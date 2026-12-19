using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Controls;

internal sealed class NetworkProxySettingsEditor
{
    private readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _dirty;
    private readonly ComboBox NetworkProxyModeComboBox;
    private readonly TextBox NetworkProxyAddressTextBox;
    private readonly TextBlock NetworkProxyFeedback;

    internal NetworkProxySettingsEditor(Window window)
    {
        NetworkProxyModeComboBox = (ComboBox)window.FindName("NetworkProxyModeComboBox");
        NetworkProxyAddressTextBox = (TextBox)window.FindName("NetworkProxyAddressTextBox");
        NetworkProxyFeedback = (TextBlock)window.FindName("NetworkProxyFeedback");
        _delay.Tick += (_, _) => Save();
        NetworkProxyAddressTextBox.LostKeyboardFocus += (_, _) => Save();
        NetworkProxyAddressTextBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Save();
        };
        window.Deactivated += (_, _) => { if (_delay.IsEnabled) Save(); };
        window.Closing += (_, _) => Save();
    }

    private bool _proxySettingsReady;
    private (AppProxyMode Mode, string Address) _savedSettings;

    internal void Initialize()
    {
        var settings = Application.Current is App app
            ? app.UpdateSettings.NetworkProxy : new AppProxySettings();
        LoadProxySettingsDraft(settings);
    }

    internal void RefreshIfChanged()
    {
        if (Application.Current is App app)
        {
            var current = app.UpdateSettings.NetworkProxy;
            if (_savedSettings != (current.Mode, current.Address)) LoadProxySettingsDraft(current);
        }
    }

    private void LoadProxySettingsDraft(AppProxySettings settings)
    {
        _delay.Stop();
        _dirty = false;
        _savedSettings = (settings.Mode, settings.Address);
        _proxySettingsReady = false;
        try
        {
            NetworkProxyModeComboBox.SelectedValue = settings.Mode.ToString();
            NetworkProxyAddressTextBox.Text = string.IsNullOrWhiteSpace(settings.Address)
                ? "http://127.0.0.1:7897" : settings.Address;
            NetworkProxyAddressTextBox.IsEnabled = settings.Mode == AppProxyMode.Manual;
            NetworkProxyFeedback.Visibility = Visibility.Collapsed;
        }
        finally { _proxySettingsReady = true; }
    }

    internal void ChangeMode()
    {
        if (!_proxySettingsReady) return;
        NetworkProxyAddressTextBox.IsEnabled = NetworkProxyModeComboBox.SelectedValue is "Manual";
        _dirty = true;
        Save();
    }

    internal void ChangeDraft()
    {
        if (!_proxySettingsReady || !NetworkProxyAddressTextBox.IsEnabled) return;
        NetworkProxyFeedback.Visibility = Visibility.Collapsed;
        _dirty = true;
        _delay.Stop();
        _delay.Start();
    }

    private void Save()
    {
        _delay.Stop();
        if (!_proxySettingsReady || !_dirty || Application.Current is not App app) return;
        if (NetworkProxyModeComboBox.SelectedValue is not string modeValue ||
            !Enum.TryParse<AppProxyMode>(modeValue, out var mode) ||
            !Enum.IsDefined(mode) ||
            !AppProxyPolicy.TryNormalize(new AppProxySettings
            {
                Mode = mode,
                Address = mode == AppProxyMode.Manual ? NetworkProxyAddressTextBox.Text : _savedSettings.Address,
            }, out var normalized))
        {
            SetProxySettingsFeedback("NetworkProxyInvalidAddress", error: true);
            return;
        }

        var previous = app.UpdateSettings.NetworkProxy;
        app.UpdateSettings.NetworkProxy = normalized;
        if (!app.SaveUpdateSettings())
        {
            app.UpdateSettings.NetworkProxy = previous;
            SetProxySettingsFeedback("NetworkProxySaveFailed", error: true);
            return;
        }

        // Never rewrite the text or move the caret during a typing pause.
        if (NetworkProxyAddressTextBox.IsKeyboardFocused)
        {
            _savedSettings = (normalized.Mode, normalized.Address);
            _dirty = false;
        }
        else LoadProxySettingsDraft(normalized);
        SetProxySettingsFeedback("NetworkProxySaved", error: false);
    }

    private void SetProxySettingsFeedback(string resourceKey, bool error)
    {
        NetworkProxyFeedback.SetResourceReference(TextBlock.TextProperty, resourceKey);
        NetworkProxyFeedback.SetResourceReference(TextBlock.ForegroundProperty,
            error ? "ErrorBrush" : "MutedTextBrush");
        NetworkProxyFeedback.Visibility = Visibility.Visible;
    }
}
