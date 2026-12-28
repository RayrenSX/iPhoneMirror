using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunDeviceHubSidebarTests(string output)
    {
        Directory.CreateDirectory(output);
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(Path.GetFullPath(output), "settings.json")));
        SetApplicationDisplayMode(app, ApplicationDisplayMode.Complete);
        var language = LocalizationService.SelectedLanguage;
        var theme = ThemeService.Preference;
        var window = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        // Keep the placement assertions on-screen when the startup monitor is narrower than the fixture.
        window.Width = Math.Min(window.Width, SystemParameters.WorkArea.Width);
        window.Left = SystemParameters.WorkArea.Left;
        window.Top = SystemParameters.WorkArea.Top;
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        var calls = new List<(string Device, string Action)>();
        JsonElement lastFileArguments = default;
        JsonElement lastLocation = default;
        var settingValues = new Dictionary<string, JsonElement>
        {
            ["showBorders"] = JsonSerializer.SerializeToElement(new { showBorders = new { enabled = true } }),
            ["appearance"] = JsonSerializer.SerializeToElement(new { style = "dark" }),
            ["textSize"] = JsonSerializer.SerializeToElement(new { textSize = new { size = new { large = new { } } } })
        };
        TaskCompletionSource<JsonElement>? delayed = null;
        TaskCompletionSource<bool>? pauseNext = null;
        string? pauseAction = null;
        string? launchedBundle = null;
        string? closedBundle = null;
        var closeStatus = "signal-sent";
        bool ready = true;
        bool emptyProfiles = false, profileReadError = false, pagedFiles = false, failProcessRead = false, failFileRead = false;
        var iconCalls = 0;
        var activeIconCalls = 0;
        var maximumIconCalls = 0;
        TaskCompletionSource? iconRequestStarted = null;
        TaskCompletionSource? resumeIconRequest = null;
        var manyApps = false;
        var fixtureVersion = "1.0";
        async Task<JsonElement> Request(DeviceViewModel device, string action, object? args, CancellationToken ct)
        {
            if (action == "get_app_icon")
            {
                iconCalls++; activeIconCalls++; maximumIconCalls = Math.Max(maximumIconCalls, activeIconCalls);
                try
                {
                    if (iconRequestStarted?.TrySetResult() == true)
                        await resumeIconRequest!.Task.WaitAsync(ct);
                    await Task.Delay(5, ct);
                }
                finally { activeIconCalls--; }
            }
            else Console.WriteLine("Request: " + device.Udid + " / " + action);
            calls.Add((device.Udid, action));
            if (action == pauseAction && pauseNext is not null)
            {
                var pending = pauseNext; pauseNext = null; await pending.Task;
            }
            if (action == "apps" && delayed is not null)
            {
                // Deliberately ignore cancellation, as a late external response might.
                var pending = delayed; delayed = null; return await pending.Task;
            }
            ct.ThrowIfCancellationRequested();
            var arguments = JsonSerializer.SerializeToElement(args);
            if (action == "list_processes" && failProcessRead)
            { failProcessRead = false; throw new InvalidOperationException("Fixture process read failed."); }
            if (action == "list_dir")
            {
                lastFileArguments = arguments.Clone();
                if (failFileRead) { failFileRead = false; throw new InvalidOperationException("Fixture folder read failed."); }
                var path = arguments.GetProperty("path").GetString();
                if (path == "DCIM") return JsonSerializer.SerializeToElement(new { entries = Array.Empty<object>(), nextOffset = (int?)null, total = 0 });
                if (pagedFiles)
                {
                    var offset = arguments.GetProperty("offset").GetInt32();
                    return JsonSerializer.SerializeToElement(new { entries = (offset == 0 ? new[] { "first.jpg", "second.jpg" } : new[] { "third.jpg" })
                        .Select(name => new { name, path = name, type = "file", size = 120 }), nextOffset = offset == 0 ? (int?)2 : null, total = 3 });
                }
            }
            if (action == "set_location") lastLocation = arguments.Clone();
            if (action == "launch") launchedBundle = arguments.GetProperty("bundleId").GetString();
            if (action == "close_app")
            {
                closedBundle = arguments.GetProperty("bundleId").GetString();
                return JsonSerializer.SerializeToElement(new { status = closeStatus });
            }
            if (action == "set_setting")
            {
                var key = arguments.GetProperty("key").GetString()!;
                settingValues[key] = JsonSerializer.SerializeToElement(new { enabled = arguments.GetProperty("value").GetBoolean() });
            }
            return action switch
            {
                "apps" => manyApps ? HubFixtureLargeApps(device.Udid) : HubFixtureApps(device.Udid, fixtureVersion),
                "get_app_icon" => JsonSerializer.SerializeToElement(new { data = HubFixtureIcon(arguments.GetProperty("bundleId").GetString()!) }),
                "list_processes" => JsonSerializer.SerializeToElement(new { processes = new[] { new { processIdentifier = 251, executableURL = new { relative = "/Applications/WeChat.app/WeChat" } } } }),
                "get_settings" => JsonSerializer.SerializeToElement(new { settings = settingValues.ToDictionary(pair => pair.Key, pair => new { available = true, value = pair.Value }) }),
                "get_setting" => JsonSerializer.SerializeToElement(new { value = settingValues[arguments.GetProperty("key").GetString()!] }),
                "device_info" => JsonSerializer.SerializeToElement(new
                {
                    device = new { available = true, values = new { DeviceName = device.DisplayName, ProductType = "iPhone17,3", ProductVersion = "18.6", BuildVersion = "22G86", SerialNumber = "TEST-SERIAL", UniqueDeviceID = device.Udid } },
                    battery = new { available = true, values = new { BatteryCurrentCapacity = 86, BatteryIsCharging = true } },
                    disk = new { available = true, values = new { TotalDiskCapacity = 256L * 1024 * 1024 * 1024, TotalDataAvailable = 92L * 1024 * 1024 * 1024 } }
                }),
                "list_profiles" => JsonSerializer.SerializeToElement(new { profiles = emptyProfiles ? Array.Empty<object>() : new object[] { new { id = "fixture-profile", name = "iPhoneMirror Development", kind = "provisioning", organization = "Development Team", expires = "2027-11-15" } },
                    errors = profileReadError ? new Dictionary<string, string> { ["configuration"] = "Fixture unavailable." } : new Dictionary<string, string>() }),
                "shared_document_apps" => JsonSerializer.SerializeToElement(new { apps = new[] { new { bundleId = "com.test.documents", name = "Documents app" } } }),
                "list_dir" => JsonSerializer.SerializeToElement(new { entries = new[] {
                    new { name = "DCIM", path = "DCIM", type = "directory", size = 0 },
                    new { name = "IMG_1024.JPG", path = "IMG_1024.JPG", type = "file", size = 4821320 },
                    new { name = "device-report.ips", path = "device-report.ips", type = "file", size = 172410 }
                }, nextOffset = (int?)null, total = 3 }),
                "syslog_start" => JsonSerializer.SerializeToElement(new { streamId = "fixture-stream" }),
                "syslog_poll" => JsonSerializer.SerializeToElement(new { lines = new[] { new { text = "14:32:18 SpringBoard: Application launch request received" }, new { text = "14:32:18 runningboardd: Process started successfully" } }, cursor = 2L, running = true, dropped = 0 }),
                "launch" => JsonSerializer.SerializeToElement(new { success = true }),
                _ => JsonSerializer.SerializeToElement(new { success = true })
            };
        }
        var iconCache = Path.Combine(output, "icon-cache-" + Guid.NewGuid().ToString("N"));
        var panel = new DeviceHubPanel(vm, Request, _ => ready, iconCache, (_, _) => Task.CompletedTask, developerMode: true);
        string? copied = null;
        panel.CopyText = value => copied = value;
        Console.WriteLine("Device manager constructed.");
        SetKeyboardField(window, "_deviceHubPanel", panel);
        ((ContentControl)window.FindName("DeviceHubPanelHost")).Content = panel;
        DeviceViewModel Device(string id, string name) => DeviceViewModel.FromNative(new NativeDeviceInfo
        { Udid = id, Name = name, ProductType = "iPhone17,3", OsVersion = "18.6", ConnectionType = "USB", State = ConnectionState.Ready });
        var first = Device("hub-ui-first", "Ray 的 iPhone");
        var second = Device("hub-ui-second", "测试 iPhone");
        var guidance = (HashSet<string>)KeyboardField(window, "_deviceProfileGuidanceShown");
        guidance.Add(first.Udid); guidance.Add(second.Udid);
        void Finish()
        {
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            WaitReviewTask((Task)KeyboardField(panel, "_operation"));
            FinishWorkspaceReveal(window); AdvanceDispatcher(TimeSpan.FromMilliseconds(60)); window.UpdateLayout();
        }
        T Find<T>(string name) where T : FrameworkElement => (T)panel.FindName(name);
        void Select(int page)
        {
            ((RadioButton)((System.Windows.Controls.Primitives.UniformGrid)panel.FindName("PageTabs")).Children[page]).IsChecked = true;
            Finish();
        }
        void ClickAction(string action)
        {
            FindVisualDescendants<Button>(panel).Single(button => button.Tag?.ToString() == action)
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Finish();
        }
        ContextMenu Menu(ListBox list) => (ContextMenu)KeyboardCall(panel, "PopulateListMenu", list)!;
        MenuItem MenuAction(ContextMenu menu, string action) => menu.Items.OfType<MenuItem>().Single(item => item.Tag?.ToString() == action);
        void ClickMenu(ContextMenu menu, string action)
        {
            MenuAction(menu, action).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Finish();
        }
        try
        {
            KeyboardCall(window, "SetDeviceHubPanelVisible", true); Finish();
            var host = (ContentControl)window.FindName("DeviceHubPanelHost");
            Verify(!host.Focusable && !host.IsTabStop && host.FocusVisualStyle is null,
                "The management content host is an extra keyboard stop that can draw a white frame around the entire panel.");
            Verify(!panel.Focusable && !panel.IsTabStop,
                "The management page must leave keyboard focus on its actionable controls.");
            var closeAction = FindVisualDescendants<Button>(panel).First(button => button.IsVisible && button.IsEnabled);
            Verify(closeAction.FocusVisualStyle is null && closeAction.Focus() &&
                closeAction.Template.FindName("IconRoot", closeAction) is Border { BorderBrush: SolidColorBrush focusBrush } &&
                focusBrush.Color == ((SolidColorBrush)closeAction.FindResource("AccentBrush")).Color,
                "Management actions must show focus on their rounded border without a second external frame.");
            Console.WriteLine("No-device navigation passed.");
            Verify(Find<FrameworkElement>("ConnectionPrompt").IsVisible && !Find<FrameworkElement>("PageTabs").IsVisible && calls.Count == 0,
                "Opening without a device must show guidance, hide device pages and avoid starting control/capture.");
            Console.WriteLine("Adding first device."); vm.Devices.Add(first);
            Console.WriteLine("Adding second device."); vm.Devices.Add(second);
            Console.WriteLine("Selecting first device."); vm.SelectedDevice = first;
            Console.WriteLine("Finishing first refresh: " + ((Task)KeyboardField(panel, "_operation")).Status); Finish();
            Console.WriteLine("First device loaded.");
            Verify(calls.Any(c => c == (first.Udid, "apps")), "Panel must follow the main selection and load apps.");
            Verify(((ListBox)panel.FindName("AppsList")!).GroupStyle.Count == 1 &&
                ((ListBox)panel.FindName("AppsList")!).Items.Cast<object>().Select(row => row.GetType().GetProperty("Initial")!.GetValue(row)!.ToString()).Distinct().Count() >= 2,
                "Applications must be displayed in first-letter groups.");
            var expectedInitials = new Dictionary<string, string> { ["阿福"] = "A", ["哔哩哔哩"] = "B", ["菜鸟"] = "C", ["抖音"] = "D",
                ["番茄小说"] = "F", ["个人所得税"] = "G", ["国家反诈中心"] = "G", ["海马云电脑"] = "H", ["微信"] = "W", ["12306"] = "#", ["éReader"] = "E" };
            foreach (var row in Find<ListBox>("AppsList").Items.Cast<object>())
            {
                var title = row.GetType().GetProperty("Title")!.GetValue(row)!.ToString()!;
                if (expectedInitials.TryGetValue(title, out var initial))
                    Verify(row.GetType().GetProperty("Initial")!.GetValue(row)!.ToString() == initial, $"Incorrect initial for {title}.");
            }
            AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
            WaitReviewTask((Task)KeyboardField(panel, "_iconOperation"));
            var firstIconCalls = iconCalls;
            Verify(firstIconCalls > 0 && Directory.GetFiles(iconCache, "*.png").Length > 0,
                "Visible app icons must be fetched and written to the persistent cache.");
            SaveWindowRender(window, Path.Combine(output, "alphabetical-initial.png"));
            var pointerFindings = new HashSet<string>();
            foreach (var bar in FindVisualDescendants<System.Windows.Controls.Primitives.ScrollBar>(panel).Where(bar => bar.IsVisible))
                AuditScrollBarPointerTargets(bar, "DeviceHub/app-list", pointerFindings);
            Verify(pointerFindings.Count == 0, string.Join(Environment.NewLine, pointerFindings));
            Find<Button>("HeaderMore").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var headerMenu = Find<Button>("HeaderMore").ContextMenu!;
            Verify(headerMenu.Items.OfType<MenuItem>().All(item => item.Tag?.ToString() != "replay") &&
                headerMenu.Items.OfType<MenuItem>().Any(item => item.Tag?.ToString() == "app-install") &&
                headerMenu.Items[headerMenu.Items.Count - 1] is MenuItem,
                "The app header menu must offer installation without replay or an empty trailing separator.");
            headerMenu.IsOpen = false;
            ((System.Collections.IDictionary)KeyboardField(panel, "_iconCache")).Clear();
            _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
            WaitReviewTask((Task)KeyboardField(panel, "_iconOperation"));
            Verify(iconCalls == firstIconCalls, "A refresh must use the disk icon cache instead of refetching visible icons.");
            Verify(maximumIconCalls == 1, "Icon loading must respect the phone bridge's single-request admission contract.");
            using (var restarted = new DeviceHubPanel(vm, Request, _ => ready, iconCache, (_, _) => Task.CompletedTask, developerMode: true))
            {
                ((ContentControl)window.FindName("DeviceHubPanelHost")).Content = restarted;
                restarted.SetDevice(first, true);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                WaitReviewTask((Task)KeyboardField(restarted, "_operation"));
                AdvanceDispatcher(TimeSpan.FromMilliseconds(150));
                WaitReviewTask((Task)KeyboardField(restarted, "_iconOperation"));
                Verify(iconCalls == firstIconCalls, "A new panel with an empty memory cache must reuse icons from the previous session's disk cache.");
            }
            ((ContentControl)window.FindName("DeviceHubPanelHost")).Content = panel; Finish();
            var reopenReads = calls.Count(call => call.Action == "apps");
            KeyboardCall(window, "SetDeviceHubPanelVisible", false); Finish();
            KeyboardCall(window, "SetDeviceHubPanelVisible", true); Finish();
            Verify(calls.Count(call => call.Action == "apps") == reopenReads, "Reopening the same connected device must immediately reuse its loaded app list.");
            Console.WriteLine($"PASS icon cache: {firstIconCalls} cold requests; zero requests after refresh and recreated panel; max phone concurrency {maximumIconCalls}.");
            var firstRow = Find<ListBox>("AppsList").Items[0];
            var firstId = firstRow.GetType().GetProperty("Id")!.GetValue(firstRow)!.ToString();
            var damagedCache = (string)KeyboardCall(panel, "IconCachePath", first.Udid + ":" + firstId + ":1.0")!;
            File.WriteAllText(damagedCache, "damaged fixture icon");
            ((System.Collections.IDictionary)KeyboardField(panel, "_iconCache")).Clear();
            var cachedBundle = "com.fixture.weixin";
            var cachedPath = (string)KeyboardCall(panel, "IconCachePath", first.Udid + ":" + cachedBundle + ":1.0")!;
            File.WriteAllBytes(cachedPath, Convert.FromBase64String(HubFixtureIcon(cachedBundle)));
            iconRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            resumeIconRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = KeyboardCall(panel, "RefreshAsync"); Finish(); AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            try
            {
                WaitReviewTask(iconRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(3)));
                Find<TextBox>("AppSearch").Text = cachedBundle;
                var cachedRow = Find<ListBox>("AppsList").Items.Cast<object>().Single();
                var iconProperty = cachedRow.GetType().GetProperty("Icon")!;
                var cachedIconShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ((System.ComponentModel.INotifyPropertyChanged)cachedRow).PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == "Icon" && iconProperty.GetValue(cachedRow) is not null)
                        cachedIconShown.TrySetResult();
                };
                if (iconProperty.GetValue(cachedRow) is null)
                    WaitReviewTask(cachedIconShown.Task.WaitAsync(TimeSpan.FromSeconds(3)));
                Verify(iconCalls == firstIconCalls + 1 && activeIconCalls == 1,
                    "The cached search result must display while the uncached phone request is still pending, without another phone request.");
            }
            finally { resumeIconRequest.TrySetResult(); }
            WaitReviewTask((Task)KeyboardField(panel, "_iconOperation"));
            Verify(iconCalls == firstIconCalls + 1 && File.ReadAllBytes(damagedCache).Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                "A damaged cached image must trigger one fetch and be replaced by a valid thumbnail.");
            Console.WriteLine("PASS a cached search result shows while an earlier phone icon request is blocked.");
            // Keep the known cached app visible. Clearing the filter first can leave
            // a group header at the viewport edge instead of the versioned row.
            var beforeVersionChange = iconCalls;
            iconRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixtureVersion = "2.0"; _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            WaitReviewTask(iconRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            WaitReviewTask((Task)KeyboardField(panel, "_iconOperation"));
            Verify(iconCalls == beforeVersionChange + 1, "A changed app version must fetch an updated icon.");
            Find<TextBox>("AppSearch").Clear(); Finish();
            fixtureVersion = "1.0"; _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            Console.WriteLine("PASS cache corruption recovery and per-version invalidation.");
            Verify(!calls.Any(c => c.Action == "media_start"), "Opening management must not change the capture source.");
            var list = Find<ListBox>("AppsList");
            // Starting QuickTime can temporarily downgrade normal usbmux discovery
            // even while the prepared CoreDevice management bridge remains ready.
            var populated = list.Items.Count;
            first.UpdateFrom(DeviceViewModel.FromNative(new NativeDeviceInfo
            { Udid = first.Udid, Name = first.Name, ProductType = first.ProductType, OsVersion = first.OsVersion, ConnectionType = "USB", State = ConnectionState.Paired }));
            SetKeyboardField(vm, "_isCapturing", true);
            KeyboardCall(vm, "NotifyCaptureSessionChanged"); Finish();
            Verify(Find<Grid>("Pages").IsVisible && list.Items.Count == populated,
                "Starting projection must not hide a ready management bridge when discovery briefly reports Paired.");
            var readsBeforeRecovery = calls.Count(c => c.Device == first.Udid && c.Action == "apps");
            Find<TextBox>("AppSearch").Text = "WeChat"; list.SelectedIndex = 0;
            for (var cycle = 0; cycle < 3; cycle++)
            {
                ready = false;
                KeyboardCall(vm, "NotifyUsbControlStateChanged"); Finish();
                Verify(Find<Grid>("Pages").IsVisible && !Find<Grid>("Pages").IsEnabled && list.Items.Count == 1,
                    "A capture transport reconnect must keep the selected device's filtered list visible and disable actions.");
                Verify(Find<TextBlock>("RecoveryHint").IsVisible && !Find<FrameworkElement>("ConnectionPrompt").IsVisible,
                    "A previously connected device must show recovery guidance instead of the first-connection prompt.");
                var requestsWhileOffline = calls.Count;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(550));
                Verify(calls.Count == requestsWhileOffline, "Recovery observation must never start a connection or request on an offline device.");
                ready = true;
                // No view-model notification: the bridge may restore readiness on
                // its worker after the last capture/control property notification.
                AdvanceDispatcher(TimeSpan.FromMilliseconds(600)); Finish();
                Verify(Find<Grid>("Pages").IsVisible && Find<Grid>("Pages").IsEnabled && list.Items.Count == 1,
                    "A recovered bridge must restore the current page without switching devices, including while native discovery remains Paired.");
                Verify(list.SelectedItem is not null, "Recovery refresh must preserve the selected app.");
                Verify(!Find<TextBlock>("RecoveryHint").IsVisible && ReferenceEquals(vm.SelectedDevice, first),
                    "Recovery must clear its hint while retaining the original main selection.");
                Verify(calls.Count(c => c.Device == first.Udid && c.Action == "apps") == readsBeforeRecovery + cycle + 1,
                    "Each recovered connection must perform one current-page refresh, not a retry loop.");
            }
            var blockedRefresh = delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var interruptedRefresh = (Task)KeyboardCall(panel, "RefreshAsync")!;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            ready = false; KeyboardCall(vm, "NotifyUsbControlStateChanged");
            ready = true; KeyboardCall(vm, "NotifyUsbControlStateChanged");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            blockedRefresh.SetResult(HubFixtureApps("pre-recovery-response"));
            WaitReviewTask(interruptedRefresh); Finish();
            Verify(Find<Grid>("Pages").IsEnabled && !((bool)KeyboardField(panel, "_busy")) && list.Items.Count == 1,
                "Recovery during an in-flight refresh must complete the pending refresh and release the busy state.");
            Verify(list.Items.Cast<object>().All(row => ((JsonElement)row.GetType().GetProperty("Data")!.GetValue(row)!).GetProperty("source").GetString() == first.Udid),
                "A response from the pre-recovery management context must not replace the recovered app list.");
            Console.WriteLine("PASS projection startup / discovery downgrade, three reconnects, retained app selection/filter and in-flight refresh recovery.");
            Find<TextBox>("AppSearch").Clear();
            first.UpdateFrom(DeviceViewModel.FromNative(new NativeDeviceInfo
            { Udid = first.Udid, Name = first.Name, ProductType = first.ProductType, OsVersion = first.OsVersion, ConnectionType = "USB", State = ConnectionState.Ready }));
            SetKeyboardField(vm, "_isCapturing", false);
            KeyboardCall(vm, "NotifyCaptureSessionChanged"); Finish();
            Find<TextBox>("AppSearch").Text = "WeChat"; window.UpdateLayout();
            Verify(list.Items.Count == 1, "App search must match names and bundle IDs.");
            Find<TextBox>("AppSearch").Text = "no-such-app"; Finish();
            Verify(Find<StackPanel>("AppsEmpty").IsVisible && Find<Button>("ResetAppFilters").IsVisible && Find<Button>("AppSearchClear").IsVisible,
                "An empty search must explain the result and offer a direct way to reset it.");
            SaveWindowRender(window, Path.Combine(output, "search-empty.png"));
            Find<Button>("ResetAppFilters").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Finish();
            Verify(list.Items.Count == populated && Find<TextBox>("AppSearch").Text.Length == 0 && !Find<Button>("AppSearchClear").IsVisible,
                "Resetting filters must restore the complete list without another device read.");
            Find<TextBox>("AppSearch").Text = "WeChat"; Finish();
            list.SelectedIndex = 0;
            var appContainer = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var rowMore = FindVisualDescendants<Button>(appContainer).Single(button => button.Name == "RowMore");
            rowMore.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Finish();
            var appMenu = (ContextMenu)KeyboardField(panel, "_rowMenu");
            Verify(appMenu.IsOpen && ReferenceEquals(appMenu.PlacementTarget, rowMore) && !list.ContextMenu!.IsOpen,
                "A row's visible more button must open the same operations on that exact application.");
            VerifyHubRowMenuPosition(rowMore, appMenu);
            Verify(MenuAction(appMenu, "app-launch").IsEnabled && MenuAction(appMenu, "app-close").IsEnabled &&
                MenuAction(appMenu, "app-remove").IsEnabled, "The selected application must expose open, close and uninstall.");
            SavePreviewVisual(appMenu, Path.Combine(output, "app-actions-close-app.png"));
            ClickMenu(appMenu, "copy");
            Verify(copied == "com.tencent.xin", "Copy Bundle ID must copy the pointed application's identifier.");
            ClickMenu(appMenu, "app-launch");
            Console.WriteLine("App launch passed.");
            Verify(calls.Last(c => c.Action == "launch").Device == first.Udid, "Launch must target the selected main device.");
            Verify(launchedBundle == "com.tencent.xin", "The context menu must launch its captured application.");
            ClickMenu(appMenu, "app-close");
            Verify(calls.Last(c => c.Action == "close_app").Device == first.Udid && closedBundle == "com.tencent.xin" &&
                Find<TextBlock>("StatusText").Text == LocalizationService.Format("DeviceHubPanelAppCloseRequested", "WeChat"),
                "Close must target the captured application on the selected device.");
            closeStatus = "not-running";
            ClickMenu(appMenu, "app-close");
            var idleStatus = Find<TextBlock>("StatusText").Text;
            Verify(idleStatus == LocalizationService.Format("DeviceHubPanelAppNotRunning", "WeChat"),
                "Closing an idle application must report that it is inactive.");
            closeStatus = "unexpected";
            ClickMenu(appMenu, "app-close");
            Verify(Find<TextBlock>("StatusText").Text == LocalizationService.Get("DeviceHubPanelOperationFailed"),
                "An unrecognized close result must show an error.");
            var staleLaunch = MenuAction(Menu(list), "app-launch");
            var staleClose = MenuAction(Menu(list), "app-close");
            Find<TextBox>("AppSearch").Clear();
            var pointed = list.Items[1];
            list.ScrollIntoView(pointed); window.UpdateLayout();
            var pointedContainer = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(pointed);
            list.SelectedItem = list.Items[0];
            OpenHubContextMenu(pointedContainer, 4, 4);
            var pointedMenu = list.ContextMenu!;
            Verify(pointedMenu.IsOpen && pointedMenu.Placement == PlacementMode.MousePoint && ReferenceEquals(list.SelectedItem, pointed),
                "The mouse menu must select the row it opens on and retain cursor placement.");
            pointedMenu.IsOpen = false; Finish();
            OpenHubContextMenu(list, 4, 4);
            var blankMenu = list.ContextMenu!;
            Verify(list.SelectedItem is null && !blankMenu.Items.OfType<MenuItem>().Any(item => item.Tag?.ToString() == "app-remove") &&
                MenuAction(blankMenu, "app-install").IsEnabled, "Blank-space menus must offer page actions without exposing a previous app's uninstall.");
            blankMenu.IsOpen = false; Finish();
            list.SelectedItem = list.Items[0];
            OpenHubContextMenu(pointedContainer, -1, -1);
            var keyboardMenu = (ContextMenu)KeyboardField(panel, "_rowMenu");
            Finish();
            Verify(keyboardMenu.IsOpen && keyboardMenu.Placement == PlacementMode.Bottom &&
                ReferenceEquals(keyboardMenu.PlacementTarget, pointedContainer) && ReferenceEquals(list.SelectedItem, pointed),
                $"The keyboard menu must open beside the focused row (open={keyboardMenu.IsOpen}, placement={keyboardMenu.Placement}, " +
                $"anchor={ReferenceEquals(keyboardMenu.PlacementTarget, pointedContainer)}, selected={ReferenceEquals(list.SelectedItem, pointed)}).");
            keyboardMenu.IsOpen = false; Finish();
            void DoubleClickApp(MouseButton button) => KeyboardCall(panel, "OnAppDoubleClick", list,
                new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button) { RoutedEvent = Control.MouseDoubleClickEvent, Source = pointedContainer });
            var priorLaunches = calls.Count(call => call.Action == "launch");
            DoubleClickApp(MouseButton.Right); Finish();
            Verify(calls.Count(call => call.Action == "launch") == priorLaunches, "Right double-click must not launch an app.");
            list.SelectedItem = list.Items[0];
            DoubleClickApp(MouseButton.Left); Finish();
            Verify(calls.Count(call => call.Action == "launch") == priorLaunches + 1 &&
                Equals(launchedBundle, pointed.GetType().GetProperty("Id")!.GetValue(pointed)),
                "Double-click must open the app under the pointer even if selection differs.");
            Verify(panel.FindName("AppLaunch") is null && panel.FindName("AppRemove") is null,
                "Application actions must not retain the old footer button row.");
            KeyboardCall(window, "SetSettingsPanelVisible", true); Finish();
            Verify(!((bool)KeyboardField(window, "_isDeviceHubPanelVisible")) && ((Border)window.FindName("ControlPanelContent")).IsVisible && !panel.IsVisible,
                "Settings and device management must share exactly one right card.");
            KeyboardCall(window, "SetDeviceHubPanelVisible", true); Finish();
            Console.WriteLine("Right card navigation passed.");
            Verify(!((bool)KeyboardField(window, "_isSettingsPanelVisible")) && panel.IsVisible, "Opening management must replace settings in the right card.");

            var slow = delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldOperation = (Task)KeyboardCall(panel, "RefreshAsync")!;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            vm.SelectedDevice = second;
            var launchCount = calls.Count(c => c.Action == "launch");
            var closeCount = calls.Count(c => c.Action == "close_app");
            staleLaunch.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            staleClose.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            slow.SetResult(HubFixtureApps("stale-device"));
            WaitReviewTask(oldOperation); Finish();
            Console.WriteLine("Stale-response protection passed.");
            Verify(Find<TextBlock>("DeviceNameText").Text == second.DisplayName, "Device name must follow selection.");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100)); WaitReviewTask((Task)KeyboardField(panel, "_iconOperation"));
            Verify(iconCalls > firstIconCalls, "A second device must use its own icon cache namespace.");
            Verify(list.Items.Cast<object>().All(row => ((JsonElement)row.GetType().GetProperty("Data")!.GetValue(row)!).GetProperty("source").GetString() == second.Udid),
                "A stale response must not appear on another device.");
            Verify(calls.Last(c => c.Action == "apps").Device == second.Udid, "The new device must get its own refresh after cancellation.");
            Verify(calls.Count(c => c.Action == "launch") == launchCount, "A menu from a previous device must never execute on the new device.");
            Verify(calls.Count(c => c.Action == "close_app") == closeCount, "A stale menu must never close an app on the newly selected device.");

            var appFilter = Find<ComboBox>("AppFilter");
            appFilter.SelectedIndex = 5; Finish();
            Verify(Find<TextBox>("AppSearch").IsEnabled, "Process search must remain available.");
            Find<TextBox>("AppSearch").Text = "251"; Finish();
            Verify(list.Items.Count == 1, "Process search must match a PID.");
            Find<TextBox>("AppSearch").Text = "no-process"; Finish();
            Verify(list.Items.Count == 0 && Find<StackPanel>("AppsEmpty").IsVisible, "Process searches must show a useful empty result.");
            Find<Button>("AppSearchClear").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Finish();
            list.SelectedIndex = 0;
            var processMenu = Menu(list);
            Verify(list.Items.Count == 1 && !processMenu.Items.OfType<MenuItem>().Any(item => item.Tag?.ToString() is "app-launch" or "app-close") &&
                MenuAction(processMenu, "app-remove").IsEnabled, "Processes must expose terminate, with no application launch action.");
            ClickMenu(processMenu, "copy"); Verify(copied == "251", "Process menus must copy the PID.");
            appFilter.SelectedIndex = 0; Finish();
            Find<TextBox>("AppSearch").Text = "WeChat";
            failProcessRead = true; appFilter.SelectedIndex = 5; Finish();
            Verify(list.Items.Count == 0 && !Menu(list).Items.OfType<MenuItem>().Any(item => item.Tag?.ToString() == "app-remove"),
                "A failed process read must never expose cached applications as terminable processes.");
            appFilter.SelectedIndex = 0; Finish();

            window.Height = 680; Finish();
            list.SelectedIndex = 7; list.ScrollIntoView(list.SelectedItem); Finish();
            var selectedId = list.SelectedItem!.GetType().GetProperty("Id")!.GetValue(list.SelectedItem);
            var listScroll = FindVisualDescendants<ScrollViewer>(list).First();
            var listOffset = listScroll.VerticalOffset;
            var selectedTop = ((ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem)).TranslatePoint(new Point(), list).Y;
            _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            var refreshedTop = ((ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem)).TranslatePoint(new Point(), list).Y;
            Verify(Equals(list.SelectedItem!.GetType().GetProperty("Id")!.GetValue(list.SelectedItem), selectedId) &&
                Math.Abs(refreshedTop - selectedTop) < 1, $"Refreshing must preserve app selection and its visible position (row top {selectedTop} → {refreshedTop}; estimated offset {listOffset} → {listScroll.VerticalOffset}).");
            window.Height = 900; Finish();
            manyApps = true; _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            Verify(list.Items.Count == 624, "The performance fixture must contain 624 applications.");
            list.ScrollIntoView(list.Items[0]); Finish();
            var realized = FindVisualDescendants<ListBoxItem>(list).Count();
            Verify(realized < 60, $"Grouping must retain virtualization; only visible and nearby rows may be realized ({realized}/624).");
            SaveWindowRender(window, Path.Combine(output, "alphabetical-large.png"));
            Console.WriteLine($"PASS grouped virtualization: {realized} realized rows for 624 applications.");
            var appBar = FindVisualDescendants<System.Windows.Controls.Primitives.ScrollBar>(list).Single(bar => bar.IsVisible);
            var appTrack = (System.Windows.Controls.Primitives.Track)appBar.Template.FindName("PART_Track", appBar);
            pointerFindings.Clear(); AuditScrollBarPointerTargets(appBar, "DeviceHub/624-apps", pointerFindings);
            Verify(pointerFindings.Count == 0, string.Join(Environment.NewLine, pointerFindings));
            appTrack.Thumb.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(0, 40)
                { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragDeltaEvent });
            Finish();
            Verify(listScroll.VerticalOffset > 0, "Dragging the grouped app scrollbar must move the list.");
            listScroll.ScrollToHome(); Finish();
            System.Windows.Controls.Primitives.ScrollBar.PageDownCommand.Execute(null, appBar); Finish();
            Verify(listScroll.VerticalOffset > 0, "Clicking the grouped app scrollbar track must page down.");
            Console.WriteLine("PASS grouped app scrollbar: full-width thumb/track hit targets, dragging and page down.");
            var viewport = FindVisualDescendants<ScrollContentPresenter>(listScroll).First();
            var scrolledContainer = FindVisualDescendants<ListBoxItem>(viewport).First(item =>
            {
                var top = item.TranslatePoint(new Point(), viewport).Y;
                return top >= 0 && top + item.ActualHeight <= viewport.ActualHeight;
            });
            var scrolledRow = list.ItemContainerGenerator.ItemFromContainer(scrolledContainer);
            var scrolledMore = FindVisualDescendants<Button>(scrolledContainer).Single(button => button.Name == "RowMore");
            Verify(scrolledMore.Focus(), "A visible three-dot button should accept focus.");
            Finish();
            var menuOffset = listScroll.VerticalOffset;
            scrolledMore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var scrolledMenu = (ContextMenu)KeyboardField(panel, "_rowMenu");
            Finish();
            Verify(scrolledMenu.IsOpen && ReferenceEquals(list.SelectedItem, scrolledRow),
                $"A recycled menu button must target the row now under it (open={scrolledMenu.IsOpen}, selected={ReferenceEquals(list.SelectedItem, scrolledRow)}, same anchor={ReferenceEquals(scrolledMenu.PlacementTarget, scrolledMore)}, offset={menuOffset} -> {listScroll.VerticalOffset}).");
            VerifyHubRowMenuPosition(scrolledMore, scrolledMenu);
            listScroll.ScrollToTop(); Finish();
            Verify(!scrolledMenu.IsOpen, "Scrolling away from a row must dismiss its popup.");
            Console.WriteLine("PASS device app row menu: pixel alignment, recycled row and dismissal on scroll.");
            manyApps = false; _ = KeyboardCall(panel, "RefreshAsync"); Finish();

            Select(2); var profiles = Find<ListBox>("ProfilesList"); profiles.SelectedIndex = 0;
            var profileMenu = Menu(profiles); ClickMenu(profileMenu, "copy");
            Verify(copied == "fixture-profile" && MenuAction(profileMenu, "profile-remove").IsEnabled && MenuAction(profileMenu, "profile-install").IsEnabled,
                "Profile menus must provide copy, remove and install actions.");
            emptyProfiles = true; _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            Verify(Find<StackPanel>("ProfilesEmpty").IsVisible &&
                FindVisualDescendants<Button>(Find<StackPanel>("ProfilesEmpty")).Single().IsEnabled,
                "An empty profile list must explain the state and provide an install entry.");
            SaveWindowRender(window, Path.Combine(output, "profiles-empty.png"));
            profileReadError = true; _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            Verify(Find<TextBlock>("ProfilesEmptyTitle").Text == LocalizationService.Get("DeviceHubPanelProfileReadFailed") && !Find<Button>("ProfileEmptyInstall").IsVisible,
                "An unreadable profile list must be distinguished from a successful, empty list.");
            profileReadError = false;
            emptyProfiles = false; _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            Select(3); var files = Find<ListBox>("FilesList"); files.SelectedIndex = 0;
            var mappingToggle = Find<CheckBox>("ExplorerMappingToggle");
            var mappingOpen = Find<Button>("ExplorerMappingOpen");
            Verify(mappingToggle.IsVisible && mappingToggle.IsChecked == false && mappingToggle.IsEnabled && !mappingOpen.IsVisible,
                "Media Explorer mapping must start off and expose Open only after a drive is mapped.");
            Verify(mappingToggle.ToolTip?.ToString()?.Contains(LocalizationService.Get("DeviceHubExplorerHelp"), StringComparison.Ordinal) == true,
                "The Explorer mapping switch must explain its phone scope and automatic disconnect lifetime.");
            var mappingDriveType = typeof(MainViewModel).Assembly.GetType("IPhoneMirror.App.Services.ExplorerMapping.WindowsExplorerDrive", true)!;
            // This creates only the inert ownership wrapper. No drive mapping,
            // WebClient call or Explorer process is started by this UI fixture.
            var mappingDrive = Activator.CreateInstance(mappingDriveType,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
                ["Z:", @"\\127.0.0.1@1\DavWWWRoot\ui-fixture-" + Guid.NewGuid().ToString("N")], null)!;
            SetKeyboardField(mappingDrive, "_disposeTask", Task.CompletedTask);
            var mappingSessionType = typeof(MainViewModel).GetNestedType("ExplorerMappingSession",
                System.Reflection.BindingFlags.NonPublic)!;
            using var mappingLifetime = new CancellationTokenSource();
            var mappingSession = Activator.CreateInstance(mappingSessionType,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
                null, [second, null, mappingLifetime], null)!;
            SetKeyboardField(mappingSession, "Drive", mappingDrive);
            ((TaskCompletionSource)mappingSessionType.GetProperty("Finished",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(mappingSession)!).TrySetResult();
            try
            {
                SetKeyboardField(vm, "_explorerMappingBusy", true);
                KeyboardCall(vm, "NotifyExplorerMapping");
                Verify(!mappingToggle.IsEnabled && mappingToggle.IsChecked == false,
                    "A busy mapping operation must disable duplicate user requests.");
                SetKeyboardField(vm, "_explorerMappingBusy", false);
                SetKeyboardField(vm, "_explorerMapping", mappingSession);
                SetKeyboardField(vm, "_explorerStatusKey", "DeviceHubExplorerMappedFormat");
                KeyboardCall(vm, "NotifyExplorerMapping");
                Verify(mappingToggle.IsChecked == true && mappingOpen.IsVisible &&
                    Find<TextBlock>("ExplorerMappingFeedback").Text == LocalizationService.Format("DeviceHubExplorerMappedFormat", "Z:"),
                    "The mapping switch and drive feedback must follow the current device's successful mapping.");
                window.UpdateLayout();
                Rect MappingBounds(FrameworkElement element) => element.TransformToAncestor(panel)
                    .TransformBounds(new Rect(element.RenderSize));
                var mappingBounds = MappingBounds(Find<StackPanel>("ExplorerMappingRow"));
                var toolbarBounds = MappingBounds(Find<StackPanel>("FileToolbar"));
                var switchBounds = MappingBounds(mappingToggle);
                var titleBounds = MappingBounds(Find<TextBlock>("ExplorerMappingTitle"));
                var openBounds = MappingBounds(mappingOpen);
                Verify(mappingBounds.Top >= toolbarBounds.Bottom &&
                    mappingBounds.Bottom <= MappingBounds(files).Top &&
                    Math.Abs(mappingBounds.Left - toolbarBounds.Left) < 1 &&
                    Math.Abs(mappingBounds.Right - toolbarBounds.Right) < 1 &&
                    titleBounds.Right <= openBounds.Left && openBounds.Right <= switchBounds.Left &&
                    mappingOpen.ActualWidth <= 32 && mappingToggle.ActualWidth >= 48,
                    "Mapping must form a compact aligned bar between file tools and files, with a right-side switch and icon action.");
                ready = false; panel.SetDevice(second, true); Finish();
                Verify(!Find<Grid>("Pages").IsEnabled && mappingToggle.IsEnabled,
                    "A lost phone page connection must not disable disconnecting an owned Explorer mapping.");
                ready = true; panel.SetDevice(second, true); Finish();
                panel.SetDevice(first, true); Finish();
                Verify(mappingToggle.IsChecked == false && !mappingOpen.IsVisible,
                    "A mapping owned by another phone must never appear checked or openable on this phone.");
                panel.SetDevice(second, true); Finish();
                Find<ComboBox>("FileRoot").SelectedIndex = 1; Finish();
                Verify(Find<StackPanel>("ExplorerMappingRow").IsVisible && mappingToggle.IsChecked == true &&
                    ReferenceEquals(KeyboardField(vm, "_explorerMapping"), mappingSession),
                    "Selecting crash logs must retain the device's unified mapped drive.");
                Find<ComboBox>("FileRoot").SelectedIndex = 0; Finish();
                SaveWindowRender(window, Path.Combine(output, "files-explorer-mapped.png"));
            }
            finally
            {
                // Clear the inert wrapper before normal VM shutdown, so the
                // fixture never invokes Windows disconnection for any drive.
                SetKeyboardField(vm, "_explorerMapping", null);
                SetKeyboardField(mappingSession, "Drive", null);
                SetKeyboardField(vm, "_explorerMappingBusy", false);
                ready = true; panel.SetDevice(second, true);
                KeyboardCall(vm, "NotifyExplorerMapping");
            }
            SetKeyboardField(vm, "_explorerMappingError", true);
            SetKeyboardField(vm, "_explorerStatusKey", "DeviceHubExplorerFailedFormat");
            SetKeyboardField(vm, "_explorerFailure", "53");
            KeyboardCall(vm, "NotifyExplorerMapping");
            Verify(Find<TextBlock>("ExplorerMappingFeedback").IsVisible && mappingToggle.IsChecked == false && !mappingOpen.IsVisible,
                "An Explorer mapping failure must be visible without pretending a drive exists.");
            SetKeyboardField(vm, "_explorerMappingError", false);
            SetKeyboardField(vm, "_explorerStatusKey", null);
            SetKeyboardField(vm, "_explorerFailure", null);
            KeyboardCall(vm, "NotifyExplorerMapping");
            Console.WriteLine("PASS Explorer mapping UI: default off, owned drive, busy/error feedback, other-device isolation and disconnect availability with disabled phone pages.");
            var documentRoot = Find<ComboBox>("FileRoot");
            var documentChoice = documentRoot.Items.OfType<ComboBoxItem>().Single(item => item.Tag?.ToString() == "documents:com.test.documents");
            documentRoot.SelectedItem = documentChoice; Finish();
            Verify(lastFileArguments.GetProperty("root").GetString() == "documents" &&
                lastFileArguments.GetProperty("bundleId").GetString() == "com.test.documents" &&
                lastFileArguments.GetProperty("path").GetString() == "" && mappingToggle.IsVisible &&
                mappingToggle.IsChecked == false && Find<Button>("FileImport").IsVisible,
                "Selecting shared app documents must reset the path and scope browsing/import/mapping to that app.");
            foreach (var action in new[] { "read_file", "upload_file", "delete_file" })
            {
                var scoped = JsonSerializer.SerializeToElement(KeyboardCall(panel, "DocumentArguments", action, new { root = "media", path = "中文.txt" }));
                Verify(scoped.GetProperty("root").GetString() == "documents" &&
                    scoped.GetProperty("bundleId").GetString() == "com.test.documents" &&
                    scoped.GetProperty("path").GetString() == "中文.txt", "Every file operation must preserve the selected app scope.");
            }
            try
            {
                SetKeyboardField(mappingSession, "Drive", mappingDrive);
                SetKeyboardField(vm, "_explorerMapping", mappingSession);
                KeyboardCall(vm, "NotifyExplorerMapping");
                Verify(mappingToggle.IsChecked == true && mappingOpen.IsVisible, "Shared app documents must retain access to the unified drive.");
                documentRoot.SelectedIndex = 0; Finish();
                Verify(mappingToggle.IsChecked == true && mappingOpen.IsVisible &&
                    ReferenceEquals(KeyboardField(vm, "_explorerMapping"), mappingSession), "Switching to media disconnected the unified mapping.");
                documentRoot.SelectedIndex = 2; Finish();
                SetKeyboardField(mappingSession, "Drive", null);
                SetKeyboardField(vm, "_explorerMappingBusy", true);
                KeyboardCall(vm, "NotifyExplorerMapping");
                Verify(mappingToggle.IsChecked == true && mappingToggle.IsEnabled && !mappingOpen.IsVisible,
                    "An owned folder scan must be cancellable without showing an unopened drive.");
                SetKeyboardField(vm, "_explorerMappingBusy", false);
                SetKeyboardField(mappingSession, "Drive", mappingDrive);
                KeyboardCall(vm, "NotifyExplorerMapping");
                SaveWindowRender(window, Path.Combine(output, "files-app-documents.png"));
            }
            finally
            {
                SetKeyboardField(vm, "_explorerMapping", null);
                SetKeyboardField(mappingSession, "Drive", null);
                KeyboardCall(vm, "NotifyExplorerMapping");
            }
            documentRoot.SelectedIndex = 0; Finish();
            Verify(lastFileArguments.GetProperty("root").GetString() == "media" && !lastFileArguments.TryGetProperty("bundleId", out _),
                "Switching back to media must remove the app bundle scope.");
            Console.WriteLine("PASS app document scopes: app picker, root reset, scoped file arguments, unified mapping across folders and cancellable discovery.");
            files.SelectedIndex = 0;
            var fileMenu = Menu(files); ClickMenu(fileMenu, "copy");
            Verify(copied == "DCIM" && MenuAction(fileMenu, "file-download").IsEnabled, "File menus must copy the selected path and offer open/save.");
            ClickMenu(fileMenu, "file-download");
            Verify(Find<TextBox>("FilePath").Text == "/DCIM", "Opening a folder from the context menu must browse the selected directory.");
            Verify(Find<StackPanel>("FilesEmpty").IsVisible && Find<Button>("FileParent").IsEnabled,
                "An empty subfolder must show guidance and allow returning to its parent.");
            SaveWindowRender(window, Path.Combine(output, "files-empty.png"));
            Find<TextBox>("FilePath").Text = "/unfinished-address"; ClickAction("file-parent");
            Verify(Find<TextBox>("FilePath").Text == "/" && files.SelectedItem?.GetType().GetProperty("Id")!.GetValue(files.SelectedItem)?.ToString() == "DCIM" &&
                !Find<Button>("FileParent").IsEnabled, "Parent navigation must use the open folder and reselect the child, regardless of unfinished address edits.");
            failFileRead = true; Find<TextBox>("FilePath").Text = "/unreadable"; ClickAction("file-browse");
            Verify(Find<TextBox>("FilePath").Text == "/" && files.Items.Count == 3,
                "An unsuccessful folder navigation must preserve the last open address and files.");
            pagedFiles = true; Find<ComboBox>("FileRoot").SelectedIndex = 1; Finish(); files.SelectedIndex = 0;
            Verify(files.Items.Count == 2 && Find<Button>("FileNext").IsVisible, "Paged folders must offer load more.");
            ClickAction("file-next");
            Verify(files.Items.Count == 3 && files.SelectedItem?.GetType().GetProperty("Id")!.GetValue(files.SelectedItem)?.ToString() == "first.jpg" &&
                !Find<Button>("FileNext").IsVisible, "Load more must append files while retaining the first page and selection.");
            files.SelectedIndex = 2; Find<TextBox>("FilePath").Text = "/unfinished-address";
            _ = KeyboardCall(panel, "RefreshAsync"); Finish();
            Verify(files.Items.Count == 3 && Find<TextBox>("FilePath").Text == "/" &&
                files.SelectedItem?.GetType().GetProperty("Id")!.GetValue(files.SelectedItem)?.ToString() == "third.jpg",
                "Refresh must retain loaded pages and the selected file, without submitting an unfinished address.");
            pagedFiles = false; Find<ComboBox>("FileRoot").SelectedIndex = 0; Finish();

            Select(5); ClickAction("settings-read");
            Verify(!Find<Button>("HeaderMore").IsVisible, "Pages without additional actions must hide the empty header menu after replay removal.");
            var settings = (System.Collections.IDictionary)KeyboardField(panel, "_settings");
            var borderEditor = settings["showBorders"]!;
            var borderCheck = (CheckBox)borderEditor.GetType().GetProperty("Input")!.GetValue(borderEditor)!;
            Verify(borderCheck.IsChecked == true, "Phone settings must display the actual nested CoreDevice value.");
            var unavailableEditor = settings["liquidGlass"]!;
            Verify(((Grid)unavailableEditor.GetType().GetProperty("Row")!.GetValue(unavailableEditor)!).Visibility == Visibility.Collapsed,
                "Unsupported settings must be removed from the page instead of leaving unusable switches.");
            Verify(!FindVisualDescendants<Button>(panel).Any(button => button.Tag?.ToString() is "media-start" or "media-stop" or "media-status" or "record:h265" or "record:imrtp"),
                "The unusable native-media and encoded-recording buttons must be removed.");

            borderCheck.IsChecked = false; ClickAction("setting:showBorders");
            Verify(settingValues["showBorders"].GetProperty("enabled").GetBoolean() == false && borderCheck.IsChecked == false,
                "A setting change must be applied and re-read on the same target.");
            ((TextBox)KeyboardField(panel, "_latitude")).Text = "91";
            var locationCalls = calls.Count(c => c.Action == "set_location"); ClickAction("location-set");
            Verify(calls.Count(c => c.Action == "set_location") == locationCalls, "Invalid coordinates must not reach the device.");
            var previousCulture = CultureInfo.CurrentCulture;
            try
            {
                foreach (var name in new[] { "en-US", "es-ES" })
                {
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
                    ((TextBox)KeyboardField(panel, "_latitude")).Text = "4.65";
                    ((TextBox)KeyboardField(panel, "_longitude")).Text = "-74,08";
                    locationCalls = calls.Count(c => c.Action == "set_location"); ClickAction("location-set");
                    Verify(calls.Count(c => c.Action == "set_location") == locationCalls + 1 &&
                        lastLocation.GetProperty("latitude").GetDouble() == 4.65 && lastLocation.GetProperty("longitude").GetDouble() == -74.08,
                        $"Coordinates must accept a decimal point or comma in {name}.");
                }
            }
            finally { CultureInfo.CurrentCulture = previousCulture; }

            Select(4);
            Verify(Find<StackPanel>("LogsEmpty").IsVisible && Find<Button>("LogStart").IsVisible && !Find<Button>("LogStop").IsVisible,
                "An idle console must show a start hint and only the available toggle action.");
            SaveWindowRender(window, Path.Combine(output, "logs-idle.png"));
            Find<Button>("LogStart").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Finish();
            Verify(!Find<Button>("LogStart").IsVisible && Find<Button>("LogStop").IsVisible,
                "Starting logs must replace start with stop.");
            KeyboardCall(panel, "OnLogTick", null, EventArgs.Empty); Finish();
            Verify(Find<TextBox>("LogText").Text.Contains("SpringBoard"), "Console must render real log messages.");
            Find<TextBox>("LogSearch").Text = "runningboardd";
            Verify(!Find<TextBox>("LogText").Text.Contains("SpringBoard"), "Console filter must filter messages.");
            Find<TextBox>("LogSearch").Text = "no-log-match"; Finish();
            Verify(Find<StackPanel>("LogsEmpty").IsVisible && !Find<Button>("LogSave").IsEnabled,
                "A log filter without results must show a clear-search hint and prevent saving an empty result.");
            Find<Button>("LogSearchClear").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Finish();
            ClickAction("log-stop");
            Verify(Find<TextBox>("LogText").Text.Contains("SpringBoard") && Find<Button>("LogStart").IsVisible && Find<Button>("LogSave").IsEnabled,
                "Stopping the console must retain captured logs for searching and saving.");
            var logFile = Path.Combine(output, "console.txt");
            File.WriteAllText(logFile, "previous export");
            var logSnapshot = Find<TextBox>("LogText").Text;
            try
            {
                WaitReviewTask(DeviceHubPanel.SaveLogSnapshotAsync(logFile, logSnapshot,
                    () => throw new OperationCanceledException(), CancellationToken.None));
                throw new InvalidOperationException("An export from an obsolete device completed.");
            }
            catch (OperationCanceledException) { }
            Verify(File.ReadAllText(logFile) == "previous export" &&
                !Directory.EnumerateFiles(output, ".syslog-*.tmp").Any(),
                "Cancelled export must preserve the old file and clean up the temporary snapshot.");
            WaitReviewTask(DeviceHubPanel.SaveLogSnapshotAsync(logFile, logSnapshot,
                () => { }, CancellationToken.None));
            Verify(File.ReadAllText(logFile) == logSnapshot, "Log export lost visible text.");
            ClickAction("log-start");
            Select(1); AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            Console.WriteLine("Console passed.");
            Verify(calls.Any(c => c.Action == "syslog_stop" && c.Device == second.Udid), "Leaving the console must stop the original device's log stream.");

            slow = delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            oldOperation = (Task)KeyboardCall(panel, "RefreshAsync")!;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            KeyboardCall(window, "SetDeviceHubPanelVisible", false);
            slow.SetResult(HubFixtureApps("hidden-stale-device")); WaitReviewTask(oldOperation);
            Verify(!((bool)KeyboardField(panel, "_busy")), "Closing the panel must release the busy state.");
            KeyboardCall(window, "SetDeviceHubPanelVisible", true); Finish();

            ready = false; panel.SetDevice(second, true); Finish();
            Verify(Find<TextBlock>("RecoveryHint").IsVisible && Find<Grid>("Pages").IsVisible && !Find<Grid>("Pages").IsEnabled,
                "An established connection must preserve content while it recovers.");
            SaveWindowRender(window, Path.Combine(output, "connection-guidance.png"));
            ready = true; panel.SetDevice(second, true); Finish();
            foreach (var culture in IPhoneMirror.UI.Services.SupportedUiCultures.All)
            foreach (var dark in new[] { false, true })
            {
                LocalizationService.SetLanguage(culture); ThemeService.Apply(dark ? AppTheme.Dark : AppTheme.Light);
                Console.WriteLine($"Rendering {culture}, dark={dark}.");
                window.Width = 1440; window.Height = 900; Finish();
                for (var page = 0; page < 6; page++)
                {
                    Select(page);
                    pointerFindings.Clear();
                    foreach (var bar in FindVisualDescendants<System.Windows.Controls.Primitives.ScrollBar>(panel).Where(bar => bar.IsVisible))
                        AuditScrollBarPointerTargets(bar, $"DeviceHub/{culture}/{dark}/{page}", pointerFindings);
                    Verify(pointerFindings.Count == 0, string.Join(Environment.NewLine, pointerFindings));
                    if (culture == "zh-CN")
                    {
                        var brightBefore = HubBrightPixelFraction(Find<Grid>("Pages"));
                        var gate = pauseNext = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        pauseAction = page switch { 0 => "device_info", 1 => "apps", 2 => "list_profiles", 3 => "list_dir", 4 => "syslog_start", _ => "get_settings" };
                        if (page < 4) _ = KeyboardCall(panel, "RefreshAsync");
                        else
                        {
                            var action = page == 4 ? "log-start" : "settings-read";
                            FindVisualDescendants<Button>(panel).Single(button => button.Tag?.ToString() == action)
                                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        }
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(50)); window.UpdateLayout();
                        Verify((bool)KeyboardField(panel, "_busy") && !Find<Grid>("Pages").IsEnabled && !FindVisualDescendants<ProgressBar>(panel).Any(),
                            "Every page must block duplicate device actions and show progress during a pending request.");
                        if (dark) Verify(HubBrightPixelFraction(Find<Grid>("Pages")) <= brightBefore + .03,
                            $"Refreshing page {page} must retain its dark background, without a white disabled-control flash.");
                        SaveWindowRender(window, Path.Combine(output, $"busy-{(dark ? "dark" : "light")}-{page}.png"));
                        gate.SetResult(true); Finish(); pauseAction = null;
                        Verify(Find<Grid>("Pages").IsEnabled && !((bool)KeyboardField(panel, "_busy")),
                            "A finished request must restore page interaction and remove the progress indicator.");
                        if (page == 1)
                        {
                            list.SelectedIndex = 0;
                            var popup = Menu(list); popup.PlacementTarget = list; popup.IsOpen = true;
                            AdvanceDispatcher(TimeSpan.FromMilliseconds(60)); popup.ApplyTemplate(); popup.UpdateLayout();
                            Verify(popup.IsVisible && MenuAction(popup, "app-launch").IsVisible &&
                                !string.IsNullOrWhiteSpace(MenuAction(popup, "copy").Header?.ToString()),
                                "The first opened app context menu must render localized, actionable items.");
                            if (dark) Verify(HubBrightPixelFraction(popup) < .1, "Dark context menus must use the app theme without a white system background.");
                            _ = KeyboardCall(panel, "RefreshAsync"); Finish();
                            Verify(!popup.IsOpen, "Refreshing must close the previously opened menu.");
                        }
                    }
                    Verify(panel.ActualWidth >= 350, "The inspector must retain a usable width.");
                    var connection = Find<TextBlock>("ConnectionText");
                    var connectionWidth = new FormattedText(connection.Text, System.Globalization.CultureInfo.CurrentUICulture, connection.FlowDirection,
                        new Typeface(connection.FontFamily, connection.FontStyle, connection.FontWeight, connection.FontStretch), connection.FontSize,
                        connection.Foreground, VisualTreeHelper.GetDpi(connection).PixelsPerDip).WidthIncludingTrailingWhitespace;
                    var connectionEnd = connection.TranslatePoint(new Point(connection.ActualWidth, 0), panel).X;
                    var connectionParent = (FrameworkElement)connection.Parent;
                    Verify(connection.ActualWidth + 1 >= connectionWidth && connectionEnd <= panel.ActualWidth - 15,
                        $"The connection status must remain fully readable in {culture}: text={connectionWidth:0.0}, actual={connection.ActualWidth:0.0}, desired={connection.DesiredSize}, offset={VisualTreeHelper.GetOffset(connection)}, end={connectionEnd:0.0}, panel={panel.ActualWidth:0.0}, parent={connectionParent.GetType().Name}/{connectionParent.ActualWidth:0.0}/{connectionParent.DesiredSize}/{connectionParent.TranslatePoint(new Point(), panel)}.");
                    var preview = (Border)window.FindName("PreviewPanel");
                    var origin = panel.TranslatePoint(new Point(), window); var end = preview.TranslatePoint(new Point(preview.ActualWidth, 0), window);
                    Verify(origin.X >= end.X - 1, "Inspector must not overlap the projection.");
                    foreach (RadioButton tab in ((System.Windows.Controls.Primitives.UniformGrid)panel.FindName("PageTabs")).Children)
                        Verify(tab.IsVisible && tab.ActualWidth > 40, "All six management tabs must remain visible.");
                    if (culture is "zh-CN" or "en-US" || page == 1)
                        SaveWindowRender(window, Path.Combine(output, $"{culture}-{(dark ? "dark" : "light")}-{page}.png"));
                }
                window.Width = 880; window.Height = 680; Finish(); Select(1);
                var tabs = Find<System.Windows.Controls.Primitives.UniformGrid>("PageTabs");
                void CheckLabels()
                {
                    foreach (var tab in tabs.Children.OfType<RadioButton>())
                    {
                        var label = FindVisualDescendants<TextBlock>(tab).Single();
                        var measured = new FormattedText(label.Text, LocalizationService.EffectiveCulture,
                            label.FlowDirection, new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
                            label.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(label).PixelsPerDip);
                        Verify(label.ActualHeight <= measured.Height + 2 && label.ActualWidth + 1 >= measured.Width,
                            $"Device manager tab wraps or clips in {culture} at {label.FontSize}: {label.Text} ({tabs.Columns} columns).");
                    }
                }
                CheckLabels();
                SaveWindowRender(window, Path.Combine(output, $"{culture}-{(dark ? "dark" : "light")}-compact.png"));
                if (!dark)
                {
                    // Exercise a live text-size change without a resize or a language switch.
                    var initialColumns = tabs.Columns;
                    foreach (var tab in tabs.Children.OfType<RadioButton>()) tab.FontSize = 22;
                    Finish();
                    CheckLabels();
                    foreach (var tab in tabs.Children.OfType<RadioButton>()) tab.ClearValue(Control.FontSizeProperty);
                    Finish();
                    Verify(tabs.Columns == initialColumns, $"Tab layout did not recover in {culture}.");
                }
            }
            SetApplicationDisplayMode(app, ApplicationDisplayMode.Lightweight);
            KeyboardCall(window, "ApplyApplicationDisplayMode"); Finish();
            SaveWindowRender(window, Path.Combine(output, "lightweight.png"));
            Verify(panel.IsVisible && panel.ActualWidth >= 350,
                $"Management must also work in lightweight mode: visible={panel.IsVisible}, panel={panel.ActualWidth:0.0}, window={window.ActualWidth:0.0}, host={((FrameworkElement)window.FindName("DeviceHubPanelHost")).ActualWidth:0.0}, control={((FrameworkElement)window.FindName("ControlPanel")).ActualWidth:0.0}.");
            vm.Devices.Clear(); vm.SelectedDevice = null; Finish();
            Verify(Find<ListBox>("AppsList").Items.Count == 0, "Deselecting the phone must clear its private data from the inspector.");
        }
        catch (Exception error) { Console.Error.WriteLine("Device manager test failed: " + error); throw; }
        finally
        {
            panel.Dispose(); LocalizationService.SetLanguage(language); ThemeService.Apply(theme);
            CloseWorkspaceTestWindow(window); app.Shutdown();
        }
        Console.WriteLine("Integrated device manager passed: alphabetical/pinyin groups, 624-app virtualization, persistent icon cache/restart/version/corruption/isolation, replay removal, row menus, search/reset, retained list position, file navigation/pagination, log controls, projection recovery, stale-response protection, six pages, all supported languages, two themes and compact/lightweight layout.");
        return 0;
    }

    private static double HubBrightPixelFraction(FrameworkElement element)
    {
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
        var bright = 0;
        for (var i = 0; i < pixels.Length; i += 4)
            if (pixels[i] > 232 && pixels[i + 1] > 232 && pixels[i + 2] > 232 && pixels[i + 3] > 240) bright++;
        return (double)bright / (width * height);
    }

    private static void VerifyHubRowMenuPosition(Button trigger, ContextMenu menu)
    {
        var buttonTop = trigger.PointToScreen(new Point(trigger.ActualWidth, 0));
        var buttonBottom = trigger.PointToScreen(new Point(trigger.ActualWidth, trigger.ActualHeight));
        var menuTop = menu.PointToScreen(new Point(menu.ActualWidth, 0));
        var menuBottom = menu.PointToScreen(new Point(menu.ActualWidth, menu.ActualHeight));
        var tolerance = System.Windows.Media.VisualTreeHelper.GetDpi(trigger).DpiScaleX * 8;
        Verify(Math.Abs(menuTop.X - buttonTop.X) <= tolerance &&
            (Math.Abs(menuTop.Y - buttonBottom.Y) <= tolerance || Math.Abs(menuBottom.Y - buttonTop.Y) <= tolerance),
            $"Row menu must align with its button (button {buttonTop} to {buttonBottom}, menu {menuTop} to {menuBottom}).");
    }

    private static void OpenHubContextMenu(IInputElement source, double x, double y)
    {
        const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var service = typeof(FrameworkElement).GetProperty("PopupControlService", Static)!.GetValue(null)!;
        var open = service.GetType().GetMethod("RaiseContextMenuOpeningEvent", Instance,
            [typeof(IInputElement), typeof(double), typeof(double), typeof(bool)])!;
        Verify((bool)open.Invoke(service, [source, x, y, false])!, "WPF did not open the context menu.");
    }

    private static JsonElement HubFixtureApps(string source, string version = "1.0") => JsonSerializer.SerializeToElement(new
    {
        apps = new[] { ("WeChat", "com.tencent.xin"), ("Safari", "com.apple.mobilesafari"), ("YouTube", "com.google.ios.youtube"), ("App Store", "com.apple.AppStore"),
            ("Music", "com.apple.Music"), ("Booking.com", "com.booking.BookingApp"), ("Skype", "com.skype.skype"), ("Calculator", "com.apple.calculator"),
            ("NewsBreak", "com.particlenews.newsbreak"), ("Files", "com.apple.DocumentsApp"), ("Maps", "com.apple.Maps"), ("Camera", "com.apple.camera"),
            ("阿福", "com.fixture.afu"), ("哔哩哔哩", "com.fixture.bili"), ("菜鸟", "com.fixture.cainiao"), ("抖音", "com.fixture.douyin"),
            ("番茄小说", "com.fixture.fanqie"), ("个人所得税", "com.fixture.tax"), ("国家反诈中心", "com.fixture.antifraud"), ("海马云电脑", "com.fixture.haima"),
            ("微信", "com.fixture.weixin"), ("12306", "com.fixture.train"), ("éReader", "com.fixture.ereader") }
            .Select(a => new { bundleId = a.Item2, name = a.Item1, version, isFirstParty = a.Item2.StartsWith("com.apple"), isDeveloper = false, isAppClip = false, source })
    });

    private static JsonElement HubFixtureLargeApps(string source) => JsonSerializer.SerializeToElement(new
    {
        apps = Enumerable.Range(0, 624).Select(index => new { bundleId = "com.fixture.large" + index,
            name = ((char)('A' + index / 24)) + " App " + (index % 24).ToString("00"), version = "1.0", isFirstParty = false,
            isDeveloper = false, isAppClip = false, source })
    });

    private static string HubFixtureIcon(string id)
    {
        var palette = new[] { Color.FromRgb(38, 165, 83), Color.FromRgb(35, 132, 234), Color.FromRgb(235, 69, 69), Color.FromRgb(135, 88, 212) };
        var color = palette[Math.Abs(id.GetHashCode()) % palette.Length];
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(color), null, new Rect(0, 0, 64, 64), 14, 14);
            var label = new FormattedText(id.Split('.').Last()[..1].ToUpperInvariant(), System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 32, Brushes.White, 1);
            dc.DrawText(label, new Point((64 - label.Width) / 2, (64 - label.Height) / 2));
        }
        var image = new System.Windows.Media.Imaging.RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32); image.Render(drawing);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
        using var stream = new MemoryStream(); encoder.Save(stream); return Convert.ToBase64String(stream.ToArray());
    }
}
