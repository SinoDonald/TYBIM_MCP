// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Tybim.Private.Common;
using Tybim.Private.AutoBuild.Models;
namespace Tybim.Private.AutoBuild { internal sealed class CadBeamBuilder { internal CadBeamCreationInfo Info {get;set;}
        internal ExtensionResult<CadBeamCreationResult> CreateBeams(Document doc)
        {
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            CadLayerReader.DefaultLevels(doc, out Level defaultLevel, out _);
            Level level = string.IsNullOrWhiteSpace(Info.Level) ? defaultLevel : levels.FirstOrDefault(l => l.Name == Info.Level);
            if (level == null)
                return Fail("請指定梁所在樓層（level），或切換到該樓層的平面視圖。");
            var fixedSymbol = Info.BeamTypeId.HasValue ? doc.GetElement(ElementIdHelper.FromLong(Info.BeamTypeId.Value)) as FamilySymbol : null;
            if ((Info.BeamTypeId.HasValue || !Info.PairEdges) && fixedSymbol?.Category?.Id.Value != (long)BuiltInCategory.OST_StructuralFraming)
                return Fail("單線建樑或指定樑型時，須指定有效的結構構架類型 beamTypeId。");
            if (!(Info.MinWidthMm > 0 && Info.MaxWidthMm >= Info.MinWidthMm && Info.MaxWidthMm <= 10000))
                return Fail("樑寬範圍無效。");
            var stats = new CadBeamCreationResult { Level = level.Name };
            var reader = new CadLayerReader(doc) { Bounds = CadLayerReader.CropRegion(doc.ActiveView) };
            stats.CroppedToView = reader.Bounds != null;
            reader.Read(Info.ImportIds);
            if (reader.Imports.Count == 0)
                return Fail("目前視圖沒有連結的 CAD，請切換到含有結構平面 DWG 連結的平面視圖。");

            double tolerance = 1 / 304.8;
            var layerLines = reader.Lines.Where(l => Math.Abs(l.Start.Z - l.End.Z) <= tolerance)
                .Select(l => new KeyValuePair<string, WallRegionGeometry.Segment>(l.Layer,
                    new WallRegionGeometry.Segment(new WallRegionGeometry.Point(l.Start.X, l.Start.Y), new WallRegionGeometry.Point(l.End.X, l.End.Y))))
                .Where(l => l.Value.Length > tolerance).ToList();
            stats.LayersAutoDetected = Info.Layers == null || Info.Layers.Count == 0;
            // 自動判定：名稱像梁圖層，且有足夠的平行雙線
            var beamLayers = new HashSet<string>(stats.LayersAutoDetected
                ? WallLayerDetector.Analyze(layerLines.Where(l => (StructureDetector.LooksLikeBeamLayer(l.Key) || BeamGeometry.IsSuggestedLayer(l.Key))), 120 / 30.48)
                    .Where(a => a.PairedRatio >= 0.3 && a.PairedLength >= 2 / 0.3048).Select(a => a.Layer)
                : Info.Layers);
            if (stats.LayersAutoDetected && !Info.PairEdges)
                beamLayers.UnionWith(reader.Layers.Where(BeamGeometry.IsSuggestedLayer));
            stats.UsedLayers = beamLayers.Where(reader.Layers.Contains).OrderBy(l => l).ToList();
            if (stats.UsedLayers.Count == 0)
                return Fail(stats.LayersAutoDetected
                    ? "無法自動判定梁圖層。請用 get_cad_layers 查看圖層後指定 layers。"
                    : "連結 CAD 中找不到指定的梁圖層：" + string.Join("、", Info.Layers));

            var texts = DwgTextReader.Read(doc, reader, stats.Notes);
            var existing = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFraming)
                .OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Where(e => e.StructuralType == Autodesk.Revit.DB.Structure.StructuralType.Beam)
                .Select(e => (e.Location as LocationCurve)?.Curve).OfType<Line>().Where(line => line.IsBound && Math.Abs(line.GetEndPoint(0).Z - level.ProjectElevation) <= tolerance && Math.Abs(line.GetEndPoint(1).Z - level.ProjectElevation) <= tolerance)
                .Select(line => new WallRegionGeometry.Segment(BeamGeometry.ToPlan(line.GetEndPoint(0)),
                    BeamGeometry.ToPlan(line.GetEndPoint(1)))).Where(axis => axis.Length > tolerance).ToList();
            var beams = new List<StructureDetector.Beam>();
            foreach (var import in reader.Lines.Where(line => beamLayers.Contains(line.Layer)).GroupBy(line => line.ImportId))
            {
                var geometry = BeamGeometry.Build(import, existing, Info.PairEdges, Info.MinWidthMm / 304.8, Info.MaxWidthMm / 304.8,
                    doc.Application.ShortCurveTolerance, 0);
                beams.AddRange(geometry.Candidates.Select(c => new StructureDetector.Beam { Axis = c.Axis, Width = c.Width }));
                existing.AddRange(geometry.Candidates.Select(c => c.Axis));
                stats.Notes.Add(geometry.Summary);
            }
            StructureDetector.ReadLabels(beams, texts);
            stats.BeamsDetected = beams.Count;
            stats.Labeled = beams.Count(b => b.Label != null && !b.Label.EndsWith("（沿用）"));
            stats.LabelInherited = beams.Count(b => b.Label != null && b.Label.EndsWith("（沿用）"));
            stats.Unlabeled = beams.Count(b => b.Label == null);
            if (beams.Count == 0)
                return new ExtensionResult<CadBeamCreationResult> { Success = false, Message = "所選圖層找不到梁的雙線（間距 15～120 cm 的平行線）。", Response = stats };

            var columns = new List<StructureDetector.Column>();
            Level below = levels.LastOrDefault(l => l.Elevation < level.Elevation - 1e-6);
            if (Info.PlaceColumns && below != null)
            {
                var circles = reader.Circles.Select(c => new KeyValuePair<string, Tuple<WallRegionGeometry.Point, double>>(c.Layer,
                    Tuple.Create(new WallRegionGeometry.Point(c.Center.X, c.Center.Y), c.Radius)));
                var found = StructureDetector.FindColumns(layerLines, circles, tolerance, beams.Select(b => b.Axis).ToList());
                var chosen = Info.ColumnLayers != null && Info.ColumnLayers.Count > 0
                    ? found.Where(f => Info.ColumnLayers.Contains(f.Layer)).ToList()
                    : found.Where(f => f.Recommended && StructureDetector.LooksLikeColumnLayer(f.Layer)).ToList();
                stats.ColumnLayers = chosen.Select(f => f.Layer).OrderBy(l => l).ToList();
                columns = StructureDetector.Distinct(chosen.SelectMany(f => f.Columns), tolerance);
            }
            else if (Info.PlaceColumns) stats.Notes.Add("梁所在樓層下方沒有樓層，未放置柱。");

            CadLayerReader.CheckLimit(beams.Count + columns.Count);
            using (var transaction = new Transaction(doc, columns.Count > 0 ? "自動建梁、柱" : "自動建梁"))
            {
                var failureOptions = transaction.GetFailureHandlingOptions();
                failureOptions.SetFailuresPreprocessor(new WarningSwallower());
                transaction.SetFailureHandlingOptions(failureOptions);
                transaction.Start();
                var placer = new StructurePlacer(doc, stats.Notes);
                stats.BeamsPlaced = placer.PlaceBeams(beams, level, Info.DefaultDepthRatio > 0 ? Info.DefaultDepthRatio : 1.4, out int skippedSteel, fixedSymbol);
                stats.SkippedSteel = skippedSteel;
                if (columns.Count > 0) stats.ColumnsPlaced = placer.PlaceColumns(columns, below, level).Count;
                stats.TypeCounts = placer.TypeCounts;
                stats.CreatedTypes = placer.CreatedTypes;
                stats.Failed = placer.Failed;
                stats.Errors = placer.Errors;
                stats.ElementIds = placer.CreatedIds;
                if (transaction.Commit() != TransactionStatus.Committed)
                    return Fail("建梁交易未成功提交，請檢查 Revit 的錯誤訊息。");
            }

            string message = $"已建立梁 {stats.BeamsPlaced} 支（共辨識 {stats.BeamsDetected} 支，梁頂齊 {level.Name}）。\n" +
                $"使用圖層{(stats.LayersAutoDetected ? "（自動判定）" : "")}：{string.Join("、", stats.UsedLayers)}" +
                (stats.CroppedToView ? "（只處理目前視圖裁剪範圍內的圖形）" : "") + "\n" +
                $"梁尺寸：依標註 {stats.Labeled}、沿用同線標註 {stats.LabelInherited}、無標註 {stats.Unlabeled}（梁深採梁寬 × {Info.DefaultDepthRatio}）";
            if (stats.SkippedSteel > 0) message += $"\n鋼梁 {stats.SkippedSteel} 支：專案中沒有相同斷面（例如 H500X200）的結構構架類型，未放置，請先載入鋼梁族群。";
            if (Info.PlaceColumns && below != null)
                message += stats.ColumnLayers.Count == 0 ? "\n結構柱：此平面沒有柱輪廓，未放置。" :
                    $"\n結構柱 {stats.ColumnsPlaced} 支（{below.Name} → {level.Name}，圖層：{string.Join("、", stats.ColumnLayers)}）";
            if (stats.TypeCounts.Count > 0) message += "\n類型：" + string.Join("、", stats.TypeCounts.Select(p => $"{p.Key} {p.Value}"));
            if (stats.CreatedTypes.Count > 0) message += "\n新建類型：" + string.Join("、", stats.CreatedTypes);
            if (stats.Failed > 0) message += $"\n放置失敗 {stats.Failed} 處" + (stats.Errors.Count == 0 ? "" : "：" + string.Join("；", stats.Errors));
            foreach (var note in stats.Notes) message += "\n" + note;
            return new ExtensionResult<CadBeamCreationResult> { Success = stats.BeamsPlaced + stats.ColumnsPlaced > 0, Message = message, Response = stats };
        }

        private static ExtensionResult<CadBeamCreationResult> Fail(string message)
        {
            return new ExtensionResult<CadBeamCreationResult> { Success = false, Message = message };
        }

        private class WarningSwallower : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
            {
                foreach (var failure in failuresAccessor.GetFailureMessages())
                    if (failure.GetSeverity() == FailureSeverity.Warning) failuresAccessor.DeleteWarning(failure);
                return FailureProcessingResult.Continue;
            }
        }


}}
