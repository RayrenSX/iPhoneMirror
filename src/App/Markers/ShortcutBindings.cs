using System.Windows.Input;

using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal enum MarkerAction { Up, Left, Down, Right, Increase, Decrease, Delete }

// Stored by WPF key name; the label (e.g. ↑) is only presentation, never a binding.
internal sealed record ShortcutBindings(string Up = "W", string Left = "A", string Down = "S", string Right = "D",
                                        string Increase = "Q", string Decrease = "E", string Delete = "Delete")
{
    internal static readonly MarkerAction[] Actions = Enum.GetValues<MarkerAction>();
    internal string this[MarkerAction action] => action switch
    {
        MarkerAction.Up => Up,
        MarkerAction.Left => Left,
        MarkerAction.Down => Down,
        MarkerAction.Right => Right,
        MarkerAction.Increase => Increase,
        MarkerAction.Decrease => Decrease,
        MarkerAction.Delete => Delete,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };
    internal static string Title(MarkerAction action) => L.Get("MarkerKey" + action);
    internal static bool Supported(Key key) => key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9
        or >= Key.NumPad0 and <= Key.NumPad9 or >= Key.F1 and <= Key.F24 or Key.Up or Key.Down or Key.Left or Key.Right
        or Key.Delete or Key.Back or Key.Insert or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Add or Key.Subtract or Key.Multiply or Key.Divide
        or Key.Decimal or Key.OemPlus or Key.OemMinus or Key.OemOpenBrackets or Key.OemCloseBrackets or Key.OemComma or Key.OemPeriod;
    internal static string Label(string key) => key switch
    {
        "D0" or "D1" or "D2" or "D3" or "D4" or "D5" or "D6" or "D7" or "D8" or "D9" => key[1..],
        "Delete" => "Del",
        "Back" => "Backspace",
        "Up" => "↑",
        "Left" => "←",
        "Down" => "↓",
        "Right" => "→",
        "Prior" => "PageUp",
        "Next" => "PageDown",
        "OemPlus" => "=",
        "OemMinus" => "-",
        "OemOpenBrackets" or "Oem4" => "[",
        "OemCloseBrackets" or "Oem6" => "]",
        "OemComma" => ",",
        "OemPeriod" => ".",
        _ => key
    };
    internal bool IsValid => Actions.All(a => Enum.TryParse<Key>(this[a], out var k) && Supported(k) && k.ToString() == this[a])
        && Actions.Select(a => this[a]).Distinct().Count() == Actions.Length;
    internal MarkerAction? Match(Key key)
    {
        if (!Supported(key)) return null;
        var name = key.ToString();
        foreach (var a in Actions) if (this[a] == name) return a;
        return null;
    }
    internal ShortcutBindings Assign(MarkerAction action, Key key)
    {
        if (!Supported(key) || (Match(key) is { } used && used != action)) throw new ArgumentException(L.Get("MarkerKeyInvalid"));
        var name = key.ToString();
        return action switch
        {
            MarkerAction.Up => this with { Up = name },
            MarkerAction.Down => this with { Down = name },
            MarkerAction.Left => this with { Left = name },
            MarkerAction.Right => this with { Right = name },
            MarkerAction.Increase => this with { Increase = name },
            MarkerAction.Decrease => this with { Decrease = name },
            MarkerAction.Delete => this with { Delete = name },
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }
}
