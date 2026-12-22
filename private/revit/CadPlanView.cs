// Copyright © 2026 拓源數位科技. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;

namespace Tybim.Revit.Commands
{
    public sealed partial class UpstreamCommand
    {
        partial void PrepareCadView(UIApplication app, JObject payload)
        {
            switch (command)
            {
                case "private.get_cad_layers":
                case "private.create_columns_from_cad":
                case "private.create_beams_from_cad":
                case "private.create_walls_from_cad":
                case "private.create_floors_from_cad":
                case "study.preview_dwg_columns":
                case "study.create_columns_from_dwg":
                    break;
                default: return;
            }

            var ui = app.ActiveUIDocument;
            var doc = ui.Document;
            bool Plan(View v) => v is ViewPlan plan && !plan.IsTemplate && plan.GenLevel != null &&
                (plan.ViewType == ViewType.FloorPlan || plan.ViewType == ViewType.EngineeringPlan);
            bool study = command.StartsWith("study.", StringComparison.Ordinal);
            var requested = new HashSet<long>(payload["importIds"]?.ToObject<long[]>() ?? Array.Empty<long>());
            var imports = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>()
                .Where(i => (study || i.IsLinked) && (requested.Count == 0 || requested.Contains(i.Id.Value))).ToList();
            if (imports.Count == 0 && requested.Count > 0)
                throw new InvalidOperationException("找不到指定的 DWG 連結。");
            if (imports.Count == 0 && command != "private.create_floors_from_cad") return;

            HashSet<long> Visible(View v) => new HashSet<long>(
                new FilteredElementCollector(doc, v.Id).OfClass(typeof(ImportInstance)).ToElementIds().Select(id => id.Value));
            var active = ui.ActiveView;
            var visible = FilteredElementCollector.IsViewValidForElementIteration(doc, active.Id)
                ? Visible(active) : new HashSet<long>();
            if (Plan(active) && (imports.Count == 0 || (requested.Count > 0 ? requested.IsSubsetOf(visible) : imports.Any(i => visible.Contains(i.Id.Value))))) return;

            var target = imports.Where(i => visible.Contains(i.Id.Value)).ToList();
            if (requested.Count > 0 || target.Count == 0) target = imports;
            var levelName = (string)payload["baseLevel"] ?? (string)payload["level"];
            var open = new HashSet<long>(ui.GetOpenUIViews().Select(v => v.ViewId.Value));
            var plans = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .Where(Plan).Where(v => FilteredElementCollector.IsViewValidForElementIteration(doc, v.Id))
                .Select(v => {
                    var ids = Visible(v);
                    var matches = target.Where(i => ids.Contains(i.Id.Value)).ToList();
                    return new { View = v, Count = matches.Count, HasAll = requested.IsSubsetOf(ids),
                        Named = v.GenLevel.Name.Equals(levelName, StringComparison.OrdinalIgnoreCase),
                        Owned = matches.Count(i => i.OwnerViewId == v.Id),
                        SameLevel = matches.Count(i => i.LevelId == v.GenLevel.Id),
                        Distance = matches.Select(i => Math.Abs(i.GetTransform().Origin.Z - v.GenLevel.ProjectElevation)).DefaultIfEmpty(0).Average() };
                }).Where(x => x.HasAll && (x.Count > 0 || imports.Count == 0 && x.Named))
                .OrderByDescending(x => x.Named).ThenByDescending(x => x.Owned).ThenByDescending(x => x.Count)
                .ThenByDescending(x => x.SameLevel).ThenBy(x => Math.Round(x.Distance, 5)).ThenByDescending(x => open.Contains(x.View.Id.Value))
                .ThenByDescending(x => x.View.Name == x.View.GenLevel.Name).ThenBy(x => x.View.Id.Value).ToList();
            if (plans.Count == 0)
                throw new InvalidOperationException("找不到能讀取指定 DWG 的樓層平面或結構平面。請確認 DWG 可見範圍與來源樓層。");
            var best = plans[0];
            if (plans.Any(x => x.View.GenLevel.Id != best.View.GenLevel.Id && x.Named == best.Named && x.Owned == best.Owned &&
                x.Count == best.Count && x.SameLevel == best.SameLevel && Math.Abs(x.Distance-best.Distance) < 0.001 &&
                open.Contains(x.View.Id.Value) == open.Contains(best.View.Id.Value)))
                throw new InvalidOperationException("多個樓層平面同樣符合 DWG，請開啟來源樓層平面後重試。");
            ui.ActiveView = best.View;
            if (ui.ActiveView.Id != best.View.Id) throw new InvalidOperationException("Revit 未完成平面視圖切換。");
        }
    }
}
