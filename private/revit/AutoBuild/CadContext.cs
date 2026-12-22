// Copyright © 2026 拓源數位科技. All rights reserved.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Tybim.Private.Common;
using Tybim.Private.AutoBuild.Models;
namespace Tybim.Private.AutoBuild { internal static class CadContext {internal static object Read(UIApplication uiapp,List<long> importIds){
                Document doc = uiapp.ActiveUIDocument.Document;
                var reader = CadInputs.Read(doc, importIds);
                var lineCounts = reader.Lines.GroupBy(l => l.Layer).ToDictionary(g => g.Key, g => g.Count());
                var analysis = reader.AnalyzeLayers(1500 / 304.8).ToDictionary(a => a.Layer);
                CadLayerReader.DefaultLevels(doc, out Level defaultBase, out Level defaultTop);
                double tolerance = 1 / 304.8;
                var columnCounts = StructureDetector.FindColumns(
                    reader.Lines.Where(l => Math.Abs(l.Start.Z - l.End.Z) <= tolerance && l.Start.DistanceTo(l.End) > tolerance)
                        .Select(l => new KeyValuePair<string, WallRegionGeometry.Segment>(l.Layer, new WallRegionGeometry.Segment(
                            new WallRegionGeometry.Point(l.Start.X, l.Start.Y), new WallRegionGeometry.Point(l.End.X, l.End.Y)))),
                    reader.Circles.Select(c => new KeyValuePair<string, Tuple<WallRegionGeometry.Point, double>>(c.Layer,
                        Tuple.Create(new WallRegionGeometry.Point(c.Center.X, c.Center.Y), c.Radius))), tolerance)
                    .ToDictionary(c => c.Layer, c => c.Columns.Count);
                var floorTypes = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().Where(t => !t.IsFoundationSlab).ToList();
                var defaultFloor = doc.GetDefaultElementTypeId(ElementTypeGroup.FloorType);

                var result = new CadLayersResult
                {
                    ActiveView = doc.ActiveView.Name,
                    CadLinks = reader.Imports.Select(i => new CadImportInfo { Id = i.Id.ToLong().ToString(), Name = i.Name }).ToList(),
                    Layers = reader.Layers.Select(layer => new CadLayerInfo
                    {
                        Name = layer,
                        LineCount = lineCounts.TryGetValue(layer, out int lines) ? lines : 0,
                        UnsupportedCurveCount = reader.UnsupportedCurves.TryGetValue(layer, out int curves) ? curves : 0,
                        IsOpeningLayer = WallRegionGeometry.IsOpeningLayer(layer),
                        PairedRatio = analysis.TryGetValue(layer, out var a) ? Math.Round(a.PairedRatio, 2) : 0,
                        PairedLength = a == null ? 0 : Math.Round(a.PairedLength * 0.3048, 1),
                        TypicalThicknesses = a == null ? new List<double>() : a.TypicalThicknesses.Select(t => Math.Round(t * 304.8)).ToList(),
                        WallLength = a == null ? 0 : Math.Round(a.WallLength * 0.3048, 1),
                        NetworkLength = a == null ? 0 : Math.Round(a.NetworkLength * 0.3048, 1),
                        MeanWallLength = a == null ? 0 : Math.Round(a.MeanWallLength * 0.3048, 2),
                        Recommended = a?.Recommended ?? false,
                        ColumnShapes = columnCounts.TryGetValue(layer, out int shapes) ? shapes : 0,
                        BeamLikeName = BeamGeometry.IsSuggestedLayer(layer) || StructureDetector.LooksLikeBeamLayer(layer)
                    }).ToList(),
                    FloorTypes = floorTypes.Select(t => t.Name).OrderBy(n => n).ToList(),
                    DefaultFloorType = floorTypes.FirstOrDefault(t => t.Id == defaultFloor)?.Name ?? floorTypes.FirstOrDefault()?.Name,
                    BeamTypes = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFraming)
                        .OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().OrderBy(t => t.FamilyName).ThenBy(t => t.Name)
                        .Select(t => new CadColumnTypeInfo { Id = t.Id.Value.ToString(), Name = t.Name, FamilyName = t.FamilyName, Category = t.Category.Name }).ToList(),
                    ColumnTypes = RevitMCP.Core.ColumnTypeSelection.Loaded(doc).Select(t => new CadColumnTypeInfo
                    {
                        Id = t.Id.ToLong().ToString(), Name = t.Name, FamilyName = t.FamilyName, Category = t.Category.Name
                    }).ToList(),
                    WallTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                        .Where(t => t.Kind == WallKind.Basic).OrderBy(t => t.Name)
                        .Select(t => new CadWallTypeInfo { Id = t.Id.ToLong().ToString(), Name = t.Name, Width = Math.Round(t.Width * 304.8, 1) })
                        .ToList(),
                    Levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation)
                        .Select(l => new CadLevelInfo { Id = l.Id.ToLong().ToString(), Name = l.Name, Elevation = Math.Round(l.Elevation * 304.8, 1) })
                        .ToList(),
                    RecommendedLayers = analysis.Values.Where(a => a.Recommended).Select(a => a.Layer).OrderBy(l => l).ToList(),
                    DefaultBaseLevel = defaultBase?.Name,
                    DefaultTopLevel = defaultTop?.Name
                };


return result;
}}}
