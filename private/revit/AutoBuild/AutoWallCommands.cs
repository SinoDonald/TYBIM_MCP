// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using Tybim.Private.AutoBuild.Models;
using Tybim.Private.Common;
namespace Tybim.Private.AutoBuild
{
    internal static class AutoWallCommands
    {
        internal static object JoinCreatedWalls(UIApplication app, JObject p, object nativeResult)
        {
            var result = nativeResult as ExtensionResult<CadWallCreationResult>;
            if (result == null || !result.Success) return nativeResult;
            var stats = result.Response;
            var place = stats.PlacePendingOpenings;
            stats.PlacePendingOpenings = null;
            if (place != null)
            {
                bool doors = (p.Value<bool?>("placeDoors") ?? false) || (p.Value<bool?>("placeOpenings") ?? false);
                bool windows = (p.Value<bool?>("placeWindows") ?? false) || (p.Value<bool?>("placeOpenings") ?? false);
                string name = doors && windows ? "自動放門窗" : windows ? "自動放窗" : "自動放門";
                using (var group = new TransactionGroup(app.ActiveUIDocument.Document, name))
                {
                    if (group.Start() != TransactionStatus.Started)
                        throw new InvalidOperationException(name + "交易群組無法啟動。");
                    try
                    {
                        place();
                        if (group.Assimilate() != TransactionStatus.Committed)
                            throw new InvalidOperationException(name + "交易群組未提交。");
                    }
                    catch
                    {
                        if (group.GetStatus() == TransactionStatus.Started) group.RollBack();
                        stats.DoorsPlaced = stats.DoubleDoorsPlaced = stats.SlidingDoorsPlaced = stats.WindowsPlaced = 0;
                        stats.OpeningTypeCounts.Clear();
                        stats.CreatedOpeningTypes.Clear();
                        throw;
                    }
                }
                result.Message += $"\n門 {stats.DoorsPlaced + stats.DoubleDoorsPlaced + stats.SlidingDoorsPlaced} 樘，窗 {stats.WindowsPlaced} 樘；失敗 {stats.OpeningFailures} 處，未辨識 {stats.UnknownOpenings.Count} 處。";
                CadWallDiagnostics.Capture(app, stats.Issues.Where(i => i.Stage == "opening").ToList(),
                    stats.ScreenshotPaths, stats.DiagnosticNotes, 3, out var report);
                if (report != null) stats.DiagnosticReportPath = report;
            }
            if (!(p.Value<bool?>("autoJoin") ?? true)) return result;
            stats.AutoJoinAttempted = true;
            if (stats.WallIds.Count < 2) { stats.JoinsDeferred = false; return result; }
            var joined = (ExtensionResult<WallJoinResult>)CadWallJoinCommand.Execute(app,
                JObject.FromObject(new { wallIds = stats.WallIds, mode = "auto", captureLimit = 3 }));
            stats.AutoJoin = joined.Response;
            stats.JoinsDeferred = joined.Response.FailedPairs > 0;
            stats.Issues.AddRange(joined.Response.Issues);
            stats.ScreenshotPaths.AddRange(joined.Response.ScreenshotPaths);
            stats.DiagnosticNotes.AddRange(joined.Response.DiagnosticNotes);
            if (joined.Response.DiagnosticReportPath != null) stats.DiagnosticReportPath = joined.Response.DiagnosticReportPath;
            result.Message += "\n" + joined.Message;
            // Creation remains successful even when some optional joins failed.
            return result;
        }
        internal static void Validate(JObject p)
        {
            foreach (string key in new[] {"layers", "columnLayers"})
            {
                var names = p[key]?.ToObject<List<string>>();
                if (names != null && (names.Count > 50 || names.Any(string.IsNullOrWhiteSpace) || names.Distinct().Count() != names.Count))
                    throw new InvalidOperationException("一次最多 50 個不重複且非空白的 CAD 圖層。");
            }
            var ids = p["importIds"]?.ToObject<List<long>>();
            if (ids != null && (ids.Count > 100 || ids.Any(id => id <= 0))) throw new InvalidOperationException("CAD 連結 ID 必須為正整數，一次最多 100 個。");
        }
        internal static object Context(UIApplication app, JObject p) { Validate(p); return CadContext.Read(app,p["importIds"]?.ToObject<List<long>>()); }
        internal static object Create(UIApplication app, JObject p)
        {
            Validate(p); var info = p.ToObject<CadWallCreationInfo>();
            if (!Finite(info.MaxThickness) || info.MaxThickness <= 0 || info.MaxThickness > 10000) throw new InvalidOperationException("最大牆厚須介於 0 與 10000 mm。");
            if (info.WindowSillHeight.HasValue && (!Finite(info.WindowSillHeight.Value) || info.WindowSillHeight < 0 || info.WindowSillHeight > 10000)) throw new InvalidOperationException("窗台高度須介於 0 與 10000 mm。");
            if (info.WallTypeId.HasValue && info.WallTypeId <= 0) throw new InvalidOperationException("牆型 ID 無效。");
            return new CadWallBuilder { Info=info }.CreateWalls(app);
        }
        internal static object Beams(UIApplication app, JObject p)
        {
            Validate(p); var info=p.ToObject<CadBeamCreationInfo>();
            if (!Finite(info.DefaultDepthRatio) || info.DefaultDepthRatio < .5 || info.DefaultDepthRatio > 5) throw new InvalidOperationException("預設梁深比例須介於 0.5 與 5。");
            return new CadBeamBuilder { Info=info }.CreateBeams(app.ActiveUIDocument.Document);
        }
        internal static object Columns(UIApplication app, JObject p)
        {
            Validate(p);
            var info=p.ToObject<CadColumnCreationInfo>();
            if(p["columnLayers"]==null && p["layers"]!=null) info.ColumnLayers=p["layers"].ToObject<List<string>>();
            return new CadColumnBuilder {Info=info}.CreateColumns(app.ActiveUIDocument.Document);
        }
        internal static object Floors(UIApplication app, JObject p)
        {
            Validate(p);
            return new CadFloorBuilder {Info=p.ToObject<CadFloorCreationInfo>()}.CreateFloors(app.ActiveUIDocument.Document);
        }
        private static bool Finite(double n)=>!double.IsNaN(n)&&!double.IsInfinity(n);
        private static CadLayerReader Read(Document doc,JObject p)=>new CadLayerReader(doc){Bounds=CadLayerReader.CropRegion(doc.ActiveView)}.Read(p["importIds"]?.ToObject<List<long>>());
        private static List<KeyValuePair<string,WallRegionGeometry.Segment>> Lines(CadLayerReader reader)=>reader.Lines.Where(l=>Math.Abs(l.Start.Z-l.End.Z)<=1/304.8 && l.Start.DistanceTo(l.End)>1/304.8).Select(l=>new KeyValuePair<string,WallRegionGeometry.Segment>(l.Layer,new WallRegionGeometry.Segment(new WallRegionGeometry.Point(l.Start.X,l.Start.Y),new WallRegionGeometry.Point(l.End.X,l.End.Y)))).ToList();
    }
}
