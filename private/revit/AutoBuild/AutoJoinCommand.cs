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
    /// <summary>自有接合 API：明確元素範圍或目前視圖的主體／目標品類；不跨文件。</summary>
    internal static class AutoJoinCommand
    {
        internal static object Execute(UIApplication app, JObject p)
        {
            var doc = app.ActiveUIDocument.Document;
            string action = p.Value<string>("action") ?? "join";
            string order = p.Value<string>("floorPriority") ?? (action == "join" ? "otherCutsFloor" : "preserve");
            double mm = p.Value<double?>("toleranceMm") ?? 5;
            int max = p.Value<int?>("maxPairs") ?? 1000, captures = p.Value<int?>("captureLimit") ?? 3;
            if ((action != "join" && action != "unjoin") || !new[]{"preserve","floorCuts","otherCutsFloor"}.Contains(order)
                || double.IsNaN(mm) || double.IsInfinity(mm) || mm < 0 || mm > 50 || max < 1 || max > 2000 || captures < 0 || captures > 5)
                throw new InvalidOperationException("自動接合參數無效；尚未修改模型。");
            if (action == "unjoin" && order != "preserve") throw new InvalidOperationException("取消接合不使用切割順序，floorPriority 請保持 preserve。");
            var ids = p["elementIds"]?.ToObject<List<long>>();
            var hostCategory = p.Value<string>("hostCategory");
            var targets = p["targetCategories"]?.ToObject<List<string>>();
            List<Element> hosts, others;
            if (ids != null)
            {
                if (hostCategory != null || targets != null || ids.Count < 2 || ids.Count > 500 || ids.Any(id=>id<=0) || ids.Distinct().Count()!=ids.Count)
                    throw new InvalidOperationException("elementIds 須為 2～500 個不同 ID，且不得同時指定品類範圍。");
                hosts = ids.Select(id=>doc.GetElement(ElementIdHelper.FromLong(id))).ToList();
                if (hosts.Any(e=>e==null || CategoryName(e)==null)) throw new InvalidOperationException("含不存在或非柱、樑、牆、板的元素；尚未修改模型。");
                others = hosts;
            }
            else
            {
                var allowed = new[]{"columns","beams","walls","floors"};
                if (!allowed.Contains(hostCategory) || targets==null || targets.Count==0 || targets.Count>4 || targets.Distinct().Count()!=targets.Count || targets.Any(t=>!allowed.Contains(t)))
                    throw new InvalidOperationException("請指定 elementIds，或明確指定目前視圖的 hostCategory 與 targetCategories；不預設整個模型。");
                var visible = new FilteredElementCollector(doc,doc.ActiveView.Id).WhereElementIsNotElementType()
                    .Where(e=>CategoryName(e)==hostCategory || targets.Contains(CategoryName(e))).Take(501).ToList();
                if (visible.Count>500) throw new InvalidOperationException("目前視圖範圍超過 500 個元素，請縮小範圍或明確指定 ID。");
                hosts = visible.Where(e=>CategoryName(e)==hostCategory).ToList();
                others = visible.Where(e=>targets.Contains(CategoryName(e))).ToList();
            }
            var pairs = new List<Tuple<Element,Element,XYZ>>();
            var seen = new HashSet<string>();
            foreach (var a in hosts) foreach (var b in others)
            {
                if (a.Id==b.Id) continue;
                string key = Math.Min(a.Id.Value,b.Id.Value)+":"+Math.Max(a.Id.Value,b.Id.Value);
                if (!seen.Add(key)) continue;
                var ab=a.get_BoundingBox(null); var bb=b.get_BoundingBox(null);
                bool joined=JoinGeometryUtils.AreElementsJoined(doc,a,b);
                // Unjoin must include existing joins even when bounding boxes moved apart.
                if (action=="unjoin" ? !joined : !joined && !Overlaps(ab,bb,mm/304.8)) continue;
                XYZ center = ab!=null && bb!=null ? new XYZ(
                    (Math.Max(ab.Min.X,bb.Min.X)+Math.Min(ab.Max.X,bb.Max.X))*0.5,
                    (Math.Max(ab.Min.Y,bb.Min.Y)+Math.Min(ab.Max.Y,bb.Max.Y))*0.5,
                    (Math.Max(ab.Min.Z,bb.Min.Z)+Math.Min(ab.Max.Z,bb.Max.Z))*0.5)
                    : ab!=null ? (ab.Min+ab.Max)*0.5 : bb!=null ? (bb.Min+bb.Max)*0.5 : null;
                pairs.Add(Tuple.Create(a,b,center));
                if (pairs.Count>max) throw new InvalidOperationException("候選接合超過 maxPairs，請縮小範圍；尚未修改模型。");
            }
            var result = new AutoJoinResult { Action=action,FloorPriority=order,CandidatePairs=pairs.Count,
                ElementIds=hosts.Concat(others).Select(e=>e.Id.Value.ToString()).Distinct().ToList() };
            using (var group = new TransactionGroup(doc, action == "join" ? "自動接合" : "自動取消接合"))
            {
                if (group.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("接合交易群組無法啟動。");
                var pending = pairs.Where(pair => action == "unjoin" ||
                    !JoinGeometryUtils.AreElementsJoined(doc, pair.Item1, pair.Item2) ||
                    !OrderMatches(doc, pair.Item1, pair.Item2, order)).ToList();
                result.AlreadyJoinedPairs = pairs.Count - pending.Count;

                void Apply(Tuple<Element,Element,XYZ> pair)
                {
                    var a = pair.Item1;
                    var b = pair.Item2;
                    if (action == "unjoin") JoinGeometryUtils.UnjoinGeometry(doc, a, b);
                    else
                    {
                        if (!JoinGeometryUtils.AreElementsJoined(doc, a, b)) JoinGeometryUtils.JoinGeometry(doc, a, b);
                        if (!OrderMatches(doc, a, b, order)) JoinGeometryUtils.SwitchJoinOrder(doc, a, b);
                    }
                }
                bool Verified(Tuple<Element,Element,XYZ> pair)
                {
                    bool joined = JoinGeometryUtils.AreElementsJoined(doc, pair.Item1, pair.Item2);
                    return action == "unjoin" ? !joined : joined && OrderMatches(doc, pair.Item1, pair.Item2, order);
                }
                void RunBatch(int start, int count)
                {
                    if (count == 0) return;
                    var batch = pending.GetRange(start, count);
                    var outcome = JoinPairTransaction.Run(doc, action == "join" ? "自動接合" : "取消接合",
                        () => batch.ForEach(Apply), () => batch.All(Verified));
                    if (outcome.Committed) { result.CompletedPairs += count; return; }
                    if (count > 1)
                    {
                        int half = count / 2;
                        RunBatch(start, half);
                        RunBatch(start + half, count - half);
                        return;
                    }
                    var pair = batch[0];
                    var a = pair.Item1;
                    var b = pair.Item2;
                    result.FailedPairs++;
                    result.Issues.Add(new WallIssue { Stage="auto-"+action,ElementIds=new List<string>{a.Id.Value.ToString(),b.Id.Value.ToString()},
                        WallIds=new[]{a,b}.OfType<Wall>().Select(w=>w.Id.Value.ToString()).ToList(),Reason=outcome.Error,FailureIds=outcome.FailureIds,
                        LocationMm=pair.Item3==null ? null : new[]{pair.Item3.X*304.8,pair.Item3.Y*304.8,pair.Item3.Z*304.8} });
                }
                RunBatch(0, pending.Count);
                if (group.Assimilate() != TransactionStatus.Committed)
                    throw new InvalidOperationException("接合交易群組未提交。");
            }
            CadWallDiagnostics.Capture(app,result.Issues,result.ScreenshotPaths,result.DiagnosticNotes,captures,out var report);
            result.DiagnosticReportPath=report;
            return new ExtensionResult<AutoJoinResult> { Success=result.FailedPairs==0,Response=result,
                Message=$"自動{(action=="join"?"接合":"取消接合")}完成：成功 {result.CompletedPairs} 組、原已接合 {result.AlreadyJoinedPairs} 組、失敗 {result.FailedPairs} 組。原有元素保留；本次成功操作合併為一筆 Revit Undo，失敗只回復該組。" };
        }
        private static bool Overlaps(BoundingBoxXYZ a,BoundingBoxXYZ b,double t) => a!=null && b!=null &&
            a.Min.X<=b.Max.X+t && b.Min.X<=a.Max.X+t && a.Min.Y<=b.Max.Y+t && b.Min.Y<=a.Max.Y+t && a.Min.Z<=b.Max.Z+t && b.Min.Z<=a.Max.Z+t;
        private static bool OrderMatches(Document doc,Element a,Element b,string order)
        {
            if(order=="preserve" || (a is Floor)==(b is Floor)) return true;
            Element floor=a is Floor?a:b, other=a is Floor?b:a;
            return JoinGeometryUtils.IsCuttingElementInJoin(doc,floor,other)==(order=="floorCuts");
        }
        private static string CategoryName(Element e)
        {
            long? id=e.Category?.Id.Value;
            if(id==(long)BuiltInCategory.OST_Walls) return "walls";
            if(id==(long)BuiltInCategory.OST_Columns || id==(long)BuiltInCategory.OST_StructuralColumns) return "columns";
            if(id==(long)BuiltInCategory.OST_StructuralFraming) return "beams";
            if(id==(long)BuiltInCategory.OST_Floors) return "floors";
            return null;
        }
    }
}
