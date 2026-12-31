using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Markers;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static Button RowButton(MarkerPanel panel, string name, int? index = null)
    {
        panel.UpdateLayout();
        var item = (ListBoxItem)panel.MarkerList.ItemContainerGenerator.ContainerFromIndex(index ?? panel.MarkerList.SelectedIndex);
        return FindVisualDescendants<Button>(item).Single(button => button.Name == name && button.IsVisible);
    }

    private static void ClickKeyField(TextBox field)
    {
        field.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
    }

    private static TextBox RowKey(MarkerPanel panel)
    {
        panel.UpdateLayout();
        var item = (ListBoxItem)panel.MarkerList.ItemContainerGenerator.ContainerFromIndex(panel.MarkerList.SelectedIndex);
        return FindVisualDescendants<TextBox>(item).Single(box => box.Name == "KeyField");
    }

    private static void FocusRowKey(MarkerPanel panel)
    {
        var field = RowKey(panel);
        ClickKeyField(field);
        InteractionAssert(panel.IsRecording && !panel.Pending.IsVisible && field.Text == LocalizationService.Get("MappingListening"),
            "Rebinding should use the selected key field in place.");
    }

    private static void SelectKeyAction(Button source, string resource)
    {
        source.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var menu = source.ContextMenu!;
        var option = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, LocalizationService.Get(resource)));
        menu.IsOpen = false;
        option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static void PlaceGuide(MarkerPanel panel, MappingCanvas overlay, double x, double y)
    {
        panel.AddMappingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var point = new Point(x * overlay.ActualWidth, y * overlay.ActualHeight);
        overlay.PointerDown(point, 100);
        overlay.PointerUp(point, 180);
        InteractionAssert(panel.FindName("GuideButton") == null && !panel.IsRecording && !panel.Pending.IsVisible &&
            RowKey(panel).Text == overlay.Markers.Last().Label, "A guide should be saved immediately with an empty field.");
        var item = overlay.Markers.Last();
        InteractionAssert(!item.Linked && Math.Abs(item.XRatio - x) < .0001 && Math.Abs(item.YRatio - y) < .0001 &&
            !panel.Pending.IsVisible, "Visual-only placement lost the chosen point or left capture active.");
    }

    private static void VerifyGuideRotation(ProfileStore store)
    {
        var original = new MappingPreviewSurface(1, 1, "A", 42, 1080, 1920, 0, 0, 0, false, false);
        foreach (var action in new[] { MappedTouchAction.Tap, MappedTouchAction.Swipe, MappedTouchAction.SwipeRight })
        {
            var entry = new KeyboardMappingEntry { X = .2, Y = .3, EndX = .6, EndY = .3, Distance = .4,
                Action = action, DurationMs = 240, DeviceCoordinates = true, Key = MappingTestKey };
            var state = new KeyboardMappingSettings { Mappings = [entry] };
            var manager = new KeyboardMappingWindow(state, next => { state = next.Clone(); return null; },
                _ => null, _ => null, () => { }, () => "MappingOff", previewSurface: () => original);
            try
            {
                var profile = manager.Profiles.Current;
                MappingMarkers.Project(profile, state, original);
                InteractionAssert(manager.KeepGuide(profile.Markers.Single()) == null && state.Mappings.Count == 0,
                    "Clearing should remove the active mapping.");
                var loaded = store.Load(JsonSerializer.Deserialize<KeyboardMappingSettings>(JsonSerializer.Serialize(state))!).Current;
                var guide = loaded.Markers.Single();
                foreach (int rotation in new[] { 1, 2, 3, 0 })
                {
                    var surface = original with { Rotation = rotation, ReverseX = rotation == 2, ReverseY = rotation == 3 };
                    MappingMarkers.Project(loaded, state, surface);
                    var expected = surface.ToPreview(entry.X, entry.Y);
                    var draft = guide.Draft(surface);
                    InteractionAssert(!guide.Linked && draft.Key == null && Math.Abs(guide.XRatio - expected.X) < .00001 &&
                        Math.Abs(guide.YRatio - expected.Y) < .00001 && draft.X == entry.X && draft.Y == entry.Y &&
                        draft.Action == action && (!entry.IsSwipe || draft.EndPoint == entry.EndPoint && draft.DurationMs == 240),
                        $"Changed device coordinates after clearing and rotation {rotation} for {action}");
                }
                guide.XRatio += .1f;
                MappingMarkers.ApplyPositions(state, loaded.Markers, original);
                var moved = guide.Draft(original);
                InteractionAssert(Math.Abs(moved.X - .3) < .00001 && (!entry.IsSwipe || Math.Abs(moved.EndX - .7) < .00001),
                    "Moving an unbound point lost the device path.");
            }
            finally { manager.Close(); }
        }
    }

    private static int RunMarkerTests(string output)
    {
        var path = Directory.CreateDirectory(Path.Combine(output, Guid.NewGuid().ToString("N"))).FullName;
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        LocalizationService.Initialize("zh-CN");
        SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(path, "settings.json")));
        var owner = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        SetKeyboardField(owner, "_markerDirectory", path);
        static void Pump() => AdvanceDispatcher(TimeSpan.FromMilliseconds(280));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Render(FrameworkElement element, string file)
        {
            element.UpdateLayout();
            var image = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * 1.5),
                (int)Math.Ceiling(element.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
            {
                var rect = new Rect(element.RenderSize);
                if (file is "guides-dark.png" or "sidebar.png" or "idle-dark.png" or "keys-dark.png" or "options-dark.png" or "capture-dark.png" or "entry.png" or "style.png" or "toolbar.png" or "shortcuts.png")
                    context.DrawRectangle((Brush)app.FindResource("WindowBackgroundBrush"), null, rect);
                context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.Fill }, null, rect);
            }
            image.Render(drawing);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var stream = File.Create(Path.Combine(output, file));
            png.Save(stream);
        }
        try
        {
            var a = new WindowChoice(10, 10, "A", 1, "Mirror");
            var b = new WindowChoice(20, 20, "B", 2, "Mirror");
            var mainB = b with { Handle = 21 };
            var nextA = a with { Handle = 30, Root = 30, Session = 3 };
            InteractionAssert(MarkerPanel.ChooseTarget([b], "A", true) == null &&
                MarkerPanel.ChooseTarget([mainB], "A", true) == null &&
                MarkerPanel.ChooseTarget([b, nextA], "A", true) == nextA &&
                MarkerPanel.ChooseTarget([a, b], null, false) == null, "Markers moved to a different phone.");
            var store = new ProfileStore(Path.Combine(path, "profiles"));
            var lib = store.Load(new());
            InteractionAssert(lib.Profiles.Count == 0, "A new installation should not contain a generated layout.");
            var stale = store.Load(new KeyboardMappingSettings { Mappings = [MappingEntry()] });
            InteractionAssert(stale.Profiles.Count == 1 && stale.Current.Controls!.Mappings.Length == 1,
                "Legacy bindings must not disappear behind an empty library.");
            var pack = ProfileStore.Parse("""{"profiles":[{"name":"A","markers":[{"type":"JOYSTICK"}]},{"name":"A"}]}""");
            foreach (var profile in pack) lib.Add(profile);
            InteractionAssert(lib.Profiles.Count == 2 && lib.Profiles[1].Name == "A (2)", "Import overwrote a layout.");
            lib.ActiveId = pack[0].Id;
            var duplicate = lib.Current.Copy();
            duplicate.Markers[0].Id = Guid.NewGuid().ToString();
            lib.Add(duplicate);
            InteractionAssert(lib.Current.Markers[0].Id != pack[0].Markers[0].Id, "Duplicate shares marker identity.");
            lib.Shortcuts = lib.Shortcuts.Assign(MarkerAction.Delete, Key.X);
            var roundtrip = new KeyboardMappingSettings { ProfileLibrary = ProfileStore.Snapshot(lib) };
            var restored = store.Load(JsonSerializer.Deserialize<KeyboardMappingSettings>(JsonSerializer.Serialize(roundtrip))!);
            InteractionAssert(restored.Shortcuts.Delete == "X", "Shortcut lost on reload.");
            var loaded = ProfileStore.Parse(JsonSerializer.Serialize(lib, ProfileStore.Json));
            InteractionAssert(loaded.Count == 3, "Export lost profiles.");
            var fixture = new KeyboardMappingSettings { Mappings = [MappingEntry()], Game = new() { Enabled = true } };
            var surface = new MappingPreviewSurface(1, 1, "A", 42, 1200, 800, 1, 0, 0, true, false);
            fixture.Mappings[0] = fixture.Mappings[0] with { X = .23, Y = .65, DeviceCoordinates = true };
            GameProfile linked = new();
            MappingMarkers.Project(linked, fixture, surface);
            InteractionAssert(linked.Markers.Count == 3 && linked.Markers[0].BindingId == fixture.Mappings[0].Id, "Missing generated markers.");
            linked.Markers[0].XRatio = .31f;
            linked.Markers[0].YRatio = .61f;
            linked.Markers[1].XRatio = .2f;
            var location = surface.ToDevice(.31, .61);
            InteractionAssert(MappingMarkers.ApplyPositions(fixture, linked.Markers, surface) == null &&
                Math.Abs(fixture.Mappings[0].X - location.X) < .00001 &&
                Math.Abs(fixture.Mappings[0].Y - location.Y) < .00001 && fixture.Game.StickX == 20,
                "Moving a bound marker lost orientation or failed to move the joystick.");
            VerifyGuideRotation(store);
            var prior = new GameProfile { Name = "Legacy", Markers = [new Marker { Label = "Old" }] };
            LibraryFile.Write(store.LibraryPath, JsonSerializer.SerializeToUtf8Bytes(new ProfileLibrary { Profiles = [prior] }, ProfileStore.Json));
            InteractionAssert(store.Load(fixture).Current.Markers.Single().Label == "Old", "Legacy markers were lost.");
            var defaults = new UpdateSettingsStore(Path.Combine(path, "new.json")).Load(false);
            InteractionAssert(!defaults.UsbAutoMirroring && !defaults.UsbAutoPreview &&
                !defaults.BluetoothMouseReverseHorizontal && !defaults.BluetoothMouseReverseVertical &&
                !PreviewToolbarSettings.DefaultItems.Contains("QuickMarkersButton"), "Marker feature changed defaults.");
            Console.WriteLine("PASS identity, imports, shortcuts, conflicts and defaults");

            owner.Width = 1360;
            KeyboardCall(owner, "SetSettingsPanelVisible", true);
            ((RadioButton)owner.FindName("ControlSettingsTab")).IsChecked = true;
            app.RefreshInterfaceDescriptionVisibility(false);
            Pump();
            var entry = (Button)owner.FindName("OpenKeyboardMappingButton");
            entry.BringIntoView();
            Pump();
            InteractionAssert(entry.IsVisible && entry.Command != null, "Missing settings entry.");
            SaveWindowRender(owner, Path.Combine(output, "workspace.png"));
            Render((FrameworkElement)((FrameworkElement)entry.Parent).Parent, "entry.png");
            owner.ApplyPreviewToolbar(new PreviewToolbarSettings { Items = [.. PreviewToolbarSettings.DefaultItems, "QuickMarkersButton"] });
            Pump();
            var toolbar = (Button)owner.FindName("QuickMarkersButton");
            InteractionAssert(toolbar.IsVisible && toolbar.Command != null, "Marker toolbar action did not appear.");
            Render((FrameworkElement)owner.FindName("PreviewQuickActions"), "toolbar.png");
            entry.Command!.Execute(null);
            Pump();
            var manager = (KeyboardMappingWindow)KeyboardField(owner, "_mappingWindow");
            // This rendering suite drives recording with deterministic key packets.
            // Keep unrelated physical input out of the screenshots and fixtures.
            var testCapture = new KeyboardMappingCapture();
            SetKeyboardField(manager, "_beginCapture", (Func<Action<MappedKey>, string?>)(callback =>
            {
                testCapture.Begin(callback, onPress: manager.IsQuickRecording);
                return null;
            }));
            SetKeyboardField(manager, "_endCapture", (Action)testCapture.Cancel);
            var panel = (MarkerPanel)manager.MarkerHost.Content;
            var overlay = (MappingCanvas)KeyboardField(panel, "_overlay");
            var sidebar = (Border)owner.FindName("MappingSidebar");
            var settings = (Border)owner.FindName("ControlPanelContent");
            var previewArea = (Border)owner.FindName("PreviewPanel");
            InteractionAssert(manager.ProfilePage.IsVisible && manager.EmptyLibrary.IsVisible && manager.AddProfileButton.IsVisible &&
                !manager.ProfileSearch.IsVisible && !panel.IsVisible && !overlay.IsVisible && !manager.IsEditing &&
                manager.Profiles.Profiles.Count == 0 && app.UpdateSettings.KeyboardMapping.ProfileLibrary == null,
                "Mapping entry must open an empty library without taking over the preview or saving a placeholder.");
            ThemeService.Apply(AppTheme.Light);
            Pump();
            SaveWindowRender(owner, Path.Combine(output, "first-open.png"));
            foreach (var language in new[] { "en-US", "es-ES", "ja-JP", "zh-TW", "zh-HK", "zh-CN" })
            {
                LocalizationService.SetLanguage(language);
                app.RefreshInterfaceDescriptionVisibility(true);
                DrainDispatcher();
                InteractionAssert(manager.EmptyTitle.Text == LocalizationService.Get("MappingLibraryEmpty") &&
                    !manager.EmptyHelp.IsVisible && manager.AddProfileButton.IsVisible && manager.CloseLibrary.IsVisible,
                    "Library prompt or required controls failed " + language);
                app.RefreshInterfaceDescriptionVisibility(false);
            }
            app.IsUiPreviewMode = false;
            Click(manager.AddProfileButton);
            Pump();
            InteractionAssert(manager.Profiles.Profiles.Count == 1 && manager.Workspace.IsVisible &&
                !manager.ProfilePage.IsVisible && !manager.NamePage.IsVisible && !app.UpdateSettings.KeyboardMapping.Enabled,
                "New must create one paused profile and enter the editor immediately. " + manager.ProfileError.Text);
            Click(manager.RenameCurrent);
            Pump();
            manager.NameInput.Text = "   ";
            Click(manager.ConfirmName);
            InteractionAssert(manager.NamePage.IsVisible && manager.NameError.Text.Length > 0, "Invalid name accepted.");
            manager.NameInput.Text = "横屏练习";
            Click(manager.ConfirmName);
            Pump();
            InteractionAssert(manager.Profiles.Current.Name == "横屏练习" && !manager.NamePage.IsVisible,
                "Inline rename failed.");
            InteractionAssert(manager.IsDocked && !manager.IsVisible && panel.IsVisible && !settings.IsVisible &&
                sidebar.IsVisible && sidebar.ActualWidth == settings.ActualWidth &&
                sidebar.PointToScreen(new Point()).X >= previewArea.PointToScreen(new Point(previewArea.ActualWidth, 0)).X - 1 &&
                owner.FindName("OpenMarkersButton") == null, "Editor must replace only the settings area.");
            InteractionAssert(panel.AddMappingButton.IsVisible && manager.RuntimeStatus.Visibility == Visibility.Collapsed &&
                !manager.PickStick.IsVisible && !panel.ShowBox.IsVisible && !manager.SuppressBox.IsVisible &&
                manager.OptionsButton.IsVisible && manager.EnabledBox.IsVisible && overlay.IsVisible &&
                panel.IsEditingMarkers && !app.UpdateSettings.KeyboardMapping.Enabled, "Missing preview or core actions.");
            SaveWindowRender(owner, Path.Combine(output, "mapping.png"));
            var floating = new ProjectionSettingsWindow((MainViewModel)owner.DataContext,
                () => Task.CompletedTask, () => Task.CompletedTask, () => Task.CompletedTask,
                () => Task.CompletedTask, () => { }, previewOnly: true) { Owner = owner };
            floating.Show();
            ((RadioButton)floating.FindName("ControlSettingsTab")).IsChecked = true;
            Pump();
            var floatingEntry = (Button)floating.FindName("OpenKeyboardMappingButton");
            floatingEntry.BringIntoView();
            Pump();
            InteractionAssert(floatingEntry.IsVisible && floatingEntry.Command != null, "Missing standalone settings action.");
            SaveWindowRender(floating, Path.Combine(output, "standalone.png"));
            floatingEntry.Command!.Execute(null);
            toolbar.Command!.Execute(null);
            Pump();
            InteractionAssert(app.Windows.OfType<KeyboardMappingWindow>().Single() == manager && manager.MappingRoot.IsVisible && manager.MarkerHost.Content == panel && floating.FindName("OpenMarkersButton") == null, "Each entry must share the same editor.");
            floating.Close();
            foreach (var lang in new[] { "en-US", "ja-JP", "es-ES", "zh-HK", "zh-TW", "zh-CN" })
            {
                LocalizationService.SetLanguage(lang);
                DrainDispatcher();
                InteractionAssert(manager.PageTitle.Text == LocalizationService.Get("MappingTitle") &&
                    manager.OptionsButton.IsVisible && AutomationProperties.GetName(manager.OptionsButton).Contains("WASD") &&
                    panel.EditHelp.Text == LocalizationService.Get("MappingQuickHint") &&
                    panel.ShortcutHelp.Contains("Ctrl+Z"), "Missing translation " + lang);
                InteractionAssert(manager.MappingScroll.ScrollableWidth < 1, "Narrow sidebar overflow " + lang);
                Click(manager.OptionsButton);
                app.RefreshInterfaceDescriptionVisibility(true);
                DrainDispatcher();
                InteractionAssert(manager.OptionsTitle.Text == LocalizationService.Get("MappingOptions") &&
                    manager.BackToKeys.IsVisible && !panel.KeysPage.IsVisible && panel.ShowBox.IsVisible &&
                    manager.PickStick.IsVisible && manager.PickLook.IsVisible && manager.SuppressBox.IsVisible &&
                    !manager.GameHint.IsVisible && overlay.IsVisible, "Incomplete profile settings " + lang);
                app.RefreshInterfaceDescriptionVisibility(false);
                DrainDispatcher();
                InteractionAssert(manager.GameHint.IsVisible && manager.MappingScroll.ScrollableWidth < 1, "Hidden help or overflow " + lang);
                Click(manager.BackToKeys);
            }
            app.IsUiPreviewMode = false;
            void Place(double x, double y, int vk, int scan, double dx = 0, double dy = 0)
            {
                var point = new Point(x * overlay.ActualWidth, y * overlay.ActualHeight);
                overlay.PointerDown(point, 100);
                overlay.PointerUp(point + new Vector(dx * overlay.ActualWidth, dy * overlay.ActualHeight), 350);
                var capture = testCapture;
                app.RefreshInterfaceDescriptionVisibility(true);
                var field = RowKey(panel);
                var saved = new ProfileStore(path).Load(app.UpdateSettings.KeyboardMapping).Current.Markers.Last();
                InteractionAssert(!saved.Linked && saved.Id == overlay.Markers.Last().Id &&
                    (dx == 0 || saved.Draft(null) is { IsSwipe: true, DurationMs: 250 }),
                    "The marker or swipe did not persist before key capture.");
                InteractionAssert(!panel.EditHelp.IsVisible && !panel.Pending.IsVisible && field.IsVisible &&
                    !capture.Waiting && field.Text == saved.Label && AutomationProperties.GetName(field).Contains(saved.Label),
                    "Placing a point must leave keyboard input alone until the field receives focus.");
                app.RefreshInterfaceDescriptionVisibility(false);
                ClickKeyField(field);
                InteractionAssert(capture.Waiting && panel.IsRecording && field.Text == LocalizationService.Get("MappingListening"),
                    "Focusing the key field did not start recording. " + field.Text);
                var key = new MappedKey(vk, scan, false);
                capture.Process(key, true, true, a => a());
                InteractionAssert(!capture.Waiting && !panel.IsRecording && capture.HasHeldKeys,
                    "A key press must complete the assignment immediately.");
                InteractionAssert(capture.Process(key, true, true, a => a()) && capture.Process(key, false, true, a => a()) &&
                    !capture.HasHeldKeys, "Key repeat or release escaped capture.");
                Pump();
            }
            InteractionAssert(panel.FindName("ShapeButtons") == null && panel.FindName("AddCircle") == null,
                "A second creation path is still visible.");
            Click(panel.AddMappingButton);
            Pump();
            Place(.2, .72, 0x45, 0x12);
            Place(.45, .33, 27, 1);
            InteractionAssert(overlay.Markers.Count == 2 && !overlay.Markers.Last().Linked && manager.Rows.Count == 1,
                "Escape should leave the new point as a label.");
            overlay.Undo();
            Place(.48, .43, 0x45, 0x12);
            InteractionAssert(manager.Rows.Count == 1 && panel.StatusText.Text == LocalizationService.Get("MappingDuplicate"),
                "Cancel or duplicate replaced a previous binding.");
            InteractionAssert(!panel.Pending.IsVisible && !panel.IsRecording && !overlay.Markers.Last().Linked, "Duplicate lost the selected position.");
            ClickKeyField(RowKey(panel));
            InteractionAssert(testCapture.Waiting, "Failed to retry in the same key field.");
            testCapture.Process(new MappedKey(27, 1, false), true, true, a => a());
            testCapture.Process(new MappedKey(27, 1, false), false, true, a => a());
            InteractionAssert(!panel.Pending.IsVisible && !testCapture.Waiting && !overlay.Markers.Last().Linked,
                "Esc did not leave a guide.");
            overlay.Undo();
            Click(panel.AddMappingButton);
            Place(.55, .72, 0x52, 0x13, .25, -.36);
            InteractionAssert(manager.Rows.Count == 2 && manager.Rows[1].Entry is { Action: MappedTouchAction.Swipe, DurationMs: 250 } swipe &&
                Math.Abs(swipe.EndX - .8) < .001 && Math.Abs(swipe.EndY - .36) < .001 &&
                !app.UpdateSettings.KeyboardMapping.Enabled, "Quick swipe did not preserve the path or defaults.");
            var afterCreate = new ProfileStore(path).Load(app.UpdateSettings.KeyboardMapping);
            InteractionAssert(afterCreate.Current.Markers.Count == 2 && afterCreate.Current.UseMarkerStyles &&
                afterCreate.Current.Markers.Last().Id == overlay.Markers.Last().Id, "A new point was not saved with its binding.");
            SaveWindowRender(owner, Path.Combine(output, "bindings.png"));
            Render(sidebar, "sidebar.png");
            SelectKeyAction(RowButton(panel, "RowMenu"), "MarkerAppearance");
            Pump();
            var style = (MarkerEditorWindow)KeyboardField(panel, "_editor");
            InteractionAssert(!style.IsVisible && manager.DetailHost.IsVisible && style.DoneButton.IsVisible && overlay.IsVisible,
                "Style editor covered preview.");
            SaveWindowRender(owner, Path.Combine(output, "style-sidebar.png"));
            Click(style.CancelButton);
            Pump();
            InteractionAssert(!manager.DetailHost.IsVisible && panel.IsEnabled, "Style editing did not restore the list.");
            FocusRowKey(panel);
            var rekey = testCapture;
            var replacement = new MappedKey(0x54, 0x14, false);
            rekey.Process(replacement, true, true, a => a());
            rekey.Process(replacement, false, true, a => a());
            Pump();
            InteractionAssert(manager.Rows.Count == 2 && manager.Rows[1].Entry.Key == replacement &&
                manager.Rows[1].Entry.Action == MappedTouchAction.Swipe, "Rebinding lost the swipe.");
            var same = overlay.Markers.Last().Id;
            SelectKeyAction(RowButton(panel, "ActionButton"), "MappingActionDoubleTap");
            Pump();
            InteractionAssert(manager.Rows[1].Entry.Action == MappedTouchAction.DoubleTap && overlay.Markers.Last().Id == same,
                "Changing the action created a duplicate.");
            SelectKeyAction(RowButton(panel, "RowMenu"), "MappingClearKey");
            Pump();
            InteractionAssert(overlay.Markers.Count == 2 && overlay.Markers.Last().Id == same &&
                !overlay.Markers.Last().Linked && manager.Rows.Count == 1 && overlay.Markers.Last().Label == "T",
                "Converting to visual only lost the label or left a live mapping.");
            SaveWindowRender(owner, Path.Combine(output, "label.png"));
            FocusRowKey(panel);
            var alternate = new MappedKey(0x51, 0x10, false);
            rekey.Process(alternate, true, true, a => a());
            rekey.Process(alternate, false, true, a => a());
            Pump();
            var clear = FindVisualDescendants<Button>(panel.MarkerList).Single(b => b.Name == "ClearKeyButton" &&
                b.DataContext is MarkerListRow { Id: var id } && id == same);
            var keyField = RowKey(panel);
            if (WindowDragGetCursorPos(out var originalPointer))
            {
                var centre = keyField.PointToScreen(new Point(keyField.ActualWidth / 2, keyField.ActualHeight / 2));
                try
                {
                    MappingSetCursorPos((int)centre.X, (int)centre.Y);
                    Pump();
                    InteractionAssert(clear.IsVisible && AutomationProperties.GetName(clear).Contains("Q"),
                        "Hover did not reveal a named clear action.");
                    SaveWindowRender(owner, Path.Combine(output, "clear-hover.png"));
                    Click(clear);
                }
                finally { MappingSetCursorPos(originalPointer.X, originalPointer.Y); }
            }
            else Click(clear);
            Pump();
            InteractionAssert(overlay.Markers.Last().Label == "Q" && RowKey(panel).Text == "Q" &&
                !overlay.Markers.Last().Linked && manager.Rows.Count == 1, "Clearing Q resurrected the previous T label.");
            FocusRowKey(panel);
            rekey.Process(replacement, true, true, a => a());
            rekey.Process(replacement, false, true, a => a());
            Pump();
            InteractionAssert(overlay.Markers.Count == 2 && overlay.Markers.Last().Id == same &&
                overlay.Markers.Last().Linked && manager.Rows.Count == 2 && manager.Rows.Last().Entry.Action == MappedTouchAction.DoubleTap,
                "Rebinding created a second point or forgot the gesture.");
            SelectKeyAction(RowButton(panel, "ActionButton"), "MappingActionSwipe");
            var from = new Point(.55 * overlay.ActualWidth, .72 * overlay.ActualHeight);
            overlay.PointerDown(from, 500);
            overlay.PointerUp(new Point(.8 * overlay.ActualWidth, .36 * overlay.ActualHeight), 750);
            Pump();
            InteractionAssert(manager.Rows.Last().Entry.IsSwipe && overlay.Markers.Last().Id == same,
                "Re-recording did not update the same point.");
            Click(manager.OptionsButton);
            Pump();
            Click(manager.PickStick);
            var midpoint = new Point(overlay.ActualWidth / 2, overlay.ActualHeight / 2);
            overlay.PointerDown(midpoint, 100);
            overlay.PointerUp(midpoint, 110);
            InteractionAssert(manager.CurrentMapping.Game is { Enabled: false, StickX: 50, StickY: 50 },
                "Offline center placement failed or enabled input.");
            Click(manager.BackToKeys);
            Pump();
            panel.MarkerList.SelectedIndex = 0;
            SelectKeyAction(RowButton(panel, "ActionButton"), "MappingMore");
            Pump();
            var advanced = (KeyboardMappingEditorWindow)KeyboardField(manager, "_editor");
            InteractionAssert(!advanced.IsVisible && advanced.EditorRoot.IsVisible && !overlay.IsEnabled,
                "The gesture editor must stay in the sidebar and guard against unrelated edits.");
            WizardNext(advanced);
            Pump();
            SaveWindowRender(owner, Path.Combine(output, "gesture-sidebar.png"));
            advanced.Close();
            Pump();
            InteractionAssert(overlay.IsEnabled && !manager.DetailHost.IsVisible, "Advanced editor did not release the preview.");
            Click(manager.OptionsButton);
            Click(panel.ShortcutButton);
            Pump();
            var shortcutsPage = (ShortcutWindow)KeyboardField(panel, "_shortcutEditor");
            InteractionAssert(!shortcutsPage.IsVisible && shortcutsPage.KeysPanel.IsVisible &&
                !overlay.IsEnabled, "Shortcut editor must use sidebar.");
            Click(shortcutsPage.ApplyButton);
            Pump();
            InteractionAssert(overlay.IsEnabled && !manager.DetailHost.IsVisible, "Shortcut editor did not release input.");
            Click(manager.BackToKeys);
            Click(manager.ProfileButton);
            Pump();
            InteractionAssert(!overlay.IsVisible && manager.ProfilePage.IsVisible, "Library must suspend editing.");
            SaveWindowRender(owner, Path.Combine(output, "library.png"));
            Click(FindVisualDescendants<Button>(manager.ProfileItems).Single(b => Equals(b.Content, LocalizationService.Get("MappingEdit"))));
            Pump();
            InteractionAssert(overlay.IsVisible, "Returning to the editor did not resume the preview.");
            foreach (var action in new[] { "Tap", "Swipe", "LongPress", "HoldUntilRelease" })
            {
                SelectKeyAction(panel.GestureMenuButton, "MappingAction" + action);
                InteractionAssert(panel.Pending.IsVisible && !panel.GestureChoices.IsVisible && overlay.Picking,
                    "The selected gesture did not prompt for a target.");
                panel.FinishPick();
                InteractionAssert(!panel.Pending.IsVisible && panel.GestureChoices.IsVisible && !overlay.Picking,
                    "Cancelling placement failed to restore gesture choices.");
            }
            SelectKeyAction(panel.GestureMenuButton, "MappingActionDoubleTap");
            Pump();
            InteractionAssert(panel.Pending.IsVisible && overlay.Picking, "Guided placement was not started.");
            SaveWindowRender(owner, Path.Combine(output, "choose-gesture.png"));
            Place(.37, .25, 0x47, 0x22);
            InteractionAssert(manager.Rows.Count == 3 && manager.Rows.Last().Entry.Action == MappedTouchAction.DoubleTap,
                "Gesture selection was not applied.");
            ThemeService.Apply(AppTheme.Dark);
            Pump();
            InteractionAssert(manager.MappingScroll.ScrollableHeight < 1 && !manager.PausedBindings.IsVisible &&
                !FindVisualDescendants<CheckBox>(panel.MarkerList).Any(), "Redundant switches or status in the default editor.");
            SaveWindowRender(owner, Path.Combine(output, "dark-editor.png"));
            Render(sidebar, "keys-dark.png");
            SelectKeyAction(RowButton(panel, "RowMenu", 1), "MappingDeactivate");
            Pump();
            InteractionAssert(!manager.Rows[1].Enabled && manager.Rows[0].Enabled && !manager.CurrentMapping.Enabled,
                "Row menu disabled the wrong binding or changed the master switch.");
            SelectKeyAction(RowButton(panel, "RowMenu", 1), "MappingActivate");
            Click(manager.OptionsButton);
            Pump();
            Render(sidebar, "options-dark.png");
            Click(manager.BackToKeys);
            Pump();
            InteractionAssert(manager.Rows[1].Enabled && overlay.IsVisible && panel.MarkerList.SelectedIndex == 1,
                "Settings navigation lost the selection or input state.");
            overlay.PointerDown(midpoint, 200);
            overlay.PointerUp(midpoint, 240);
            InteractionAssert(!rekey.Waiting && !panel.Pending.IsVisible && panel.MarkerList.IsVisible &&
                RowKey(panel).IsVisible && overlay.Markers.Count == 4 && !overlay.Markers.Last().Linked,
                "A new guide should appear immediately in the same list.");
            Pump();
            Render(sidebar, "idle-dark.png");
            var guide = overlay.Markers.Last().Copy();
            guide.AutomaticLabel = false;
            guide.Label = "开火";
            overlay.ReplaceMarker(guide);
            overlay.AddGuide(new Point(.68, .23), new GuideGesture(MappedTouchAction.Swipe, .2, .04));
            var second = overlay.Markers.Last().Copy();
            second.Label = "跳跃";
            second.AutomaticLabel = false;
            overlay.ReplaceMarker(second);
            Pump();
            var fields = FindVisualDescendants<TextBox>(panel.MarkerList).Where(box => box.Name == "KeyField" && box.IsVisible).ToList();
            foreach (var title in new[] { "开火", "跳跃" })
                InteractionAssert(fields.Any(box => box.Text == title && AutomationProperties.GetName(box).Contains(title)),
                    "Missing distinct guide label " + title);
            SaveWindowRender(owner, Path.Combine(output, "named-guides.png"));
            Render(sidebar, "guides-dark.png");
            var longLabel = second.Copy();
            longLabel.Label = new string('X', 80);
            overlay.ReplaceMarker(longLabel);
            foreach (var language in new[] { "en-US", "es-ES", "ja-JP", "zh-TW", "zh-HK", "zh-CN" })
            {
                LocalizationService.SetLanguage(language);
                app.RefreshInterfaceDescriptionVisibility(true);
                DrainDispatcher();
                var named = RowKey(panel);
                InteractionAssert(named.Text == longLabel.Label && named.ActualHeight <= 48 &&
                    named.ToolTip.ToString()!.Contains(longLabel.Label) && !panel.EditHelp.IsVisible &&
                    FindVisualDescendants<TextBlock>(panel.MarkerList).Count(t => t.IsVisible &&
                        t.Text == LocalizationService.Get("ShortcutSettingsUnbound")) == 2,
                    "Hidden descriptions, long label or unbound state failed " + language);
                if (language == "es-ES") SaveWindowRender(owner, Path.Combine(output, "long-label-es.png"));
            }
            app.RefreshInterfaceDescriptionVisibility(false);
            overlay.Undo();
            overlay.Undo();
            overlay.Undo();
            overlay.SelectMarker(guide.Id);
            Pump();
            InteractionAssert(RowKey(panel).Foreground.ToString() == app.FindResource("MutedTextBrush").ToString(),
                "Idle capture did not follow the current theme.");
            ClickKeyField(RowKey(panel));
            Pump();
            InteractionAssert(rekey.Waiting && panel.MarkerList.IsVisible, "Recording hid the other keys.");
            SaveWindowRender(owner, Path.Combine(output, "pending.png"));
            Render(sidebar, "capture-dark.png");
            manager.SetRuntimeStatus("MappingWaiting");
            InteractionAssert(manager.RuntimeStatus.Text.Length == 0, "Capture displayed two instructions.");
            manager.SetRuntimeStatus("MappingOff");
            KeyboardCall(panel, "OwnerDeactivated", owner, EventArgs.Empty);
            InteractionAssert(!rekey.Waiting && !panel.Pending.IsVisible, "Leaving the editor retained recording.");
            InteractionAssert(overlay.Markers.Count == 4 && !overlay.Markers.Last().Linked, "Leaving the editor removed a guide.");
            ClickKeyField(RowKey(panel));
            InteractionAssert(rekey.Waiting, $"Could not restart recording after focus loss. Field visible={RowKey(panel).IsVisible}, focused={RowKey(panel).IsKeyboardFocused}, recording={panel.IsRecording}");
            Click(manager.OptionsButton);
            Pump();
            InteractionAssert(!rekey.Waiting && !panel.Pending.IsVisible && manager.GameBox.IsVisible,
                "Opening settings did not end recording.");
            Click(manager.BackToKeys);
            InteractionAssert(overlay.Markers.Count == 4 && !overlay.Markers.Last().Linked, "Changing pages removed a guide.");
            ClickKeyField(RowKey(panel));
            InteractionAssert(rekey.Waiting, "Recording did not restart after settings.");
            Click(manager.DoneButton);
            Pump();
            InteractionAssert(!rekey.Waiting && !sidebar.IsVisible && settings.IsVisible && !overlay.IsVisible && entry.IsVisible,
                "Closing must restore settings and release preview.");
            entry.Command.Execute(null);
            Pump();
            var again = (KeyboardMappingWindow)KeyboardField(owner, "_mappingWindow");
            InteractionAssert(again.ProfilePage.IsVisible && again.ProfileItems.Items.Count == 1 &&
                again.Profiles.Current.Name == "横屏练习" && !again.IsEditing && !again.EmptyLibrary.IsVisible &&
                again.Profiles.Current.Markers.Count == 4 && !again.Profiles.Current.Markers.Last().Linked &&
                again.CurrentMapping.Mappings.Count == 3,
                "Existing profiles did not reopen at the library.");
            Click(again.AddProfileButton);
            Pump();
            var longPanel = (MarkerPanel)again.MarkerHost.Content;
            var longCanvas = (MappingCanvas)KeyboardField(longPanel, "_overlay");
            for (int i = 0; i < 18; i++)
                longCanvas.AddGuide(new Point(.1 + i % 6 * .14, .2 + i / 6 * .2));
            Pump();
            InteractionAssert(again.MappingScroll.ScrollableHeight > 0 && again.EnabledBox.IsVisible &&
                !FindVisualDescendants<ScrollViewer>(longPanel.MarkerList).Any(v => v.TemplatedParent == longPanel.MarkerList), "Long lists need a single scroll area.");
            longCanvas.SelectMarker(longCanvas.Markers[0].Id);
            Pump();
            longCanvas.SelectMarker(longCanvas.Markers[^1].Id);
            Pump();
            InteractionAssert(again.MappingScroll.VerticalOffset > 0 && longPanel.MarkerList.SelectedIndex == 17,
                "A key selected in the preview did not scroll into view.");
            Click(again.ProfileButton);
            Pump();
            InteractionAssert(again.ProfileItems.Items.Count == 2, "Creating a second profile discarded the first.");
            SaveWindowRender(owner, Path.Combine(output, "library-dark.png"));
            var switchButton = FindVisualDescendants<Button>(again.ProfileItems).Single(b => b.IsVisible &&
                Equals(b.Content, LocalizationService.Get("MappingUse")));
            Click(switchButton);
            Pump();
            InteractionAssert(again.ProfilePage.IsVisible && !again.IsEditing && !again.CurrentMapping.Enabled &&
                again.CurrentMapping.Mappings.Count == 3 && again.Profiles.Current.Name == "横屏练习",
                "Switch must leave the library visible and the new profile paused.");
            ThemeService.Apply(AppTheme.Light);
            Pump();
            SaveWindowRender(owner, Path.Combine(output, "profiles-light.png"));
            foreach (var lang in new[] { "ja-JP", "es-ES", "en-US", "zh-TW", "zh-HK", "zh-CN" })
            {
                LocalizationService.SetLanguage(lang);
                DrainDispatcher();
                InteractionAssert(again.ProfileItems.Items.Count == 2 && again.ProfileFilter.IsVisible &&
                    FindVisualDescendants<Button>(again.ProfileItems).Count(b => b.IsVisible &&
                        Equals(b.Content, LocalizationService.Get("MappingEdit"))) == 2, "Profile actions lost " + lang);
            }
            foreach (var enabled in new[] { true, false })
            {
                var currentSwitch = FindVisualDescendants<CheckBox>(again.ProfileItems).Single(b => b.IsVisible);
                currentSwitch.IsChecked = enabled;
                currentSwitch.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Pump();
                InteractionAssert(again.CurrentMapping.Enabled == enabled && again.ProfilePage.IsVisible &&
                    !again.IsEditing, "Library switch should work without entering edit mode.");
            }
            void RemoveActive()
            {
                again.Dispatcher.BeginInvoke(() =>
                {
                    var prompt = app.Windows.OfType<AppPromptWindow>().Single();
                    KeyboardCall(prompt, "OnConfirmClick", prompt, new RoutedEventArgs());
                });
                KeyboardCall(again, "DeleteProfile", again.Profiles.Current);
                Pump();
            }
            RemoveActive();
            RemoveActive();
            InteractionAssert(again.EmptyLibrary.IsVisible && again.Profiles.Profiles.Count == 0 &&
                new ProfileStore(path).Load(app.UpdateSettings.KeyboardMapping).Profiles.Count == 0 &&
                !again.CurrentMapping.Enabled, "Deleting the final profile resurrected the default.");
            var incoming = new GameProfile { Name = "Import", Controls = MappingSnapshot.From(fixture) };
            InteractionAssert(again.AppendProfiles([incoming]) && again.Profiles.Profiles.Count == 1 &&
                again.Profiles.Current.Name == "Import" && !again.CurrentMapping.Enabled && again.CurrentMapping.Mappings.Count == 1 &&
                !again.IsEditing && again.ProfilePage.IsVisible, "First import should select its own bindings, paused.");
            Console.WriteLine("PASS empty library, one-click creation, rename, guided gesture, library switch, delete last, first import.");
            Click(again.CloseLibrary);
            Pump();
            // The standalone fallback still manages independent HWNDs and pass-through.
            manager = new KeyboardMappingWindow(new(), next =>
            {
                return app.TrySetUpdatePreference(v => v.KeyboardMapping, (v, value) => v.KeyboardMapping = value, next)
                    ? null : "save failed";
            }, _ => null, _ => null, () => { }, () => "MappingOff") { Owner = owner };
            manager.Show();
            Pump();
            panel = (MarkerPanel)manager.MarkerHost.Content;
            overlay = (MappingCanvas)KeyboardField(panel, "_overlay");
            Click(panel.PracticeButton);
            Pump();
            InteractionAssert(overlay.IsVisible && panel.AddMappingButton.IsEnabled && panel.IsEditingMarkers &&
                !app.UpdateSettings.KeyboardMapping.Enabled, "Practice should start editing without turning on input mapping.");
            var center = new Point(overlay.ActualWidth / 2, overlay.ActualHeight / 2);
            PlaceGuide(panel, overlay, .5, .5);
            overlay.PointerDown(center, 1000);
            KeyboardCall(overlay, "PointerMove", new Point(center.X + 30, center.Y));
            overlay.FinishGesture();
            InteractionAssert(overlay.Markers.Single().XRatio > .50, "Drag did not move the marker.");
            overlay.Undo();
            overlay.Undo();
            InteractionAssert(overlay.Markers.Count == 0, "Gesture undo did not restore the empty canvas.");
            PlaceGuide(panel, overlay, .25, .5);
            PlaceGuide(panel, overlay, .5, .5);
            PlaceGuide(panel, overlay, .75, .5);
            InteractionAssert(overlay.Markers.Select(m => (m.XRatio, m.YRatio)).Distinct().Count() == 3,
                "Repeated adds stacked the new markers.");
            overlay.Undo();
            overlay.Undo();
            overlay.Undo();
            foreach (var shape in new[] { 0, 1, 2 })
            {
                Click(panel.ModeButton);
                InteractionAssert(!panel.IsEditingMarkers, "Finish did not lock the overlay.");
                PlaceGuide(panel, overlay, .5, .5);
                InteractionAssert(panel.IsEditingMarkers, "Add must enter edit mode.");
                SelectKeyAction(RowButton(panel, "RowMenu"), "MarkerAppearance");
                var styling = (MarkerEditorWindow)KeyboardField(panel, "_editor");
                new[] { styling.Circle, styling.Rectangle, styling.Joystick }[shape].IsChecked = true;
                Click(styling.DoneButton);
                var mark = overlay.Markers.Last().Copy();
                mark.XRatio = new[] { .52f, .80f, .20f }[shape];
                mark.YRatio = new[] { .36f, .64f, .72f }[shape];
                mark.Label = new[] { "E", "Space", "WASD" }[shape];
                overlay.ReplaceMarker(mark);
            }
            InteractionAssert(overlay.Markers.Select(m => m.Type).Distinct().Count() == 3, "Shape picker failed.");
            InteractionAssert(panel.EditCommand(Key.Return, ModifierKeys.None), "Enter did not start rename.");
            var rename = (QuickNameWindow)KeyboardField(panel, "_rename");
            rename.Input.Text = "Move";
            rename.Close();
            InteractionAssert(overlay.Markers.Last().Label == "Move", "Rename was lost.");
            overlay.Undo();
            var oldX = overlay.Markers.Last().XRatio;
            InteractionAssert(overlay.AdjustSelected(MarkerAction.Right, false) &&
                Math.Abs((overlay.Markers.Last().XRatio - oldX) * overlay.CurrentBounds!.Value.Width - 1) < .001,
                "Movement must be one physical pixel.");
            overlay.Undo();
            InteractionAssert(overlay.ResizeSelected(120), "Wheel resize failed.");
            overlay.Undo();
            InteractionAssert(panel.EditCommand(Key.C, ModifierKeys.Control) && panel.EditCommand(Key.V, ModifierKeys.Control)
                && overlay.Markers.Count == 4 && overlay.Markers[2].Id != overlay.Markers[3].Id, "Paste failed.");
            overlay.AdjustSelected(MarkerAction.Delete, false);
            overlay.Undo();
            InteractionAssert(overlay.Markers.Count == 4, "Undo lost the deleted copy.");
            overlay.Undo();
            overlay.SelectMarker(overlay.Markers[2].Id);
            KeyboardCall(panel, "OpenEditor", overlay.Markers[2]);
            Pump();
            var dialog = (MarkerEditorWindow)KeyboardField(panel, "_editor");
            Render((FrameworkElement)dialog.Content, "style.png");
            dialog.LabelBox.Text = "Draft";
            AdvanceDispatcher(TimeSpan.FromMilliseconds(380));
            var storeOnDisk = new UpdateSettingsStore(Path.Combine(path, "settings.json"));
            var profileStore = new ProfileStore(path);
            GameProfile Saved() => profileStore.Load(storeOnDisk.Load(false).KeyboardMapping).Current;
            InteractionAssert(Saved().Markers.Last().Label == "Draft", "Draft not flushed.");
            Click(dialog.CancelButton);
            InteractionAssert(Saved().Markers.Last().Label == "WASD", "Cancel failed to restore the original.");
            foreach (var hidden in new[] { true, false })
            {
                app.RefreshInterfaceDescriptionVisibility(hidden);
                Pump();
                InteractionAssert(panel.EditHelp.IsVisible != hidden &&
                    panel.AddMappingButton.IsVisible && panel.SurfaceText.IsVisible, "Hidden descriptions affected editor controls.");
            }
            manager.Width = 560;
            foreach (var lang in new[] { "en-US", "ja-JP", "es-ES", "zh-HK", "zh-TW", "zh-CN" })
            {
                LocalizationService.SetLanguage(lang);
                DrainDispatcher();
                CheckMappingButtons(manager);
                InteractionAssert(manager.MappingScroll.ScrollableWidth < 1 && panel.ModeButton.IsVisible, "Narrow marker panel " + lang);
            }
            manager.Width = 700;
            app.RefreshInterfaceDescriptionVisibility(true);
            Pump();
            SaveWindowRender(manager, Path.Combine(output, "editor.png"));
            app.RefreshInterfaceDescriptionVisibility(false);
            Pump();
            SaveWindowRender(manager, Path.Combine(output, "editor-help.png"));
            var shortcuts = new ShortcutWindow(new()) { Owner = manager };
            shortcuts.Show();
            Pump();
            Render((FrameworkElement)shortcuts.Content, "shortcuts.png");
            shortcuts.Close();
            Click(panel.ModeButton);
            InteractionAssert(!overlay.AdjustSelected(MarkerAction.Delete, false) &&
                !panel.EditCommand(Key.V, ModifierKeys.Control), "Locked markers accepted input.");
            var practice = (PracticeWindow)KeyboardField(panel, "_practice");
            Pump();
            var hwnd = new System.Windows.Interop.WindowInteropHelper((Window)KeyboardField(panel, "_live")).Handle;
            InteractionAssert(((long)WindowInterop.GetLong(hwnd, -20) & 0x08000020) == 0x08000020,
                "Locked overlay was not click-through and non-activating.");
            var initial = overlay.CurrentBounds!.Value;
            double originalWidth = practice.ActualWidth;
            var originalHeight = practice.ActualHeight;
            practice.Width = originalWidth + 160;
            practice.Height = originalHeight + 100;
            Pump();
            InteractionAssert(overlay.CurrentBounds is { } smaller && smaller.Width != initial.Width &&
                Math.Abs(smaller.Width - smaller.Height * 16d / 9) < 2, "Overlay failed to follow resized content.");
            practice.WindowState = WindowState.Minimized;
            Pump();
            InteractionAssert(!overlay.IsVisible, "A minimized target left an overlay on the desktop.");
            practice.WindowState = WindowState.Normal;
            practice.Width = originalWidth;
            practice.Height = originalHeight;
            Pump();
            InteractionAssert(overlay.IsVisible && overlay.CurrentBounds?.Width == initial.Width,
                "Overlay did not resume after restore.");
            Render((FrameworkElement)practice.Content, "canvas.png");
            Render(overlay, "overlay.png");
            var practiceImage = new RenderTargetBitmap((int)overlay.ActualWidth, (int)overlay.ActualHeight,
                96, 96, PixelFormats.Pbgra32);
            var combined = new DrawingVisual();
            using (var context = combined.RenderOpen())
            {
                var rect = new Rect(overlay.RenderSize);
                context.DrawRectangle(new VisualBrush(((Viewbox)practice.Content).Child), null, rect);
                context.DrawRectangle(new VisualBrush(overlay) { ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = rect }, null, rect);
            }
            practiceImage.Render(combined);
            var shot = new PngBitmapEncoder();
            shot.Frames.Add(BitmapFrame.Create(practiceImage));
            using (var stream = File.Create(Path.Combine(output, "practice.png"))) shot.Save(stream);
            Click(panel.ModeButton);
            Click(manager.ProfileButton);
            Pump();
            InteractionAssert(!panel.IsEditingMarkers && !practice.IsVisible && !app.UpdateSettings.KeyboardMapping.Enabled,
                "Opening profiles must lock the overlay and close practice without enabling touch mappings.");
            Click(FindVisualDescendants<Button>(manager.ProfileItems).Single(b => Equals(b.Content, LocalizationService.Get("MappingEdit"))));
            Pump();
            InteractionAssert(!overlay.IsVisible && !panel.IsEditingMarkers, "Practice edit mode leaked to the phone.");
            // Hold a read lock through the first save and decline the destructive close prompt.
            using var readLock = File.OpenRead(Path.Combine(path, "settings.json"));
            Click(manager.OptionsButton);
            panel.OpacitySlider.Value = 75;
            var cancel = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            cancel.Tick += (_, _) =>
            {
                if (app.Windows.OfType<AppPromptWindow>().FirstOrDefault() is not { } prompt) return;
                cancel.Stop();
                prompt.Close();
            };
            cancel.Start();
            manager.Close();
            cancel.Stop();
            InteractionAssert(panel.IsVisible && panel.SaveError.IsVisible, "Failed save silently closed the editor.");
            readLock.Dispose();
            manager.Close();
            app.IsUiPreviewMode = true;
            InteractionAssert(!overlay.IsVisible && !practice.IsVisible && Saved().Markers.Count == 3 &&
                Saved().ScreenshotOverallOpacity == .75f, "Editor cleanup failed.");
            Console.WriteLine("PASS six languages, practice, shapes, resize, editing, undo, draft recovery, visibility and cleanup");

            VerifyMappingProfiles(path, output, app);
            using var preview = CreateIndependentReviewPreview();
            var invoked = false;
            preview.SetPreviewTools(() => { }, screenshot: _ => { }, workflow: () => { }, markers: () => invoked = true);
            var menu = (ContextMenu)KeyboardField(preview, "_contextMenu");
            menu.IsOpen = true;
            Pump();
            var item = menu.Items.OfType<MenuItem>().Single(i => AutomationProperties.GetAutomationId(i) == "PreviewMarkers");
            Render(menu, "independent-menu.png");
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            InteractionAssert(invoked, "Independent preview menu command not wired.");
            Console.WriteLine("PASS independent preview context menu");
            return 0;
        }
        finally
        {
            SetKeyboardField(owner, "_allowClose", true);
            owner.Close();
            app.Shutdown();
        }
    }


    private static void VerifyMappingProfiles(string path, string output, App app)
    {
        var profilePath = Path.Combine(path, "combined");
        var persisted = new KeyboardMappingSettings
        {
            Enabled = true, Mappings = [MappingEntry() with { X = .33, Y = .6 }],
            Game = new GameMappingSettings { Enabled = true, LookSpeed = 136, StickRadius = 14 }
        };
        bool fail = false;
        Action<MappedKey>? capture = null;
        var manager = new KeyboardMappingWindow(persisted, next =>
        {
            if (fail) return "save failed";
            persisted = next.Clone();
            return null;
        }, _ => null, callback => { capture = callback; return null; }, () => { },
            () => persisted.Enabled ? "MappingReady" : "MappingOff", profileDirectory: profilePath);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void Pump() => AdvanceDispatcher(TimeSpan.FromMilliseconds(270));
        manager.Show();
        Pump();
        try
        {
            var panel = (MarkerPanel)manager.MarkerHost.Content;
            var overlay = (MappingCanvas)KeyboardField(panel, "_overlay");
            panel.MarkerList.SelectedIndex = 0;
            Pump();
            InteractionAssert(overlay.Markers.Count == 3 && overlay.SelectedMarkerId == overlay.Markers[0].Id &&
                overlay.Markers[0].Label == KeyboardMappingKeys.Display(MappingTestKey) && !overlay.DeleteSelected(),
                "Existing mappings were not projected into the same editor.");
            Click(panel.PracticeButton);
            Pump();
            var stick = overlay.Markers.Single(m => m.GameTarget == "stick").Copy();
            stick.ColorHex = "#FF0000";
            stick.WRatio = .23f;
            overlay.ReplaceMarker(stick);
            var look = overlay.Markers.Single(m => m.GameTarget == "look").Copy();
            look.Opacity = .6f;
            overlay.ReplaceMarker(look);
            Click(manager.OptionsButton);
            manager.GameBox.IsChecked = false;
            manager.GameBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Pump();
            InteractionAssert(overlay.Markers.All(m => m.GameTarget == null) && panel.MarkerList.Items.Count == 1,
                "Disabled game controls stayed visible.");
            Click(manager.BackToKeys);
            PlaceGuide(panel, overlay, .75, .32);
            overlay.Undo();
            var paused = new ProfileStore(profilePath).Load(persisted).Current;
            InteractionAssert(paused.Markers.Single(m => m.GameTarget == "stick").ColorHex == "#FF0000" &&
                paused.Markers.Single(m => m.GameTarget == "look").Opacity == .6f,
                "Edits with game controls off discarded hidden styles.");
            Click(manager.OptionsButton);
            manager.GameBox.IsChecked = true;
            manager.GameBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Click(manager.BackToKeys);
            Pump();
            InteractionAssert(overlay.Markers.Single(m => m.GameTarget == "stick") is { WRatio: .23f, ColorHex: "#FF0000" } &&
                overlay.Markers.Single(m => m.GameTarget == "look").Opacity == .6f,
                "Re-enabling WASD lost custom styles.");
            var move = overlay.Markers[0].Copy();
            move.XRatio = .42f;
            overlay.ReplaceMarker(move);
            InteractionAssert(Math.Abs(persisted.Mappings[0].X - .42) < .00001, "Dragging the linked marker did not move the binding.");
            overlay.Undo();
            InteractionAssert(Math.Abs(persisted.Mappings[0].X - .33) < .00001, "Undo did not restore the binding.");
            fail = true;
            overlay.ReplaceMarker(move);
            InteractionAssert(Math.Abs(persisted.Mappings[0].X - .33) < .00001 &&
                Math.Abs(overlay.Markers[0].XRatio - .33) < .00001, "Failed move left marker apart from binding.");
            var retained = manager.Profiles.Current.Markers.First();
            var binding = retained.BindingId;
            InteractionAssert(manager.KeepGuide(retained) == "save failed" && retained.BindingId == binding &&
                persisted.Mappings.Count == 1, "Failed unbind left a detached label.");
            fail = false;
            PlaceGuide(panel, overlay, .5, .5);
            SelectKeyAction(RowButton(panel, "RowMenu"), "MarkerAppearance");
            var appearance = (MarkerEditorWindow)KeyboardField(panel, "_editor");
            appearance.LabelBox.Text = "跳跃";
            appearance.Rectangle.IsChecked = true;
            Click(appearance.DoneButton);
            var placed = overlay.Markers.Last().Copy();
            SelectKeyAction(RowButton(panel, "ActionButton"), "MappingMore");
            Pump();
            var wizard = app.Windows.OfType<KeyboardMappingEditorWindow>().Single();
            InteractionAssert(wizard.Wizard.HasPosition && capture != null, "Binding did not inherit the marker position.");
            capture!(new MappedKey(0x45, 0x12, false));
            WizardNext(wizard);
            WizardNext(wizard);
            WizardNext(wizard);
            WizardNext(wizard);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(820));
            InteractionAssert(persisted.Mappings.Count == 2 && persisted.Mappings[1].X == placed.XRatio &&
                overlay.Markers.Count == 4 && overlay.Markers.Last().BindingId == persisted.Mappings[1].Id,
                "Binding a marker created a duplicate or lost its position.");
            overlay.SelectMarker(overlay.Markers.Last().Id);
            Pump();
            var linkedRect = overlay.Markers.Last();
            InteractionAssert(manager.KeepGuide(manager.Profiles.Current.Markers.Last()) == null &&
                overlay.Markers.Last() is { Type: MarkerType.RECT, Linked: false } retainedRect &&
                retainedRect.Id == linkedRect.Id && retainedRect.Label == "跳跃" && persisted.Mappings.Count == 1, "Unbinding lost rectangle style or position.");
            FocusRowKey(panel);
            capture!(new MappedKey(0x45, 0x12, false));
            InteractionAssert(overlay.Markers.Last().Id == linkedRect.Id && overlay.Markers.Last().Type == MarkerType.RECT &&
                persisted.Mappings.Count == 2, "Rebinding did not reuse the styled point.");
            InteractionAssert(panel.MarkerList.Items.Count == 4, "Expected four markers in the unified list.");
            SaveWindowRender(manager, Path.Combine(output, "linked.png"));
            Pump();
            SaveWindowRender(manager, Path.Combine(output, "combined.png"));
            Pump();
            var liveTarget = new Window { Width = 680, Height = 410, ShowInTaskbar = false, Content = new Border { Background = Brushes.Black } };
            liveTarget.Show();
            var handle = new System.Windows.Interop.WindowInteropHelper(liveTarget).Handle;
            var liveSurface = new MappingPreviewSurface(handle, handle, "display", 1, 960, 540, 0, 0, 0, false, false);
            var live = new KeyboardMappingOverlayWindow(liveSurface);
            try
            {
                var styles = ProfileStore.ForDisplay(persisted);
                live.Update(liveSurface, persisted.Mappings, styles, persisted);
                Pump();
                live.Update(liveSurface, persisted.Mappings, styles, persisted);
                Pump();
                InteractionAssert(styles != null && MappingOverlayPixelCount(live) > 20 &&
                    FindVisualDescendants<System.Windows.Shapes.Rectangle>(live).Any() &&
                    FindVisualDescendants<TextBlock>(live).Any(t => t.Text == "WASD"),
                    "The live overlay dropped bound shapes or game labels.");
                live.Update(liveSurface, [], styles!.Copy(), new KeyboardMappingSettings());
                Pump();
                InteractionAssert(MappingOverlayPixelCount(live) == 0, "Deleted bindings left ghost markers.");
                var guides = styles.Copy();
                guides.Markers.Add(new Marker { XRatio = .25f, YRatio = .5f, Gesture = new(MappedTouchAction.Swipe, .4, -.25),
                    Opacity = .5f });
                guides.ScreenshotOverallOpacity = .6f;
                live.Update(liveSurface, [], guides, new KeyboardMappingSettings());
                Pump();
                InteractionAssert(FindVisualDescendants<System.Windows.Shapes.Line>(live).Any(l =>
                    l.X2 > l.X1 && l.Y2 < l.Y1 && Math.Abs(l.Opacity - .3) < .001 && !l.IsHitTestVisible) &&
                    FindVisualDescendants<System.Windows.Shapes.Polygon>(live).Any(),
                    "Passive swipe guide lost the line, direction, opacity or click-through.");
                SaveWindowRender(live, Path.Combine(output, "passive-swipe.png"));
                var swipe = MappingEntry(MappedTouchAction.Swipe) with { X = .15, Y = .22, EndX = .68, EndY = .72 };
                var active = new KeyboardMappingSettings { Enabled = true, Mappings = [swipe] };
                var styledSwipe = new GameProfile { Name = "swipe", UseMarkerStyles = true, OverallOpacity = .4f };
                styledSwipe.ScreenshotOverallOpacity = null;
                live.Update(liveSurface, active.Mappings, styledSwipe, active);
                Pump();
                InteractionAssert(FindVisualDescendants<System.Windows.Shapes.Line>(live).Single() is { Opacity: > .39 and < .41 },
                    "Bound arrow ignored overall opacity.");
                var invisible = styledSwipe.Copy();
                invisible.OverallOpacity = 0;
                live.Update(liveSurface, active.Mappings, invisible, active);
                Pump();
                InteractionAssert(MappingOverlayPixelCount(live) == 0, "An invisible swipe left a ghost arrow.");
                guides = guides.Copy();
                guides.ShowMarkers = false;
                live.Update(liveSurface, [], guides, new KeyboardMappingSettings());
                Pump();
                InteractionAssert(!FindVisualDescendants<System.Windows.Shapes.Line>(live).Any(),
                    "Hiding guides left the swipe arrow visible.");
            }
            finally { live.Close(); liveTarget.Close(); }
            Click(manager.ProfileButton);
            Pump();
            InteractionAssert(manager.ProfilePage.IsVisible && manager.ProfileItems.Items.Count == 1 && !panel.IsEditingMarkers,
                "Profile library did not release editing.");
            Click(manager.AddProfileButton);
            Pump();
            Click(manager.RenameCurrent);
            manager.NameInput.Text = "横屏练习";
            Click(manager.ConfirmName);
            Pump();
            InteractionAssert(!persisted.Enabled && persisted.Mappings.Count == 0 && !persisted.Game.Enabled &&
                manager.Profiles.Current.Name == "横屏练习" && overlay.Markers.Count == 0,
                "A new profile retained input from the old one.");
            Click(panel.PracticeButton);
            Pump();
            PlaceGuide(panel, overlay, .5, .5);
            Click(manager.ProfileButton);
            Pump();
            manager.ProfileSearch.Text = "WASD";
            InteractionAssert(manager.ProfileItems.Items.Count == 1, "Key search did not find the original layout.");
            manager.ProfileSearch.Clear();
            Pump();
            SaveWindowRender(manager, Path.Combine(output, "profiles.png"));
            var source = manager.Profiles.Profiles.First();
            var duplicates = ProfileStore.Parse(JsonSerializer.Serialize(manager.Profiles, ProfileStore.Json));
            InteractionAssert(duplicates.Count == 2 && duplicates.First().Controls?.Mappings.Length == 2 &&
                duplicates.Last().Markers.Count == 1, "Exporting all profiles lost a binding or a visual-only marker.");
            fail = true;
            KeyboardCall(manager, "SwitchTo", source);
            InteractionAssert(manager.ProfilePage.IsVisible && manager.Profiles.Current.Name == "横屏练习" &&
                manager.ProfileError.Text == "save failed", "Failed switch discarded the active profile.");
            fail = false;
            KeyboardCall(manager, "SwitchTo", source);
            Pump();
            var loaded = JsonSerializer.Deserialize<KeyboardMappingSettings>(JsonSerializer.Serialize(persisted))!;
            var library = new ProfileStore(profilePath).Load(loaded);
            InteractionAssert(loaded.Mappings.Count == 2 && !loaded.Enabled && loaded.Game.LookSpeed == 136 &&
                loaded.Game.StickRadius == 14 && library.Current.Markers.Count == 4 && library.Profiles.Last().Markers.Count == 1,
                "Mappings, game parameters and markers did not round-trip as a paused profile.");
            InteractionAssert(ProfileStore.Parse(JsonSerializer.Serialize(library.Current, ProfileStore.Json)).Single()
                .Controls?.Mappings.Length == 2, "JSON export lost touch bindings.");
            Pump();
            SaveWindowRender(manager, Path.Combine(output, "restored.png"));
            Console.WriteLine("PASS combined profiles, marker binding, position undo, library search, rollback and paused restore.");
        }
        finally { manager.Close(); }
    }
}
