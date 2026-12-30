using System.IO;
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
                if (file is "entry.png" or "style.png" or "toolbar.png" or "shortcuts.png")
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
            InteractionAssert(MarkerWindow.ChooseTarget([b], "A", true) == null &&
                MarkerWindow.ChooseTarget([mainB], "A", true) == null &&
                MarkerWindow.ChooseTarget([b, nextA], "A", true) == nextA &&
                MarkerWindow.ChooseTarget([a, b], null, false) == null, "Markers moved to a different phone.");
            var store = new ProfileStore(Path.Combine(path, "profiles"));
            var lib = store.Load();
            var pack = ProfileStore.Parse("""{"profiles":[{"name":"A","markers":[{"type":"JOYSTICK"}]},{"name":"A"}]}""");
            foreach (var profile in pack) lib.Add(profile);
            InteractionAssert(lib.Profiles.Count == 3 && lib.Profiles[2].Name == "A (2)", "Import overwrote a layout.");
            lib.ActiveId = pack[0].Id;
            lib.Duplicate();
            InteractionAssert(lib.Current.Markers[0].Id != pack[0].Markers[0].Id, "Duplicate shares marker identity.");
            lib.Shortcuts = lib.Shortcuts.Assign(MarkerAction.Delete, Key.X);
            store.Save(lib);
            var other = new ProfileStore(Path.Combine(path, "profiles"));
            InteractionAssert(other.Load().Shortcuts.Delete == "X", "Shortcut lost on reload.");
            File.SetLastWriteTimeUtc(store.LibraryPath, DateTime.UtcNow.AddMinutes(-2));
            try { store.Save(lib); throw new Exception("Overwrote an external edit."); }
            catch (IOException) { }
            var defaults = new UpdateSettingsStore(Path.Combine(path, "new.json")).Load(false);
            InteractionAssert(!defaults.UsbAutoMirroring && !defaults.UsbAutoPreview &&
                !defaults.BluetoothMouseReverseHorizontal && !defaults.BluetoothMouseReverseVertical &&
                !PreviewToolbarSettings.DefaultItems.Contains("QuickMarkersButton"), "Marker feature changed defaults.");
            Console.WriteLine("PASS identity, imports, shortcuts, conflicts and defaults");

            KeyboardCall(owner, "SetSettingsPanelVisible", true);
            ((RadioButton)owner.FindName("ControlSettingsTab")).IsChecked = true;
            app.RefreshInterfaceDescriptionVisibility(false);
            Pump();
            var entry = (Button)owner.FindName("OpenMarkersButton");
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
            var panel = (MarkerWindow)KeyboardField(owner, "_markerWindow");
            var overlay = (OverlayWindow)KeyboardField(panel, "_overlay");
            InteractionAssert(panel.IsVisible && !overlay.IsVisible && panel.MarkingModeSwitch.IsChecked == false,
                "The editor must open directly without an active overlay.");
            var floating = new ProjectionSettingsWindow((MainViewModel)owner.DataContext,
                () => Task.CompletedTask, () => Task.CompletedTask, () => Task.CompletedTask,
                () => Task.CompletedTask, () => { }, previewOnly: true) { Owner = owner };
            floating.Show();
            ((RadioButton)floating.FindName("ControlSettingsTab")).IsChecked = true;
            Pump();
            var floatingEntry = (Button)floating.FindName("OpenMarkersButton");
            floatingEntry.BringIntoView();
            Pump();
            InteractionAssert(floatingEntry.IsVisible && floatingEntry.Command != null, "Missing standalone settings action.");
            SaveWindowRender(floating, Path.Combine(output, "standalone.png"));
            floatingEntry.Command!.Execute(null);
            toolbar.Command!.Execute(null);
            InteractionAssert(app.Windows.OfType<MarkerWindow>().Single() == panel, "Each entry must share the same editor.");
            floating.Close();
            foreach (var lang in new[] { "en-US", "ja-JP", "es-ES", "zh-HK", "zh-TW", "zh-CN" })
            {
                LocalizationService.SetLanguage(lang);
                DrainDispatcher();
                InteractionAssert(panel.Title == LocalizationService.Get("MarkerTitle") &&
                    panel.Title != "MarkerTitle" && panel.ShortcutHelp.Text.Contains("Ctrl+Z"), "Missing translation " + lang);
            }
            Click(panel.PracticeButton);
            Pump();
            panel.MarkingModeSwitch.IsChecked = true;
            Pump();
            InteractionAssert(overlay.IsVisible && panel.AddButton.IsEnabled, "Practice did not attach.");
            var center = new Point(overlay.Surface.ActualWidth / 2, overlay.Surface.ActualHeight / 2);
            KeyboardCall(overlay, "PointerDown", center, 100);
            KeyboardCall(overlay, "PointerDown", center, 180);
            InteractionAssert(overlay.Markers.Count == 1, "Double click did not add a marker.");
            KeyboardCall(overlay, "PointerDown", center, 1000);
            KeyboardCall(overlay, "PointerMove", new Point(center.X + 30, center.Y));
            overlay.FinishGesture();
            InteractionAssert(overlay.Markers.Single().XRatio > .50, "Drag did not move the marker.");
            overlay.Undo();
            overlay.Undo();
            InteractionAssert(overlay.Markers.Count == 0, "Gesture undo did not restore the empty canvas.");
            foreach (var shape in new[] { 0, 1, 2 })
            {
                panel.MarkerTypeBox.SelectedIndex = shape;
                Click(panel.AddButton);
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
            var disk = new ProfileStore(path);
            InteractionAssert(disk.Load().Current.Markers.Last().Label == "Draft", "Draft not flushed.");
            Click(dialog.CancelButton);
            InteractionAssert(disk.Load().Current.Markers.Last().Label == "WASD", "Cancel failed to restore the original.");
            foreach (var hidden in new[] { true, false })
            {
                app.RefreshInterfaceDescriptionVisibility(hidden);
                Pump();
                InteractionAssert(panel.EditHelp.IsVisible != hidden && panel.ShortcutHelp.IsVisible != hidden &&
                    panel.AddButton.IsVisible && panel.SurfaceText.IsVisible, "Hidden descriptions affected editor controls.");
            }
            SaveWindowRender(panel, Path.Combine(output, "editor.png"));
            var shortcuts = new ShortcutWindow(new()) { Owner = panel };
            shortcuts.Show();
            Pump();
            Render((FrameworkElement)shortcuts.Content, "shortcuts.png");
            shortcuts.Close();
            panel.MarkingModeSwitch.IsChecked = false;
            InteractionAssert(!overlay.AdjustSelected(MarkerAction.Delete, false) &&
                !panel.EditCommand(Key.V, ModifierKeys.Control), "Locked markers accepted input.");
            var practice = (PracticeWindow)KeyboardField(panel, "_practice");
            Pump();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
            InteractionAssert(((long)WindowInterop.GetLong(hwnd, -20) & 0x08000020) == 0x08000020,
                "Locked overlay was not click-through and non-activating.");
            var initial = overlay.CurrentBounds!.Value;
            practice.Width -= 180;
            Pump();
            InteractionAssert(overlay.CurrentBounds is { } smaller && smaller.Width < initial.Width &&
                Math.Abs(smaller.Width - smaller.Height * 16d / 9) < 2, "Overlay failed to follow resized content.");
            practice.WindowState = WindowState.Minimized;
            Pump();
            InteractionAssert(!overlay.IsVisible, "A minimized target left an overlay on the desktop.");
            practice.WindowState = WindowState.Normal;
            practice.Width += 180;
            Pump();
            InteractionAssert(overlay.IsVisible && overlay.CurrentBounds?.Width == initial.Width,
                "Overlay did not resume after restore.");
            Render((FrameworkElement)practice.Content, "canvas.png");
            Render(overlay.Surface, "overlay.png");
            var practiceImage = new RenderTargetBitmap((int)overlay.Surface.ActualWidth, (int)overlay.Surface.ActualHeight,
                96, 96, PixelFormats.Pbgra32);
            var combined = new DrawingVisual();
            using (var context = combined.RenderOpen())
            {
                var rect = new Rect(overlay.Surface.RenderSize);
                context.DrawRectangle(new VisualBrush(((Viewbox)practice.Content).Child), null, rect);
                context.DrawRectangle(new VisualBrush(overlay.Surface) { ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = rect }, null, rect);
            }
            practiceImage.Render(combined);
            var shot = new PngBitmapEncoder();
            shot.Frames.Add(BitmapFrame.Create(practiceImage));
            using (var stream = File.Create(Path.Combine(output, "practice.png"))) shot.Save(stream);
            panel.MarkingModeSwitch.IsChecked = true;
            Click(panel.PracticeButton);
            InteractionAssert(!overlay.IsVisible && panel.MarkingModeSwitch.IsChecked == false, "Practice edit mode leaked to the phone.");
            // Hold a read lock through the first save and decline the destructive close prompt.
            using var readLock = File.OpenRead(disk.LibraryPath);
            panel.OpacitySlider.Value = 75;
            var cancel = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            cancel.Tick += (_, _) =>
            {
                if (app.Windows.OfType<AppPromptWindow>().FirstOrDefault() is not { } prompt) return;
                cancel.Stop();
                prompt.Close();
            };
            cancel.Start();
            panel.Close();
            cancel.Stop();
            InteractionAssert(panel.IsVisible && panel.SaveError.IsVisible, "Failed save silently closed the editor.");
            readLock.Dispose();
            panel.Close();
            InteractionAssert(!overlay.IsVisible && !practice.IsVisible && disk.Load().Current.Markers.Count == 3 &&
                disk.Load().Current.ScreenshotOverallOpacity == .75f, "Editor cleanup failed.");
            Console.WriteLine("PASS six languages, practice, shapes, resize, editing, undo, draft recovery, visibility and cleanup");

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
}
