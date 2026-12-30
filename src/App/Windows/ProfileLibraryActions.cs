using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace IPhoneMirror.App.Windows;

// Shared library actions for saved workflows and keyboard profiles.
internal static class ProfileLibraryActions
{
    internal static bool Matches(string query, string name, string details, string keys) =>
        name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        details.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        keys.Contains(query, StringComparison.OrdinalIgnoreCase);

    internal static ContextMenu MakeMenu(FrameworkElement anchor) => new()
    {
        PlacementTarget = anchor, Placement = PlacementMode.Bottom, MaxHeight = Math.Max(180, SystemParameters.WorkArea.Height / 2)
    };

    internal static MenuItem MenuEntry(string title, Action? select = null)
    {
        var item = new MenuItem { Header = title };
        if (select != null) item.Click += (_, _) => select();
        return item;
    }
}
