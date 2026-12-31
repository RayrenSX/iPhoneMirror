using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void ReviewWorkflowAppPicker(string output)
    {
        const string files = "com.apple.DocumentsApp";
        WorkflowInstalledApp[] apps = [new("org.example.files", "我的文件"), new(files, "Files"),
            new(files, "Local Drive"), new("org.example.other", "Files")];
        var pending = new TaskCompletionSource<WorkflowInstalledApp[]>();
        var window = new OcrWorkflowWindow(() => null,
            new WorkflowDraft([new(WorkflowAction.Home), new(WorkflowAction.Launch), new(WorkflowAction.CloseApp)], "15", new Rect(0, 0, 1, 1)),
            listApps: (_, token) => pending.Task.WaitAsync(token));
        void Open(int index = 1)
        {
            window.UpdateLayout();
            var row = (ContentPresenter)window.Steps.ItemContainerGenerator.ContainerFromIndex(index);
            var button = (Button)((FrameworkElement)VisualTreeHelper.GetChild(row, 0)).FindName("PickAppButton");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            DrainDispatcher();
            InteractionAssert(window.AppPicker.IsOpen && window.AppSearch.IsVisible, "App search did not open");
        }
        string FirstName()
        {
            window.AppResults.UpdateLayout();
            var item = (ListBoxItem)window.AppResults.ItemContainerGenerator.ContainerFromIndex(0);
            return System.Windows.Automation.AutomationProperties.GetName(item);
        }
        void Press(Key key)
        {
            window.AppSearch.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window.AppSearch)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            DrainDispatcher();
        }
        try
        {
            window.Show();
            Open();
            window.AppSearch.Text = " 文件 ";
            pending.SetResult(apps);
            DrainDispatcher();
            InteractionAssert(window.AppResults.Items.Count == 2 && Equals(window.AppResults.SelectedValue, files),
                "An exact Files alias should outrank partial matches, even when typed during loading");
            SavePreviewVisual((FrameworkElement)window.AppPicker.Child, Path.Combine(output, "workflow-app-search.png"));
            foreach (var query in new[] { "檔案", "fIlEs", "APPLE.Documents", "Documents", "ファイル", "Archivos", "Local Drive", "文件" })
            {
                window.AppSearch.Text = query;
                InteractionAssert(Equals(window.AppResults.SelectedValue, files), $"Files lookup failed for {query}");
            }
            window.AppSearch.Clear();
            DrainDispatcher();
            var title = LocalizationService.Get("DeviceHubPanelFilesTab") + " · Apple";
            InteractionAssert(window.AppResults.Items.Count == 3 && FirstName() == title &&
                Equals(window.AppResults.SelectedValue, files), "Files must be pinned exactly once");
            Press(Key.Down);
            InteractionAssert(Equals(window.AppResults.SelectedValue, apps[0].Id), "First unrelated app moved");
            Press(Key.Down);
            InteractionAssert(Equals(window.AppResults.SelectedValue, apps[3].Id), "Third-party Files was removed");
            Press(Key.Up);
            Press(Key.Up);
            Press(Key.Enter);
            InteractionAssert(!window.AppPicker.IsOpen && window.Draft.Steps.SequenceEqual(
                [new WorkflowStep(WorkflowAction.Home), new WorkflowStep(WorkflowAction.Launch, files), new WorkflowStep(WorkflowAction.CloseApp)]),
                "Picking Files did not store its original bundle ID on the chosen step");
            pending = new();
            Open();
            pending.SetResult([apps[0]]);
            DrainDispatcher();
            var manual = LocalizationService.Format("FlowUnlistedAppFormat", title);
            InteractionAssert(window.AppResults.Items.Count == 2 && FirstName() == manual,
                "Unlisted Files must be visible before searching");
            foreach (var query in new[] { "檔", "Fil", "APPLE.Doc", "ファイ", "Archi" })
            {
                window.AppSearch.Text = query;
                InteractionAssert(Equals(window.AppResults.SelectedValue, files), $"Missing Files suggestion for {query}");
            }
            window.AppSearch.Text = "missing";
            InteractionAssert(window.AppResults.Items.Count == 0 && window.AppSearchStatus.IsVisible, "Missing no-results state");
            window.AppSearch.Text = "Files";
            DrainDispatcher();
            InteractionAssert(Equals(window.AppResults.SelectedValue, files) && FirstName() == manual,
                "A missing Files app must be marked as a manual ID suggestion");
            Press(Key.Escape);
            InteractionAssert(!window.AppPicker.IsOpen, "Escape did not dismiss app search");
            pending = new();
            Open(2);
            pending.SetResult([apps[3]]);
            DrainDispatcher();
            window.AppSearch.Text = "Files";
            InteractionAssert(window.AppResults.Items.Count == 1 && Equals(window.AppResults.SelectedValue, apps[3].Id),
                "Close App must not suggest uninstalled Files");
            Press(Key.Escape);
            pending = new();
            Open();
            Press(Key.Escape);
            pending.TrySetResult(apps);
            DrainDispatcher();
            InteractionAssert(window.AppResults.Items.Count == 0, "Cancelled load repopulated a closed picker");
            pending = new();
            Open();
            pending.SetResult([]);
            DrainDispatcher();
            InteractionAssert(window.AppResults.Items.Count == 1 && FirstName() == manual,
                "Empty inventory must offer the unconfirmed Files ID");
            Press(Key.Escape);
        }
        finally { window.Close(); }
    }

    private static int ReviewWorkflows(string output)
    {
        Directory.CreateDirectory(output);
        var old = UpdateSettingsStore.DeserializeSettings("""
            {"GameControl":true,"StickX":31,"GameInvertY":true,"VisualPointer":true,"UseNekoDropForFileDrops":true}
            """);
        InteractionAssert(old.PointerMode == BluetoothPointerMode.Visual && old.FileTransfer == FileTransferMethod.NekoDrop &&
            old.KeyboardMapping.HasActiveMappings && old.KeyboardMapping.Game is { StickX: 31, InvertY: true }, "Migration failed");
        var restored = UpdateSettingsStore.DeserializeSettings(JsonSerializer.Serialize(old));
        InteractionAssert(restored.KeyboardMapping.Game == old.KeyboardMapping.Game &&
            restored.PointerMode == old.PointerMode && restored.FileTransfer == old.FileTransfer, "Round trip failed");
        var bad = UpdateSettingsStore.DeserializeSettings("""
            {"KeyboardMapping":{"Enabled":true,"Game":{"Enabled":true,"LookSpeed":-1}}}
            """);
        InteractionAssert(!bad.KeyboardMapping.HasActiveMappings, "Invalid configuration was accepted");
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        typeof(LocalizationService).GetMethod("ApplyLanguage", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, ["zh-CN", false, true]);
        void Wait(Func<bool> done)
        {
            var end = Environment.TickCount64 + 15000;
            do { AdvanceDispatcher(TimeSpan.FromMilliseconds(45)); } while (!done() && Environment.TickCount64 < end);
            InteractionAssert(done(), "Timed out waiting for workflow");
        }
        void Render(Window window, string name)
        {
            AdvanceDispatcher(TimeSpan.FromMilliseconds(420));
            window.UpdateLayout();
            SaveWindowRender(window, Path.Combine(output, name + ".png"));
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static Button LibraryAction(OcrWorkflowWindow window, string name)
        {
            window.UpdateLayout();
            var item = (ContentPresenter)window.LibraryItems.ItemContainerGenerator.ContainerFromIndex(0);
            return (Button)((FrameworkElement)VisualTreeHelper.GetChild(item, 0)).FindName(name);
        }
        try
        {
            ApplyTheme(typeof(App).Assembly, AppTheme.Light);
            ReviewWorkflowAppPicker(output);
            var owner = new Window { Style = new Style(typeof(Window)), ShowInTaskbar = false, ShowActivated = false, Width = 600, Height = 600 };
            owner.Show();
            var status = new ControlStatusService();
            status.Begin(ControlStatusMode.Bluetooth, "iPhone");
            var tablet = new ControlPromptOption("tablet", "iPad", LocalizationService.Format("BluetoothClientBoundToFormat", "iPad"), false);
            var phone = new ControlPromptOption("phone", "iPhone", "12:35 · 12…34");
            var choice = status.RequestPromptAsync(new ControlPrompt(ControlPromptType.Selection,
                LocalizationService.Get("BluetoothClientBindingTitle"),
                LocalizationService.Format("BluetoothClientBindingTargetFormat", "iPhone") + "\n" +
                    LocalizationService.Get("BluetoothClientBindingHint"),
                LocalizationService.Get("BluetoothClientBindingConfirm"), LocalizationService.Get("Cancel"),
                Options: [tablet])
            {
                RefreshOptions = _ => Task.FromResult<IReadOnlyList<ControlPromptOption>>([tablet, phone])
            });
            ReverseControlStatusWindow.Show(owner, status);
            var dialog = app.Windows.OfType<ReverseControlStatusWindow>().Single();
            var selection = (ReverseControlStatusViewModel)dialog.DataContext;
            Wait(() => dialog.BindingCandidates.IsVisible);
            InteractionAssert(!selection.IsPromptPrimaryEnabled, "An unrelated client was preselected");
            selection.RefreshPromptOptionsAsync().GetAwaiter().GetResult();
            dialog.BindingCandidates.SelectedItem = phone;
            Render(dialog, "bluetooth-selection");
            InteractionAssert(dialog.ControlContentScrollViewer.ScrollableHeight < 2 && dialog.BindingCandidates.SelectedIndex == 1,
                "Binding prompt is clipped or selection is lost");
            selection.ResolvePrompt(ControlPromptAction.Primary);
            InteractionAssert(choice.IsCompletedSuccessfully && choice.Result.Value == "phone", "Bluetooth dialog selection");
            dialog.Close();
            owner.Close();
            var profile = new KeyboardMappingSettings();
            var surface = new MappingPreviewSurface(1, 1, "fixture", 1, 1120, 800, 0, 0, 0, true, false);
            var mapping = new KeyboardMappingWindow(profile, s => { profile = s.Clone(); return null; },
                _ => null, _ => null, () => { }, () => profile.HasActiveMappings ? "MappingReady" : "MappingOff", () => "iPad",
                (entry, complete) =>
                {
                    var (x, y) = surface.ToDevice(.21, .72);
                    complete(entry with { X = x, Y = y, DeviceCoordinates = true });
                    return null;
                }, null, () => surface);
            mapping.Show();
            mapping.OptionsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            mapping.GameBox.IsChecked = true;
            mapping.GameBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            mapping.PickStick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            InteractionAssert(profile.HasActiveMappings && profile.Game is { Enabled: true, StickX: 21, StickY: 72 },
                "Picking or enabling failed");
            Render(mapping, "mapping");
            mapping.EnabledBox.IsChecked = false;
            mapping.EnabledBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            InteractionAssert(!profile.HasActiveMappings && profile.Game.Enabled && mapping.GameBox.IsChecked == false &&
                mapping.PausedBindings.Text.Contains("WASD"), "Paused controls appear active or lost their settings");
            Render(mapping, "mapping-paused");
            InteractionAssert(mapping.RemovePausedGame.IsVisible, "No way to opt out of WASD when resuming");
            mapping.RemovePausedGame.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            mapping.EnabledBox.IsChecked = true;
            mapping.EnabledBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            InteractionAssert(profile.Enabled && !profile.Game.Enabled && profile.Game.StickX == 21 &&
                !mapping.RemovePausedGame.IsVisible, "Excluding WASD should preserve calibration without reactivation");
            mapping.Close();

            var transfer = new TransferWindow(Path.Combine(Path.GetFullPath(output), "transfer-test"));
            transfer._addresses.Items.Clear();
            transfer._addresses.Items.Add(IPAddress.Loopback);
            transfer._addresses.SelectedIndex = 0;
            transfer.Show();
            try
            {
                InteractionAssert(!transfer.CopyLink.IsEnabled && transfer.Connection.Visibility == Visibility.Collapsed &&
                    !transfer.ShareImage.IsEnabled, "Transfer actions enabled before start");
                Render(transfer, "safari-idle");
                transfer._start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Wait(() => transfer.CopyLink.IsEnabled);
                var host = (LanTransferService)KeyboardField(transfer, "_service");
                InteractionAssert(!host.HasPairedBrowser && transfer.SessionState.Text == LocalizationService.Get("TransferWaiting"),
                    "Unexpected initial session state");
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(host.Address) };
                using var result = client.PostAsync("/session", new StringContent(host.PairCode)).GetAwaiter().GetResult();
                result.EnsureSuccessStatusCode();
                Wait(() => transfer.SessionState.Text == LocalizationService.Get("TransferPaired"));
                Render(transfer, "safari-paired");
                var samples = new[] { "sample-a.txt", "sample-b.txt", "sample-c.txt" }
                    .Select(name => Path.GetFullPath(Path.Combine(output, name))).ToArray();
                foreach (var sample in samples) File.WriteAllText(sample, "sample");
                transfer.StageFiles(samples);
                transfer._pending.SelectedItems.Add(transfer._pending.Items[1]);
                transfer._pending.SelectedItems.Add(transfer._pending.Items[2]);
                InteractionAssert(transfer.RemoveFromQueue.IsEnabled && host.OfferedFiles.Count == 0,
                    "Staged files must be editable without sharing");
                Render(transfer, "safari-queue");
                transfer.RemoveFromQueue.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                InteractionAssert(transfer._pending.Items.Count == 1 && transfer._sharePending.Content.ToString()!.Contains('1'),
                    "Queue count disagrees with selection");
                transfer._sharePending.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Wait(() => transfer._pending.Items.Count == 0);
                InteractionAssert(host.OfferedFiles.Single().Name == "sample-a.txt", "Unselected files should be the only offers");
                using var upload = new HttpRequestMessage(HttpMethod.Post, "/upload") { Content = new StringContent("sample") };
                upload.Headers.Add("X-File-Name", "sample.txt");
                using var sent = client.SendAsync(upload).GetAwaiter().GetResult();
                sent.EnsureSuccessStatusCode();
                Wait(() => transfer._files.SelectedItem is LanTransferService.SharedFile);
                var received = (LanTransferService.SharedFile)transfer._files.SelectedItem;
                SetKeyboardField(host, "<ExpiresAt>k__BackingField", DateTimeOffset.UtcNow.AddSeconds(-1));
                Wait(() => transfer.SessionState.Text == LocalizationService.Get("TransferExpired"));
                InteractionAssert(!transfer.CopyLink.IsEnabled && transfer._link.Text == "" && transfer._start.IsEnabled,
                    "Expired session must clear link and allow restart");
                Render(transfer, "safari-expired");
                transfer._start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Wait(() => transfer.CopyLink.IsEnabled);
                InteractionAssert(transfer.SessionState.Text == LocalizationService.Get("TransferWaiting") &&
                    transfer.OpenFolder.IsEnabled && ReferenceEquals(transfer._files.SelectedItem, received) &&
                    File.ReadAllText(received.Path) == "sample", "Restart lost the received file or reused the pairing");
                transfer.EndSession.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Wait(() => transfer.SessionState.Text == LocalizationService.Get("TransferIdle"));
            }
            finally { transfer.Close(); }

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 800, 600));
                void Label(string value, double x, double y, double size) =>
                    dc.DrawText(new FormattedText(value, CultureInfo.GetCultureInfo("en-US"), FlowDirection.LeftToRight,
                        new Typeface("Segoe UI"), size, Brushes.Black, 1), new Point(x, y));
                Label("Settings", 52, 44, 56);
                Label("General", 52, 180, 44);
                Label("Display", 52, 315, 44);
                Label("Accessibility", 52, 450, 44);
            }
            var bitmap = new RenderTargetBitmap(800, 600, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[800 * 600 * 4];
            bitmap.CopyPixels(pixels, 3200, 0);
            var frame = new VideoFrame(800, 600, 3200, 0, pixels);
            var recorder = new WorkflowRecorder(30);
            recorder.Sample("down", 0.1, 0.2, 0);
            recorder.Sample("up", 0.102, 0.2, 60);
            recorder.Sample("down", 0.1, 0.2, 160);
            recorder.Sample("up", 0.1, 0.2, 200);
            recorder.Sample("down", 0.3, 0.5, 700);
            recorder.Sample("up", 0.3, 0.5, 1500);
            recorder.Sample("down", 0.5, 0.8, 1600);
            recorder.Sample("move", 0.8, 0.5, 1800);
            recorder.Sample("up", 0.5, 0.2, 2000);
            var simplified = JsonSerializer.Deserialize<WorkflowStep[]>(JsonSerializer.Serialize(recorder.Steps))!;
            InteractionAssert(simplified.SequenceEqual(recorder.Steps) && simplified is
                [{ Action: WorkflowAction.DoubleTap }, { Action: WorkflowAction.Wait, Value: "0.5" },
                 { Action: WorkflowAction.LongPress }, { Action: WorkflowAction.Swipe }] &&
                simplified[2].Gesture()?.DurationMs == 800 &&
                simplified[3].Gesture()?.Path?.Any(point => point.X > 0.75) == true &&
                !(simplified[3] with { Trace = "10001,0" }).Valid, "Gesture simplification or path round trip failed");

            ReviewRecordingEdges(frame, Wait, output);
            ReviewPlaybackPreview(frame, Wait, output);
            var sessions = new WorkflowSessions();
            var playback = new List<(string Device, string Action)>();
            WorkflowSource Phone(string id) => new(id, () => frame, () => true, (_, _) =>
                new(id, () => true, (action, x, y, _) =>
                {
                    playback.Add((id, action));
                    return Task.CompletedTask;
                }, (x, y) => (x, y)), PhysicalId: id);
            OcrWorkflowWindow Editor(string id) => new(() => Phone(id), fixedDevice: id, sessions: sessions,
                devices: () => [new("a", "iPhone A"), new("b", "iPhone B")], resolveDevice: key => Phone(key!));
            var left = Editor("a");
            var right = Editor("b");
            left.Show();
            right.Show();
            Wait(() => left.CanTest && right.CanTest);
            left.RecordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => sessions.Recording("a") && left.Surface.IsHitTestVisible);
            sessions.Input("b", "down", 0.5, 0.5);
            sessions.Input("b", "up", 0.5, 0.5);
            InteractionAssert(left.Steps.Items.Count == 0, "Recording leaked between devices");
            sessions.Input("a", "down", 0.1, 0.2);
            sessions.Input("a", "up", 0.1, 0.2);
            InteractionAssert(left.Draft.Steps.Single().Action == WorkflowAction.Tap, "Recording did not populate the editor live");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(380));
            sessions.Input("a", "down", 0.5, 0.8);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
            sessions.Input("a", "move", 0.7, 0.5);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
            sessions.Input("a", "up", 0.5, 0.2);
            InteractionAssert(left.Draft.Steps is [{ Action: WorkflowAction.Tap }, { Action: WorkflowAction.Wait },
                { Action: WorkflowAction.Swipe, Trace: not null }], "Right-hand step list did not simplify the swipe");
            var originalVisibility = app.FindResource("InterfaceDescriptionsVisibility");
            app.Resources["InterfaceDescriptionsVisibility"] = Visibility.Visible;
            Render(left, "workflow-recording-help");
            InteractionAssert(left.RecordingHint.IsVisible && left.Stop.IsVisible, "Recording instructions missing");
            app.Resources["InterfaceDescriptionsVisibility"] = Visibility.Collapsed;
            Render(left, "workflow-recording");
            InteractionAssert(!left.RecordingHint.IsVisible && left.Stop.IsVisible && left.Status.IsVisible &&
                left.Steps.IsVisible, "Hiding recording help hid steps or Stop");
            app.Resources["InterfaceDescriptionsVisibility"] = originalVisibility;
            left.Stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => left.Run.IsEnabled);
            var recorded = left.Draft.Steps;
            var changeDuration = new WorkflowSwipeWindow(recorded[^1], null);
            changeDuration.TimeMs.Text = "720";
            InteractionAssert(changeDuration.Trace == recorded[^1].Trace && changeDuration.ApplyButton.IsEnabled,
                "Editing duration lost a recorded curve");
            changeDuration.Close();
            left.RecordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => left.Surface.IsHitTestVisible);
            KeyboardCall(left, "RecordEditorPoint", "down", 0.2, 0.4);
            KeyboardCall(left, "RecordEditorPoint", "move", 0.2, 0.6);
            KeyboardCall(left, "RecordEditorPoint", "up", 0.2, 0.8);
            InteractionAssert(playback.SequenceEqual([("a", "down"), ("a", "move"), ("a", "up")]) &&
                left.Draft.Steps.Length == recorded.Length + 1, "Live preview input was missed or duplicated");
            playback.Clear();
            left.Discard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => left.Run.IsEnabled);
            InteractionAssert(left.Draft.Steps.SequenceEqual(recorded), "Discard affected existing steps");
            var tapPlan = new WorkflowPlan([new(WorkflowAction.Tap, "20,30")], 15, 0, 0, 1, 1);
            var otherTarget = new SavedWorkflow(Guid.NewGuid(), "Other device", tapPlan, false, "", ["a"]);
            KeyboardCall(right, "UseDraft", tapPlan, otherTarget);
            Wait(() => right.CanTest);
            InteractionAssert(!right.Hotkey.IsVisible && right.SaveButton.Content.ToString() == LocalizationService.Get("FlowSaveAs"),
                "A pinned editor exposed another device's global shortcut or overwrite action");
            right.Rounds.Text = "2";
            right.Gap.Text = "0.1";
            left.Forever.IsChecked = true;
            left.Gap.Text = "0.2";
            Render(left, "workflow-replay");
            var looping = left.RunAsync(null);
            var finite = right.RunAsync(null);
            Wait(() => finite.IsCompleted);
            finite.GetAwaiter().GetResult();
            InteractionAssert(!looping.IsCompleted && playback.Count(p => p == ("b", "down")) == 2 &&
                right.Status.Text.Contains(LocalizationService.Get("FlowDone")), $"Independent run left={left.Status.Text} right={right.Status.Text} completed={looping.IsCompleted} sends={string.Join(",", playback.Take(20))}");
            Wait(() => playback.Count(p => p == ("a", "down")) >= 3);
            left.Stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => looping.IsCompleted);
            InteractionAssert(playback.Count(p => p.Action == "up") == playback.Count(p => p.Action == "down") &&
                left.Status.Text.Contains(LocalizationService.Get("FlowCancelled")), "Stop leaked a touch");
            left.Close();
            right.Close();

            var current = true;
            var events = new List<string>();
            var window = new OcrWorkflowWindow(() => new("iPad", () => frame, () => current, (_, _) =>
                new("fixture", () => current, (a, x, y, token) => { events.Add(a); return Task.CompletedTask; }, (x, y) => (x, y))));
            window.Show();
            Wait(() => window.Preview.Source != null);
            var job = new OcrWorkflow(["General", "Settings", "Display"], 15, 0, 0, 1, 1);
            KeyboardCall(window, "LoadJson", JsonSerializer.Serialize(job));
            KeyboardCall(window, "Move", 1, -1);
            InteractionAssert(window.Draft.Steps.All(step => step.Action == WorkflowAction.Text) &&
                window.Draft.Steps[0].Value == "Settings", "Legacy text import or reorder failed");
            var trial = window.RunAsync(1);
            Wait(() => trial.IsCompleted);
            Console.WriteLine(window.Status.Text);
            InteractionAssert(window.Hit.Width > 0 && events.Count == 0, "Single-step OCR failed or clicked");
            Render(window, "workflow");
            var sequence = window.RunAsync(null);
            Wait(() => sequence.IsCompleted);
            InteractionAssert(window.Status.Text.Contains(LocalizationService.Get("FlowDone")), window.Status.Text);
            ApplyTheme(typeof(App).Assembly, AppTheme.Dark);
            var clickPlan = new WorkflowPlan([new(WorkflowAction.TextTap, "Settings"), new(Value: "General")],
                15, 0, 0, 1, 1);
            var encodedClickPlan = JsonSerializer.Serialize(clickPlan);
            InteractionAssert(JsonSerializer.Deserialize<WorkflowPlan>(encodedClickPlan)!.Steps.SequenceEqual(clickPlan.Steps),
                "OCR click and wait did not round-trip as distinct steps.");
            KeyboardCall(window, "UseDraft", clickPlan, null);
            var confirm = window.RunAsync(null);
            Wait(() => window.Confirm.IsVisible || confirm.IsCompleted);
            InteractionAssert(!confirm.IsCompleted && events.Count == 0, "Confirmation bypassed");
            InteractionAssert(window.Status.Text.Contains(LocalizationService.Get("FlowAwaitingConfirmation")),
                "The confirmation prompt still says it is searching for text");
            Render(window, "workflow-dark");
            window.Stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => confirm.IsCompleted);
            InteractionAssert(events.Count == 0 && window.Run.IsVisible, "Cancel failed");
            var stale = window.RunAsync(null);
            Wait(() => window.Confirm.IsVisible || stale.IsCompleted);
            current = false;
            window.Confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => stale.IsCompleted);
            InteractionAssert(events.Count == 0 && window.Status.Text.Contains(LocalizationService.Get("FlowChanged")), "Stale tap");
            InteractionAssert(window.Preview.Source == null && !window.Run.IsEnabled && !window.CanTest &&
                window.Draft.Steps[0].Action == WorkflowAction.TextTap, "Disconnect broke the saved OCR click intent.");
            current = true;
            window.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => window.Preview.Source != null);
            var confirmed = window.RunAsync(null);
            Wait(() => window.Confirm.IsVisible || confirmed.IsCompleted);
            InteractionAssert(!confirmed.IsCompleted && events.Count == 0, "OCR click ran before confirmation.");
            window.Confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => confirmed.IsCompleted);
            InteractionAssert(events.SequenceEqual(["down", "up"]) &&
                window.Status.Text.Contains(LocalizationService.Get("FlowDone")),
                "Only the explicit OCR-click step should send a tap.");
            window.Close();
            current = true;
            var detached = new OcrWorkflowWindow(() => new("Preview", () => frame, () => current, (_, _) => null),
                new WorkflowDraft([new(Value: "Settings")], "15", new Rect(0, 0, 1, 1)));
            detached.Show();
            Wait(() => detached.Run.IsEnabled);
            var dryRunPlan = new WorkflowPlan([new(WorkflowAction.TextTap, "Settings")], 15, 0, 0, 1, 1);
            KeyboardCall(detached, "UseDraft", dryRunPlan, null);
            var dryRun = detached.RunAsync(0);
            Wait(() => dryRun.IsCompleted);
            InteractionAssert(detached.Hit.Width > 0 && detached.Confirm.Visibility == Visibility.Collapsed,
                "Testing an OCR click should highlight the text without needing a touch connection.");
            var partial = dryRunPlan with { Steps = [new(WorkflowAction.Text, "Setti")] };
            KeyboardCall(detached, "UseDraft", partial, null);
            var partialTest = detached.RunAsync(0);
            Wait(() => partialTest.IsCompleted);
            InteractionAssert(detached.Hit.Width > 0, "Wait-for-text test rejected a unique substring");
            KeyboardCall(detached, "UseDraft", partial with { Steps = [new(WorkflowAction.TextTap, "Setti")] }, null);
            var exactTest = detached.RunAsync(0);
            Wait(() => exactTest.IsCompleted);
            InteractionAssert(detached.Hit.Width == 0 && !detached.Confirm.IsVisible, "OCR tap accepted partial text");
            KeyboardCall(detached, "UseDraft", dryRunPlan, null);
            current = false;
            Wait(() => detached.Preview.Source == null);
            InteractionAssert(!detached.Run.IsEnabled && !detached.CanTest &&
                detached.ExportButton.IsEnabled && detached.Draft.Steps.Single().Value == "Settings", "Disconnect broke draft or safety");
            Render(detached, "workflow-detached");
            detached.Close();
            var offlineLibrary = new WorkflowLibrary(Path.Combine(output, "offline", "workflows.json"));
            var offline = new OcrWorkflowWindow(() => null, library: offlineLibrary, save: offlineLibrary.Save)
                { Width = 790, Height = 560 };
            offline.Show();
            Render(offline, "library-empty");
            InteractionAssert(offline.LibraryEmpty.IsVisible && offline.NewButton.IsVisible && !offline.EditorPage.IsVisible &&
                !offline.Run.IsVisible && !offline.ExportButton.IsVisible, "Empty library did not open first");
            app.Resources["InterfaceDescriptionsVisibility"] = Visibility.Visible;
            DrainDispatcher();
            InteractionAssert(offline.EmptyHelp.IsVisible, "Empty library guidance is missing");
            app.Resources["InterfaceDescriptionsVisibility"] = Visibility.Collapsed;
            DrainDispatcher();
            InteractionAssert(!offline.EmptyHelp.IsVisible && offline.EmptyTitle.IsVisible && offline.NewButton.IsVisible,
                "Hiding help removed the empty state or the next action");
            app.Resources["InterfaceDescriptionsVisibility"] = originalVisibility;
            Click(offline.NewButton);
            Render(offline, "offline");
            InteractionAssert(offline.AddActionButton.IsEnabled && offline.Placeholder.IsVisible, "Offline editing failed");
            InteractionAssert(!offline.Run.IsEnabled && !offline.CanTest && !offline.ExportButton.IsEnabled, "Offline actions");
            KeyboardCall(offline, "LoadJson", JsonSerializer.Serialize(job with { Steps = ["Settings"] }));
            InteractionAssert(!offline.Run.IsEnabled && offline.ExportButton.IsEnabled, "Offline export failed");
            KeyboardCall(offline, "AddAction", new WorkflowStep(WorkflowAction.TextTap));
            InteractionAssert(!offline.ExportButton.IsEnabled &&
                offline.Status.Text == LocalizationService.Format("FlowEmptyStep", 2), "Missing blank step feedback");
            InteractionAssert(KeyboardField(offline, "_marked") is TextBox { Text.Length: 0 },
                "Empty step must be highlighted");
            Render(offline, "workflow-empty");
            var editor = new WorkflowPlan([new(WorkflowAction.TextTap, "继续"), new(WorkflowAction.Tap, "50, 50"),
                new(WorkflowAction.Paste, "天气")], 15, 0, 0, 1, 1);
            KeyboardCall(offline, "UseDraft", editor, null);
            offline.UpdateLayout();
            var gestureRow = (ContentPresenter)offline.Steps.ItemContainerGenerator.ContainerFromIndex(1);
            var row = (FrameworkElement)VisualTreeHelper.GetChild(gestureRow, 0);
            var field = (TextBox)row.FindName("Phrase");
            var label = (TextBlock)row.FindName("StepLabelText");
            var labelCenter = label.TranslatePoint(new Point(label.ActualWidth / 2, label.ActualHeight / 2), row);
            var fieldCenter = field.TranslatePoint(new Point(field.ActualWidth / 2, field.ActualHeight / 2), row);
            InteractionAssert(labelCenter.X < fieldCenter.X && Math.Abs(labelCenter.Y - fieldCenter.Y) < 2,
                "Touch label and coordinate input must appear on the same row.");
            InteractionAssert(OcrWorkflowWindow.FormatHotkeyPress(System.Windows.Input.Key.F8,
                    System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt) == "Ctrl+Alt+F8" &&
                OcrWorkflowWindow.FormatHotkeyPress(System.Windows.Input.Key.V, System.Windows.Input.ModifierKeys.Control) == null &&
                WorkflowStep.ParseKeys("Ctrl + Alt + F8", true) == (3u, 0x77u),
                "Shortcut recording and manual entry permissions differ.");
            Render(offline, "workflow-step-types");
            InteractionAssert(offline.StepScroll.ScrollableHeight == 0 && offline.SaveButton.IsEnabled &&
                offline.ProfileLabel.Text.Contains(LocalizationService.Get("FlowUnsaved")),
                "Three single-line steps should fit at minimum size and be savable offline");
            KeyboardCall(offline, "UseDraft", null, null);
            KeyboardCall(offline, "AddAction", new WorkflowStep(WorkflowAction.Swipe));
            Button SwipeButton()
            {
                offline.UpdateLayout();
                var container = (ContentPresenter)offline.Steps.ItemContainerGenerator.ContainerFromIndex(0);
                return (Button)((FrameworkElement)VisualTreeHelper.GetChild(container, 0)).FindName("SwipeButton");
            }
            var preset = SwipeButton();
            InteractionAssert(preset.IsVisible && preset.Content.ToString()!.Contains("上滑") && offline.SaveButton.IsEnabled &&
                offline.Draft.Steps.Single().Gesture() is { X: 0.5, Y: 0.8, EndX: 0.5, EndY: 0.2, DurationMs: 300 },
                "New offline swipes should start with a valid upward path");
            Render(offline, "workflow-swipe");
            var directions = new[] { (0.5, 0.8, 0.5, 0.2), (0.5, 0.2, 0.5, 0.8), (0.8, 0.5, 0.2, 0.5), (0.2, 0.5, 0.8, 0.5) };
            for (int i = 0; i < directions.Length; i++)
            {
                var menu = (ContextMenu)KeyboardCall(offline, "SwipeMenu", SwipeButton())!;
                ((MenuItem)menu.Items[i]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var g = offline.Draft.Steps.Single().Gesture()!;
                InteractionAssert((g.X, g.Y, g.EndX, g.EndY) == directions[i], "Swipe preset has wrong direction");
            }
            var adjust = new WorkflowSwipeWindow(offline.Draft.Steps.Single(), null) { Owner = offline };
            adjust.Show();
            adjust.TimeMs.Text = "49";
            InteractionAssert(!adjust.ApplyButton.IsEnabled, "Short swipe duration accepted");
            adjust.TimeMs.Text = "750";
            KeyboardCall(adjust, "SetCoordinates", new Point(40, 240), new Point(120, 80));
            Render(adjust, "workflow-swipe-editor");
            var customSwipe = new WorkflowStep(WorkflowAction.Swipe, adjust.Value);
            InteractionAssert(adjust.ApplyButton.IsEnabled &&
                customSwipe.Gesture() is { X: 0.25, Y: 0.75, EndX: 0.75, EndY: 0.25, DurationMs: 750 },
                "Custom swipe editor changed the path or timing");
            adjust.X1.Text = adjust.X2.Text;
            adjust.Y1.Text = adjust.Y2.Text;
            InteractionAssert(!adjust.ApplyButton.IsEnabled, "Identical start and end accepted");
            adjust.Close();
            var customFlow = new SavedWorkflow(Guid.NewGuid(), "Swipe", editor with { Steps = [customSwipe] }, false, "", []);
            var swipeLibrary = new WorkflowLibrary(Path.Combine(output, Guid.NewGuid().ToString("N"), "swipe.json"));
            swipeLibrary.Save(customFlow);
            var reopened = swipeLibrary.Load().Single();
            KeyboardCall(offline, "UseDraft", reopened.Plan, reopened);
            InteractionAssert(offline.Draft.Steps.Single() == customSwipe && SwipeButton().Content.ToString()!.Contains("750"),
                "Custom swipe did not survive save and reload");
            var up = (ContextMenu)KeyboardCall(offline, "SwipeMenu", SwipeButton())!;
            ((MenuItem)up.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            InteractionAssert(offline.Draft.Steps.Single().Gesture() is { DurationMs: 750, EndY: 0.2 },
                "Switching direction lost duration");
            var longList = editor with { Steps = [new(WorkflowAction.TextTap),
                .. Enumerable.Repeat(new WorkflowStep(WorkflowAction.Home), 12)] };
            KeyboardCall(offline, "UseDraft", longList, null);
            KeyboardCall(offline, "AddAction", new WorkflowStep(WorkflowAction.Tap));
            offline.UpdateLayout();
            var last = (ContentPresenter)offline.Steps.ItemContainerGenerator.ContainerFromIndex(13);
            var lastInput = (TextBox)((FrameworkElement)VisualTreeHelper.GetChild(last, 0)).FindName("Phrase");
            lastInput.Text = "50，50";
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            InteractionAssert(offline.StepScroll.VerticalOffset > 0 && offline.Draft.Steps.Last().Valid,
                "Typing coordinates scrolled back to a previous incomplete step or rejected Chinese punctuation");
            offline.Close();
            var library = new WorkflowLibrary(Path.Combine(output, Guid.NewGuid().ToString("N"), "workflows.json"));
            var child = new SavedWorkflow(Guid.NewGuid(), "Volume controls",
                new([new(WorkflowAction.VolumeUp), new(WorkflowAction.VolumeDown)], 15, 0, 0, 1, 1), false, "", []);
            var parent = new SavedWorkflow(Guid.NewGuid(), "Two phones",
                new([new(WorkflowAction.Call, child.Id.ToString()), new(WorkflowAction.Home)], 15, 0, 0, 1, 1),
                false, "Ctrl+Alt+F8", ["a", "b"]);
            library.Save(child);
            library.Save(parent);
            var persisted = library.Load().Single(item => item.Id == parent.Id);
            InteractionAssert(persisted.Plan.Steps.SequenceEqual(parent.Plan.Steps) &&
                persisted.Targets.SequenceEqual(parent.Targets) && persisted.Hotkey == parent.Hotkey &&
                WorkflowStep.ParseKeys(persisted.Hotkey, true) == (3u, 0x77u), "Saved workflow did not round-trip");
            var expanded = WorkflowLibrary.Expand(persisted.Plan, false, persisted.Id, library.Load());
            InteractionAssert(expanded.Select(item => item.Step.Action).SequenceEqual(
                [WorkflowAction.VolumeUp, WorkflowAction.VolumeDown, WorkflowAction.Home]), "Nested ordering");
            var cycle = child with { Plan = child.Plan with { Steps = [new(WorkflowAction.Call, parent.Id.ToString())] } };
            bool refusedCycle = false;
            try { WorkflowLibrary.Expand(parent.Plan, false, parent.Id, [parent, cycle]); }
            catch (InvalidOperationException) { refusedCycle = true; }
            InteractionAssert(refusedCycle && !new WorkflowStep(WorkflowAction.Swipe, "5,5,5,5").Valid &&
                !new WorkflowStep(WorkflowAction.Tap, "101,50").Valid &&
                new WorkflowStep(WorkflowAction.LongPress, "10,20,750").Gesture() is { X: 0.1, Y: 0.2, DurationMs: 750 },
                "Call or gesture validation failed");

            var captures = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var available = true;
            var swipePackets = new List<(string Action, double X, double Y)>();
            WorkflowSource PreviewSource(string id) => new(id, () =>
            {
                captures.Enqueue(id);
                return available ? frame : null;
            }, () => true, (_, _) => new(id, () => true, (action, x, y, _) =>
            {
                swipePackets.Add((action, x, y));
                return Task.CompletedTask;
            }, (x, y) => (x, y)));
            var pinned = new OcrWorkflowWindow(() => PreviewSource("current"), library: library,
                devices: () => [new("a", "iPhone A"), new("b", "iPhone B")],
                resolveDevice: id => id is "a" or "b" ? PreviewSource(id) : null,
                save: library.Save, delete: library.Delete) { Width = 790, Height = 560 };
            pinned.Show();
            Render(pinned, "library-small");
            InteractionAssert(pinned.LibraryItems.Items.Count == 2 && captures.Count == 0 && !pinned.Run.IsVisible,
                "Browsing the library must not capture a device or show the editor");
            pinned.LibrarySearch.Text = "missing name";
            InteractionAssert(pinned.LibraryEmpty.IsVisible && !pinned.EmptyHelp.IsVisible, "Empty search results");
            pinned.LibrarySearch.Text = "iphone B";
            InteractionAssert(pinned.LibraryItems.Items.Count == 1, "Target name search");
            pinned.LibrarySearch.Text = "ctrl+alt";
            InteractionAssert(pinned.LibraryItems.Items.Count == 1, "Shortcut search");
            Click(LibraryAction(pinned, "EditSavedButton"));
            Wait(() => pinned.CanTest);
            InteractionAssert(pinned.DeviceLabel.Text.StartsWith("a ") && pinned.ProfileLabel.Text == persisted.Name,
                "Saved profile did not preview the first selected phone or was marked unsaved");
            pinned.Hotkey.Text = "Ctrl+F7";
            Click(pinned.LibraryButton);
            Render(pinned, "library-resume");
            InteractionAssert(pinned.LibraryPage.IsVisible && !pinned.EditorPage.IsVisible && pinned.ResumeButton.IsVisible &&
                pinned.LibrarySearch.Text == "ctrl+alt" && pinned.Preview.Source == null, "Back lost the draft or search");
            Click(pinned.ResumeButton);
            Wait(() => pinned.CanTest);
            InteractionAssert(pinned.Hotkey.Text == "Ctrl+F7" && pinned.Draft.Profile?.Id == persisted.Id &&
                pinned.Draft.Steps.SequenceEqual(persisted.Plan.Steps), "Resume lost edits");
            var fixedDevice = child with { Plan = dryRunPlan, Targets = ["b"] };
            KeyboardCall(pinned, "UseDraft", fixedDevice.Plan, fixedDevice);
            Wait(() => pinned.CanTest);
            var captureCount = captures.Count;
            var fixedTest = pinned.RunAsync(0);
            Wait(() => fixedTest.IsCompleted);
            InteractionAssert(captures.Count > captureCount && captures.Skip(captureCount).All(id => id == "b") &&
                pinned.Hit.Width > 0 && pinned.TargetLabel.Text.Contains("iPhone B"), "OCR test used the wrong device");
            pinned.Hotkey.Text = "Alt + Ctrl + F8";
            InteractionAssert(!pinned.SaveButton.IsEnabled && pinned.Status.Text.Contains("Alt + Ctrl + F8"),
                "Duplicate shortcut should be explained before saving");
            pinned.Hotkey.Clear();
            var hold = dryRunPlan with { Steps = [new(WorkflowAction.LongPress, "10，20，950")] };
            KeyboardCall(pinned, "UseDraft", hold, fixedDevice);
            KeyboardCall(pinned, "ApplyGesturePick", 0, new Point(400, 300), new Point(400, 300));
            InteractionAssert(pinned.Draft.Steps.Single().Gesture() is { X: 0.5, Y: 0.5, DurationMs: 950 },
                "Changing a gesture location lost the custom duration");
            KeyboardCall(pinned, "UseDraft", hold with { Steps = [customSwipe] }, fixedDevice);
            KeyboardCall(pinned, "ApplyGesturePick", 0, new Point(400, 480), new Point(400, 120));
            InteractionAssert(pinned.Draft.Steps.Single().Gesture() is { Y: 0.8, EndY: 0.2, DurationMs: 750 },
                "Drawing a swipe on a preview lost its duration");
            Render(pinned, "workflow-swipe-preview");
            InteractionAssert(swipePackets.Count == 0, "Editing a swipe sent touch input");
            var swipeRun = pinned.RunAsync(null);
            Wait(() => swipeRun.IsCompleted);
            InteractionAssert(swipePackets.Count >= 3 && swipePackets.First() == ("down", 0.5, 0.8) &&
                swipePackets.Any(p => p.Action == "move") && swipePackets.Last().Action == "up" &&
                Math.Abs(swipePackets.Last().Y - 0.2) < 0.00001, "Swipe run disagrees with preview");
            var postSwipe = captures.Count;
            Wait(() => captures.Count > postSwipe);
            InteractionAssert(captures.Skip(postSwipe).All(id => id == "b") && pinned.DeviceLabel.Text.StartsWith("b ") &&
                pinned.Status.Text.Contains(LocalizationService.Get("FlowDone")), "Post-run preview lost its selected device.");
            available = false;
            pinned.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => pinned.RefreshButton.IsEnabled);
            InteractionAssert(!pinned.CanTest && !pinned.Run.IsEnabled && pinned.Preview.Source == null &&
                pinned.Status.Text == LocalizationService.Get("ScreenshotNoFrame"), "Refresh retained an old image");
            KeyboardCall(pinned, "UseDraft", dryRunPlan, fixedDevice with { Targets = ["offline"] });
            InteractionAssert(!pinned.CanTest && pinned.Preview.Source == null && !pinned.Run.IsEnabled &&
                pinned.Status.Text.Contains("offline"), "Missing saved device fell back to the main selection");
            pinned.Close();

            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sends = new List<(string Device, WorkflowAction Action)>();
            WorkflowSource? ResolvePhone(string? id) => id is null ? null :
                new(id == "a" ? "iPhone A" : "iPhone B", () => null, () => true, (_, _) => null, (step, current) =>
                    new(current, async token =>
                    {
                        sends.Add((id, step.Action));
                        if (step.Action == WorkflowAction.VolumeUp) await release.Task.WaitAsync(token);
                        return !(id == "b" && step.Action == WorkflowAction.VolumeDown);
                    }), () => false, id);
            var multi = new OcrWorkflowWindow(() => null, library: library, devices: () =>
                [new("a", "iPhone A"), new("b", "iPhone B")], resolveDevice: ResolvePhone,
                save: library.Save, delete: library.Delete);
            multi.Show();
            Render(multi, "workflow-library");
            multi.LibrarySearch.Text = "two";
            Click(LibraryAction(multi, "EditSavedButton"));
            Render(multi, "workflow-saved");
            multi.Forever.IsChecked = true;
            KeyboardCall(multi, "AddAction", new WorkflowStep(WorkflowAction.Home));
            Click(multi.LibraryButton);
            Click(LibraryAction(multi, "RunSavedButton"));
            Wait(() => sends.Count == 2);
            InteractionAssert(multi.Stop.IsVisible && !multi.LibraryPage.IsEnabled && sends.All(item => item.Action == WorkflowAction.VolumeUp),
                "Targets ran serially or steps ran out of order");
            release.TrySetResult();
            Wait(() => multi.LibraryPage.IsEnabled);
            InteractionAssert(multi.LibraryPage.IsVisible && multi.Draft.Steps.Length == 3 && multi.ResumeButton.IsVisible &&
                !multi.Run.IsVisible, "Direct playback replaced the parked draft");
            InteractionAssert(sends.Where(item => item.Device == "a").Select(item => item.Action).SequenceEqual(
                    [WorkflowAction.VolumeUp, WorkflowAction.VolumeDown, WorkflowAction.Home]) &&
                sends.Where(item => item.Device == "b").Select(item => item.Action).SequenceEqual(
                    [WorkflowAction.VolumeUp, WorkflowAction.VolumeDown]) &&
                multi.Status.Text.Contains("iPhone A") && multi.Status.Text.Contains("iPhone B") &&
                multi.Status.Text.Contains(LocalizationService.Get("FlowDone")) && multi.Status.Text.Contains(LocalizationService.Get("FlowChanged")),
                "A failed target affected the other workflow or the result omitted a device");
            Render(multi, "workflow-batch");
            var parked = multi.Draft;
            multi.Close();

            ApplyTheme(typeof(App).Assembly, AppTheme.Light);
            var tapWorkflow = new SavedWorkflow(Guid.NewGuid(), "确认设置", dryRunPlan, false, "Ctrl+Alt+W", []);
            library.Save(tapWorkflow);
            available = true;
            swipePackets.Clear();
            var home = new OcrWorkflowWindow(() => PreviewSource("iPad"), parked, library,
                () => [new("a", "iPhone A"), new("b", "iPhone B")], save: library.Save, delete: library.Delete);
            home.Show();
            Render(home, "library-light-draft");
            InteractionAssert(home.ResumeButton.IsVisible && home.Draft.Steps.Length == 3, "Draft lost across reopen");
            home.LibrarySearch.Text = "确认";
            Click(LibraryAction(home, "RunSavedButton"));
            Wait(() => home.Confirm.IsVisible || home.LibraryPage.IsEnabled);
            InteractionAssert(home.Confirm.IsVisible && home.Preview.IsVisible && home.Hit.Width > 0 && !home.StepPanel.IsVisible &&
                !home.LibraryPage.IsVisible && swipePackets.Count == 0, "Direct run hid the OCR confirmation or sent input");
            Render(home, "library-confirm");
            Click(home.Stop);
            Wait(() => home.LibraryPage.IsEnabled);
            InteractionAssert(home.LibraryPage.IsVisible && !home.Preview.IsVisible && !home.Run.IsVisible &&
                home.LibrarySearch.Text == "确认" && home.Draft.Steps.Length == 3 && swipePackets.Count == 0,
                "Stopping a direct run lost the library state or the parked draft");

            void AnswerPrompt(bool accept) => home.Dispatcher.InvokeAsync(() =>
                app.Windows.OfType<AppPromptWindow>().Single(w => w.Owner == home).DialogResult = accept);
            void AnswerName(string value) => home.Dispatcher.InvokeAsync(() =>
            {
                var input = app.Windows.OfType<TextInputWindow>().Single(w => w.Owner == home);
                input.InputBox.Text = value;
                Click(input.ConfirmButton);
            });
            AnswerPrompt(false);
            Click(home.NewButton);
            InteractionAssert(home.ResumeButton.IsVisible && home.Draft.Steps.Length == 3, "Cancel discarded the draft");
            AnswerName("副本");
            KeyboardCall(home, "CopySaved", tapWorkflow);
            var copy = library.Load().Single(item => item.Name == "副本");
            InteractionAssert(copy.Hotkey.Length == 0 && copy.Id != tapWorkflow.Id && home.ResumeButton.IsVisible &&
                home.LibrarySearch.Text.Length == 0, "Copy stole a shortcut, hid the new row or displaced the draft");
            AnswerName("重命名");
            KeyboardCall(home, "RenameSaved", copy);
            var renamed = library.Load().Single(item => item.Name == "重命名");
            InteractionAssert(renamed.Id == copy.Id && home.Draft.Profile?.Id == parent.Id, "Rename changed the draft identity");
            AnswerPrompt(true);
            KeyboardCall(home, "DeleteSaved", renamed);
            InteractionAssert(library.Load().Length == 3 && home.Draft.Steps.Length == 3, "Delete touched an unrelated draft");
            AnswerPrompt(true);
            Click(home.DiscardDraftButton);
            InteractionAssert(!home.ResumeButton.IsVisible && home.Draft.Steps.Length == 0 && library.Load().Length == 3,
                "Discard did not separate saved workflows from unsaved edits");
            Render(home, "library-light");
            KeyboardCall(home, "LoadJson", encodedClickPlan);
            Wait(() => home.CanTest);
            InteractionAssert(home.EditorPage.IsVisible && home.Draft.Profile == null && home.Draft.Steps.Length == 2,
                "Import did not start an independent draft");
            AnswerName("导入的工作流");
            Click(home.SaveButton);
            Click(home.LibraryButton);
            InteractionAssert(!home.ResumeButton.IsVisible && home.LibraryItems.Items.Count == 4,
                "Saved import did not appear in the library");
            home.Close();
            Console.WriteLine("PASS workflow library, search, resume, direct run, copy, rename, delete, import, recording, trace persistence, interrupted gestures, concurrent edits, independent loops, migration, game picker/pause, LAN pairing/upload/expiry/restart, offline editing, OCR, reorder, confirmation, cancel, device change, saved profiles, nested calls, and parallel devices");
            return 0;
        }
        finally { app.Shutdown(); }
    }

    private static void ReviewPlaybackPreview(VideoFrame initial, Action<Func<bool>> wait, string output)
    {
        // The list scrolls up by one row after the simulated phone releases the swipe.
        var after = initial with { Pixels = new byte[initial.Pixels.Length] };
        Array.Fill(after.Pixels, (byte)255);
        initial.Pixels.AsSpan(checked((int)initial.Stride * 135)).CopyTo(after.Pixels);
        VideoFrame? screen = initial;
        var current = true;
        var releases = 0;
        var blockCapture = false;
        using var pause = new ManualResetEventSlim();
        var capturing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        VideoFrame? Capture()
        {
            var snapshot = Volatile.Read(ref screen);
            if (Volatile.Read(ref blockCapture))
            {
                capturing.TrySetResult();
                pause.Wait(TimeSpan.FromSeconds(5));
            }
            return snapshot;
        }
        WorkflowSource Phone() => new("Phone", Capture, () => current, (_, _) =>
            new("phone", () => current, (action, _, _, _) =>
            {
                if (action == "up") releases++;
                return Task.CompletedTask;
            }, (x, y) => (x, y)), PhysicalId: "phone");
        var swipe = new WorkflowStep(WorkflowAction.Swipe, "50,70,50,47.5,150");
        var plan = new WorkflowPlan([swipe], 15, 0.1, 0.2, 0.6, 0.5);
        var window = new OcrWorkflowWindow(Phone, new WorkflowDraft(plan.Steps, "15", new Rect(0.1, 0.2, 0.6, 0.5)));
        var displayed = new byte[initial.Pixels.Length];
        bool Shows(VideoFrame image)
        {
            if (window.Preview.Source is not BitmapSource bitmap) return false;
            bitmap.CopyPixels(displayed, (int)image.Stride, 0);
            return displayed.AsSpan().SequenceEqual(image.Pixels);
        }
        try
        {
            window.Show();
            wait(() => window.CanTest && Shows(initial));
            SaveWindowRender(window, Path.Combine(output, "workflow-before-run.png"));
            var run = window.RunAsync(null);
            wait(() => run.IsCompleted);
            // The next decoded frame is not necessarily available on pointer up.
            AdvanceDispatcher(TimeSpan.FromMilliseconds(180));
            Volatile.Write(ref screen, after);
            wait(() => Shows(after));
            InteractionAssert(releases == 1 && window.Status.Text.Contains(LocalizationService.Get("FlowDone")) &&
                window.Draft.Area == new Rect(0.1, 0.2, 0.6, 0.5) && window.Draft.Steps.SequenceEqual(plan.Steps),
                "A delayed final frame must not change the execution result, selection or draft.");
            SaveWindowRender(window, Path.Combine(output, "workflow-after-run.png"));

            KeyboardCall(window, "UseDraft", plan with { Steps = [swipe, new(WorkflowAction.Wait, "8")] }, null);
            var waiting = window.RunAsync(null);
            wait(() => releases == 2);
            Volatile.Write(ref screen, initial);
            wait(() => Shows(initial) || waiting.IsCompleted);
            InteractionAssert(!waiting.IsCompleted, "Playback did not update the visible editor during a wait.");
            window.StopCurrent();
            wait(() => waiting.IsCompleted);
            Volatile.Write(ref screen, after);
            wait(() => Shows(after));
            InteractionAssert(window.Status.Text.Contains(LocalizationService.Get("FlowCancelled")) && releases == 2,
                "Refreshing after Stop lost the cancellation or repeated input.");

            // A manual refresh supersedes a delayed playback read already in flight.
            Volatile.Write(ref blockCapture, true);
            wait(() => capturing.Task.IsCompleted);
            Volatile.Write(ref blockCapture, false);
            Volatile.Write(ref screen, initial);
            window.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => window.CanTest && Shows(initial));
            pause.Set();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(450));
            InteractionAssert(Shows(initial), "A late playback frame overwrote the newer manual refresh.");

            KeyboardCall(window, "UseDraft", plan, null);
            var missing = window.RunAsync(null);
            wait(() => missing.IsCompleted);
            Volatile.Write(ref screen, null);
            wait(() => window.Preview.Source == null);
            InteractionAssert(!window.CanTest && !window.Run.IsEnabled &&
                window.Status.Text.Contains(LocalizationService.Get("FlowDone")),
                "An unavailable final frame left stale pick coordinates or replaced the result.");
            Volatile.Write(ref screen, initial);
            window.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => window.CanTest && Shows(initial));
            var last = window.RunAsync(null);
            wait(() => last.IsCompleted);
            current = false;
            wait(() => window.Preview.Source == null);
            InteractionAssert(!window.CanTest && !window.Run.IsEnabled && releases == 4, "Disconnected editor kept a stale frame.");
            Console.WriteLine("PASS playback preview follows delayed frames, waits, Stop, manual refresh and disconnect.");
        }
        finally { pause.Set(); window.Close(); }
    }

    private static void ReviewRecordingEdges(VideoFrame frame, Action<Func<bool>> wait, string output)
    {
        var sameTick = new WorkflowRecorder(3);
        sameTick.Sample("down", 0.5, 0.5, 0);
        sameTick.Sample("move", 0.8, 0.7, 0);
        sameTick.Sample("up", 0.5, 0.5, 0);
        InteractionAssert(sameTick.Steps is [{ Valid: true, Action: WorkflowAction.Swipe }] &&
            sameTick.Steps[0].Gesture()?.Path?.Any(p => p.X > 0.55) == true,
            "An immediate reversal became a stationary press");
        sameTick.Sample("down", 0.3, 0.5, 100);
        sameTick.Sample("up", double.NaN, double.NaN, 150);
        sameTick.Sample("down", 0.9, 0.8, 550);
        sameTick.Sample("up", 0.9, 0.8, 620);
        InteractionAssert(sameTick.Steps is [_, { Action: WorkflowAction.Tap, Valid: true }] &&
            sameTick.ErrorKey == "FlowRecordingFull", "Overflow left an orphan wait or an invalid coordinate");
        var overlong = new WorkflowRecorder(30);
        overlong.Sample("down", 0.1, 0.2, 0);
        overlong.Sample("up", 0.1, 0.2, 10001);
        InteractionAssert(!overlong.Pressed && overlong.Steps.Count == 0 && overlong.ErrorKey == "FlowRecordingTooLong",
            "An overlong contact leaked into the draft");

        var sessions = new WorkflowSessions();
        var live = true;
        var startCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdCapture = false;
        var sent = new List<string>();
        WorkflowSource Source() => new("Phone", () =>
        {
            if (Volatile.Read(ref holdCapture))
            {
                startCapture.TrySetResult();
                unblock.Task.Wait(TimeSpan.FromSeconds(10));
            }
            return frame;
        }, () => live, (_, _) => new("phone", () => live, (action, _, _, _) =>
        {
            sent.Add(action);
            return Task.CompletedTask;
        }, (x, y) => (x, y)), PhysicalId: "shared-phone");
        var library = new WorkflowLibrary(Path.Combine(output, Guid.NewGuid().ToString("N"), "edge.json"));
        var original = new SavedWorkflow(Guid.NewGuid(), "Shared",
            new([new(WorkflowAction.Tap, "10,20")], 15, 0, 0, 1, 1), false, "", []);
        library.Save(original);
        OcrWorkflowWindow Open() => new(Source, library: library, save: library.Save, sessions: sessions);
        var first = Open();
        var second = Open();
        first.Show();
        second.Show();
        try
        {
            first.NewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            second.NewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => first.CanTest && second.CanTest);
            Volatile.Write(ref holdCapture, true);
            second.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => startCapture.Task.IsCompleted);
            var pendingShortcut = second.RunSavedAsync(original);
            second.StopCurrent();
            Volatile.Write(ref holdCapture, false);
            unblock.TrySetResult();
            wait(() => pendingShortcut.IsCompleted);
            InteractionAssert(sent.Count == 0, "A shortcut waiting for a refresh ran after Stop");
            second.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => second.CanTest);
            startCapture = new(TaskCreationOptions.RunContinuationsAsynchronously);
            unblock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            KeyboardCall(first, "UseDraft", original.Plan, original);
            KeyboardCall(second, "UseDraft", original.Plan, original);
            first.RecordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => first.Surface.IsHitTestVisible && sessions.Recording("phone"));
            var blocked = second.RunAsync(null);
            wait(() => blocked.IsCompleted);
            InteractionAssert(sent.Count == 0 && second.Status.Text.Contains(LocalizationService.Get("FlowDeviceBusy")),
                "Two editors acquired the same physical phone");
            KeyboardCall(first, "RecordEditorPoint", "down", 0.2, 0.5);
            Volatile.Write(ref holdCapture, true);
            wait(() => startCapture.Task.IsCompleted);
            first.StopCurrent();
            InteractionAssert(sent.SequenceEqual(["down", "up"]), "Stop waited for a blocked screenshot before releasing");
            wait(() => first.CanTest);
            InteractionAssert(!unblock.Task.IsCompleted && first.Draft.Steps.SequenceEqual(original.Plan.Steps),
                "A cancelled gesture was saved or a blocked screenshot held the editor");
            Volatile.Write(ref holdCapture, false);
            unblock.TrySetResult();
            first.RecordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => first.Surface.IsHitTestVisible && sessions.Recording("phone"));
            sessions.Input("phone", "down", 0.6, 0.7);
            sessions.Input("phone", "up", 0.6, 0.7);
            live = false;
            KeyboardCall(first, "CheckSource");
            wait(() => first.RecordButton.IsEnabled);
            InteractionAssert(first.Draft.Steps.Length == 2 && !first.Run.IsEnabled && first.Preview.Source == null &&
                first.Status.Text == LocalizationService.Get("FlowChanged") && !sessions.Recording("phone"),
                "Disconnect lost completed gestures or displayed success");
            first.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            InteractionAssert(library.Load().Single().Plan.Steps.SequenceEqual(first.Draft.Steps), "Recorded steps did not save");
            KeyboardCall(second, "LoadLibrary");
            second.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            InteractionAssert(second.Status.Text == LocalizationService.Get("FlowLibraryChanged") &&
                library.Load().Single().Plan.Steps.Length == 2, "A stale editor overwrote a newer recording");
            live = true;
            var stale = second.RunSavedAsync(original);
            wait(() => stale.IsCompleted);
            InteractionAssert(second.Status.Text.Contains(LocalizationService.Get("FlowLibraryChanged")) &&
                sent.Count == 2, "Queued stale steps were executed");
            second.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => second.CanTest);
            second.RecordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            wait(() => second.Surface.IsHitTestVisible && sessions.Recording("phone"));
            KeyboardCall(second, "RecordEditorPoint", "down", 0.2, 0.5);
            second.Close();
            wait(() => !sessions.Recording("phone"));
            InteractionAssert(sent.SequenceEqual(["down", "up", "down", "up"]), "Closing the editor leaked a touch");
        }
        finally
        {
            unblock.TrySetResult();
            first.Close();
            if (second.IsVisible) second.Close();
        }
    }
}
