using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App.Windows;

public partial class PreviewIpaInstallWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private sealed record ProfileChoice(string Name, IpaSigningProfile? Profile);
    private readonly string[] _files;
    private readonly string _udid;
    private readonly Func<bool> _isCurrent;
    private readonly Func<string, CancellationToken, Task> _install;
    private readonly IpaSigningProfileStore _profiles;
    private readonly Action<Window, Guid?>? _manageProfiles;
    private readonly IIpaSigningSession _signing;
    private CancellationTokenSource? _operation;
    private int _installed;
    private bool _closePending, _profileReadFailed;

    internal PreviewIpaInstallWindow(string deviceName, string udid, string[] files, Func<bool> isCurrent,
        Func<string, CancellationToken, Task> install, IpaSigningProfileStore profiles,
        Action<Window, Guid?>? manageProfiles = null, IIpaSigningSession? signing = null)
    {
        _files = files;
        _udid = udid;
        _isCurrent = isCurrent;
        _install = install;
        _profiles = profiles;
        _manageProfiles = manageProfiles;
        _signing = signing ?? new IpaSigningSession();
        InitializeComponent();
        TargetText.Text = LocalizationService.Format("IpaDropTarget", deviceName, files.Length);
        FilesText.Text = string.Join(Environment.NewLine, files.Take(4).Select(Path.GetFileName));
        if (files.Length > 4)
            FilesText.Text += Environment.NewLine + LocalizationService.Format("IpaMorePackages", files.Length - 4);
        ManageButton.Visibility = manageProfiles is null ? Visibility.Collapsed : Visibility.Visible;
        Closing += OnClosing;
        Closed += async (_, _) => await _signing.DisposeAsync();
        ReloadProfiles();
    }

    private void ReloadProfiles(Guid? selected = null)
    {
        IpaSigningProfile[] profiles;
        try
        {
            profiles = _profiles.Load().Where(profile => profile.IsFor(_udid))
                .OrderByDescending(profile => profile.IsDefault)
                .ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            _profileReadFailed = false;
        }
        catch
        {
            profiles = [];
            _profileReadFailed = true;
        }
        var original = new ProfileChoice(LocalizationService.Get("IpaModeExisting"), null);
        var choices = profiles.Select(profile => new ProfileChoice(profile.IsDefault
            ? LocalizationService.Format("IpaDefaultProfileName", profile.Name) : profile.Name, profile)).ToArray();
        SigningProfile.ItemsSource = choices.Prepend(original);
        SigningProfile.SelectedItem = choices.FirstOrDefault(choice => choice.Profile?.Id == selected)
            ?? choices.FirstOrDefault(choice => choice.Profile?.IsDefault == true) ?? original;
        StatusText.Text = _profileReadFailed ? LocalizationService.Get("IpaProfilesReadError")
            : _installed > 0 ? LocalizationService.Format("IpaInstalled", _installed, _files.Length) : "";
    }

    private void SigningProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        var profile = (SigningProfile.SelectedItem as ProfileChoice)?.Profile;
        ModeHint.Text = profile is not null
            ? LocalizationService.Get(profile.ModeResource)
            : ((IEnumerable<ProfileChoice>?)SigningProfile.ItemsSource)?.Skip(1).Any() == true || _profileReadFailed
                ? LocalizationService.Get("IpaExistingHint") : LocalizationService.Get("IpaNoSavedProfiles");
    }

    private void ManageClick(object sender, RoutedEventArgs e)
    {
        var selected = (SigningProfile.SelectedItem as ProfileChoice)?.Profile;
        _manageProfiles?.Invoke(this, selected?.Id);
        ReloadProfiles(selected?.Id);
    }

    private void CheckTarget()
    {
        if (!_isCurrent()) throw new AutomationException("CONTROL_NOT_AVAILABLE", "");
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _installed >= _files.Length) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        OptionsPanel.IsEnabled = InstallButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        CloseButton.SetResourceReference(ContentProperty, "Cancel");
        try
        {
            CheckTarget();
            var selected = (SigningProfile.SelectedItem as ProfileChoice)?.Profile;
            var profile = selected is null ? null : _profiles.Load().FirstOrDefault(
                saved => saved.Id == selected.Id && saved.IsFor(_udid));
            if (selected is not null && profile?.Revision != selected.Revision)
            {
                ReloadProfiles(selected.Id);
                throw new AutomationException("IPA_PROFILE_CHANGED", "");
            }
            using var staged = profile?.StageFiles();
            while (_installed < _files.Length)
            {
                var token = cancellation.Token;
                token.ThrowIfCancellationRequested();
                CheckTarget();
                var source = _files[_installed];
                var name = Path.GetFileName(source);
                StatusText.Text = LocalizationService.Format("IpaChecking", name);
                await _signing.RequestAsync(new { action = "inspect", path = source }, token);
                var path = source;
                if (staged is not null)
                {
                    CheckTarget();
                    StatusText.Text = LocalizationService.Format("IpaSigning", name);
                    var result = await _signing.RequestAsync(staged.Request("sign", source), token);
                    path = result.GetProperty("path").GetString() ?? throw new InvalidDataException();
                }

                token.ThrowIfCancellationRequested();
                CheckTarget();
                StatusText.Text = LocalizationService.Format("IpaInstalling", name, _installed + 1, _files.Length);
                await _install(path, token);
                _installed++;
                StatusText.Text = LocalizationService.Format("IpaInstalled", _installed, _files.Length);
            }
            InstallButton.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            ShowFailure(LocalizationService.Get("IpaCancelled"));
        }
        catch (Exception error)
        {
            ShowFailure(ErrorText(error));
        }
        finally
        {
            _operation = null;
            OptionsPanel.IsEnabled = InstallButton.IsEnabled = _installed < _files.Length;
            Progress.Visibility = Visibility.Collapsed;
            CloseButton.SetResourceReference(ContentProperty, "Close");
            if (_closePending) Close();
        }
    }

    private void ShowFailure(string message)
    {
        StatusText.Text = _installed > 0
            ? $"{LocalizationService.Format("IpaInstalled", _installed, _files.Length)}\n{message}"
            : message;
    }

    internal static string ErrorText(Exception error)
    {
        var key = error is AutomationException failure ? failure.Code switch
        {
            "IPA_INVALID_FILE" => "IpaInvalidFile",
            "IPA_BAD_CERTIFICATE" => "IpaBadCertificate",
            "IPA_CERTIFICATE_EXPIRED" => "IpaCertificateExpired",
            "IPA_PROFILE_REQUIRED" => "IpaProfileRequired",
            "IPA_PROFILE_EXPIRED" => "IpaProfileExpired",
            "IPA_PROFILE_CERTIFICATE_MISMATCH" => "IpaProfileCertificateMismatch",
            "IPA_PROFILE_DEVICE_MISMATCH" => "IpaProfileDeviceMismatch",
            "IPA_PROFILE_BUNDLE_MISMATCH" => "IpaProfileBundleMismatch",
            "IPA_ACCOUNT_REQUIRED" => "IpaProfileLoginRequired",
            "IPA_FINISH_LOGIN" => "IpaCompleteLogin",
            "IPA_PROFILE_INVALID" => "IpaProfileFileReadError",
            "IPA_PROFILE_STORE_WRITE" => "IpaProfilesWriteError",
            "IPA_DEVICE_REQUIRED" => "IpaNoSigningDevice",
            "IPA_PROFILE_CHANGED" => "IpaProfileChanged",
            "PREVIEW_FILES_BINDING_REQUIRED" => "PreviewFilesBindingRequired",
            "IPA_CODE_REQUIRED" => "IpaCodeRequired",
            "IPA_INVALID_BUNDLE_ID" => "IpaInvalidBundleId",
            "IPA_INVALID_ANISETTE_SERVER" => "IpaInvalidAnisetteServer",
            "IPA_RUNTIME_UNAVAILABLE" => "IpaRuntimeUnavailable",
            "PREVIEW_FILES_CONTROL_REQUIRED" => "PreviewFilesControlRequired",
            "CONTROL_NOT_AVAILABLE" or "SESSION_CHANGED" => "PreviewFilesConnectionUnavailable",
            "CONTROL_LOCKED" or "MANAGEMENT_BUSY" => "DeviceHubPanelBusyHint",
            "APP_INSTALL_FAILED" or "SIGNATURE_OR_PERMISSION_DENIED" => "IpaInstallRejected",
            _ => null,
        } : null;
        return key is not null ? LocalizationService.Get(key) :
            LocalizationService.Format("IpaFailed", error.Message);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_operation is null) return;
        e.Cancel = true;
        _closePending = true;
        _operation.Cancel();
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
