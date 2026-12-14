using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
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
        try
        {
            ApplyTheme(typeof(App).Assembly, AppTheme.Light);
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

            var captures = new List<string>();
            var available = true;
            var swipePackets = new List<(string Action, double X, double Y)>();
            WorkflowSource PreviewSource(string id) => new(id, () =>
            {
                captures.Add(id);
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
            Wait(() => pinned.CanTest);
            KeyboardCall(pinned, "UseDraft", persisted.Plan, persisted);
            Wait(() => pinned.CanTest);
            InteractionAssert(pinned.DeviceLabel.Text.StartsWith("a ") && pinned.ProfileLabel.Text == persisted.Name,
                "Saved profile did not preview the first selected phone or was marked unsaved");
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
            KeyboardCall(multi, "UseDraft", persisted.Plan, persisted);
            Render(multi, "workflow-saved");
            var parallel = multi.RunSavedAsync(persisted);
            Wait(() => sends.Count == 2);
            InteractionAssert(!parallel.IsCompleted && sends.All(item => item.Action == WorkflowAction.VolumeUp),
                "Targets ran serially or steps ran out of order");
            release.TrySetResult();
            Wait(() => parallel.IsCompleted);
            InteractionAssert(sends.Where(item => item.Device == "a").Select(item => item.Action).SequenceEqual(
                    [WorkflowAction.VolumeUp, WorkflowAction.VolumeDown, WorkflowAction.Home]) &&
                sends.Where(item => item.Device == "b").Select(item => item.Action).SequenceEqual(
                    [WorkflowAction.VolumeUp, WorkflowAction.VolumeDown]) &&
                multi.Status.Text.Contains("iPhone A") && multi.Status.Text.Contains("iPhone B") &&
                multi.Status.Text.Contains(LocalizationService.Get("FlowDone")) && multi.Status.Text.Contains(LocalizationService.Get("FlowChanged")),
                "A failed target affected the other workflow or the result omitted a device");
            Render(multi, "workflow-batch");
            multi.Close();
            Console.WriteLine("PASS migration, game picker/pause, LAN pairing/upload/expiry/restart, offline editing, OCR, reorder, confirmation, cancel, device change, saved profiles, nested calls, and parallel devices");
            return 0;
        }
        finally { app.Shutdown(); }
    }
}
