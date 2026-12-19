using System.Globalization;
using System.Windows;
using System.Windows.Input;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Services;

internal enum ShortcutMouseButton { None, Right, Middle, XButton1, XButton2 }

/// <summary>Represents one user-configurable Windows global hotkey.</summary>
internal readonly record struct KeyboardShortcut(uint Modifiers, uint VirtualKey)
{
    internal const uint Alt = 0x0001;
    internal const uint Control = 0x0002;
    internal const uint Shift = 0x0004;
    internal const uint Windows = 0x0008;
    internal const uint NoRepeat = 0x4000;
    internal const uint MouseRight = 0x100;
    internal const uint MouseMiddle = 0x101;
    internal const uint MouseXButton1 = 0x102;
    internal const uint MouseXButton2 = 0x103;
    internal const uint MouseLeft = 0x104;
    internal static KeyboardShortcut Default { get; } = new(0, 0x78); // F9
    internal static KeyboardShortcut AppSwitcherDefault { get; } = new(0, MouseMiddle);
    internal static KeyboardShortcut HomeDefault { get; } = new(0, MouseRight);
    internal static KeyboardShortcut BossKeyDefault { get; } = new(Control | Alt, 0x42); // Ctrl+Alt+B
    internal static KeyboardShortcut Unbound { get; } = new(0, 0);
    internal bool IsBound => VirtualKey != 0;
    internal bool IsMouse => VirtualKey is MouseLeft or MouseRight or MouseMiddle or MouseXButton1 or MouseXButton2;

    internal static KeyboardShortcut TouchShortcut(uint modifiers) =>
        modifiers != 0 && (modifiers & ~(Shift | Control)) == 0 ? new(modifiers, MouseLeft) : Unbound;

    internal bool IsValidFor(BluetoothShortcutAction action) =>
        action is BluetoothShortcutAction.TwoFingerTouch or BluetoothShortcutAction.ThreeFingerTouch
            ? this == TouchShortcut(Modifiers)
            : IsValid((int)Modifiers, (int)VirtualKey) &&
        (action != BluetoothShortcutAction.BossKey || !IsMouse);

    internal uint RegistrationModifiers => Modifiers | NoRepeat;

    internal static KeyboardShortcut FromSettings(UpdateSettings settings) =>
        IsValid(settings.BluetoothControlShortcutModifiers,
            settings.BluetoothControlShortcutVirtualKey)
            ? new((uint)settings.BluetoothControlShortcutModifiers,
                (uint)settings.BluetoothControlShortcutVirtualKey)
            : Default;

    internal static KeyboardShortcut FromSettings(UpdateSettings settings,
        BluetoothShortcutAction action) => action switch
        {
            // The legacy reverse-control shortcut was replaced by the
            // Bluetooth control shortcut. Keep the enum value for old data,
            // but never expose or register its stored key again.
            BluetoothShortcutAction.ReverseControl => Unbound,
            BluetoothShortcutAction.BluetoothControl => FromStoredSettings(settings.BluetoothModeShortcutModifiers, settings.BluetoothModeShortcutVirtualKey, Default),
            BluetoothShortcutAction.WirelessControl => FromStoredSettings(settings.WirelessModeShortcutModifiers, settings.WirelessModeShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.WiredControl => FromStoredSettings(settings.WiredModeShortcutModifiers, settings.WiredModeShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.ControlCenter => FromStoredSettings(
                settings.BluetoothControlCenterShortcutModifiers,
                settings.BluetoothControlCenterShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.NotificationCenter => FromStoredSettings(
                settings.BluetoothNotificationCenterShortcutModifiers,
                settings.BluetoothNotificationCenterShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.AppSwitcher => FromStoredSettings(
                settings.BluetoothAppSwitcherShortcutModifiers,
                settings.BluetoothAppSwitcherShortcutVirtualKey,
                AppSwitcherDefault),
            BluetoothShortcutAction.Home => FromStoredSettings(
                settings.BluetoothHomeShortcutModifiers,
                settings.BluetoothHomeShortcutVirtualKey,
                HomeDefault),
            BluetoothShortcutAction.TwoFingerTouch => TouchShortcut(settings.TwoFingerModifiers),
            BluetoothShortcutAction.ThreeFingerTouch => settings.ThreeFingerModifiers == settings.TwoFingerModifiers
                ? Unbound : TouchShortcut(settings.ThreeFingerModifiers),
            BluetoothShortcutAction.SwipeBack => FromStoredSettings(
                settings.BluetoothSwipeBackShortcutModifiers,
                settings.BluetoothSwipeBackShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.BossKey => FromStoredSettings(
                settings.BluetoothBossShortcutModifiers,
                settings.BluetoothBossShortcutVirtualKey, BossKeyDefault, allowMouse: false),
            BluetoothShortcutAction.Dock => FromStoredSettings(
                settings.BluetoothDockShortcutModifiers,
                settings.BluetoothDockShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.Siri => FromStoredSettings(
                settings.BluetoothSiriShortcutModifiers,
                settings.BluetoothSiriShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.VolumeUp => FromStoredSettings(settings.BluetoothVolumeUpShortcutModifiers, settings.BluetoothVolumeUpShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.VolumeDown => FromStoredSettings(settings.BluetoothVolumeDownShortcutModifiers, settings.BluetoothVolumeDownShortcutVirtualKey, Unbound),
            BluetoothShortcutAction.LockScreen => FromStoredSettings(settings.BluetoothLockScreenShortcutModifiers, settings.BluetoothLockScreenShortcutVirtualKey, Unbound),
            _ => Default,
        };

    private static KeyboardShortcut FromStoredSettings(int modifiers, int virtualKey,
        KeyboardShortcut fallback, bool allowMouse = true)
    {
        var shortcut = IsValid(modifiers, virtualKey)
            ? new KeyboardShortcut((uint)modifiers, (uint)virtualKey) : fallback;
        // A mouse cannot restore hidden windows. Unbind old mouse boss keys
        // without taking a default combination already assigned elsewhere.
        return !allowMouse && shortcut.IsMouse ? Unbound : shortcut;
    }

    internal static bool TryCreate(Key key, ModifierKeys modifiers,
        out KeyboardShortcut shortcut)
    {
        shortcut = default;
        if (key is Key.None or Key.DeadCharProcessed or Key.F12 ||
            IsModifierKey(key) || modifiers.HasFlag(ModifierKeys.Windows))
            return false;

        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0) return false;

        var normalizedModifiers = ToNativeModifiers(modifiers);
        if (normalizedModifiers == 0 && key != Key.Escape && !IsFunctionKey(key))
            return false;

        shortcut = new KeyboardShortcut(normalizedModifiers, (uint)virtualKey);
        return true;
    }

    internal bool Matches(Key key, ModifierKeys modifiers) =>
        TryCreate(key, modifiers, out var shortcut) && shortcut == this;

    internal static bool TryCreateMouse(ShortcutMouseButton button, ModifierKeys modifiers,
        out KeyboardShortcut shortcut)
    {
        shortcut = default;
        if (button is not (ShortcutMouseButton.Right or ShortcutMouseButton.Middle or
            ShortcutMouseButton.XButton1 or ShortcutMouseButton.XButton2) ||
            modifiers.HasFlag(ModifierKeys.Windows)) return false;
        var virtualKey = button switch
        {
            ShortcutMouseButton.Right => MouseRight,
            ShortcutMouseButton.Middle => MouseMiddle,
            ShortcutMouseButton.XButton1 => MouseXButton1,
            _ => MouseXButton2,
        };
        shortcut = new KeyboardShortcut(ToNativeModifiers(modifiers), virtualKey);
        return true;
    }

    internal bool MatchesMouse(ShortcutMouseButton button, ModifierKeys modifiers) =>
        TryCreateMouse(button, modifiers, out var shortcut) && shortcut == this;

    internal bool MatchesVirtualKey(int virtualKey, bool controlPressed,
        bool altPressed, bool shiftPressed) =>
        VirtualKey == (uint)virtualKey &&
        ((Modifiers & Control) != 0) == controlPressed &&
        ((Modifiers & Alt) != 0) == altPressed &&
        ((Modifiers & Shift) != 0) == shiftPressed;

    internal string DisplayText
    {
        get
        {
            if (!IsBound) return LocalizationService.Get("ShortcutSettingsUnbound");
            var parts = new List<string>(4);
            if ((Modifiers & Control) != 0)
                parts.Add(LocalizationService.Get("ShortcutModifierControl"));
            if ((Modifiers & Alt) != 0)
                parts.Add(LocalizationService.Get("ShortcutModifierAlt"));
            if ((Modifiers & Shift) != 0)
                parts.Add(LocalizationService.Get("ShortcutModifierShift"));
            parts.Add(FormatKey());
            return string.Join(" + ", parts);
        }
    }

    internal static bool IsValid(int modifiers, int virtualKey) =>
        (modifiers == 0 && virtualKey == 0) ||
        (modifiers is >= 0 and <= (int)(Alt | Control | Shift) &&
        ((virtualKey is (int)MouseRight or (int)MouseMiddle or (int)MouseXButton1 or (int)MouseXButton2) ||
         (virtualKey is > 0 and <= 0xFE && virtualKey != 0x7B &&
          TryCreate(KeyInterop.KeyFromVirtualKey(virtualKey),
              ToModifierKeys((uint)modifiers), out _))));

    internal static KeyboardShortcut DefaultFor(BluetoothShortcutAction action) => action switch
    {
        BluetoothShortcutAction.ReverseControl => Unbound,
        BluetoothShortcutAction.BluetoothControl => Default,
        BluetoothShortcutAction.AppSwitcher => AppSwitcherDefault,
        BluetoothShortcutAction.Home => HomeDefault,
        BluetoothShortcutAction.TwoFingerTouch => TouchShortcut(Shift),
        BluetoothShortcutAction.BossKey => BossKeyDefault,
        _ => Unbound,
    };

    internal static bool HaveUniqueBoundValues(
        IEnumerable<KeyboardShortcut> shortcuts)
    {
        var bound = shortcuts.Where(shortcut => shortcut.IsBound).ToArray();
        return bound.Distinct().Count() == bound.Length;
    }

    private string FormatKey()
    {
        if (VirtualKey == MouseLeft) return LocalizationService.Get("ShortcutMouseLeft");
        if (VirtualKey == MouseRight) return LocalizationService.Get("ShortcutMouseRight");
        if (VirtualKey == MouseMiddle) return LocalizationService.Get("ShortcutMouseMiddle");
        if (VirtualKey == MouseXButton1) return LocalizationService.Get("ShortcutMouseXButton1");
        if (VirtualKey == MouseXButton2) return LocalizationService.Get("ShortcutMouseXButton2");
        var key = KeyInterop.KeyFromVirtualKey((int)VirtualKey);
        if (key is >= Key.A and <= Key.Z)
            return key.ToString();
        if (key is >= Key.D0 and <= Key.D9)
            return ((char)('0' + (key - Key.D0))).ToString(CultureInfo.InvariantCulture);
        if (key is >= Key.NumPad0 and <= Key.NumPad9)
            return LocalizationService.Format("ShortcutKeyNumPadFormat", key - Key.NumPad0);
        return new KeyConverter().ConvertToString(null, CultureInfo.CurrentCulture, key)
            ?? VirtualKey.ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsModifierKey(Key key) => key is Key.LeftAlt or Key.RightAlt or
        Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    // F12 is reserved by the application/debugger and must remain unavailable
    // as a user shortcut. F1-F11 retain the original standalone behavior.
    private static bool IsFunctionKey(Key key) => key is >= Key.F1 and <= Key.F11;

    private static uint ToNativeModifiers(ModifierKeys modifiers)
    {
        var result = 0u;
        if (modifiers.HasFlag(ModifierKeys.Control)) result |= Control;
        if (modifiers.HasFlag(ModifierKeys.Alt)) result |= Alt;
        if (modifiers.HasFlag(ModifierKeys.Shift)) result |= Shift;
        return result;
    }

    private static ModifierKeys ToModifierKeys(uint modifiers)
    {
        var result = ModifierKeys.None;
        if ((modifiers & Control) != 0) result |= ModifierKeys.Control;
        if ((modifiers & Alt) != 0) result |= ModifierKeys.Alt;
        if ((modifiers & Shift) != 0) result |= ModifierKeys.Shift;
        return result;
    }
}

internal enum BluetoothShortcutAction
{
    ReverseControl,
    BluetoothControl,
    WirelessControl,
    WiredControl,
    ControlCenter,
    NotificationCenter,
    AppSwitcher,
    Home,
    BossKey,
    Dock,
    Siri,
    VolumeUp,
    VolumeDown,
    LockScreen,
    SwipeBack,
    TwoFingerTouch,
    ThreeFingerTouch,
}
