using System.Windows;
using System.Runtime.CompilerServices;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private void SaveInteraction<T>(Func<UpdateSettings, T> get, Action<UpdateSettings, T> set, T value,
        [CallerMemberName] string? name = null)
    {
        if (Application.Current is not App app || EqualityComparer<T>.Default.Equals(get(app.UpdateSettings), value)) return;
        if (!app.TrySetUpdatePreference(get, set, value)) AddUiLog(LocalizationService.Get("SetupSaveFailed"));
        OnPropertyChanged(name);
    }

    public bool FrameButtonsEnabled
    {
        get => (Application.Current as App)?.UpdateSettings.FrameButtonsEnabled ?? true;
        set => SaveInteraction(s => s.FrameButtonsEnabled, (s, v) => s.FrameButtonsEnabled = v, value);
    }

    public bool WheelZoom
    {
        get => (Application.Current as App)?.UpdateSettings.WheelZoom ?? false;
        set => SaveInteraction(s => s.WheelZoom, (s, v) => s.WheelZoom = v, value);
    }

    public bool ClickWake
    {
        get => (Application.Current as App)?.UpdateSettings.ClickWake ?? false;
        set => SaveInteraction(s => s.ClickWake, (s, v) => s.ClickWake = v, value);
    }

    public bool ImageClipboard
    {
        get => (Application.Current as App)?.UpdateSettings.ImageClipboard ?? false;
        set => SaveInteraction(s => s.ImageClipboard, (s, v) => s.ImageClipboard = v, value);
    }
}
