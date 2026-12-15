using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunStatusBarCustomizationTests(string output)
    {
        Directory.CreateDirectory(output);
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SetApplicationDisplayMode(app, ApplicationDisplayMode.Complete);
        var store = new UpdateSettingsStore(Path.GetFullPath(Path.Combine(output, "settings.json")));
        SetKeyboardField(app, "_settingsStore", store);
        app.UpdateSettings.PreviewToolbar = new() { Items = ["QuickScreenshotButton"] };
        var main = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var vm = (MainViewModel)main.DataContext;
        var panel = (Border)main.FindName("StatsPanel");
        var row = (Panel)main.FindName("StatisticsItems");
        var battery = (TextBlock)main.FindName("UsbHealthStatus");
        var temperature = (TextBlock)main.FindName("UsbTemperatureStatus");
        var baseline = PreviewToolbarSettings.StatusDefaults();
        void Settle() { DrainDispatcher(); main.UpdateLayout(); }
        try
        {
            vm.HideInterfaceDescriptions = true;
            KeyboardCall(vm, "ApplyCaptureStatus", new NativeCaptureStatus
            {
                State = CaptureState.Streaming, Width = 2360, Height = 1640, Fps = 59.9,
                LatencyMs = 3.7, AudioSampleRate = 48000, AudioChannels = 2, Message = string.Empty
            });
            KeyboardCall(vm, "UpdatePreviewRate", 117.4, 5U, 120U);
            var rate = (TextBlock)main.FindName("PreviewRateValue");
            SetKeyboardField(vm, "_batteryDevice", "status-fixture");
            SetKeyboardField(vm, "_batterySample", new UsbBatterySample(48, false, 36.5));
            KeyboardCall(vm, "NotifyUsbHealthProperties");
            Settle();
            InteractionAssert(rate.IsVisible && rate.Text == $"{117.4:F1}" && vm.FpsDisplay == $"{59.9:F1}",
                "The preview and input rates must come from separate readings.");
            SaveWindowRender(main, Path.Combine(output, "preview-rate.png"));
            var source = main.ToolbarFocusRegion(true);
            InteractionAssert(!source.IsEmpty && source.Top > main.ActualHeight / 2, "Status bar has no bottom origin.");
            var editor = new PreviewToolbarSettingsWindow(baseline, main.StatusBarCatalog(), main.ApplyPreviewStatusBar, _ => true)
                { Owner = main, AnimateInPreview = true, FocusAnimationEnabled = true };
            editor.ConfigureToolbarFocus(main, panel);
            var snapshot = (System.Windows.Media.Imaging.BitmapSource)((Image)editor.FindName("FocusToolbarImage")).Source;
            var pixels = new byte[snapshot.PixelWidth * snapshot.PixelHeight * 4];
            snapshot.CopyPixels(pixels, snapshot.PixelWidth * 4, 0);
            InteractionAssert(pixels.Where((_, index) => index % 4 == 3).Any(alpha => alpha > 200),
                "The entrance snapshot is transparent rather than showing the live status bar.");
            editor.Show();
            WaitForToolbarAnimation(() => editor.FocusProgress > 0);
            var scene = (Image)editor.FindName("SceneImage");
            InteractionAssert(editor.IsFocusMoving && scene.RenderTransform.Value.OffsetY < 0 &&
                !((FrameworkElement)editor.FindName("EditorContent")).IsHitTestVisible,
                "The camera did not pan toward the bottom during entrance.");
            WaitForToolbarAnimation(() => !editor.IsFocusMoving);
            Settle();
            Rect Bounds(string name)
            {
                var element = (FrameworkElement)editor.FindName(name);
                return element.TransformToAncestor(editor).TransformBounds(new Rect(element.RenderSize));
            }
            var target = editor.TargetToolbarBounds;
            InteractionAssert(!editor.IsFocusMoving && target.Top > editor.ActualHeight / 2 &&
                Math.Abs(editor.SceneTargetMatrix.Transform(source.BottomRight).Y - target.Bottom) < 1 &&
                Bounds("SettingsPanel").Bottom < target.Top && editor.SceneCaptureCount == 1,
                "The status editor did not anchor its zoom to the lower edge.");
            SaveWindowRender(editor, Path.Combine(output, "focused.png"));
            var list = (ListBox)editor.FindName("PreviewList");
            Point Center(int index)
            {
                var item = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(index);
                return item.TranslatePoint(new Point(item.ActualWidth / 2, item.ActualHeight / 2), list);
            }
            editor.BeginToolbarDrag("Battery", Center(baseline.Items.IndexOf("Battery")));
            editor.UpdateToolbarDrag(new Point(0, Center(0).Y));
            editor.EndToolbarDrag(cancel: false);
            Settle();
            InteractionAssert(row.Children[0] == main.FindName("BatteryMetric") &&
                Bounds("SelectionTools").Top >= Bounds("PreviewList").Bottom - 2 &&
                Bounds("SelectionTools").Bottom <= editor.ActualHeight,
                "Reordering the bottom row did not preserve the selection below it.");
            editor.SetItemVisible("PreviewRate", false);
            editor.SetItemVisible("Temperature", false);
            KeyboardCall(editor, "OnLibrary", editor, new RoutedEventArgs());
            Settle();
            InteractionAssert(battery.IsVisible && !temperature.IsVisible && Bounds("SettingsPanel").Bottom < target.Top,
                "The library obscured the row or hiding temperature also removed battery.");
            SaveWindowRender(editor, Path.Combine(output, "library.png"));
            InteractionAssert(!rate.IsVisible, "Hiding the preview rate left a value on the bar.");
            editor.SetItemVisible("PreviewRate", true);
            editor.SetItemVisible("Temperature", true);
            var mode = (CheckBox)editor.FindName("IconsOnlyCheck");
            mode.IsChecked = true;
            mode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Settle();
            InteractionAssert(rate.IsVisible && rate.Text == $"{117.4:F1}" && battery.Text == "48%" && temperature.Text.Contains("°C") &&
                ((FrameworkElement)main.FindName("TemperatureMetric")).IsVisible, "Icon mode lost live readings.");
            SaveWindowRender(main, Path.Combine(output, "icons.png"));
            KeyboardCall(editor, "OnCancel", editor, new RoutedEventArgs());
            WaitForToolbarAnimation(() => !editor.IsVisible && !app.Windows.Cast<Window>().Any(w =>
                w.IsVisible && w.GetType().Name == "FocusExitOverlay"));
            Settle();
            InteractionAssert(!editor.IsVisible && row.Children[0] == main.FindName("ResolutionMetric") &&
                battery.Text == vm.UsbBatteryLevelText && app.UpdateSettings.PreviewStatusBar is null,
                "Reverse zoom did not restore the original status bar.");

            // Exercise the actual context-menu handler and its save callback.
            main.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var modal = app.Windows.OfType<PreviewToolbarSettingsWindow>().Single();
                modal.MoveItem("Latency", -3);
                modal.SetItemVisible("Battery", false);
                KeyboardCall(modal, "OnDone", modal, new RoutedEventArgs());
            });
            ((MenuItem)panel.ContextMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Settle();
            store.Save(app.UpdateSettings);
            var restored = store.Load().Clone();
            InteractionAssert(restored.PreviewStatusBar is { IsStatusBar: true } saved && saved.Items[0] == "Latency" &&
                saved.Items.Contains("PreviewRate") && !saved.Items.Contains("Battery") && restored.PreviewToolbar!.Items.SequenceEqual(["QuickScreenshotButton"]) &&
                row.Children[0] == main.FindName("LatencyMetric") && temperature.IsVisible && !battery.IsVisible,
                "Saving a custom status bar lost its order, broke USB visibility or affected the top toolbar.");
            var invalid = JsonSerializer.Deserialize<UpdateSettings>(
                """{"PreviewStatusBar":{"Items":["Audio","Audio","Unknown","UsbControlButton"]}}""")!;
            InteractionAssert(invalid.PreviewStatusBar!.Items.SequenceEqual(["Audio"]), "Invalid status items survived loading.");
            var usbOnly = PreviewToolbarSettings.StatusDefaults();
            usbOnly.Items = ["Temperature", "Battery"];
            main.ApplyPreviewStatusBar(usbOnly);
            SetKeyboardField(vm, "_batterySample", null);
            KeyboardCall(vm, "NotifyUsbHealthProperties");
            Settle();
            InteractionAssert(!battery.IsVisible && !temperature.IsVisible &&
                ((TextBlock)main.FindName("UsbHealthPending")).IsVisible, "Pending battery data needs one shared message.");
            SetKeyboardField(vm, "_batteryDevice", null);
            KeyboardCall(vm, "NotifyUsbHealthProperties");
            Settle();
            InteractionAssert(!panel.IsVisible, "A disconnected USB-only strip left an empty card.");
            SetKeyboardField(vm, "_batteryDevice", "status-fixture");
            SetKeyboardField(vm, "_batterySample", new UsbBatterySample(48, false, 36.5));
            KeyboardCall(vm, "NotifyUsbHealthProperties");
            Settle();
            InteractionAssert(panel.IsVisible && battery.IsVisible && temperature.IsVisible, "USB-only strip did not return.");
            var empty = PreviewToolbarSettings.StatusDefaults();
            empty.Items.Clear();
            main.ApplyPreviewStatusBar(empty);
            Settle();
            InteractionAssert(!panel.IsVisible, "An empty status bar still reserves space.");
            var hidden = new PreviewToolbarSettingsWindow(empty, main.StatusBarCatalog(), main.ApplyPreviewStatusBar, _ => true)
                { Owner = main, AnimateInPreview = true, FocusAnimationEnabled = true };
            hidden.ConfigureToolbarFocus(main, panel);
            hidden.Show();
            WaitForToolbarAnimation(() => hidden.FocusProgress > 0);
            var surface = (FrameworkElement)hidden.FindName("ToolbarSurface");
            InteractionAssert(hidden.SceneTargetMatrix.IsIdentity && surface.RenderTransform.Value.OffsetY > 0 &&
                hidden.ToolbarCaptureCount == 0, "An empty status bar did not slide from the bottom.");
            WaitForToolbarAnimation(() => !hidden.IsFocusMoving);
            KeyboardCall(hidden, "OnReset", hidden, new RoutedEventArgs());
            Settle();
            InteractionAssert(hidden.Draft.Items.SequenceEqual(PreviewToolbarSettings.StatusItems) &&
                battery.IsVisible && temperature.IsVisible, "Reset did not restore all seven metrics.");
            hidden.FocusAnimationEnabled = false;
            KeyboardCall(hidden, "OnCancel", hidden, new RoutedEventArgs());
            Console.WriteLine("PASS status customization: lower zoom, drag, library, independent USB fields, icons, cancel, persistence, empty slide and reset.");
            return 0;
        }
        finally { CloseWorkspaceTestWindow(main); app.Shutdown(); }
    }
}
