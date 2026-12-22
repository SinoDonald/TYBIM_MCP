// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Tybim.Private.Common;
using Tybim.Private.AutoBuild.Models;
namespace Tybim.Private.AutoBuild { internal sealed class CadWallBuilder { internal CadWallCreationInfo Info {get;set;}
        internal ExtensionResult<CadWallCreationResult> CreateWalls(UIApplication uiapp)
        {
            Document doc = uiapp.ActiveUIDocument.Document;
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            // 省略樓層時：基準為目前平面視圖的樓層，頂部為基準的上一層
            CadLayerReader.DefaultLevels(doc, out Level defaultBase, out _);
            Level bottom = string.IsNullOrWhiteSpace(Info.BaseLevel) ? defaultBase : levels.FirstOrDefault(l => l.Name == Info.BaseLevel);
            Level top = !string.IsNullOrWhiteSpace(Info.TopLevel) ? levels.FirstOrDefault(l => l.Name == Info.TopLevel) :
                bottom == null ? null : levels.FirstOrDefault(l => l.Elevation > bottom.Elevation + 1e-6);
            if (bottom == null || top == null || top.Elevation <= bottom.Elevation)
                return Fail("請指定有效的基準／頂部樓層，且頂部樓層須高於基準樓層（省略時使用目前平面視圖的樓層與其上一層）。");
            // 未指定類型時優先同厚度；必要時複製單層牆型，不改動既有類型。
            var basicTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                .Where(t => t.Kind == WallKind.Basic).ToList();
            bool autoType = string.IsNullOrWhiteSpace(Info.WallTypeName) && !Info.WallTypeId.HasValue;
            WallType fixedType = autoType ? null : FindWallType(doc);
            if (autoType ? basicTypes.Count == 0 : fixedType == null || fixedType.Kind != WallKind.Basic)
                return Fail("找不到指定的基本牆類型，請先用 get_cad_layers 查詢可用的牆類型。");

            var reader = CadInputs.Read(doc, Info.ImportIds);
            if (reader.Imports.Count == 0)
                return Fail("目前視圖沒有連結的 CAD，請切換到含有 DWG 連結的平面視圖。");
            double maxThickness = Info.MaxThickness / 304.8;
            bool autoLayers = Info.Layers == null || Info.Layers.Count == 0;
            // 省略圖層時：依雙線特徵判定的牆線圖層，加上全部開口圖層
            var selected = new HashSet<string>(autoLayers
                ? reader.AnalyzeLayers(maxThickness).Where(a => a.Recommended).Select(a => a.Layer)
                : Info.Layers);
            if (autoLayers && selected.Count == 0)
                return Fail("無法自動判定牆線圖層（沒有圖層具有足夠的平行雙線）。請用 get_cad_layers 查看各圖層統計後指定 layers。");
            if (autoLayers) selected.UnionWith(reader.Layers.Where(WallRegionGeometry.IsOpeningLayer));
            var missing = selected.Where(l => !reader.Layers.Contains(l)).ToList();
            if (missing.Count == selected.Count)
                return Fail("連結 CAD 中找不到指定的圖層：" + string.Join("、", missing));

            double tolerance = 1 / 304.8; // 1 mm
            double minimumLength = Math.Max(uiapp.Application.ShortCurveTolerance, tolerance);
            var stats = new CadWallCreationResult
            {
                UnsupportedCurves = reader.UnsupportedCurves.Where(p => selected.Contains(p.Key)).Sum(p => p.Value),
                UsedLayers = selected.Where(reader.Layers.Contains).OrderBy(l => l).ToList(),
                LayersAutoDetected = autoLayers,
                BaseLevel = bottom.Name,
                TopLevel = top.Name
            };
            // 中心線連同其 CAD 牆厚
            var centerLines = new List<Tuple<WallRegionGeometry.Segment, double>>();
            // 開口圖層已補齊的牆缺口（放置門窗用）
            var gaps = new List<WallRegionGeometry.Gap>();
            // 不同的 DWG 連結分開求牆，避免互相干擾。
            var heights = levels.Where(level => level.Elevation >= bottom.Elevation && level.Elevation < top.Elevation)
                .Select(level => level.ProjectElevation + 10 / 304.8).Distinct().ToList();
            var columnFaces = ColumnWallCaps.ReadFaces(doc, heights);
            foreach (var import in reader.Lines.Where(l => selected.Contains(l.Layer)).GroupBy(l => l.ImportId))
            {
                var input = new List<KeyValuePair<string, WallRegionGeometry.Segment>>();
                var openings = new List<WallRegionGeometry.Segment>();
                foreach (var line in import)
                {
                    if (Math.Abs(line.Start.Z - line.End.Z) > tolerance) { stats.NonPlanarLines++; continue; }
                    var segment = new WallRegionGeometry.Segment(new WallRegionGeometry.Point(line.Start.X, line.Start.Y),
                        new WallRegionGeometry.Point(line.End.X, line.End.Y));
                    if (WallRegionGeometry.IsOpeningLayer(line.Layer)) openings.Add(segment);
                    else input.Add(new KeyValuePair<string, WallRegionGeometry.Segment>(line.Layer, segment));
                }
                var built = WallPairBuilder.Build(input, maxThickness, tolerance, openings);
                centerLines.AddRange(built.Walls.Where(w => w.Axis.Length > minimumLength).Select(w => Tuple.Create(w.Axis, w.Thickness)));
                var rails = input.Select(pair => pair.Value).ToList();
                var axes = built.Walls.Select(w => w.Axis).ToList();
                foreach (var w in built.Walls) w.Axis.WidthMm = (int)Math.Round(w.Thickness * 304.8);
                var caps = ColumnWallCaps.Find(rails, columnFaces, heights, maxThickness);
                var region = WallRegionGeometry.Build(rails.Concat(caps), tolerance, maxThickness);
                foreach (var axis in region.CenterLines.Where(a => a.WidthMm > 0 && a.Length > minimumLength))
                {
                    if (axes.Any(a => AlignedOverlap(axis, a, tolerance))) continue;
                    axes.Add(axis);
                    centerLines.Add(Tuple.Create(axis, axis.WidthMm / 304.8));
                }
                foreach (var span in WallRegionGeometry.FramedOpeningHosts(openings, rails, axes, maxThickness, tolerance).ToList())
                {
                    if (span.WidthMm <= 0 || axes.Any(a => AlignedOverlap(span, a, tolerance))) continue;
                    axes.Add(span);
                    centerLines.Add(Tuple.Create(span, span.WidthMm / 304.8));
                    gaps.Add(new WallRegionGeometry.Gap { Start = span.A, End = span.B, Width = span.WidthMm / 304.8 });
                }
                var radii = reader.Arcs.Where(a => a.ImportId == import.Key && selected.Contains(a.Layer) && a.SwingStart != null)
                    .SelectMany(a => new[] { a.SwingStart, a.SwingEnd }.Select(end =>
                        new WallRegionGeometry.Segment(BeamGeometry.ToPlan(a.Center), BeamGeometry.ToPlan(end)))).ToList();
                var swingHosts = radii.Select(r => WallRegionGeometry.SwingHost(r, axes)).Where(h => h != null)
                    .Concat(WallRegionGeometry.DoubleDoorHosts(radii, axes)).ToList();
                foreach (var span in swingHosts)
                {
                    if (span.WidthMm <= 0 || axes.Any(a => WallRegionGeometry.CoversDoor(a, span))) continue;
                    axes.Add(span);
                    centerLines.Add(Tuple.Create(span, span.WidthMm / 304.8));
                    gaps.Add(new WallRegionGeometry.Gap { Start = span.A, End = span.B, Width = span.WidthMm / 304.8 });
                }
                gaps.AddRange(built.Gaps);
                stats.JoinedOpenings += built.Gaps.Count;
                stats.SkippedPatterns += built.Patterns;
                stats.SkippedSymbols += built.Symbols;
                stats.SkippedIsolated += built.Isolated;
            }
            // 門窗：依牆中心線的缺口與全部圖層的線、圓弧判斷（不看圖層名稱），門窗缺口補成連續牆
            var openingList = new List<OpeningDetector.Opening>();
            // 全部圖層的水平直線（門窗、柱、樓板判斷用）
            var layerLines = CadInputs.LayerLines(reader);
            var allLines = layerLines.Select(l => l.Value).ToList();
            // 門、窗分別開關；舊版 PlaceOpenings 代表兩者都放
            bool placeDoors = Info.PlaceDoors || Info.PlaceOpenings, placeWindows = Info.PlaceWindows || Info.PlaceOpenings;
            Func<OpeningDetector.Kind, bool> wanted = k => k != OpeningDetector.Kind.Unknown && OpeningSelection.Includes(k, placeDoors, placeWindows);
            if ((placeDoors || placeWindows) && centerLines.Count > 0)
            {
                var detected = OpeningDetector.Detect(centerLines, gaps, allLines, CadInputs.Arcs(reader), tolerance, 400 / 304.8, 3600 / 304.8, wanted);
                // 只放要求的種類；無法判斷的缺口只回報
                openingList = detected.Openings.Where(o => o.Kind == OpeningDetector.Kind.Unknown || wanted(o.Kind)).ToList();
                centerLines = detected.CenterLines.Where(c => c.Item1.Length > minimumLength).ToList();
            }
            stats.CenterLines = centerLines.Count;
            // 結構柱：封閉小矩形或圓、尺寸重複且貼著牆的圖層（或指定的圖層）
            var columns = new List<StructureDetector.Column>();
            if (Info.PlaceColumns && centerLines.Count > 0)
            {
                columns = CadInputs.Columns(reader, layerLines, Info.ColumnLayers, centerLines.Select(c => c.Item1).ToList(), out var columnLayers);
                stats.ColumnLayers = columnLayers;
            }
            if (centerLines.Count == 0)
                return new ExtensionResult<CadWallCreationResult>
                {
                    Success = false,
                    Message = (autoLayers ? "自動判定的圖層（" + string.Join("、", stats.UsedLayers) + "）" : "所選圖層") +
                        $"未找到可建牆的平行雙線（間距 50～{Info.MaxThickness} mm、直線）。\n" +
                        Summary(stats),
                    Response = stats
                };

            var stories = Info.ByLevel ? levels.Where(l => l.Elevation >= bottom.Elevation && l.Elevation <= top.Elevation)
                .GroupBy(l => l.Elevation).Select(g => g.First()).ToList() : new List<Level> { bottom, top };
            stories[0] = bottom; stories[stories.Count - 1] = top;

            CadLayerReader.CheckLimit(centerLines.Count * Math.Max(1, stories.Count-1) + columns.Count);
            using (var transaction = new Transaction(doc, "自動建牆" + (placeDoors ? "、門" : "") + (placeWindows ? "、窗" : "") + (Info.PlaceColumns ? "、柱" : "") + (Info.PlaceFloors ? "、樓板" : "")))
            {
                // 略過警告（例如牆重疊），避免跳出對話框卡住 MCP 呼叫。
                var ownedWallIds = new HashSet<long>();
                var warnings = new CadWallFailureHandler(ownedWallIds);
                CadWallFailureHandler.StartTransaction(transaction, warnings);
                var typeSelector = new CadWallTypeSelector(doc, basicTypes, stats.CreatedWallTypes);
                // Prepare types outside individual wall subtransactions. A failed
                // wall must not roll back a cached type used by the next wall.
                var automaticTypes = autoType ? centerLines.Select(c => c.Item2).Distinct()
                    .ToDictionary(width => width, width => typeSelector.Select(width)) : null;
                var created = new List<Wall>();
                // 基準樓層的牆與其中心線，門窗放在這些牆上
                var hosts = new List<Tuple<WallRegionGeometry.Segment, Wall>>();
                for (int i = 0; i < stories.Count - 1; i++)
                    foreach (var c in centerLines)
                    {
                        var s = c.Item1;
                        using (var step = new SubTransaction(doc))
                        {
                            step.Start();
                            try
                            {
                                WallType type = fixedType ?? automaticTypes[c.Item2];
                                Line axis = Line.CreateBound(new XYZ(s.A.X, s.A.Y, stories[i].Elevation), new XYZ(s.B.X, s.B.Y, stories[i].Elevation));
                                Wall wall = CadWallPlacement.CreateUnjoined(doc,axis,type.Id,stories[i].Id,
                                    stories[i + 1].Elevation - stories[i].Elevation);
                                wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM).Set(0);
                                wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).Set(stories[i + 1].Id);
                                ownedWallIds.Add(wall.Id.Value);
                                step.Commit();
                                created.Add(wall);
                                if (i == 0) hosts.Add(Tuple.Create(s, wall));
                                stats.WallTypeCounts[type.Name] = (stats.WallTypeCounts.TryGetValue(type.Name, out int n) ? n : 0) + 1;
                                if (autoType && Math.Abs(type.Width - c.Item2) > 1 / 304.8) stats.ThicknessMismatches++;
                            }
                            catch (Exception ex)
                            {
                                step.RollBack(); stats.Failed++;
                                if (stats.Errors.Count < 3) stats.Errors.Add(ex.Message);
                                stats.Issues.Add(new WallIssue { Reason = ex.Message,
                                    LocationMm = new[] { (s.A.X+s.B.X)*152.4, (s.A.Y+s.B.Y)*152.4, stories[i].Elevation*304.8 },
                                    Stage = "create", SourceSegmentMm = new[] { s.A.X*304.8,s.A.Y*304.8,s.B.X*304.8,s.B.Y*304.8 } });
                            }
                        }
                    }
                if (openingList.Count > 0)
                {
                    stats.PlacePendingOpenings = () => new OpeningPlacer(doc, bottom, stats).Place(openingList, hosts, Info.WindowSillHeight);
                }
                if (columns.Count > 0)
                {
                    var placer = new StructurePlacer(doc, stats.StructureNotes);
                    stats.ColumnsPlaced = placer.PlaceColumns(columns, bottom, top).Count;
                    foreach (var p in placer.TypeCounts) stats.StructureTypeCounts[p.Key] = p.Value;
                    stats.CreatedStructureTypes.AddRange(placer.CreatedTypes);
                    stats.Errors.AddRange(placer.Errors.Take(Math.Max(0, 5 - stats.Errors.Count)));
                    if (placer.Failed > 0) stats.StructureNotes.Add($"柱放置失敗 {placer.Failed} 處。");
                }
                if (Info.PlaceFloors && stats.CreatedCount + created.Count > 0)
                {
                    var floorType = CadInputs.FloorType(doc, Info.FloorTypeName);
                    if (floorType == null) stats.StructureNotes.Add("找不到樓板類型，未建立樓板。");
                    else
                    {
                        stats.FloorType = floorType.Name;
                        var builder = new FloorBuilder();
                        builder.Build(doc, bottom, floorType, allLines, reader.Bounds);
                        stats.FloorsCreated = builder.Created;
                        stats.FloorsSkippedShafts = builder.SkippedShafts;
                        stats.FloorsSkippedStairs = builder.SkippedStairs;
                        stats.FloorFailures = builder.Failed;
                stats.FloorIds = builder.CreatedIds;
                        stats.FloorsSkippedOverlap = builder.SkippedOverlap;
                stats.FloorsSkippedOutside = builder.SkippedOutside;
                        stats.Errors.AddRange(builder.Errors.Take(Math.Max(0, 5 - stats.Errors.Count)));
                    }
                }
                if (transaction.Commit() != TransactionStatus.Committed)
                {
                    stats.CreatedCount=0; stats.WallIds.Clear(); stats.CreatedWallTypes.Clear(); stats.WallTypeCounts.Clear();
                    foreach(var center in centerLines.Take(3)) stats.Issues.Add(new WallIssue {
                        Stage="create-rollback",Reason="整筆建牆交易回滾；暫時牆 ID 已失效，請依 CAD 座標定位。",
                        LocationMm=new[]{(center.Item1.A.X+center.Item1.B.X)*152.4,(center.Item1.A.Y+center.Item1.B.Y)*152.4,bottom.Elevation*304.8},
                        SourceSegmentMm=new[]{center.Item1.A.X*304.8,center.Item1.A.Y*304.8,center.Item1.B.X*304.8,center.Item1.B.Y*304.8} });
                    CadWallDiagnostics.Capture(uiapp,stats.Issues,stats.ScreenshotPaths,stats.DiagnosticNotes,3,out var failedReport);
                    stats.DiagnosticReportPath=failedReport;
                    return new ExtensionResult<CadWallCreationResult>{ Success=false,Response=stats,
                        Message="建牆交易未提交，新增 0 道牆。診斷位置僅為 CAD 候選牆段，不代表已精確定位所有失敗交點；請一併查看 failures。" };
                }
                stats.SuppressedWarnings = warnings.WarningCount;
                stats.RecoveredJoinElementIds = warnings.RecoveredJoins;
                stats.WallIds = created.Where(w => w.IsValidObject).Select(w => w.Id.ToLong().ToString()).ToList();
                stats.CreatedCount = stats.WallIds.Count;
            }

            string message = $"已生成 {stats.CreatedCount} 道牆（{bottom.Name} → {top.Name}；" +
                string.Join("、", stats.WallTypeCounts.Select(p => $"{p.Key} {p.Value} 道")) + "）。\n" +
                $"使用圖層{(autoLayers ? "（自動判定）" : "")}：{string.Join("、", stats.UsedLayers)}\n" + Summary(stats);
            message += "\n牆體先以不接合方式提交；autoJoin=true 時提交後逐組嘗試接合，失敗保留牆體。";
            CadWallDiagnostics.Capture(uiapp, stats.Issues, stats.ScreenshotPaths, stats.DiagnosticNotes, 3, out var reportPath);
            stats.DiagnosticReportPath = reportPath;
            if (reader.Bounds != null) message += "\n（只處理目前視圖裁剪範圍內的 CAD 圖形）";
            if (Info.PlaceColumns)
                message += stats.ColumnLayers.Count == 0 ? "\n結構柱：找不到柱圖層，未放置（可指定 columnLayers）。" :
                    $"\n結構柱 {stats.ColumnsPlaced} 支（圖層：{string.Join("、", stats.ColumnLayers)}）";
            if (Info.PlaceFloors && stats.FloorType != null)
            {
                message += $"\n樓板 {stats.FloorsCreated} 塊（{stats.FloorType}，依樑牆柱圍合區域）";
                if (stats.FloorsSkippedOverlap > 0) message += $"；重疊略過 {stats.FloorsSkippedOverlap} 處";
            if (stats.FloorsSkippedOutside > 0) message += $"；不完全在裁剪範圍內的房間 {stats.FloorsSkippedOutside} 個未建板";
                if (stats.FloorsSkippedShafts + stats.FloorsSkippedStairs > 0)
                    message += $"；略過電梯井／管道間 {stats.FloorsSkippedShafts}、樓梯 {stats.FloorsSkippedStairs} 處";
                if (stats.FloorFailures > 0) message += $"；失敗 {stats.FloorFailures} 處";
            }
            if (stats.StructureTypeCounts.Count > 0) message += "\n柱類型：" + string.Join("、", stats.StructureTypeCounts.Select(p => $"{p.Key} {p.Value}"));
            if (stats.CreatedStructureTypes.Count > 0) message += "\n新建類型：" + string.Join("、", stats.CreatedStructureTypes);
            foreach (var note in stats.StructureNotes) message += "\n" + note;
            if (stats.CreatedWallTypes.Count > 0)
                message += "\n依 CAD 牆厚新建類型：" + string.Join("、", stats.CreatedWallTypes);
            if (stats.RecoveredJoinElementIds.Count > 0)
                message += $"\n已解除 {stats.RecoveredJoinElementIds.Count} 組無法保持的牆接合，牆體保留，請檢查接角：" + string.Join("；", stats.RecoveredJoinElementIds);
            if (stats.ThicknessMismatches > 0)
                message += $"\n有 {stats.ThicknessMismatches} 道牆找不到厚度相符（±1 mm）的類型，也無可安全複製的單層牆型，已使用最接近的類型，請檢查。";
            if (missing.Count > 0) message += "\n找不到的圖層：" + string.Join("、", missing);
            return new ExtensionResult<CadWallCreationResult> { Success = stats.CreatedCount > 0, Message = message, Response = stats };
        }

        private WallType FindWallType(Document doc)
        {
            if (Info.WallTypeId.HasValue)
            {
                return doc.GetElement(ElementIdHelper.FromLong(Info.WallTypeId.Value)) as WallType;
            }
            return new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                .FirstOrDefault(t => t.Name == Info.WallTypeName);
        }


        private static string Summary(CadWallCreationResult s)
        {
            return $"開口圖層補齊的門窗缺口 {s.JoinedOpenings} 處；排除的雙線：樓梯／填充線 {s.SkippedPatterns}、開口符號框 {s.SkippedSymbols}、" +
                $"柱／設備等獨立小框或短線 {s.SkippedIsolated}；非水平線段 {s.NonPlanarLines}；不支援的曲線（弧形牆） {s.UnsupportedCurves}；建牆失敗 {s.Failed}" +
                (s.Errors.Count == 0 ? "" : "\n" + string.Join("\n", s.Errors));
        }

        private static bool AlignedOverlap(WallRegionGeometry.Segment axis, WallRegionGeometry.Segment pair, double tolerance)
        {
            var d = (axis.B - axis.A) * (1 / axis.Length);
            var a = pair.A - axis.A;
            var b = pair.B - axis.A;
            if (Math.Abs(a.X * d.Y - a.Y * d.X) > tolerance || Math.Abs(b.X * d.Y - b.Y * d.X) > tolerance) return false;
            double p = a.X * d.X + a.Y * d.Y, q = b.X * d.X + b.Y * d.Y;
            return Math.Min(axis.Length, Math.Max(p, q)) - Math.Max(0, Math.Min(p, q)) > tolerance;
        }

        private static ExtensionResult<CadWallCreationResult> Fail(string message)
        {
            return new ExtensionResult<CadWallCreationResult> { Success = false, Message = message };
        }



}}
