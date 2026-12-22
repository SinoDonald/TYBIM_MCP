// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Tybim.Private.AutoBuild.Models;
using Tybim.Private.Common;

namespace Tybim.Private.AutoBuild
{
    internal static class CadWallDiagnostics
    {
        internal static void Capture(UIApplication app, List<WallIssue> issues, List<string> images,
            List<string> notes, int limit, out string reportPath)
        {
            reportPath = null;
            if (issues.Count == 0) return;
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TYBIM", "McpDiagnostics", app.Application.VersionNumber, Guid.NewGuid().ToString("N"));
            try { Directory.CreateDirectory(directory); }
            catch (Exception error) { notes.Add("診斷目錄無法建立：" + error.Message); return; }
            for (int i = 0; i < issues.Count; i++)
            {
                var issue = issues[i];
                if (i >= limit) { issue.ScreenshotError = "超出本次截圖上限；仍提供牆 ID 與位置。"; continue; }
                try
                {
                    issue.ScreenshotPath = CaptureOne(app, issue, directory, "issue-" + (i+1).ToString("000"));
                    images.Add(issue.ScreenshotPath);
                }
                catch (Exception error) { issue.ScreenshotError = error.Message; }
            }
            try
            {
                reportPath = Path.Combine(directory, "report.json");
                var settings = new JsonSerializerSettings { ContractResolver = new CamelCasePropertyNamesContractResolver(), Formatting = Formatting.Indented };
                File.WriteAllText(reportPath, JsonConvert.SerializeObject(new { project = app.ActiveUIDocument.Document.Title,
                    sourceView = app.ActiveUIDocument.Document.ActiveView.Name, unit = "mm", issues, notes }, settings));
            }
            catch (Exception error) { reportPath = null; notes.Add("診斷報告無法儲存：" + error.Message); }
        }

        private static string CaptureOne(UIApplication app, WallIssue issue, string directory, string prefix)
        {
            var doc = app.ActiveUIDocument.Document;
            if (doc.IsModifiable || doc.IsReadOnly) throw new InvalidOperationException("目前文件狀態不允許建立暫時截圖視圖。");
            if (issue.LocationMm == null || issue.LocationMm.Length != 3) throw new InvalidOperationException("沒有可定位的問題座標。");
            var center = new XYZ(issue.LocationMm[0]/304.8, issue.LocationMm[1]/304.8, issue.LocationMm[2]/304.8);
            using (var group = new TransactionGroup(doc, "暫時問題截圖（回復）"))
            {
                group.Start();
                try
                {
                    View view;
                    using (var transaction = new Transaction(doc, "建立暫時截圖視圖"))
                    {
                    transaction.Start();
                    transaction.SetFailureHandlingOptions(transaction.GetFailureHandlingOptions()
                        .SetFailuresPreprocessor(new ScreenshotFailures()).SetClearAfterRollback(true));
                    // Copy the source plan for CAD creation failures (including
                    // view-specific CAD); join failures use a local 3D section box.
                    if (issue.WallIds.Count == 0 && issue.ElementIds.Count == 0 && doc.ActiveView is ViewPlan && doc.ActiveView.CanViewBeDuplicated(ViewDuplicateOption.Duplicate))
                    {
                        view = (View)doc.GetElement(doc.ActiveView.Duplicate(ViewDuplicateOption.Duplicate));
                        if (view.ViewTemplateId != ElementId.InvalidElementId) view.ViewTemplateId = ElementId.InvalidElementId;
                        var box = view.CropBox;
                        var point = box.Transform.Inverse.OfPoint(center);
                        double radius = 2500/304.8;
                        view.CropBox = new BoundingBoxXYZ { Transform=box.Transform,
                            Min=new XYZ(point.X-radius,point.Y-radius,box.Min.Z),
                            Max=new XYZ(point.X+radius,point.Y+radius,box.Max.Z) };
                        view.CropBoxActive = true; view.CropBoxVisible = false;
                    }
                    else
                    {
                        var type = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                            .First(t => t.ViewFamily == ViewFamily.ThreeDimensional);
                        var three = View3D.CreateIsometric(doc, type.Id);
                        if (three.ViewTemplateId != ElementId.InvalidElementId) three.ViewTemplateId = ElementId.InvalidElementId;
                        three.SetSectionBox(new BoundingBoxXYZ { Min = center-new XYZ(2500/304.8,2500/304.8,3000/304.8),
                            Max = center+new XYZ(2500/304.8,2500/304.8,3000/304.8) });
                        three.IsSectionBoxActive = true; view = three;
                    }
                    view.Name = "TYBIM_Issue_" + Guid.NewGuid().ToString("N");
                    foreach(var text in issue.ElementIds.Concat(issue.WallIds).Distinct())
                        if(long.TryParse(text,out var value))
                        {
                            var id=ElementIdHelper.FromLong(value);
                            if(doc.GetElement(id)!=null) view.SetElementOverrides(id,new OverrideGraphicSettings()
                                .SetProjectionLineColor(new Color(255,0,0)).SetProjectionLineWeight(6));
                        }
                    doc.Regenerate();
                    if (transaction.Commit()!=TransactionStatus.Committed) throw new InvalidOperationException("暫時截圖視圖無法建立。");
                    }
                    // Export outside a modifying transaction. Roll back the group
                    // afterwards so neither a view nor an Undo entry is retained.
                    var options = new ImageExportOptions { ExportRange = ExportRange.SetOfViews,
                        FilePath = Path.Combine(directory,prefix), HLRandWFViewsFileType = ImageFileType.PNG,
                        ShadowViewsFileType = ImageFileType.PNG, ZoomType = ZoomFitType.FitToPage, PixelSize = 1200 };
                    options.SetViewsAndSheets(new List<ElementId> { view.Id });
                    doc.ExportImage(options);
                    var path = Directory.GetFiles(directory,prefix+"*.png").FirstOrDefault();
                    if (path == null) throw new IOException("Revit 未輸出 PNG；請依牆 ID 定位。" );
                    return path;
                }
                finally
                {
                    if (group.GetStatus() == TransactionStatus.Started) group.RollBack();
                }
            }
        }
        private sealed class ScreenshotFailures : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                bool error=false;
                foreach(var failure in accessor.GetFailureMessages())
                    if(failure.GetSeverity()==FailureSeverity.Warning) accessor.DeleteWarning(failure); else error=true;
                return error ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }
    }
}
