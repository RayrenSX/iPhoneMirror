using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

public partial class ShortcutSettingsWindow : IPhoneMirror.UI.Controls.RoundedWindow,
    INotifyPropertyChanged
{
    private readonly Func<IReadOnlyDictionary<BluetoothShortcutAction, KeyboardShortcut>, string?> _apply;
    private readonly Func<IReadOnlyDictionary<BluetoothShortcutAction, KeyboardShortcut>,
        IReadOnlyList<SettingShortcutBinding>, (string Allow, string Block)?, string?>? _applySettings;
    private string _statusText = string.Empty;
    public ObservableCollection<ShortcutBindingRow> Rows { get; } = [];
    public ObservableCollection<ShortcutBindingSection> Sections { get; } = [];
    public bool ShowBoundOnly => ShortcutFilterBound?.IsChecked == true;
    public bool ShowSettingShortcutSection => !ShowBoundOnly || SettingRows.Any(row => row.IsBound);

    internal ShortcutSettingsWindow(
        IReadOnlyDictionary<BluetoothShortcutAction, KeyboardShortcut> shortcuts,
        Func<IReadOnlyDictionary<BluetoothShortcutAction, KeyboardShortcut>, string?> apply,
        IEnumerable<SettingShortcutBinding>? settingShortcuts = null,
        Func<IReadOnlyDictionary<BluetoothShortcutAction, KeyboardShortcut>,
            IReadOnlyList<SettingShortcutBinding>, (string Allow, string Block)?, string?>? applySettings = null,
        (string? Allow, string? Block) hotkeys = default)
    {
        _apply = apply;
        _applySettings = applySettings;
        foreach (var binding in settingShortcuts ?? []) SettingRows.Add(new(binding));
        foreach (var action in Enum.GetValues<BluetoothShortcutAction>().Where(
            action => action != BluetoothShortcutAction.ReverseControl))
        {
            var row = new ShortcutBindingRow(action,
                shortcuts.TryGetValue(action, out var shortcut)
                    ? shortcut : KeyboardShortcut.DefaultFor(action));
            if (row.IsTouch) row.AssignTouch = shortcut => TryAssignShortcut(row, shortcut);
            Rows.Add(row);
            var category = GetCategory(action);
            var section = Sections.FirstOrDefault(candidate =>
                candidate.Category == category);
            if (section is null)
            {
                section = new ShortcutBindingSection(category);
                Sections.Add(section);
            }
            section.Add(row);
        }
        InitializeComponent();
        PreviewHotkeysAllow.Text = hotkeys.Allow ?? "";
        PreviewHotkeysBlock.Text = hotkeys.Block ?? "";
        DataContext = this;
        InitializeWindowsHotkeyCapture();
        void OnFilterChecked(object sender, RoutedEventArgs e)
        {
            OnPropertyChanged(nameof(ShowBoundOnly));
            OnPropertyChanged(nameof(ShowSettingShortcutSection));
            ShortcutListScrollViewer.ScrollToTop();
        }
        ShortcutFilterAll.Checked += OnFilterChecked;
        ShortcutFilterBound.Checked += OnFilterChecked;
        LocalizationService.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => LocalizationService.LanguageChanged -= OnLanguageChanged;
    }

    internal static void ShowDeveloperPreview(Window owner) =>
        new ShortcutSettingsWindow(
            new Dictionary<BluetoothShortcutAction, KeyboardShortcut>(),
            _ => LocalizationService.Get("DeveloperReadOnlyPreview"))
        { Owner = owner }.Show();

    public string StatusText
    {
        get => LocalizationService.RefreshText(_statusText);
        private set
        {
            if (string.Equals(_statusText, value, StringComparison.Ordinal)) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnShortcutPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SettingShortcutRow settingRow)
        {
            CaptureSettingKey(settingRow, e);
            return;
        }
        if ((sender as FrameworkElement)?.DataContext is not ShortcutBindingRow row) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        // Navigation and dismissal remain local to the settings window.
        if (key is Key.Tab or Key.Escape) return;
        if (Keyboard.Modifiers == ModifierKeys.None && key is Key.Back or Key.Delete)
        {
            TryAssignShortcut(row, KeyboardShortcut.Unbound);
            e.Handled = true;
            return;
        }
        if (row.IsTouch) return; // Keep normal keyboard navigation in the combo box.
        if (!KeyboardShortcut.TryCreate(key, Keyboard.Modifiers, out var shortcut))
        {
            StatusText = LocalizationService.Get("ShortcutSettingsInvalid");
            e.Handled = true;
            return;
        }

        TryAssignShortcut(row, shortcut);
        e.Handled = true;
    }

    private void OnShortcutPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SettingShortcutRow settingRow)
        {
            CaptureSettingMouse(settingRow, e);
            return;
        }
        if ((sender as FrameworkElement)?.DataContext is not ShortcutBindingRow row) return;
        if (row.IsTouch)
        {
            if (sender is System.Windows.Controls.ComboBox { IsDropDownOpen: true } ||
                e.ChangedButton == MouseButton.Left && Keyboard.Modifiers == ModifierKeys.None) return;
            var modifiers = Keyboard.Modifiers;
            if (e.ChangedButton != MouseButton.Left || (modifiers & (ModifierKeys.Windows | ModifierKeys.Alt)) != 0)
                StatusText = LocalizationService.Get("TouchShortcutHint");
            else
                TryAssignShortcut(row, KeyboardShortcut.TouchShortcut(
                    (modifiers.HasFlag(ModifierKeys.Shift) ? KeyboardShortcut.Shift : 0) |
                    (modifiers.HasFlag(ModifierKeys.Control) ? KeyboardShortcut.Control : 0)));
            e.Handled = true;
            return;
        }
        var button = e.ChangedButton switch
        {
            MouseButton.Right => ShortcutMouseButton.Right,
            MouseButton.Middle => ShortcutMouseButton.Middle,
            MouseButton.XButton1 => ShortcutMouseButton.XButton1,
            MouseButton.XButton2 => ShortcutMouseButton.XButton2,
            _ => ShortcutMouseButton.None,
        };
        if (!KeyboardShortcut.TryCreateMouse(button, Keyboard.Modifiers,
                out var shortcut))
            return;
        TryAssignShortcut(row, shortcut);
        e.Handled = true;
    }

    private void OnResetRowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ShortcutBindingRow row) return;
        TryAssignShortcut(row, row.DefaultShortcut);
    }

    internal bool TryAssignShortcut(ShortcutBindingRow row, KeyboardShortcut shortcut)
    {
        if (row.Action == BluetoothShortcutAction.BossKey && shortcut.IsMouse)
        {
            StatusText = LocalizationService.Get("ShortcutSettingsBossKeyKeyboardOnly");
            return false;
        }
        if (!shortcut.IsValidFor(row.Action))
        {
            StatusText = LocalizationService.Get("ShortcutSettingsInvalid");
            return false;
        }
        var conflict = Rows.FirstOrDefault(other => other != row &&
            shortcut.IsBound && other.Shortcut == shortcut);
        if (conflict is not null)
        {
            StatusText = LocalizationService.Format("ShortcutSettingsDuplicateBindingFormat",
                shortcut.DisplayText, conflict.Label);
            return false;
        }
        if (shortcut.IsBound && SettingRows.Any(other => other.Shortcut == shortcut))
        {
            StatusText = LocalizationService.Get("ShortcutSettingsDuplicate");
            return false;
        }
        row.Shortcut = shortcut;
        StatusText = string.Empty;
        return true;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var shortcuts = Rows.ToDictionary(row => row.Action, row => row.Shortcut);
        if (!KeyboardShortcut.HaveUniqueBoundValues(shortcuts.Values.Concat(SettingRows.Select(row => row.Shortcut))))
        {
            StatusText = LocalizationService.Get("ShortcutSettingsDuplicate");
            return;
        }
        var error = _applySettings is null ? _apply(shortcuts) :
            _applySettings(shortcuts, SettingRows.Select(row => row.ToBinding()).ToArray(),
                (PreviewHotkeysAllow.Text.Trim(), PreviewHotkeysBlock.Text.Trim()));
        if (!string.IsNullOrWhiteSpace(error))
        {
            StatusText = error;
            return;
        }

        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var section in Sections) section.RefreshTitle();
        foreach (var row in Rows) row.RefreshLabel();
        foreach (var row in SettingRows) row.RefreshLabels();
        OnPropertyChanged(nameof(StatusText));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static ShortcutBindingCategory GetCategory(BluetoothShortcutAction action) =>
        action switch
        {
            BluetoothShortcutAction.BluetoothControl or
            BluetoothShortcutAction.WirelessControl or
            BluetoothShortcutAction.WiredControl or
            BluetoothShortcutAction.VolumeUp or
            BluetoothShortcutAction.VolumeDown or
            BluetoothShortcutAction.LockScreen => ShortcutBindingCategory.Control,
            BluetoothShortcutAction.BossKey => ShortcutBindingCategory.Control,
            BluetoothShortcutAction.Siri => ShortcutBindingCategory.Assistant,
            BluetoothShortcutAction.TwoFingerTouch or BluetoothShortcutAction.ThreeFingerTouch => ShortcutBindingCategory.Touch,
            _ => ShortcutBindingCategory.Navigation,
        };
}

public enum ShortcutBindingCategory
{
    Control,
    Navigation,
    Assistant,
    Touch,
}

public sealed class ShortcutBindingSection : INotifyPropertyChanged
{
    internal ShortcutBindingSection(ShortcutBindingCategory category)
    {
        Category = category;
        RefreshTitle();
    }

    internal ShortcutBindingCategory Category { get; }
    public bool IsTouch => Category == ShortcutBindingCategory.Touch;
    public ObservableCollection<ShortcutBindingRow> Rows { get; } = [];
    public bool HasBoundRows => Rows.Any(row => row.IsBound);
    public string Title { get; private set; } = string.Empty;

    internal void Add(ShortcutBindingRow row)
    {
        Rows.Add(row);
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShortcutBindingRow.IsBound))
                PropertyChanged?.Invoke(this, new(nameof(HasBoundRows)));
        };
    }

    internal void RefreshTitle()
    {
        Title = LocalizationService.Get(Category switch
        {
            ShortcutBindingCategory.Control => "ShortcutSettingsCategoryControl",
            ShortcutBindingCategory.Navigation => "ShortcutSettingsCategoryNavigation",
            ShortcutBindingCategory.Touch => "ShortcutSettingsCategoryTouch",
            ShortcutBindingCategory.Assistant => "ShortcutSettingsCategoryAssistant",
            _ => "ShortcutSettingsCategoryControl",
        });
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ShortcutBindingRow : INotifyPropertyChanged
{
    private KeyboardShortcut _shortcut;
    internal ShortcutBindingRow(BluetoothShortcutAction action, KeyboardShortcut shortcut)
    {
        Action = action;
        DefaultShortcut = KeyboardShortcut.DefaultFor(action);
        _shortcut = shortcut;
        RefreshLabel();
    }
    internal BluetoothShortcutAction Action { get; }
    public bool IsTouch => Action is BluetoothShortcutAction.TwoFingerTouch or BluetoothShortcutAction.ThreeFingerTouch;
    private static readonly uint[] TouchModifiers = [0, KeyboardShortcut.Shift, KeyboardShortcut.Control,
        KeyboardShortcut.Shift | KeyboardShortcut.Control];
    internal Func<KeyboardShortcut, bool>? AssignTouch { get; set; }
    public string[] TouchChoices => IsTouch
        ? TouchModifiers.Select(m => KeyboardShortcut.TouchShortcut(m).DisplayText).ToArray() : [];
    public int TouchChoice
    {
        get => IsTouch ? Array.IndexOf(TouchModifiers, Shortcut.Modifiers) : -1;
        set
        {
            if (!IsTouch || value == TouchChoice || value < 0 || value >= TouchModifiers.Length) return;
            if (AssignTouch?.Invoke(KeyboardShortcut.TouchShortcut(TouchModifiers[value])) != true)
                OnPropertyChanged(nameof(TouchChoice));
        }
    }
    internal KeyboardShortcut DefaultShortcut { get; }
    public string Label { get; private set; } = string.Empty;
    public string ShortcutText => _shortcut.DisplayText;
    public bool IsBound => _shortcut.IsBound;
    internal KeyboardShortcut Shortcut
    {
        get => _shortcut;
        set
        {
            if (_shortcut == value) return;
            _shortcut = value;
            OnPropertyChanged(nameof(ShortcutText));
            OnPropertyChanged(nameof(IsBound));
            if (IsTouch) OnPropertyChanged(nameof(TouchChoice));
        }
    }
    internal void RefreshLabel()
    {
        Label = LocalizationService.Get(Action switch
        {
            BluetoothShortcutAction.BluetoothControl => "ShortcutSettingsBluetoothControl",
            BluetoothShortcutAction.WirelessControl => "ShortcutSettingsWirelessControl",
            BluetoothShortcutAction.WiredControl => "ShortcutSettingsWiredControl",
            BluetoothShortcutAction.ControlCenter => "ShortcutSettingsControlCenter",
            BluetoothShortcutAction.NotificationCenter => "ShortcutSettingsNotificationCenter",
            BluetoothShortcutAction.AppSwitcher => "ShortcutSettingsAppSwitcher",
            BluetoothShortcutAction.Home => "ShortcutSettingsHome",
            BluetoothShortcutAction.TwoFingerTouch => "ShortcutTwoFingerTouch",
            BluetoothShortcutAction.ThreeFingerTouch => "ShortcutThreeFingerTouch",
            BluetoothShortcutAction.SwipeBack => "ShortcutSettingsSwipeBack",
            BluetoothShortcutAction.BossKey => "ShortcutSettingsBossKey",
            BluetoothShortcutAction.Dock => "ShortcutSettingsDock",
            BluetoothShortcutAction.Siri => "ShortcutSettingsSiri",
            BluetoothShortcutAction.VolumeUp => "ShortcutSettingsVolumeUp",
            BluetoothShortcutAction.VolumeDown => "ShortcutSettingsVolumeDown",
            BluetoothShortcutAction.LockScreen => "ShortcutSettingsLockScreen",
            _ => "ShortcutSettingsBluetoothControl",
        });
        OnPropertyChanged(nameof(Label));
        if (IsTouch)
        {
            OnPropertyChanged(nameof(TouchChoices));
            OnPropertyChanged(nameof(TouchChoice));
        }
        OnPropertyChanged(nameof(ShortcutText));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new(name));
}
