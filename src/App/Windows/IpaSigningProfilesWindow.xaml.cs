using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;
using Microsoft.Win32;

namespace IPhoneMirror.App.Windows;

internal sealed record IpaProfileDevice(string Id, string Name)
{
    public string Label { get; init; } = Name;
}

public partial class IpaSigningProfilesWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private sealed record ProfileChoice(string Name, IpaSigningProfile Profile);

    private readonly IpaSigningProfileStore _store;
    private readonly IIpaSigningSession _signing;
    private CancellationTokenSource? _operation;
    private IpaSigningProfile[] _saved = [];
    private IpaProfileDevice? _device;
    private ProfileChoice? _choice;
    private Guid? _profileBeforeDraft;
    private IpaSigningProfile? _baseline;
    private IpaSigningAttachment? _certificate, _privateKey;
    private string? _certificateMode;
    private IpaSigningAttachment[] _profiles = [];
    private (string Email, string Server)? _challenge;
    private bool _updating, _closePending;
    private string Mode => (SigningMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "apple_id";
    internal Func<string, string, bool> ConfirmOperation { get; set; }

    internal IpaSigningProfilesWindow(IpaSigningProfileStore store, IEnumerable<IpaProfileDevice> connected,
        string? initialDevice, Guid? initialProfile = null, IIpaSigningSession? signing = null)
    {
        _store = store;
        _signing = signing ?? new IpaSigningSession();
        ConfirmOperation = (title, body) => AppPromptWindow.Confirm(title, body, this);
        InitializeComponent();
        AppleId.TextChanged += AccountChanged;
        AnisetteServer.TextChanged += AccountChanged;
        Closing += OnClosing;
        Closed += async (_, _) =>
        {
            ApplePassword.Clear();
            VerificationCode.Clear();
            CertificatePassword.Clear();
            await _signing.DisposeAsync();
        };
        try
        {
            _saved = _store.Load();
            var devices = connected.Concat(_saved.Select(profile => new IpaProfileDevice(profile.DeviceId, profile.DeviceName)))
                .Where(device => IpaSigningProfile.CanBind(device.Id))
                .DistinctBy(device => AppleDeviceIdentity.Key(device.Id), StringComparer.OrdinalIgnoreCase).ToArray();
            var duplicateNames = devices.GroupBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
            devices = devices.Select(device => duplicateNames.Contains(device.Name)
                ? device with { Label = $"{device.Name} · {device.Id[^6..].ToUpperInvariant()}" }
                : device).ToArray();
            _updating = true;
            DevicePicker.ItemsSource = devices;
            _device = devices.FirstOrDefault(device => AppleDeviceIdentity.Matches(device.Id, initialDevice))
                ?? devices.FirstOrDefault();
            DevicePicker.SelectedItem = _device;
            ShowDeviceProfiles(initialProfile);
        }
        catch
        {
            OptionsPanel.IsEnabled = false;
            AddProfileButton.Visibility = SaveButton.Visibility = DeleteButton.Visibility = Visibility.Collapsed;
            EmptyProfilesPanel.Visibility = Visibility.Collapsed;
            EditorPanel.Visibility = Visibility.Collapsed;
            StatusText.Text = L("IpaProfilesReadError");
        }
        finally { _updating = false; }
    }

    private static string L(string key) => LocalizationService.Get(key);

    private void DeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || DevicePicker.SelectedItem is not IpaProfileDevice next) return;
        _updating = true;
        try
        {
            if (!CanDiscard()) { DevicePicker.SelectedItem = _device; return; }
            _device = next;
            ShowDeviceProfiles();
        }
        finally { _updating = false; }
    }

    private void ShowDeviceProfiles(Guid? selected = null)
    {
        DevicePicker.IsEnabled = _device is not null;
        if (_device is null)
        {
            StatusText.Text = L("IpaNoSigningDevice");
            return;
        }

        var profiles = _saved.Where(profile => profile.IsFor(_device.Id)).OrderByDescending(profile => profile.IsDefault)
            .ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(profile => new ProfileChoice(profile.IsDefault
                ? LocalizationService.Format("IpaDefaultProfileName", profile.Name) : profile.Name, profile)).ToArray();
        AddProfileButton.SetResourceReference(StyleProperty, profiles.Length == 0 ? "PrimaryButton" : "SecondaryButton");
        SavedProfilesPanel.Visibility = profiles.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ProfilePicker.ItemsSource = profiles;
        ProfilePicker.SelectedItem = profiles.FirstOrDefault(choice => choice.Profile.Id == selected)
            ?? profiles.FirstOrDefault();
        ShowProfile(ProfilePicker.SelectedItem as ProfileChoice);
    }

    private void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || ProfilePicker.SelectedItem is not ProfileChoice next) return;
        _updating = true;
        try
        {
            if (!CanDiscard()) { ProfilePicker.SelectedItem = _choice; return; }
            ShowProfile(next);
        }
        finally { _updating = false; }
    }

    private void AddProfileClick(object sender, RoutedEventArgs e)
    {
        if (!CanDiscard()) return;
        _updating = true;
        try
        {
            _profileBeforeDraft = _choice?.Profile.Id;
            ProfilePicker.SelectedItem = null;
            ShowProfile(null, create: true);
            SigningMode.Focus();
        }
        finally { _updating = false; }
    }

    private void CancelDraftClick(object sender, RoutedEventArgs e)
    {
        if (!CanDiscard()) return;
        _updating = true;
        try
        {
            ShowDeviceProfiles(_profileBeforeDraft);
            AddProfileButton.Focus();
        }
        finally { _updating = false; }
    }

    private void ShowProfile(ProfileChoice? choice, bool create = false)
    {
        _choice = choice;
        if (!create) _profileBeforeDraft = null;
        var profile = choice?.Profile;
        var hasEditor = create || profile is not null;
        EditorHeading.SetResourceReference(TextBlock.TextProperty, create ? "IpaNewProfileHeading" : "IpaEditProfileHeading");
        EditorPanel.Visibility = SaveButton.Visibility = hasEditor ? Visibility.Visible : Visibility.Collapsed;
        EmptyProfilesPanel.Visibility = hasEditor ? Visibility.Collapsed : Visibility.Visible;
        AddProfileButton.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
        UpdateCloseActions();
        DeleteButton.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;
        ProfileName.Text = profile?.Name ?? "";
        SigningMode.SelectedIndex = profile?.Mode switch { "p12" => 1, "pem" => 2, _ => 0 };
        AppleId.Text = profile?.Email ?? "";
        AnisetteServer.Text = profile?.AnisetteServer ?? "";
        CertificatePassword.Password = profile?.CertificatePassword ?? "";
        BundleId.Text = profile?.BundleId ?? "";
        RemoveExtensions.IsChecked = profile?.RemoveExtensions ?? false;
        DefaultProfile.IsChecked = profile?.IsDefault ?? !_saved.Any(item => item.IsFor(_device!.Id));
        _certificate = profile?.Certificate;
        _certificateMode = profile?.Mode;
        _privateKey = profile?.PrivateKey;
        _profiles = profile?.Profiles ?? [];
        ApplePassword.Clear();
        ResetChallenge();
        UpdateFileNames();
        UpdateMode();
        StatusText.Text = "";
        AccountStatus.Text = profile?.Mode == "apple_id" ? L("IpaProfileUsesSession") : "";
        _baseline = hasEditor ? ReadDraft() : null;
        FormScroll.ScrollToTop();
    }

    private IpaSigningProfile ReadDraft() => new(
        _choice?.Profile.Id ?? Guid.Empty, _device!.Id, _device.Name, ProfileName.Text.Trim(), Mode,
        DefaultProfile.IsChecked == true, AppleId.Text.Trim(), AnisetteServer.Text.Trim(), _certificate,
        _privateKey, CertificatePassword.Password, _profiles, BundleId.Text.Trim(), RemoveExtensions.IsChecked == true);

    private bool CanDiscard() => _baseline is null ||
        (ReadDraft() == _baseline && ApplePassword.Password.Length == 0) ||
        ConfirmOperation(L("IpaProfilesTitle"), L("IpaDiscardProfileChanges"));

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _updating) return;
        if (Mode is "p12" or "pem" && _certificateMode is not null && _certificateMode != Mode)
        {
            _certificate = _privateKey = null;
            _certificateMode = null;
            CertificatePassword.Clear();
            UpdateFileNames();
        }
        UpdateMode();
    }

    private void UpdateMode()
    {
        ApplePanel.Visibility = Mode == "apple_id" ? Visibility.Visible : Visibility.Collapsed;
        CertificatePanel.Visibility = Mode is "p12" or "pem" ? Visibility.Visible : Visibility.Collapsed;
        PrivateKeyPanel.Visibility = Mode == "pem" ? Visibility.Visible : Visibility.Collapsed;
        ModeHint.SetResourceReference(TextBlock.TextProperty, Mode == "apple_id" ? "IpaAppleIdHint" : "IpaCertificateHint");
        CertificateLabel.SetResourceReference(TextBlock.TextProperty, Mode == "p12" ? "IpaP12Certificate" : "IpaCertificate");
    }

    private void AccountChanged(object sender, TextChangedEventArgs e)
    {
        if (_updating) return;
        ResetChallenge();
        AccountStatus.Text = "";
    }

    private void ResetChallenge()
    {
        _challenge = null;
        VerificationCode.Clear();
        CodePanel.Visibility = Visibility.Collapsed;
    }

    private void UpdateCloseActions()
    {
        var canCancelDraft = _operation is null && _choice is null && EditorPanel.Visibility == Visibility.Visible;
        CancelDraftButton.Visibility = canCancelDraft ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Visibility = canCancelDraft ? Visibility.Collapsed : Visibility.Visible;
        CloseButton.SetResourceReference(ContentProperty, _operation is null ? "Close" : "Cancel");
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_operation is not null) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        OptionsPanel.IsEnabled = SaveButton.IsEnabled = DeleteButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        UpdateCloseActions();
        StatusText.Text = "";
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) { StatusText.Text = L("IpaCancelled"); }
        catch (Exception error) { StatusText.Text = PreviewIpaInstallWindow.ErrorText(error); }
        finally
        {
            _operation = null;
            OptionsPanel.IsEnabled = SaveButton.IsEnabled = DeleteButton.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
            UpdateCloseActions();
            if (_closePending)
            {
                _closePending = false;
                Close();
            }
        }
    }

    private async void LoginClick(object sender, RoutedEventArgs e)
    {
        await AuthenticateAsync(verify: false);
        if (CodePanel.IsVisible)
        {
            VerificationCode.Focus();
            VerificationCode.BringIntoView();
        }
    }

    private async void VerifyClick(object sender, RoutedEventArgs e) => await AuthenticateAsync(verify: true);

    private Task AuthenticateAsync(bool verify) => RunAsync(async cancellation =>
    {
        var email = AppleId.Text.Trim();
        var server = AnisetteServer.Text.Trim();
        var password = ApplePassword.Password;
        if (verify && _challenge != (email, server))
            throw new AutomationException("IPA_ACCOUNT_REQUIRED", "");
        StatusText.Text = L("IpaSigningIn");
        var result = password.Length == 0 && !verify
            ? await _signing.RequestAsync(new { action = "account_status", email, anisetteServer = server }, cancellation)
            : await _signing.RequestAsync(new
            {
                action = verify ? "verify" : "login", email, password, code = VerificationCode.Text.Trim(),
                anisetteServer = server,
            }, cancellation);
        switch (result.GetProperty("status").GetString())
        {
            case "2fa_required":
                _challenge = (email, server);
                CodePanel.Visibility = Visibility.Visible;
                StatusText.Text = L("IpaCodeSent");
                break;
            case "authenticated":
                ResetChallenge();
                ApplePassword.Clear();
                AccountStatus.Text = L("IpaProfileUsesSession");
                StatusText.Text = "";
                break;
            default:
                throw new AutomationException("IPA_SIGNING_FAILED", "");
        }
    });

    private async void SaveClick(object sender, RoutedEventArgs e) => await RunAsync(async cancellation =>
    {
        if (_baseline is null) return;
        var draft = ReadDraft();
        if (draft.Mode == "apple_id" && (_challenge is not null || ApplePassword.Password.Length > 0))
            throw new AutomationException("IPA_FINISH_LOGIN", "");
        draft = draft with
        {
            Id = draft.Id == Guid.Empty ? Guid.NewGuid() : draft.Id,
            Name = draft.Name.Length == 0 ? L(draft.ModeResource) : draft.Name,
        };
        draft = draft.Mode == "apple_id"
            ? draft with { Certificate = null, PrivateKey = null, CertificatePassword = "", Profiles = [] }
            : draft with { Email = "", AnisetteServer = "", PrivateKey = draft.Mode == "pem" ? draft.PrivateKey : null };
        if (draft.Mode != "apple_id")
        {
            if (draft.Certificate is null || (draft.Mode == "pem" && draft.PrivateKey is null))
                throw new AutomationException("IPA_BAD_CERTIFICATE", "");
            if (draft.Profiles.Length == 0) throw new AutomationException("IPA_PROFILE_REQUIRED", "");
        }
        using var staged = draft.StageFiles();
        var action = draft.Mode == "apple_id" ? "account_status" : "validate_identity";
        StatusText.Text = L("IpaValidatingProfile");
        await _signing.RequestAsync(staged.Request(action), cancellation);
        cancellation.ThrowIfCancellationRequested();
        try { _store.Save(draft); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.Cryptography.CryptographicException)
        {
            throw new AutomationException("IPA_PROFILE_STORE_WRITE", "");
        }
        RefreshAfterSave(draft.Id);
        StatusText.Text = L("IpaProfileSaved");
    });

    private void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (_choice?.Profile is not { } profile ||
            !ConfirmOperation(L("IpaRemoveProfile"), LocalizationService.Format("IpaRemoveProfilePrompt", profile.Name)))
            return;
        try
        {
            _store.Remove(profile);
            RefreshAfterSave(Guid.Empty);
            StatusText.Text = L("IpaProfileRemoved");
        }
        catch { StatusText.Text = L("IpaProfilesWriteError"); }
    }

    private void RefreshAfterSave(Guid selection)
    {
        _saved = _store.Load();
        _updating = true;
        try { ShowDeviceProfiles(selection); }
        finally { _updating = false; }
    }

    private void UpdateFileNames()
    {
        CertificatePath.Text = _certificate?.Name ?? "";
        PrivateKeyPath.Text = _privateKey?.Name ?? "";
        ProfilePaths.Text = string.Join(Environment.NewLine, _profiles.Select(file => file.Name));
    }

    private void PickCertificateClick(object sender, RoutedEventArgs e) =>
        PickFiles(Mode == "p12" ? "PKCS#12|*.p12;*.pfx" : "Certificate|*.pem;*.cer;*.crt;*.der",
            false, files => { _certificate = files[0]; _certificateMode = Mode; });

    private void PickPrivateKeyClick(object sender, RoutedEventArgs e) =>
        PickFiles("Private key|*.pem;*.key;*.der", false, files => _privateKey = files[0]);

    private void PickProfilesClick(object sender, RoutedEventArgs e) =>
        PickFiles("Provisioning profile|*.mobileprovision;*.provisionprofile", true, files => _profiles = files);

    private void PickFiles(string filter, bool multiple, Action<IpaSigningAttachment[]> assign)
    {
        var picker = new OpenFileDialog { Filter = filter, Multiselect = multiple, CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            if (picker.FileNames.Length > 64 || picker.FileNames.Sum(path => new FileInfo(path).Length) > 32L * 1024 * 1024)
                throw new AutomationException("IPA_PROFILE_INVALID", "");
            assign(picker.FileNames.Select(IpaSigningAttachment.Import).ToArray());
            UpdateFileNames();
            StatusText.Text = "";
        }
        catch { StatusText.Text = L("IpaProfileFileReadError"); }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_operation is null) { e.Cancel = !CanDiscard(); return; }
        e.Cancel = true;
        _closePending = true;
        _operation.Cancel();
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
