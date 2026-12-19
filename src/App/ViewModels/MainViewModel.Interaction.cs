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

    public bool BackgroundPreviewInput
    {
        get => (Application.Current as App)?.UpdateSettings.BackgroundPreviewInput ?? false;
        set
        {
            if (value && !BackgroundPreviewInput && !ConfirmBackgroundPreviewInput())
            {
                OnPropertyChanged();
                return;
            }
            SaveInteraction(s => s.BackgroundPreviewInput, (s, v) => s.BackgroundPreviewInput = v, value);
        }
    }

    internal Func<bool> ConfirmBackgroundPreviewInput { get; set; } = () =>
        Windows.AppPromptWindow.ConfirmDestructive(LocalizationService.Get("BackgroundPreviewInput"),
            LocalizationService.Get("BackgroundPreviewInputWarning"),
            LocalizationService.Get("BackgroundPreviewInputEnable"),
            Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ??
                Application.Current.MainWindow);

    public bool WheelZoom
    {
        get => (Application.Current as App)?.UpdateSettings.WheelZoom ?? false;
        set => SaveInteraction(s => s.WheelZoom, (s, v) => s.WheelZoom = v, value);
    }

    public bool ImageClipboard
    {
        get => (Application.Current as App)?.UpdateSettings.ImageClipboard ?? false;
        set => SaveInteraction(s => s.ImageClipboard, (s, v) => s.ImageClipboard = v, value);
    }
}
