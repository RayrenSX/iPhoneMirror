using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    // A local child exercises the real native IPC path without advertising an AirPlay service.
    private static int RunReceiverFixture(string[] args)
    {
        string Arg(string key) => args[Array.IndexOf(args, key) + 1];
        if (Arg("--name") == "Exit before ready") return 1;
        using var stop = EventWaitHandle.OpenExisting(Arg("--stop-event"));
        using var pipe = new NamedPipeClientStream(".", Arg("--pipe")[@"\\.\pipe\".Length..], PipeDirection.InOut);
        pipe.Connect(3000);
        if (stop.WaitOne(300)) return 0;
        // IpcProtocol.h v8, MessageType::Ready, no payload.
        var header = new byte[392];
        new byte[] { 0x49, 0x4d, 0x41, 0x50, 8, 0, 1, 0 }.CopyTo(header, 0);
        pipe.Write(header);
        if (Arg("--name") == "Exit after ready") { stop.WaitOne(250); return 1; }
        return stop.WaitOne(TimeSpan.FromSeconds(25)) ? 0 : 2;
    }

    private static async Task TestReceiverApplyAsync(MainViewModel vm, WirelessReceiverController receiver, int port)
    {
        const string hostKey = "IPHONE_MIRROR_AIRPLAY_HOST";
        const string uxKey = "IPHONE_MIRROR_UXPLAY_HOST";
        const string fixtureKey = "IPHONE_MIRROR_TEST_RECEIVER";
        var oldUx = Environment.GetEnvironmentVariable(uxKey);
        var oldHost = Environment.GetEnvironmentVariable(hostKey);
        var oldFixture = Environment.GetEnvironmentVariable(fixtureKey);
        var root = Directory.CreateTempSubdirectory("MirractReceiver-");
        try
        {
            // Use an isolated copy of the self-contained apphost and the actual verified receiver DLLs.
            foreach (var directory in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "Wireless") })
                foreach (var file in Directory.EnumerateFiles(directory))
                    File.Copy(file, Path.Combine(root.FullName, Path.GetFileName(file)), overwrite: true);
            Environment.SetEnvironmentVariable(hostKey, Path.Combine(root.FullName, Path.GetFileName(Environment.ProcessPath!)));
            Environment.SetEnvironmentVariable(fixtureKey, "ready");
            var profile = WirelessReceiverConfiguration.DisplayProfiles.Last().WithFrameRate(60);
            var other = profile.WithFrameRate(30);
            var cleanups = 0;
            Task BeforeRestart() { cleanups++; return Task.CompletedTask; }
            var initial = await receiver.ApplyAndWaitAsync("Stable test", profile,
                WirelessReceiverBackend.Original, port, CancellationToken.None);
            InteractionAssert(initial.Started && receiver.Ready, $"Apply did not wait for Ready. {initial.Error}");
            KeyboardCall(vm, "RefreshWirelessStatus");
            InteractionAssert(vm.AppliedWirelessProfileDisplay.Contains(profile.Label),
                "The status did not show the actual receiver quality.");
            vm.WirelessReceiverName = "Pending edit";
            vm.SelectedWirelessFrameRate = 30;
            vm.SelectedWirelessReceiverBackend = vm.WirelessReceiverBackends.First(o => o.Backend == WirelessReceiverBackend.UxPlay);
            InteractionAssert(await vm.SetupReceiverAsync(CancellationToken.None) && receiver.Ready &&
                receiver.AppliedReceiverName == "Stable test" && receiver.AppliedProfile.Matches(profile),
                "Opening device binding applied unrelated pending settings.");
            vm.SelectedWirelessReceiverBackend = vm.WirelessReceiverBackends.First(o => o.Backend == WirelessReceiverBackend.Original);
            Environment.SetEnvironmentVariable(fixtureKey, "probe-failure");
            var failedProbe = await receiver.ApplyAndWaitAsync("Bad runtime", other,
                WirelessReceiverBackend.Original, port, CancellationToken.None, BeforeRestart);
            InteractionAssert(!failedProbe.Started && cleanups == 0 && receiver.Ready,
                "A failed runtime check interrupted the healthy receiver.");
            Environment.SetEnvironmentVariable(fixtureKey, "ready");
            var failedStart = await receiver.ApplyAndWaitAsync("Exit before ready", other,
                WirelessReceiverBackend.Original, port, CancellationToken.None, BeforeRestart);
            InteractionAssert(!failedStart.Started && !string.IsNullOrEmpty(failedStart.Error) && cleanups == 1 &&
                receiver.Ready && receiver.ReceiverName == "Stable test" && receiver.ConfiguredProfile.Matches(profile) &&
                receiver.AppliedProfile.Matches(profile), "Startup failure failed to restore the previous receiver.");
            var changed = await receiver.ApplyAndWaitAsync("Stable test", other,
                WirelessReceiverBackend.Original, port, CancellationToken.None, BeforeRestart);
            InteractionAssert(changed.Started && receiver.Ready && cleanups == 2 && receiver.AppliedProfile.Matches(other),
                "A frame-rate-only change could not be applied after rollback.");
            // A running wizard switch must also roll back if the disk write fails
            // after the new receiver became ready. Preserve the editor's draft.
            var app = (App)Application.Current;
            var store = (UpdateSettingsStore)KeyboardField(app, "_settingsStore");
            var blocked = Path.Combine(root.FullName, "not-a-directory");
            File.WriteAllText(blocked, "fixture");
            var saved = app.UpdateSettings.Clone();
            var draft = vm.WirelessProfileDraft;
            var rejected = false;
            try
            {
                SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blocked, "settings.json")));
                app.IsUiPreviewMode = false;
                await vm.SetupApplyWirelessPreferencesAsync(WirelessReceiverBackend.Original, profile, CancellationToken.None);
            }
            catch (IOException) { rejected = true; }
            finally
            {
                app.IsUiPreviewMode = true;
                SetKeyboardField(app, "_settingsStore", store);
            }
            InteractionAssert(rejected && receiver.Ready && receiver.ConfiguredProfile.Matches(other) &&
                receiver.AppliedProfile.Matches(other) && vm.WirelessProfileDraft.Matches(draft) &&
                vm.AppliedWirelessProfileDisplay.Contains(other.Label) &&
                app.UpdateSettings.WirelessFrameRate == saved.WirelessFrameRate &&
                app.UpdateSettings.WirelessDisplayProfileId == saved.WirelessDisplayProfileId,
                "A failed wizard save left the new quality active on the running receiver.");
            app.IsUiPreviewMode = false;
            try
            {
                var retried = await vm.SetupApplyWirelessPreferencesAsync(WirelessReceiverBackend.Original,
                    profile, CancellationToken.None);
                var restored = store.Load();
                InteractionAssert(retried && receiver.Ready && receiver.AppliedProfile.Matches(profile) &&
                    vm.WirelessProfileDraft.Matches(profile) && restored.WirelessDisplayProfileId == profile.Id &&
                    restored.WirelessFrameRate == profile.FrameRate && restored.WirelessReceiverName == "Stable test" &&
                    vm.WirelessReceiverName == "Pending edit" &&
                    !vm.WirelessStatus.Contains(LocalizationService.Get("WirelessBackendSettingsSaveFailed")),
                    "Retrying the wizard did not save the confirmed quality or disturbed an unrelated draft.");
            }
            finally { app.IsUiPreviewMode = true; }
            // The UxPlay adapter can send Ready before an engine startup failure.
            foreach (var relative in WirelessReceiverConfiguration.GetRuntime(WirelessReceiverBackend.UxPlay).RequiredRuntimeFiles)
            {
                var path = Path.Combine(root.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!File.Exists(path)) File.WriteAllText(path, "fixture");
            }
            Environment.SetEnvironmentVariable(uxKey, Environment.GetEnvironmentVariable(hostKey));
            var failedEngine = await receiver.ApplyAndWaitAsync("Exit after ready", other,
                WirelessReceiverBackend.UxPlay, port, CancellationToken.None, BeforeRestart);
            InteractionAssert(!failedEngine.Started && receiver.Ready && receiver.Backend == WirelessReceiverBackend.Original &&
                receiver.AppliedProfile.Matches(profile), "A short-lived UxPlay engine replaced the good receiver.");
            Console.WriteLine("PASS delayed Ready, device binding isolation, preflight, early exit rollback, rate-only retry, live save rollback/retry and UxPlay exit after Ready.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(uxKey, oldUx);
            Environment.SetEnvironmentVariable(hostKey, oldHost);
            Environment.SetEnvironmentVariable(fixtureKey, oldFixture);
            await receiver.StopAsync();
            root.Delete(recursive: true);
        }
    }

    private static int RunWirelessRaopPortTests(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var store = new UpdateSettingsStore(Path.Combine(output, "settings.json"));
        SetKeyboardField(app, "_settingsStore", store);
        var window = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        var receiver = (WirelessReceiverController)KeyboardField(vm, "_wireless");
        try
        {
            var legacy = Path.Combine(output, "legacy.json");
            File.WriteAllText(legacy, "{}");
            InteractionAssert(new UpdateSettingsStore(legacy).Load().WirelessRaopPort == 5001,
                "Existing settings lost the default RAOP port.");
            foreach (var invalid in new[] { 0, -1, 65536, 5011, 7001, 7011, 7100, 8090 })
            {
                File.WriteAllText(legacy, $"{{\"WirelessRaopPort\":{invalid}}}");
                InteractionAssert(new UpdateSettingsStore(legacy).Load().WirelessRaopPort == 5001,
                    "Invalid saved port was not migrated safely.");
                vm.WirelessRaopPortText = invalid.ToString(CultureInfo.InvariantCulture);
                InteractionAssert(vm.WirelessRaopPortValidationVisibility == Visibility.Visible,
                    "Invalid port has no inline error.");
            }
            foreach (var invalid in new[] { "", "port", "1.5", "5 001" })
            {
                vm.WirelessRaopPortText = invalid;
                InteractionAssert(vm.WirelessRaopPortValidation.Length > 0, "Non-integer port was accepted.");
            }
            using var listener = new TcpListener(IPAddress.Any, 0);
            listener.ExclusiveAddressUse = true;
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            InteractionAssert(WirelessReceiverConfiguration.CheckRaopPortAvailability(port)?.Contains(port.ToString()) == true,
                "An occupied port was not reported.");
            vm.WirelessRaopPortText = port.ToString(CultureInfo.InvariantCulture);
            WaitReviewTask((Task)KeyboardCall(vm, "RestartWirelessReceiverAsync")!);
            KeyboardCall(vm, "RefreshWirelessStatus");
            InteractionAssert(vm.WirelessRaopPortValidationVisibility == Visibility.Visible &&
                vm.WirelessRaopPortValidation.Contains(port.ToString()) && receiver.RaopPort == 5001,
                "Applying an occupied port lost its inline error or changed the running configuration.");
            listener.Stop();
            InteractionAssert(WirelessReceiverConfiguration.CheckRaopPortAvailability(port) is null,
                "A released port remains unavailable.");

            vm.WirelessRaopPortText = "";
            vm.WirelessRaopPortText = port.ToString(CultureInfo.InvariantCulture);
            InteractionAssert(receiver.RaopPort == 5001, "Editing the port restarted or reconfigured the live receiver.");
            vm.SelectedWirelessReceiverBackend = vm.WirelessReceiverBackends.First(o => o.Backend == WirelessReceiverBackend.UxPlay);
            InteractionAssert(vm.WirelessRaopPortVisibility == Visibility.Collapsed, "Original-only port setting leaks into UxPlay.");
            vm.SelectedWirelessReceiverBackend = vm.WirelessReceiverBackends.First(o => o.Backend == WirelessReceiverBackend.Original);
            InteractionAssert(vm.WirelessRaopPortVisibility == Visibility.Visible && vm.WirelessRaopPortValidation.Length == 0,
                "Switching backends lost the draft or its visibility.");
            receiver.RaopPort = port;
            app.IsUiPreviewMode = false;
            InteractionAssert((bool)KeyboardCall(vm, "PersistWirelessReceiverSettings", WirelessReceiverBackend.Original,
                vm.SelectedWirelessDisplayProfile, "RAOP test")! && store.Load().WirelessRaopPort == port &&
                store.Load().Clone().WirelessRaopPort == port, "RAOP port did not survive save/load/clone.");
            var previousRate = app.UpdateSettings.WirelessFrameRate;
            var previousPort = app.UpdateSettings.WirelessRaopPort;
            var blocked = Path.Combine(output, "blocked");
            File.WriteAllText(blocked, "file instead of directory");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blocked, "settings.json")));
            receiver.RaopPort = port == 5002 ? 5003 : 5002;
            InteractionAssert(!(bool)KeyboardCall(vm, "PersistWirelessReceiverSettings", WirelessReceiverBackend.Original,
                vm.SelectedWirelessDisplayProfile.WithFrameRate(30), "RAOP test")! && app.UpdateSettings.WirelessRaopPort == previousPort &&
                app.UpdateSettings.WirelessFrameRate == previousRate,
                "Failed save replaced the previous persisted port.");
            app.IsUiPreviewMode = true;
            SetKeyboardField(app, "_settingsStore", store);

            var core = (NativeCore)KeyboardField(vm, "_core");
            foreach (var invalid in new[] { 0, 65536, 5011, 7001, 7011, 7100, 8090 })
                InteractionAssert(!core.StartWirelessReceiver("RAOP port test", Environment.ProcessPath!, 1280, 720, 30, invalid).Success,
                    "Native API accepted an invalid/conflicting port.");
            var argumentsPath = Path.Combine(output, "host-arguments.txt");
            File.Delete(argumentsPath);
            var previousEnvironment = Environment.GetEnvironmentVariable("IPHONE_MIRROR_TEST_RAOP_ARGUMENTS");
            Environment.SetEnvironmentVariable("IPHONE_MIRROR_TEST_RAOP_ARGUMENTS", argumentsPath);
            try
            {
                InteractionAssert(!core.StartWirelessReceiver("RAOP port test", Environment.ProcessPath!, 1280, 720, 120, port).Success,
                    "Native API accepted an unsupported rate.");
                foreach (var resolution in vm.WirelessDisplayProfiles)
                foreach (var fps in vm.WirelessFrameRates)
                {
                    File.Delete(argumentsPath);
                    var profile = resolution.WithFrameRate(fps);
                    var engine = profile.Id == "540p" ? Path.Combine(output, "Mock UxPlay", "uxplay.exe") : null;
                    InteractionAssert(core.StartWirelessReceiver("RAOP port test", Environment.ProcessPath!, profile.Width,
                        profile.Height, profile.FrameRate, port, engine).Success, "Native receiver failed to launch the inert host fixture.");
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!File.Exists(argumentsPath) && DateTime.UtcNow < deadline)
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(20));
                    var arguments = File.ReadAllLines(argumentsPath);
                    string Arg(string key) => arguments[Array.IndexOf(arguments, key) + 1];
                    InteractionAssert(Arg("--width") == profile.Width.ToString() && Arg("--height") == profile.Height.ToString() &&
                        Arg("--fps") == fps.ToString() && Arg("--airplay-port") == "7001" &&
                        (engine is null ? Arg("--raop-port") == port.ToString() : Arg("--uxplay") == engine),
                        "Resolution, rate, port or optional engine path was lost in the native child process.");
                    core.StopWirelessReceiver();
                }
            }
            finally
            {
                core.StopWirelessReceiver();
                Environment.SetEnvironmentVariable("IPHONE_MIRROR_TEST_RAOP_ARGUMENTS", previousEnvironment);
            }

            WaitReviewTask(TestReceiverApplyAsync(vm, receiver, port), TimeSpan.FromSeconds(45));
            KeyboardCall(window, "SetSettingsPanelVisible", true);
            FinishWorkspaceReveal(window);
            ((RadioButton)window.FindName("ProjectionSettingsTab")).IsChecked = true;
            foreach (var language in new[] { "zh-CN", "zh-TW", "zh-HK", "en-US", "ja-JP", "es-ES" })
            {
                LocalizationService.SetLanguage(language);
                InteractionAssert(LocalizationService.Get("WirelessRaopPortInvalid").Contains("7100"),
                    $"Missing reserved mirror port in {language} validation message.");
                window.Width = 1100; window.UpdateLayout(); DrainDispatcher();
                var input = Visuals(window).OfType<TextBox>().First(t => t.IsVisible &&
                    System.Windows.Automation.AutomationProperties.GetAutomationId(t) == "WirelessRaopPortTextBox");
                input.BringIntoView(); DrainDispatcher(); window.UpdateLayout();
                InteractionAssert(input.Text == port.ToString() && input.ActualWidth > 60,
                    "RAOP setting is missing or bound incorrectly.");
                SaveWindowRender(window, Path.Combine(output, $"raop-{language}.png"));
            }
            Console.WriteLine("PASS RAOP: legacy/default/invalid migration, inline validation, real occupied port and release, draft/backend isolation, save/load/clone and failure rollback, native API rejection, actual child arguments, six-language settings UI.");
            return 0;
        }
        finally { app.IsUiPreviewMode = true; CloseWorkspaceTestWindow(window); app.Shutdown(); }
    }
}
