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
    internal static class CadWallJoinCommand
    {
        internal static object Execute(UIApplication app, JObject p)
        {
            var doc = app.ActiveUIDocument.Document;
            var ids = p["wallIds"]?.ToObject<List<long>>();
            if (ids == null || ids.Count < 2 || ids.Count > 500 || ids.Any(id => id <= 0) || ids.Distinct().Count() != ids.Count)
                throw new InvalidOperationException("請明確指定 2～500 個不重複的牆 ID，不會自動處理整個模型。");
            string mode = p.Value<string>("mode") ?? "auto";
            if (mode != "geometry" && mode != "wallEnds" && mode != "auto") throw new InvalidOperationException("mode 須為 auto、geometry 或 wallEnds。");
            double mm = p.Value<double?>("toleranceMm") ?? 5;
            int limit = p.Value<int?>("maxPairs") ?? 1000, captures = p.Value<int?>("captureLimit") ?? 3;
            if (double.IsNaN(mm) || double.IsInfinity(mm) || mm < 0 || mm > 50 || limit < 1 || limit > 2000 || captures < 0 || captures > 5)
                throw new InvalidOperationException("接合範圍參數無效。");
            var walls = ids.Select(id => doc.GetElement(ElementIdHelper.FromLong(id)) as Wall).ToList();
            if (walls.Any(w => w == null || w.WallType.Kind != WallKind.Basic)) throw new InvalidOperationException("含不存在或非基本牆的 ID；尚未執行接合。");
            var selected = new HashSet<long>(ids);
            var allWalls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();
            var pairs = new List<Tuple<Wall,Wall,XYZ>>();
            double tolerance = mm/304.8;
            for (int i=0;i<walls.Count;i++) for (int j=i+1;j<walls.Count;j++)
            {
                var a = walls[i].get_BoundingBox(null); var b = walls[j].get_BoundingBox(null);
                if (a == null || b == null || !Overlaps(a,b,tolerance)) continue;
                var min = new XYZ(Math.Max(a.Min.X,b.Min.X),Math.Max(a.Min.Y,b.Min.Y),Math.Max(a.Min.Z,b.Min.Z));
                var max = new XYZ(Math.Min(a.Max.X,b.Max.X),Math.Min(a.Max.Y,b.Max.Y),Math.Min(a.Max.Z,b.Max.Z));
                pairs.Add(Tuple.Create(walls[i],walls[j],(min+max)*0.5));
                if (pairs.Count > limit) throw new InvalidOperationException("候選接合超過 maxPairs，請縮小牆 ID 範圍；尚未修改模型。");
            }
            var result = new WallJoinResult { Mode=mode, CandidatePairs=pairs.Count };
            using (var group = new TransactionGroup(doc, "自動接合"))
            {
                if (group.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("接合交易群組無法啟動。");
                foreach (var pair in pairs)
                {
                    var a=pair.Item1; var b=pair.Item2;
                    if ((mode != "wallEnds" && JoinGeometryUtils.AreElementsJoined(doc,a,b)) ||
                        (mode != "geometry" && (EndsJoined(a,b) || EndsJoined(b,a))))
                    { result.AlreadyJoinedPairs++; continue; }
                    var reasons = new List<string>();
                    var failureIds = new List<string>();
                    bool success = false;
                    foreach (var attempt in mode == "auto" ? new[] { "wallEnds", "geometry" } : new[] { mode })
                    {
                        var outcome = JoinPairTransaction.Run(doc, "牆接合 " + a.Id + "/" + b.Id, () =>
                        {
                            if (attempt == "geometry") JoinGeometryUtils.JoinGeometry(doc,a,b);
                            else
                            {
                                if (allWalls.Any(w => !selected.Contains(w.Id.Value) && Near(w,pair.Item3,Math.Max(a.Width,b.Width)+tolerance)))
                                    throw new InvalidOperationException("交點附近有未指定的牆，略過牆端接合，避免變更範圍外元素。");
                                if (EnableEnds(a,b,tolerance,allWalls,selected) + EnableEnds(b,a,tolerance,allWalls,selected) == 0)
                                    throw new InvalidOperationException("沒有可用牆端或基準樓層不同。");
                            }
                        }, () => attempt == "geometry" ? JoinGeometryUtils.AreElementsJoined(doc,a,b) : EndsJoined(a,b) || EndsJoined(b,a));
                        if (outcome.Committed)
                        {
                            result.JoinedPairs++;
                            if (attempt == "wallEnds") result.WallEndJoinedPairs++; else result.GeometryJoinedPairs++;
                            success = true; break;
                        }
                        reasons.Add(attempt + "：" + outcome.Error);
                        failureIds.AddRange(outcome.FailureIds);
                    }
                    if (!success)
                    {
                        result.FailedPairs++;
                        result.Issues.Add(new WallIssue { Stage="join", WallIds=new List<string>{a.Id.Value.ToString(),b.Id.Value.ToString()},
                            ElementIds=new List<string>{a.Id.Value.ToString(),b.Id.Value.ToString()}, Reason=string.Join("；",reasons),
                            LocationMm=new[]{pair.Item3.X*304.8,pair.Item3.Y*304.8,pair.Item3.Z*304.8},FailureIds=failureIds.Distinct().ToList() });
                    }
                }
                if (group.Assimilate() != TransactionStatus.Committed)
                    throw new InvalidOperationException("接合交易群組未提交。");
            }
            CadWallDiagnostics.Capture(app,result.Issues,result.ScreenshotPaths,result.DiagnosticNotes,captures,out var report);
            result.DiagnosticReportPath=report;
            return new ExtensionResult<WallJoinResult> { Success=result.FailedPairs==0,Response=result,
                Message=$"接合完成：成功 {result.JoinedPairs} 組（牆端 {result.WallEndJoinedPairs}、幾何 {result.GeometryJoinedPairs}）、原已接合 {result.AlreadyJoinedPairs} 組、失敗 {result.FailedPairs} 組。已建立的牆保留；本次成功接合合併為一筆 Revit Undo。" };
        }
        private static bool Overlaps(BoundingBoxXYZ a, BoundingBoxXYZ b, double t) =>
            a.Min.X<=b.Max.X+t && b.Min.X<=a.Max.X+t && a.Min.Y<=b.Max.Y+t && b.Min.Y<=a.Max.Y+t && a.Min.Z<=b.Max.Z+t && b.Min.Z<=a.Max.Z+t;
        private static bool Near(Wall wall,XYZ point,double radius)
        {
            var box=wall.get_BoundingBox(null);
            return box!=null && point.X>=box.Min.X-radius && point.X<=box.Max.X+radius && point.Y>=box.Min.Y-radius && point.Y<=box.Max.Y+radius && point.Z>=box.Min.Z-radius && point.Z<=box.Max.Z+radius;
        }
        private static int EnableEnds(Wall wall,Wall other,double tolerance,List<Wall> allWalls,HashSet<long> selected)
        {
            if (wall.LevelId != other.LevelId) return 0;
            var line=(wall.Location as LocationCurve)?.Curve; var target=(other.Location as LocationCurve)?.Curve;
            if (line==null || target==null) return 0;
            int count=0;
            for(int end=0;end<2;end++)
            {
                var point=line.GetEndPoint(end); var projection=target.Project(point);
                // Project may lie on the infinite extension of a bounded axis.
                // Compare with the actual segment endpoints in that case.
                double distance=projection!=null && target.IsInside(projection.Parameter) ? point.DistanceTo(projection.XYZPoint)
                    : Math.Min(point.DistanceTo(target.GetEndPoint(0)),point.DistanceTo(target.GetEndPoint(1)));
                double radius=(wall.Width+other.Width)*0.5+tolerance;
                if(distance>radius) continue;
                if(allWalls.Any(w=>!selected.Contains(w.Id.Value) && Near(w,point,radius)))
                    throw new InvalidOperationException("候選牆端附近有未指定的牆，復原本組牆端接合，避免變更範圍外元素。");
                WallUtils.AllowWallJoinAtEnd(wall,end); count++;
            }
            return count;
        }
        private static bool EndsJoined(Wall wall,Wall other)
        {
            var curve=wall.Location as LocationCurve;
            if (curve==null) return false;
            for(int end=0;end<2;end++)
                foreach(Element element in curve.get_ElementsAtJoin(end))
                    if(element.Id==other.Id) return true;
            return false;
        }
    }
}
