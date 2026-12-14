using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunPreviewIpaWorkerTests(string output)
    {
        Directory.CreateDirectory(output);
        var path = Path.GetFullPath(Path.Combine(output, "inspect-fixture.ipa"));
        using (var file = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var info = new StreamWriter(file.CreateEntry("Payload/Test.app/Info.plist").Open()))
                info.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>com.fixture.inspect</string><key>CFBundleExecutable</key><string>Test</string></dict></plist>");
            using var executable = file.CreateEntry("Payload/Test.app/Test").Open();
            executable.Write(new byte[64]);
        }
        async Task Check()
        {
            await using var signing = new IpaSigningSession();
            var result = await signing.RequestAsync(new { action = "inspect", path }, default);
            InteractionAssert(result.GetProperty("bundle_id").GetString() == "com.fixture.inspect",
                "The managed host could not inspect an IPA through the packaged worker.");
            try
            {
                await signing.RequestAsync(new { action = "login", email = "", password = "" }, default);
                throw new InvalidOperationException("The packaged authentication path accepted missing credentials.");
            }
            catch (AutomationException error)
            {
                InteractionAssert(error.Code == "IPA_ACCOUNT_REQUIRED", "Apple ID dependencies are missing from the packaged worker.");
            }
        }
        try { Check().GetAwaiter().GetResult(); }
        finally { File.Delete(path); }
        Console.WriteLine("PASS managed-to-packaged IPA worker: manifest, stdin/stdout, inspection, auth imports and cleanup.");
        return 0;
    }

    private static int RunPreviewIpaInstallTests(string output)
    {
        Directory.CreateDirectory(output);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(output, "settings.json")));
        SetApplicationDisplayMode(app, ApplicationDisplayMode.Complete);
        var owner = new Window
        {
            Width = 650, Height = 700, ShowInTaskbar = false, ShowActivated = false,
            Style = null, AllowsTransparency = true, WindowStyle = WindowStyle.None,
            Background = System.Windows.Media.Brushes.Transparent,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = SystemParameters.VirtualScreenLeft + 20, Top = SystemParameters.VirtualScreenTop + 20,
        };
        owner.SourceInitialized += (_, _) =>
        {
            if (!int.TryParse(Environment.GetEnvironmentVariable("MIRRACT_IPA_TEST_LEFT"), out var left)) return;
            var hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
            _ = WorkspaceSetWindowPos(hwnd, 0, left, 60, 650, 700, 0x14);
        };
        PlaceOnReviewScreen(owner, "Mirract QA - signing owner");
        owner.Show();
        var deviceA = new IpaProfileDevice("00000000-000000000000000A", "iPhone de test");
        var deviceB = new IpaProfileDevice("00000000-000000000000000B", "iPad de test");
        var location = Path.Combine(output, "profile-store.bin");
        File.Delete(location);
        var store = new IpaSigningProfileStore(location);
        void Drain() => AdvanceDispatcher(TimeSpan.FromMilliseconds(110));
        void Click(Window window, string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        TextBlock Status(Window window) => (TextBlock)window.FindName("StatusText");
        PreviewIpaInstallWindow Open(IpaTestSigningSession signing, Func<string, CancellationToken, Task> install,
            Func<bool>? current = null, string[]? files = null, IpaProfileDevice? device = null)
        {
            var target = device ?? deviceA;
            var window = new PreviewIpaInstallWindow(target.Name, target.Id, files ?? [@"C:\Demo\app.ipa"],
                current ?? (() => true), install, new IpaSigningProfileStore(location), (_, _) => { }, signing) { Owner = owner };
            window.Show(); Drain(); return window;
        }
        var files = new[] { @"C:\Demo\APP.IPA", @"C:\Demo\notes.txt" };
        try
        {
            InteractionAssert(PreviewIpaActionWindow.IpaFiles(files).SequenceEqual([files[0]]),
                "IPA routing must exclude other files.");
            foreach (var selected in new[] { PreviewIpaAction.Transfer, PreviewIpaAction.Install })
            {
                var choice = new PreviewIpaActionWindow(deviceA.Name, files) { Owner = owner };
                choice.Show(); Drain();
                InteractionAssert(choice.SelectedAction is null, "A drop must not choose an action automatically.");
                Click(choice, selected == PreviewIpaAction.Transfer ? "TransferButton" : "InstallButton");
                InteractionAssert(choice.SelectedAction == selected, "The IPA action choice was lost.");
            }

            using var sign = new IpaTestSigningSession();
            var installed = new List<string>();
            Task Install(string path, CancellationToken _) { installed.Add(path); return Task.CompletedTask; }
            var original = Open(sign, Install);
            InteractionAssert(sign.Requests.Count == 0 && installed.Count == 0, "Opening the installer must not sign or install.");
            Click(original, "InstallButton"); Drain();
            InteractionAssert(installed.SequenceEqual([@"C:\Demo\app.ipa"]) && sign.Requests.Single().GetProperty("action").GetString() == "inspect",
                "Keep-signature mode must install the original IPA.");
            original.Close(); Drain();

            LocalizationService.SetLanguage("zh-CN");
            using (var signer = new IpaTestSigningSession())
            {
                var editor = new IpaSigningProfilesWindow(store, [deviceA, deviceB], deviceA.Id, signing: signer) { Owner = owner };
                editor.Show(); Drain();
                var modes = (ComboBox)editor.FindName("SigningMode");
                var add = (Button)editor.FindName("AddProfileButton");
                var name = (TextBox)editor.FindName("ProfileName");
                var defaultProfile = (CheckBox)editor.FindName("DefaultProfile");
                var heading = (TextBlock)editor.FindName("EditorHeading");
                InteractionAssert(add.IsVisible && !modes.IsVisible &&
                    !((FrameworkElement)editor.FindName("SavedProfilesPanel")).IsVisible &&
                    !((FrameworkElement)editor.FindName("SaveButton")).IsVisible,
                    "The first visit should offer a clear new-profile action.");
                SaveWindowRender(editor, Path.Combine(output, "ipa-profiles-empty.png"));
                Click(editor, "AddProfileButton"); Drain();
                InteractionAssert(!add.IsVisible && heading.Text == LocalizationService.Get("IpaNewProfileHeading") &&
                    modes.IsVisible && name.IsVisible && defaultProfile.IsChecked == true,
                    "New signing profile must open an editor for the first device profile.");
                var allowDiscard = false;
                var discardPrompts = 0;
                editor.ConfirmOperation = (_, _) => { ++discardPrompts; return allowDiscard; };
                name.Text = "未保存的草稿";
                Click(editor, "CancelDraftButton"); Drain();
                InteractionAssert(discardPrompts == 1 && modes.IsVisible && name.Text == "未保存的草稿",
                    "Declining to discard must keep the current draft.");
                allowDiscard = true;
                Click(editor, "CancelDraftButton"); Drain();
                InteractionAssert(add.IsVisible && !modes.IsVisible && store.Load().Length == 0,
                    "Cancelling the first draft must return to the empty state.");
                Click(editor, "AddProfileButton"); Drain();
                InteractionAssert(name.Text.Length == 0, "A new draft must start with clean fields.");
                SaveWindowRender(editor, Path.Combine(output, "ipa-profiles-create.png"));
                modes.SelectedIndex = 1;
                InteractionAssert(((FrameworkElement)editor.FindName("CertificatePanel")).IsVisible &&
                    !((FrameworkElement)editor.FindName("PrivateKeyPanel")).IsVisible, "P12 must only show relevant files.");
                modes.SelectedIndex = 2;
                InteractionAssert(((FrameworkElement)editor.FindName("PrivateKeyPanel")).IsVisible,
                    "Certificate plus key must show separate private key input.");
                Drain();
                SaveWindowRender(editor, Path.Combine(output, "ipa-profiles-certificate.png"));
                modes.SelectedIndex = 0;
                name.Text = "我的 Apple ID";
                ((TextBox)editor.FindName("AppleId")).Text = "test@example.com";
                ((PasswordBox)editor.FindName("ApplePassword")).Password = "private-password-sentinel";
                Click(editor, "LoginButton"); Drain();
                InteractionAssert(((FrameworkElement)editor.FindName("CodePanel")).IsVisible, "Apple ID must present 2FA.");
                ((TextBox)editor.FindName("VerificationCode")).Text = "123456";
                Click(editor, "VerifyButton"); Drain();
                InteractionAssert(((PasswordBox)editor.FindName("ApplePassword")).Password.Length == 0,
                    "Apple ID password must be cleared after authentication.");
                Click(editor, "SaveButton"); Drain();
                InteractionAssert(!signer.Requests.Last().TryGetProperty("password", out _) &&
                    signer.Requests.Last().GetProperty("action").GetString() == "account_status", "Saving must reuse the cached session.");
                InteractionAssert(store.Load().Single().IsDefault, "The first profile should be the default.");
                InteractionAssert(heading.Text == LocalizationService.Get("IpaEditProfileHeading") && add.IsVisible,
                    "Saving must select the saved profile and restore the add action.");
                Click(editor, "AddProfileButton"); Drain();
                InteractionAssert(name.Text.Length == 0 && defaultProfile.IsChecked == false &&
                    ((ComboBox)editor.FindName("ProfilePicker")).SelectedIndex == -1,
                    "Adding another profile must open a distinct draft without changing the default.");
                Click(editor, "CancelDraftButton"); Drain();
                InteractionAssert(name.Text == "我的 Apple ID" && defaultProfile.IsChecked == true,
                    "Cancelling another draft must restore the previous saved profile.");
                editor.Close(); Drain();
            }
            var apple = store.Load().Single();
            InteractionAssert(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(location)).Contains("test@example.com"),
                "The encrypted store must not contain readable credentials.");

            foreach (var mode in new[] { "apple_id", "p12", "pem" })
            {
                if (mode != "apple_id")
                {
                    store.Save(apple with { Id = Guid.NewGuid(), Name = "测试证书 " + mode, Mode = mode,
                        Email = "", Certificate = new(mode == "pem" ? "test.cer" : "test.p12", [1, 2]),
                        PrivateKey = mode == "pem" ? new("test.key", [3]) : null,
                        Profiles = [new("test.mobileprovision", [4])] });
                }
                using var signer = new IpaTestSigningSession();
                var window = Open(signer, Install);
                InteractionAssert(window.FindName("ApplePassword") is null && window.FindName("CertificatePath") is null,
                    "Install must only offer saved profiles, with no credential inputs.");
                Click(window, "InstallButton"); Drain();
                var request = signer.Requests.Single(item => item.GetProperty("action").GetString() == "sign");
                InteractionAssert(request.GetProperty("mode").GetString() == mode && installed.Last() == @"C:\Demo\signed.ipa",
                    "The per-device default did not sign and install its output.");
                InteractionAssert(request.GetProperty("udid").GetString() == deviceA.Id, "The signing target must be the bound device.");
                window.Close(); Drain();
            }

            InteractionAssert(store.Load().Count(p => p.IsDefault && p.IsFor(deviceA.Id)) == 1 &&
                store.Load().Count(p => p.IsFor(deviceA.Id.Replace("-", ""))) == 3, "Defaults and normalized device identity must persist.");
            using (var signer = new IpaTestSigningSession())
            {
                var other = Open(signer, Install, device: deviceB);
                InteractionAssert(((ComboBox)other.FindName("SigningProfile")).Items.Count == 1,
                    "Other devices must not see saved credentials.");
                Click(other, "InstallButton"); Drain();
                InteractionAssert(signer.Requests.Count == 1, "Another phone must not reuse the default.");
                other.Close(); Drain();
            }
            using (var signer = new IpaTestSigningSession { FailSigning = true })
            {
                var before = installed.Count;
                var window = Open(signer, Install);
                Click(window, "InstallButton"); Drain();
                InteractionAssert(installed.Count == before && Status(window).Text == LocalizationService.Get("IpaBadCertificate"),
                    "A signing failure must prevent install.");
                window.Close(); Drain();
            }
            using (var signer = new IpaTestSigningSession())
            {
                var current = true;
                var before = installed.Count;
                var window = Open(signer, (path, _) => { installed.Add(path); current = false; return Task.CompletedTask; },
                    () => current, [@"C:\Demo\first.ipa", @"C:\Demo\must-not-follow.ipa"]);
                Click(window, "InstallButton"); Drain();
                InteractionAssert(installed.Count == before + 1, "A changed target must stop the remaining batch.");
                current = true;
                Click(window, "InstallButton"); Drain();
                InteractionAssert(installed.Count == before + 2 &&
                    signer.Requests.Count(item => item.GetProperty("action").GetString() == "inspect") == 2,
                    "Retry must not repeat a successful installation.");
                window.Close(); Drain();
            }
            using (var signer = new IpaTestSigningSession { BlockSigning = true })
            {
                var before = installed.Count;
                var window = Open(signer, Install);
                Click(window, "InstallButton"); Drain();
                Click(window, "CloseButton"); Drain();
                InteractionAssert(!window.IsVisible && installed.Count == before && signer.Disposed,
                    "Cancelling must close the worker and prevent installation.");
            }
            using (var signer = new IpaTestSigningSession())
            {
                var window = Open(signer, Install);
                var previous = store.Load().Single(p => p.IsDefault);
                store.Save(previous with { Name = "测试签名方案" });
                Click(window, "InstallButton"); Drain();
                InteractionAssert(signer.Requests.Count == 0 && Status(window).Text == LocalizationService.Get("IpaProfileChanged"),
                    "The user must reconfirm a profile edited by another running instance.");
                window.Close(); Drain();
            }
            foreach (var culture in IPhoneMirror.UI.Services.SupportedUiCultures.All)
            {
                LocalizationService.SetLanguage(culture);
                using var signer = new IpaTestSigningSession();
                var install = Open(signer, Install);
                var editor = new IpaSigningProfilesWindow(store, [deviceA, deviceB], deviceA.Id, signing: new IpaTestSigningSession())
                    { Owner = owner };
                editor.Show(); Drain();
                InteractionAssert(install.ActualHeight <= 680 && editor.ActualHeight <= 780, $"IPA layout exceeds its bounds in {culture}.");
                if (culture == "zh-CN")
                {
                    SaveWindowRender(editor, Path.Combine(output, "ipa-profiles.png"));
                    SaveWindowRender(install, Path.Combine(output, "ipa-install.png"));
                }
                editor.Close(); install.Close(); Drain();
            }
            var start = IpaSigningSession.StartInfo(@"C:\Demo\signing-workspace");
            InteractionAssert(start.ArgumentList.SequenceEqual(["--ipa-signing", "--ipa-workspace", @"C:\Demo\signing-workspace"]),
                "Signing credentials must never appear in process arguments.");
            Console.WriteLine("PASS IPA drop choice, encrypted per-device profiles, persistent defaults, 2FA, cancellation, stale targets, retry and all supported languages.");
            if (int.TryParse(Environment.GetEnvironmentVariable("MIRRACT_IPA_CAPTURE_SECONDS"), out var captureSeconds) &&
                captureSeconds is > 0 and <= 60)
            {
                LocalizationService.SetLanguage("zh-CN");
                var editor = new IpaSigningProfilesWindow(store, [deviceA, deviceB], deviceA.Id, signing: new IpaTestSigningSession())
                    { Owner = owner, Title = "Mirract QA - signing profiles" };
                editor.Show();
                AdvanceDispatcher(TimeSpan.FromSeconds(captureSeconds));
                editor.Close();
                using var signer = new IpaTestSigningSession();
                var install = Open(signer, Install);
                install.Title = "Mirract QA - install IPA";
                AdvanceDispatcher(TimeSpan.FromSeconds(captureSeconds));
                install.Close();
            }
        }
        finally { owner.Close(); app.Shutdown(); }
        return 0;
    }

    private sealed class IpaTestSigningSession : IIpaSigningSession, IDisposable
    {
        internal List<JsonElement> Requests { get; } = [];
        internal bool FailSigning, BlockSigning, Disposed;
        public async Task<JsonElement> RequestAsync(object request, CancellationToken cancellation)
        {
            var json = JsonSerializer.SerializeToElement(request);
            Requests.Add(json);
            var action = json.GetProperty("action").GetString();
            if (action == "sign")
            {
                if (FailSigning) throw new AutomationException("IPA_BAD_CERTIFICATE", "");
                if (BlockSigning) await Task.Delay(Timeout.Infinite, cancellation);
                return JsonSerializer.SerializeToElement(new { path = @"C:\Demo\signed.ipa" });
            }
            return JsonSerializer.SerializeToElement(new { status = action == "login" ? "2fa_required" : "authenticated" });
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        public void Dispose() { }
    }
}
