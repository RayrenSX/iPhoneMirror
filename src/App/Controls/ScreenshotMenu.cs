using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Controls;

internal static class ScreenshotMenu
{
    internal static void AddActions(ItemsControl menu, Action<ScreenshotAction> capture)
    {
        Add("ScreenshotSaveTitle", ScreenshotAction.SaveAs);
        Add("ScreenshotCopy", ScreenshotAction.Copy);
        Add("ScreenshotQuickSave", ScreenshotAction.QuickSave);

        void Add(string label, ScreenshotAction action)
        {
            var item = new MenuItem();
            item.SetResourceReference(FrameworkElement.StyleProperty, "DeviceMenuItemStyle");
            item.SetResourceReference(HeaderedItemsControl.HeaderProperty, label);
            item.Click += (_, _) => capture(action);
            menu.Items.Add(item);
        }
    }
}
