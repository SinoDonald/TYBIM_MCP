using System.Windows.Controls;
namespace RevitMCP.Commands
{
    internal static class StudySelection
    {
        internal static void OpenOnClick(ComboBox box)
        {
            box.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (box.IsDropDownOpen || !box.IsEnabled) return;
                e.Handled = true;
                box.Focus();
                box.IsDropDownOpen = true;
            };
        }
    }
}
