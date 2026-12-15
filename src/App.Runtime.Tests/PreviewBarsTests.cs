using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void VerifyPreviewBars(MainWindow window, App app, MainViewModel vm, string output, bool live)
    {
        var legacy = JsonSerializer.Deserialize<UpdateSettings>("{}")!;
        InteractionAssert(!legacy.HidePreviewToolbar && !legacy.HidePreviewStatusBar,
            "Legacy settings must keep both bars enabled.");

        var store = new UpdateSettingsStore(Path.GetFullPath(Path.Combine(output, "settings.json")));
        SetKeyboardField(app, "_settingsStore", store);
        var panelType = typeof(MainWindow).GetNestedType("LeftWorkspacePanel", BindingFlags.NonPublic)!;
        var toolbar = (FrameworkElement)window.FindName("EnvironmentPanel");
        var status = (FrameworkElement)window.FindName("StatsPanel");
        var center = (FrameworkElement)window.FindName("CenterPanel");
        var viewport = (FrameworkElement)window.FindName("PreviewViewportSlot");
        var hideToolbar = (CheckBox)window.FindName("HidePreviewToolbarCheckBox");
        var hideStatus = (CheckBox)window.FindName("HidePreviewStatusBarCheckBox");
        var sidebarScreenshot = (Button)window.FindName("SidebarQuickScreenshotButton");

        void Layout()
        {
            DrainDispatcher();
            window.UpdateLayout();
        }

        void AssertBars(bool showToolbar, bool showStatus)
        {
            Layout();
            InteractionAssert(toolbar.IsVisible == showToolbar && status.IsVisible == showStatus,
                $"Unexpected bar visibility: toolbar={toolbar.IsVisible}, status={status.IsVisible}.");
            var bounds = viewport.TransformToAncestor(center).TransformBounds(new Rect(viewport.RenderSize));
            if (!showToolbar)
                InteractionAssert(Math.Abs(bounds.Top) <= 1, "The hidden toolbar still takes space above the preview.");
            if (!showStatus)
                InteractionAssert(Math.Abs(bounds.Bottom - center.ActualHeight) <= 1, "The hidden status bar still takes space below the preview.");
        }

        KeyboardCall(window, "SetLeftWorkspacePanel", Enum.Parse(panelType, "Mirroring"));
        KeyboardCall(window, "SetSettingsPanelVisible", true);
        ((RadioButton)window.FindName("ApplicationSettingsTab")).IsChecked = true;
        FinishWorkspaceReveal(window);
        if (!live)
        {
            AssertBars(true, true);
            SetKeyboardField(vm, "_isMediaCasting", true);
            KeyboardCall(vm, "OnPropertyChanged", nameof(MainViewModel.PreviewAndObsVisibility));
            var statistics = (Panel)window.FindName("StatisticsItems");
            var statisticsViewport = (ScrollViewer)window.FindName("StatisticsViewport");
            var usbHealth = (TextBlock)window.FindName("UsbHealthStatus");
            var temperature = (TextBlock)window.FindName("UsbTemperatureStatus");
            var batterySlot = (Border)window.FindName("BatteryMetric");
            var temperatureSlot = (Border)window.FindName("TemperatureMetric");
            var groups = statistics.Children.OfType<StackPanel>().ToArray();
            void AssertDetailedRowFits()
            {
                var scale = System.Windows.Media.VisualTreeHelper.GetDpi(statistics).DpiScaleX;
                var readingScale = (double)window.FindResource("BodyFontSize") / 14;
                var required = groups.Sum(group =>
                    Math.Ceiling(Math.Max(group.MinWidth, 125 * readingScale) * scale) +
                    Math.Ceiling((group.Margin.Left + group.Margin.Right) * scale));
                var usbWidth = batterySlot.DesiredSize.Width + temperatureSlot.DesiredSize.Width;
                if ((statisticsViewport.ViewportWidth - usbWidth) * scale < required) return;
                InteractionAssert(statisticsViewport.ScrollableWidth == 0 &&
                    statisticsViewport.ComputedHorizontalScrollBarVisibility != Visibility.Visible,
                    $"A fitting status row scrolls at width {window.ActualWidth}, USB health width {usbWidth}.");
            }
            InteractionAssert(!usbHealth.IsVisible && !temperature.IsVisible, "USB health reserves space with no USB device.");
            KeyboardCall(vm, "ApplyCaptureStatus", new NativeCaptureStatus
            {
                State = CaptureState.Streaming, Width = 2360, Height = 1640, Fps = 59.9,
                LatencyMs = 3.7, AudioSampleRate = 48000, AudioChannels = 2, Message = string.Empty,
            });
            SetKeyboardField(vm, "_batteryDevice", "preview-bars-fixture");
            SetKeyboardField(vm, "_batterySample", new UsbBatterySample(48, false, 36.5));
            KeyboardCall(vm, "NotifyUsbHealthProperties");
            var originalWidth = window.Width;
            var originalDescriptions = vm.HideInterfaceDescriptions;
            try
            {
                // Adjacent widths exercise the remainder of the four-way split at fractional DPI.
                vm.HideInterfaceDescriptions = false;
                foreach (var width in Enumerable.Range(1650, 7))
                {
                    window.Width = width;
                    Layout();
                    AssertDetailedRowFits();
                    SetKeyboardField(vm, "_batteryDevice", null);
                    KeyboardCall(vm, "NotifyUsbHealthProperties");
                    Layout();
                    AssertDetailedRowFits();
                    SetKeyboardField(vm, "_batteryDevice", "preview-bars-fixture");
                    KeyboardCall(vm, "NotifyUsbHealthProperties");
                    Layout();
                    AssertDetailedRowFits();
                }
                foreach (var hidden in new[] { false, true })
                foreach (var width in new[] { 1800d, 1440d, 1280d })
                {
                    vm.HideInterfaceDescriptions = hidden;
                    window.Width = width;
                    Layout();
                    var metrics = groups.Select(item =>
                        item.TransformToAncestor(statistics).TransformBounds(new Rect(item.RenderSize))).ToArray();
                    var health = usbHealth.TransformToAncestor(statistics).TransformBounds(new Rect(usbHealth.RenderSize));
                    var heat = temperature.TransformToAncestor(statistics).TransformBounds(new Rect(temperature.RenderSize));
                    InteractionAssert(metrics.Length == 4 && metrics.Max(bounds => bounds.Top) - metrics.Min(bounds => bounds.Top) < 1 &&
                        usbHealth.IsVisible && usbHealth.Text.Contains("48", StringComparison.Ordinal) &&
                        temperature.IsVisible && heat.Left >= health.Right && Math.Abs(heat.Top - health.Top) <= 1 &&
                        health.Left >= metrics[^1].Right && health.Top >= metrics[^1].Top - 1 && health.Bottom <= metrics[^1].Bottom + 1,
                        $"The projection metrics and USB health did not share a row at width {width}, descriptions hidden={hidden}.");
                    InteractionAssert(statisticsViewport.ComputedVerticalScrollBarVisibility != Visibility.Visible &&
                        heat.Right <= statisticsViewport.ExtentWidth + 1,
                        "The statistics strip cannot show USB health by horizontal scrolling.");
                    if (hidden)
                    {
                        var resolution = groups[0];
                        InteractionAssert(statistics.ActualHeight <= resolution.DesiredSize.Height + 1 &&
                            metrics[0].Right <= metrics[1].Left,
                            "Compact status bar retained the detailed row height or clipped the resolution.");
                    }
                    else AssertDetailedRowFits();
                    SaveWindowRender(window, Path.Combine(output, $"status-single-row-{width}-descriptions-{!hidden}.png"));
                    if (!hidden && width == 1800 && statisticsViewport.ScrollableWidth == 0)
                    {
                        var audio = groups[^1];
                        var audioWidth = audio.ActualWidth;
                        SetKeyboardField(vm, "_batteryDevice", null);
                        KeyboardCall(vm, "NotifyUsbHealthProperties");
                        Layout();
                        InteractionAssert(batterySlot.DesiredSize.Width == 0 && temperatureSlot.DesiredSize.Width == 0 && audio.ActualWidth > audioWidth,
                            "Disconnecting USB did not return the space to the metrics.");
                        SetKeyboardField(vm, "_batteryDevice", "preview-bars-fixture");
                        KeyboardCall(vm, "NotifyUsbHealthProperties");
                        Layout();
                        InteractionAssert(Math.Abs(audio.ActualWidth - audioWidth) < 1,
                            "Reconnecting USB did not restore the original metrics layout.");
                    }
                }
            }
            finally
            {
                SetKeyboardField(vm, "_batteryDevice", null);
                SetKeyboardField(vm, "_batterySample", null);
                KeyboardCall(vm, "NotifyUsbHealthProperties");
                KeyboardCall(vm, "ApplyCaptureStatus", new NativeCaptureStatus { State = CaptureState.Stopped, Message = string.Empty });
                vm.HideInterfaceDescriptions = originalDescriptions;
                window.Width = originalWidth;
                Layout();
            }
            Console.WriteLine("PASS status row: projection metrics and USB health share one row at three widths in both description modes.");
        }

        app.IsUiPreviewMode = false;
        try
        {
            AssertBars(true, true);
            var previewHeight = viewport.ActualHeight;
            var sidebarEnabled = sidebarScreenshot.IsEnabled;
            var descriptionsHidden = vm.HideInterfaceDescriptions;
            foreach (var (topHidden, bottomHidden) in new[] { (true, false), (true, true), (false, true), (false, false) })
            {
                hideToolbar.IsChecked = topHidden;
                hideStatus.IsChecked = bottomHidden;
                AssertBars(!topHidden, !bottomHidden);
                InteractionAssert(sidebarScreenshot.IsVisible && sidebarScreenshot.IsEnabled == sidebarEnabled,
                    "Changing preview bars affected the separate sidebar actions.");
                InteractionAssert(vm.HideInterfaceDescriptions == descriptionsHidden,
                    "Changing preview bars affected the separate descriptions preference.");
                foreach (var settings in new[] { store.Load(), app.UpdateSettings.Clone() })
                    InteractionAssert(settings.HidePreviewToolbar == topHidden && settings.HidePreviewStatusBar == bottomHidden,
                        "Preview bar preferences did not persist independently.");
                if (topHidden || bottomHidden)
                    InteractionAssert(viewport.ActualHeight > previewHeight, "The preview did not grow into the hidden bar's space.");
                if (live)
                    InteractionAssert(vm.IsCapturing && vm.CurrentSessionHandle != 0, "Changing bar preferences interrupted real capture.");
            }

            hideStatus.IsChecked = true;
            KeyboardCall(window, "ToggleFullScreen");
            AssertBars(false, false);
            KeyboardCall(window, "ToggleFullScreen");
            AssertBars(true, false);
            vm.SelectedApplicationDisplayMode = ApplicationDisplayMode.Lightweight;
            AssertBars(false, false);
            vm.SelectedApplicationDisplayMode = ApplicationDisplayMode.Complete;
            AssertBars(true, false);
            if (live) vm.CaptureScreenshot(Path.GetFullPath(Path.Combine(output, "live-phone-after.png")));
            Console.WriteLine($"PASS {(live ? "LIVE" : "simulated")}: independent bar combinations, reclaimed preview space, persistence, sidebar actions and display mode restoration.");
        }
        finally
        {
            app.IsUiPreviewMode = true;
            if (!live) SetKeyboardField(vm, "_isMediaCasting", false);
        }
    }
}
