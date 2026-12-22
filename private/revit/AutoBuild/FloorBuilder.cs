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
using Segment = Tybim.Private.AutoBuild.WallRegionGeometry.Segment;

namespace Tybim.Private.AutoBuild
{
    /// <summary>依樓層切取樑牆柱截面形成樓板邊界，排除井道、樓梯與重疊樓板。</summary>
    internal class FloorBuilder
    {
        public int Created { get; private set; }
        public List<string> CreatedIds {get;} = new List<string>();
        public int SkippedShafts { get; private set; }
        public int SkippedStairs { get; private set; }
        public int Failed { get; private set; }
        // 不完全在視圖裁剪範圍內而略過的房間
        public int SkippedOutside { get; private set; }
        public List<string> Errors { get; } = new List<string>();

        public void Build(Document doc, Level level, FloorType type, List<Segment> cadLines, CadLayerReader.Region bounds = null)
        {
            doc.Regenerate();
            var diagnostics = new List<string>();
            var profiles = FloorRegionBuilder.GetProfiles(GetBoundaryElements(doc), level, diagnostics);
            Errors.AddRange(diagnostics);
            var guard = new FloorOverlapGuard(doc);
            CadLayerReader.CheckLimit(profiles.Count);
            foreach (var profile in profiles)
            {
                var points = profile.SelectMany(c => c.Tessellate()).ToList();
                if (bounds != null && !points.All(bounds.Contains)) { SkippedOutside++; continue; }
                var outline = points.Select(p => new WallRegionGeometry.Point(p.X, p.Y)).ToList();
                var inside = cadLines.Where(l => Contains(outline, (l.A + l.B) * .5)).ToList();
                if (IsShaft(outline, inside)) { SkippedShafts++; continue; }
                if (IsStair(inside)) { SkippedStairs++; continue; }
                var result = guard.TryCreate(doc, profile, type.Id, level.Id, out string reason, out long id);
                if (result == FloorCreationResult.Created)
                {
                    Created++;
                    CreatedIds.Add(id.ToString());
                }
                else if (result == FloorCreationResult.Failed)
                {
                    Failed++;
                    Errors.Add(reason);
                }
                else SkippedOverlap++;
            }
        }
        public int SkippedOverlap { get; private set; }

        private static IList<Element> GetBoundaryElements(Document doc)
        {
            ElementCategoryFilter columnsFilter = new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns);
            ElementCategoryFilter beamsFilter = new ElementCategoryFilter(BuiltInCategory.OST_StructuralFraming);
            ElementCategoryFilter architecturalColumnsFilter = new ElementCategoryFilter(BuiltInCategory.OST_Columns);
            LogicalOrFilter filter = new LogicalOrFilter(new List<ElementFilter> { columnsFilter, architecturalColumnsFilter, beamsFilter, new ElementCategoryFilter(BuiltInCategory.OST_Walls) });

            // Plan visibility/view range may exclude beams needed to close the slab boundary.
            // Collect the model for plan mode, then filter by the target level's elevation.
            FilteredElementCollector collector = new FilteredElementCollector(doc);
            return collector
                .WherePasses(filter)
                .WhereElementIsNotElementType()
                .Where(element => !(element is Wall wall) || wall.WallType.Kind == WallKind.Basic)
                .ToList();
        }
        // 電梯井、管道間：房間內有兩條互相交叉、長度達房間對角線 60% 的斜線（打叉）
        private static bool IsShaft(List<WallRegionGeometry.Point> outline, List<Segment> inside)
        {
            double width = outline.Max(p => p.X) - outline.Min(p => p.X), height = outline.Max(p => p.Y) - outline.Min(p => p.Y);
            double diagonal = Math.Sqrt(width * width + height * height);
            var longLines = inside.Where(l => l.Length >= 0.6 * diagonal).ToList();
            for (int i = 0; i < longLines.Count; i++)
                for (int j = i + 1; j < longLines.Count; j++)
                    if (Intersects(longLines[i], longLines[j])) return true;
            return false;
        }

        // 樓梯：至少 6 條平行、長度相近的線，相鄰間距 20～35 cm 連續出現（踏步）
        private static bool IsStair(List<Segment> inside)
        {
            foreach (var group in inside.Where(l => l.Length > 60 / 30.48).GroupBy(l => Math.Round(Angle(l) / (Math.PI / 180))))
            {
                var lines = group.ToList();
                if (lines.Count < 6) continue;
                double angle = Angle(lines[0]);
                double nx = -Math.Sin(angle), ny = Math.Cos(angle);
                var offsets = lines.Select(l => ((l.A.X + l.B.X) / 2 * nx + (l.A.Y + l.B.Y) / 2 * ny)).OrderBy(o => o).ToList();
                int run = 1;
                for (int i = 1; i < offsets.Count; i++)
                {
                    double gap = (offsets[i] - offsets[i - 1]) * 30.48;
                    run = gap >= 20 && gap <= 35 ? run + 1 : gap < 1 ? run : 1;
                    if (run >= 6) return true;
                }
            }
            return false;
        }

        private static double Angle(Segment l)
        {
            double a = Math.Atan2(l.B.Y - l.A.Y, l.B.X - l.A.X);
            return a < 0 ? a + Math.PI : a >= Math.PI ? a - Math.PI : a;
        }

        private static bool Intersects(Segment a, Segment b)
        {
            double dx1 = a.B.X - a.A.X, dy1 = a.B.Y - a.A.Y, dx2 = b.B.X - b.A.X, dy2 = b.B.Y - b.A.Y;
            double det = dx1 * dy2 - dy1 * dx2;
            if (Math.Abs(det) < 1e-9 * a.Length * b.Length || Math.Abs(det) < 0.2 * a.Length * b.Length) return false;
            double t = ((b.A.X - a.A.X) * dy2 - (b.A.Y - a.A.Y) * dx2) / det, u = ((b.A.X - a.A.X) * dy1 - (b.A.Y - a.A.Y) * dx1) / det;
            return t > 0.1 && t < 0.9 && u > 0.1 && u < 0.9;
        }

        private static bool Contains(List<WallRegionGeometry.Point> p, WallRegionGeometry.Point q)
        {
            bool inside = false;
            for (int i = 0, j = p.Count - 1; i < p.Count; j = i++)
                if ((p[i].Y > q.Y) != (p[j].Y > q.Y) && q.X < (p[j].X - p[i].X) * (q.Y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X)
                    inside = !inside;
            return inside;
        }
    }
}
