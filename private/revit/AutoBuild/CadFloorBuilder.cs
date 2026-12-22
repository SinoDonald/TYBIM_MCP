// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Tybim.Private.Common;
using Tybim.Private.AutoBuild.Models;
namespace Tybim.Private.AutoBuild { internal sealed class CadFloorBuilder { internal CadFloorCreationInfo Info {get;set;}
        internal ExtensionResult<CadStructureResult> CreateFloors(Document doc)
        {
            CadInputs.Levels(doc, Info.Level, null, out Level level, out _);
            if (level == null)
                return Fail("請指定樓板所在樓層（level），或切換到該樓層的平面視圖。");
            var floorType = CadInputs.FloorType(doc, Info.FloorTypeName);
            if (floorType == null)
                return Fail(string.IsNullOrWhiteSpace(Info.FloorTypeName) ? "專案中沒有樓板類型。" : "找不到樓板類型：" + Info.FloorTypeName);
            var reader = CadInputs.Read(doc, Info.ImportIds);
            var stats = new CadStructureResult { BaseLevel = level.Name, FloorType = floorType.Name, CroppedToView = reader.Bounds != null };
            if (reader.Imports.Count == 0) stats.Notes.Add("目前視圖沒有連結 CAD，無法辨識電梯井與樓梯，所有房間都會建板。");

            CadLayerReader.CheckLimit(0);
            using (var transaction = new Transaction(doc, "自動建板"))
            {
                WarningSwallower.Attach(transaction, new WarningSwallower());
                transaction.Start();
                var builder = new FloorBuilder();
                builder.Build(doc, level, floorType, CadInputs.LayerLines(reader).Select(l => l.Value).ToList(), reader.Bounds);
                stats.FloorsCreated = builder.Created;
                stats.FloorsSkippedShafts = builder.SkippedShafts;
                stats.FloorsSkippedStairs = builder.SkippedStairs;
                stats.FloorsSkippedOverlap = builder.SkippedOverlap;
                stats.FloorsSkippedOutside = builder.SkippedOutside;
                stats.FloorFailures = builder.Failed;
                stats.FloorIds = builder.CreatedIds;
                stats.Errors = builder.Errors;
                if (transaction.Commit() != TransactionStatus.Committed)
                    return Fail("建板交易未成功提交，請檢查 Revit 的錯誤訊息。");
            }

            string message = stats.FloorsCreated > 0
                ? $"已建立樓板 {stats.FloorsCreated} 塊（{level.Name}，{floorType.Name}，依樑牆柱圍合區域）。"
                : $"{level.Name} 沒有建立樓板：請查看封閉區域、重疊與失敗統計。";
            if (stats.FloorsSkippedShafts + stats.FloorsSkippedStairs > 0)
                message += $"\n略過電梯井／管道間 {stats.FloorsSkippedShafts}、樓梯 {stats.FloorsSkippedStairs} 處。";
            if (stats.FloorsSkippedOverlap > 0) message += $"；重疊略過 {stats.FloorsSkippedOverlap} 處";
            if (stats.FloorsSkippedOutside > 0) message += $"\n不完全在視圖裁剪範圍內的房間 {stats.FloorsSkippedOutside} 個未建板。";
            if (stats.FloorFailures > 0) message += $"\n失敗 {stats.FloorFailures} 處" + (stats.Errors.Count == 0 ? "" : "：" + string.Join("；", stats.Errors));
            foreach (var note in stats.Notes) message += "\n" + note;
            return new ExtensionResult<CadStructureResult> { Success = stats.FloorsCreated > 0, Message = message, Response = stats };
        }

        private static ExtensionResult<CadStructureResult> Fail(string message)
        {
            return new ExtensionResult<CadStructureResult> { Success = false, Message = message };
        }


}}
