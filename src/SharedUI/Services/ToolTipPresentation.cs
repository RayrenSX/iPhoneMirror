using System.Windows;
using System.Windows.Controls;

namespace IPhoneMirror.SharedUI.Services;

internal static class ToolTipPresentation
{
    internal static void Register()
    {
        EventManager.RegisterClassHandler(typeof(FrameworkElement), ToolTipService.ToolTipOpeningEvent,
            new ToolTipEventHandler(OnOpening));
        EventManager.RegisterClassHandler(typeof(FrameworkContentElement), ToolTipService.ToolTipOpeningEvent,
            new ToolTipEventHandler(OnOpening));
    }

    private static void OnOpening(object sender, ToolTipEventArgs e)
    {
        // Check the live value without replacing bindings or localized resource references.
        var value = ToolTipService.GetToolTip((DependencyObject)sender);
        if (value is ToolTip tip)
        {
            if (tip.ContentTemplate != null || tip.ContentTemplateSelector != null) return;
            value = tip.Content;
        }
        if (value is TextBlock text) value = text.Text;
        if (value is null || value is string content && string.IsNullOrWhiteSpace(content))
            e.Handled = true;
    }
}
