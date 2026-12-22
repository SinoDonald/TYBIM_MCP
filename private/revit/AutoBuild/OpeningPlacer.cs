using System;
using System.Collections.Generic;
using System.Linq;
// ============================================================================
//  TYBIM_MCP 自有開發功能
//  開發者：拓源數位科技
//  Copyright © 2026 開發者保留所有權利。
//  本檔案不適用專案根目錄之 MIT 授權；未經開發者書面授權，
//  不得使用、複製、修改或散布。詳見 private/LICENSE.md
// ============================================================================
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Tybim.Private.AutoBuild.Models;
using Kind = Tybim.Private.AutoBuild.OpeningDetector.Kind;
using Segment = Tybim.Private.AutoBuild.WallRegionGeometry.Segment;

namespace Tybim.Private.AutoBuild
{
    /// <summary>
    /// 把 OpeningDetector 判斷出的門窗放到牆上：選用專案中寬度最接近的門窗類型（相差超過 10 mm 時複製一個等寬類型），
    /// 再依平面圖中族群自身的開門弧線調整開門方向與鉸鏈側；須在已開始的交易中呼叫
    /// </summary>
    internal class OpeningPlacer
    {
        private static readonly string[] DoubleWords = { "DOUBLE", "PAIR", "雙" };
        private static readonly string[] SlidingWords = { "SLIDING", "SLIDE", "推拉", "拉門", "滑" };
        private const double MatchTolerance = 10 / 304.8;

        private readonly Document _doc;
        private readonly Level _level;
        private readonly CadWallCreationResult _stats;
        private readonly List<FamilySymbol> _doors, _windows;

        public OpeningPlacer(Document doc, Level level, CadWallCreationResult stats)
        {
            _doc = doc; _level = level; _stats = stats;
            _doors = Symbols(BuiltInCategory.OST_Doors);
            _windows = Symbols(BuiltInCategory.OST_Windows);
        }

        public void Place(IEnumerable<OpeningDetector.Opening> openings, List<Tuple<Segment, Wall>> hosts, double? sillHeight)
        {

            foreach (var opening in openings)
            {
                var c = opening.Center;
                if (opening.Kind == Kind.Unknown)
                {
                    _stats.UnknownOpenings.Add($"({Math.Round(c.X * 304.8)}, {Math.Round(c.Y * 304.8)}) 寬 {Math.Round(opening.Width * 304.8)} mm");
                    continue;
                }
                var a = new XYZ(opening.Start.X, opening.Start.Y, _level.ProjectElevation);
                var b = new XYZ(opening.End.X, opening.End.Y, _level.ProjectElevation);
                var matches = hosts.Select(h => h.Item2).Where(w => w.LevelId == _level.Id &&
                    w.Location is LocationCurve lc && lc.Curve is Line line && Fits(line, a, b, w.Width)).Take(2).ToList();
                var host = matches.Count == 1 ? matches[0] : null;
                void Report(string reason)
                {
                    _stats.OpeningFailures++;
                    var issue = new WallIssue { Stage = "opening", Reason = reason,
                        WallIds = matches.Select(w => w.Id.Value.ToString()).ToList(),
                        LocationMm = new[] { c.X * 304.8, c.Y * 304.8, _level.ProjectElevation * 304.8 } };
                    _stats.Issues.Add(issue);
                    _stats.Errors.Add(reason);
                }
                if (host == null) { Report("缺少唯一且涵蓋全寬的宿主牆。"); continue; }
                bool window = opening.Kind == Kind.Window;
                FamilySymbol symbol = null;
                FamilyInstance instance = null;
                var outcome = JoinPairTransaction.Run(_doc, window ? "放置窗" : "放置門", () =>
                {
                    symbol = SymbolFor(opening.Kind, opening.Width);
                    if (symbol == null) throw new InvalidOperationException("找不到符合 CAD 種類與寬度的族型。");
                    var line = (Line)((LocationCurve)host.Location).Curve;
                    var origin = line.GetEndPoint(0);
                    var direction = line.Direction;
                    double station = ((a + b) * 0.5 - origin).DotProduct(direction);
                    double width = WidthParameter(symbol)?.AsDouble() ?? 0;
                    if (width <= 0 || line.Length < width) throw new InvalidOperationException("宿主牆長度不足或族型寬度無效。");
                    double adjusted = Math.Max(width / 2, Math.Min(station, line.Length - width / 2));
                    if (Math.Abs(adjusted - station) > Math.Abs(width - opening.Width) / 2 + 0.003)
                        throw new InvalidOperationException("族型開口超出宿主牆端。");
                    var point = origin + adjusted * direction;
                    if (!window)
                    {
                        double height = symbol.get_Parameter(BuiltInParameter.FAMILY_HEIGHT_PARAM)?.AsDouble() ?? 0;
                        if (height <= 0 || point.Z + height > host.get_BoundingBox(null).Max.Z + 0.003)
                            throw new InvalidOperationException("門高無效或高於宿主牆。");
                    }
                    if (!symbol.IsActive) { symbol.Activate(); _doc.Regenerate(); }
                    instance = _doc.Create.NewFamilyInstance(point, symbol, host, _level, StructuralType.NonStructural);
                    var sill = instance.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                    if (sill != null && !sill.IsReadOnly && (!window || sillHeight.HasValue))
                        sill.Set(window ? sillHeight.Value / 304.8 : 0);
                    if (opening.Kind == Kind.Door || opening.Kind == Kind.DoubleDoor)
                        Orient(new List<Tuple<FamilyInstance, OpeningDetector.Opening>> { Tuple.Create(instance, opening) });
                }, () => instance?.Host?.Id == host.Id);
                if (outcome.Committed) Count(opening.Kind, symbol);
                else Report(outcome.Error);
            }
        }

        private static bool Fits(Line line, XYZ a, XYZ b, double thickness)
        {
            var origin = line.GetEndPoint(0);
            var direction = line.Direction;
            double u = (a - origin).DotProduct(direction), v = (b - origin).DotProduct(direction);
            return Math.Abs((b-a).Normalize().DotProduct(direction)) >= 0.999 &&
                Math.Min(u,v) >= -0.003 && Math.Max(u,v) <= line.Length + 0.003 &&
                Math.Max((origin + direction*u).DistanceTo(a), (origin + direction*v).DistanceTo(b)) <= thickness/2 + 0.03;
        }

        // 依族群自己在平面圖畫的開門弧線，翻轉開門方向（facing）與鉸鏈側（hand）以符合 CAD
        private void Orient(List<Tuple<FamilyInstance, OpeningDetector.Opening>> doors)
        {
            if (doors.Count == 0) return;
            var view = _doc.ActiveView as ViewPlan;
            if (view == null || view.GenLevel?.Id != _level.Id)
                view = new FilteredElementCollector(_doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .FirstOrDefault(v => !v.IsTemplate && v.GenLevel?.Id == _level.Id);
            if (view == null) { _stats.OrientationNote = "找不到基準樓層的平面視圖，門的開啟方向未依 CAD 調整。"; return; }
            _doc.Regenerate();
            var options = new Options { View = view };
            int unresolved = 0;
            foreach (var pair in doors)
            {
                var instance = pair.Item1; var opening = pair.Item2;
                var arc = SwingArc(instance, options);
                if (arc == null) { unresolved++; continue; }
                var c = opening.Center;
                var center = new XYZ(c.X, c.Y, 0);
                var normal = new XYZ(opening.SwingSide.X, opening.SwingSide.Y, 0);
                var along = new XYZ(opening.End.X - opening.Start.X, opening.End.Y - opening.Start.Y, 0).Normalize();
                var mid = arc.Evaluate(0.5, true); mid = new XYZ(mid.X, mid.Y, 0);
                bool flipFacing = (mid - center).DotProduct(normal) < 0;
                bool flipHand = false;
                if (opening.Kind == Kind.Door)
                {
                    var hinge = new XYZ(opening.Hinge.X, opening.Hinge.Y, 0);
                    var familyHinge = new XYZ(arc.Center.X, arc.Center.Y, 0);
                    flipHand = (familyHinge - center).DotProduct(along) * (hinge - center).DotProduct(along) < 0;
                }
                if (flipFacing && instance.CanFlipFacing) instance.flipFacing();
                if (flipHand && instance.CanFlipHand) instance.flipHand();
            }
            if (unresolved > 0) _stats.OrientationNote = $"{unresolved} 樘門的族群在平面圖沒有開門弧線，開啟方向未依 CAD 調整，請檢查。";
        }

        // 族群在平面視圖中最大的圓弧即為開門弧線
        private static Arc SwingArc(FamilyInstance instance, Options options)
        {
            var arcs = new List<Arc>();
            Collect(instance.get_Geometry(options), arcs);
            return arcs.Where(a => a.IsBound).OrderByDescending(a => a.Radius).FirstOrDefault();
        }

        private static void Collect(GeometryElement geometry, List<Arc> arcs)
        {
            if (geometry == null) return;
            foreach (GeometryObject obj in geometry)
            {
                if (obj is GeometryInstance gi) Collect(gi.GetInstanceGeometry(), arcs);
                else if (obj is Arc arc) arcs.Add(arc);
            }
        }

        // 依門窗種類挑族群：雙開門用名稱含 Double／雙 的族群，推拉門用含 Sliding／推拉 的族群（沒有就用一般門），
        // 再選寬度最接近的類型；相差超過 10 mm 時複製一個等寬類型
        private FamilySymbol SymbolFor(Kind kind, double width)
        {
            List<FamilySymbol> pool;
            if (kind == Kind.Window) pool = _windows;
            else
            {
                var doubles = _doors.Where(s => Has(s, DoubleWords)).ToList();
                var sliding = _doors.Where(s => Has(s, SlidingWords)).ToList();
                var single = _doors.Except(doubles).Except(sliding).ToList();
                pool = kind == Kind.DoubleDoor ? doubles : kind == Kind.SlidingDoor ? sliding : single;
                if (kind == Kind.Door)
                    pool = pool.Where(s => Has(s, new[] { "single", "單開", "单开", "單扇" })).ToList();
                return pool.Where(s => WidthParameter(s)?.StorageType == StorageType.Double)
                    .Where(s => Math.Abs(WidthParameter(s).AsDouble() - width) <= Math.Min(100 / 304.8, width * 0.12))
                    .OrderBy(s => Math.Abs(WidthParameter(s).AsDouble() - width)).ThenBy(s => s.Id.Value).FirstOrDefault();
            }
            var candidates = pool.Where(s => WidthParameter(s) != null).ToList();
            if (candidates.Count == 0) return pool.FirstOrDefault();
            var best = candidates.OrderBy(s => Math.Abs(WidthParameter(s).AsDouble() - width)).ThenBy(s => s.Name).First();
            if (Math.Abs(WidthParameter(best).AsDouble() - width) <= MatchTolerance) return best;
            string name = $"{best.Name} {Math.Round(width * 304.8)}mm";
            var existing = best.Family.GetFamilySymbolIds().Select(id => _doc.GetElement(id)).OfType<FamilySymbol>().FirstOrDefault(s => s.Name == name);
            if (existing != null) return existing;
            var parameter = WidthParameter(best);
            if (parameter.IsReadOnly) return best;
            var copy = (FamilySymbol)best.Duplicate(name);
            WidthParameter(copy).Set(width);

            return copy;
        }

        private static Parameter WidthParameter(FamilySymbol symbol)
        {
            return symbol.get_Parameter(BuiltInParameter.DOOR_WIDTH) ?? symbol.get_Parameter(BuiltInParameter.WINDOW_WIDTH) ??
                symbol.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM) ?? symbol.LookupParameter("Width") ?? symbol.LookupParameter("寬度");
        }

        private List<FamilySymbol> Symbols(BuiltInCategory category)
        {
            return new FilteredElementCollector(_doc).OfClass(typeof(FamilySymbol)).OfCategory(category).Cast<FamilySymbol>().Where(s => s.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBasedHosted).ToList();
        }

        private static bool Has(FamilySymbol symbol, string[] words)
        {
            string name = symbol.FamilyName + " " + symbol.Name;
            return words.Any(w => name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool OnSegment(Segment s, WallRegionGeometry.Point p, double tolerance)
        {
            double dx = s.B.X - s.A.X, dy = s.B.Y - s.A.Y, length = s.Length;
            double t = ((p.X - s.A.X) * dx + (p.Y - s.A.Y) * dy) / length;
            double offset = Math.Abs((p.X - s.A.X) * dy - (p.Y - s.A.Y) * dx) / length;
            return t >= -0.003 && t <= length + 0.003 && offset <= tolerance;
        }

        private void Count(Kind kind, FamilySymbol symbol)
        {
            if (kind == Kind.Door) _stats.DoorsPlaced++;
            else if (kind == Kind.DoubleDoor) _stats.DoubleDoorsPlaced++;
            else if (kind == Kind.SlidingDoor) _stats.SlidingDoorsPlaced++;
            else _stats.WindowsPlaced++;
            string key = $"{symbol.FamilyName}：{symbol.Name}";
            _stats.OpeningTypeCounts[key] = (_stats.OpeningTypeCounts.TryGetValue(key, out int n) ? n : 0) + 1;
        }
    }
}
