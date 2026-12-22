using System;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;

namespace Tybim.Private.Tutorial
{
    public static class ViewInfoCommand
    {
        public static object Execute(
            UIApplication app,
            JObject parameters)
        {
            // 取得目前開啟的 Revit 專案。
            var uiDocument = app.ActiveUIDocument;

            if (uiDocument == null)
                throw new InvalidOperationException("請先開啟 Revit 專案。");

            var document = uiDocument.Document;
            var view = document.ActiveView;

            // 將目前視圖資訊交回呼叫者。
            return new
            {
                projectName = document.Title,
                viewName = view.Name,
                viewType = view.ViewType.ToString(),
                viewId = view.Id.ToString()
            };
        }
    }
}