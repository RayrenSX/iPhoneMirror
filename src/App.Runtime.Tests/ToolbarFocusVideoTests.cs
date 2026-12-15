using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;
using Path = System.Windows.Shapes.Path;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void VerifyToolbarFocusPreview(MainWindow main, MainViewModel vm, NativePreviewHost host,
        Action<byte> pushFrame, string? output)
    {
        if (output is not null) Directory.CreateDirectory(output);
        KeyboardCall(main, "SetSettingsPanelVisible", true);
        FinishWorkspaceReveal(main);
        ((RadioButton)main.FindName("ApplicationSettingsTab")).IsChecked = true;
        main.UpdateLayout();
        DrainDispatcher();
        var ownerHandle = new WindowInteropHelper(main).Handle;
        var hwnd = host.WindowHandle;
        Action<PreviewToolbarSettingsWindow>? testEditor = null;
        EventManager.RegisterClassHandler(typeof(PreviewToolbarSettingsWindow), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                var modal = (PreviewToolbarSettingsWindow)sender;
                modal.FocusAnimationEnabled = modal.AnimateInPreview = true;
                modal.Dispatcher.BeginInvoke(DispatcherPriority.Send, () => testEditor?.Invoke(modal));
            }));

        static void WaitFor(Func<bool> condition, string message)
        {
            var timer = Stopwatch.StartNew();
            while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(8))
                AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            InteractionAssert(condition(), message);
        }

        static Color PixelAt(BitmapSource scene, double x, double y)
        {
            var bytes = new byte[4];
            var pixelX = (int)Math.Round(x * scene.DpiX / 96);
            var pixelY = (int)Math.Round(y * scene.DpiY / 96);
            scene.CopyPixels(new Int32Rect(pixelX, pixelY, 1, 1), bytes, 4, 0);
            return Color.FromArgb(bytes[3], bytes[2], bytes[1], bytes[0]);
        }

        foreach (var (framed, closeWindow, statusBar) in new[]
                 { (false, false, false), (true, false, false), (true, true, false), (true, false, true) })
        {
            var buttonId = statusBar ? "CustomizePreviewStatusBarButton" : "CustomizePreviewToolbarButton";
            var customize = FindVisualDescendants<Button>(main).Single(button =>
                AutomationProperties.GetAutomationId(button) == buttonId);
            customize.BringIntoView();
            var field = statusBar ? "_previewStatusSettings" : "_previewToolbarSettings";
            var item = statusBar ? "Audio" : "QuickScreenshotButton";
            vm.MainPreviewPhoneFrame = framed;
            pushFrame(175);
            WaitFor(() => NativeCore.GetDeviceWindowPhoneFrameOrientation(vm.CurrentSessionHandle, hwnd) == (framed ? 0 : -1),
                "The synthetic preview did not present its selected frame setting.");
            main.UpdateLayout();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(250));
            var origin = host.TranslatePoint(new Point(), main);
            var source = main.ToolbarFocusRegion(statusBar);
            var before = ((PreviewToolbarSettings)KeyboardField(main, field)).Clone();
            PreviewStyleGetWindowRect(ownerHandle, out var ownerBounds);
            PreviewStyleGetWindowRect(hwnd, out var hostBounds);
            var closed = false;
            var exitOpacitySamples = new List<double>();
            Window? handoff = null;
            Image? handoffImage = null;
            var handoffBoundsMatch = false;
            ExceptionDispatchInfo? failure = null;
            testEditor = modal =>
            {
                void SampleHandoff(object? sender, EventArgs args)
                {
                    if (handoffImage is not null) exitOpacitySamples.Add(handoffImage.Opacity);
                }
                modal.Closed += (_, _) =>
                {
                    handoff = main.OwnedWindows.Cast<Window>().SingleOrDefault(window =>
                        window.IsVisible && window.AllowsTransparency && !window.ShowActivated && window.Content is Image);
                    handoffImage = handoff?.Content as Image;
                    if (handoff is not null)
                    {
                        handoffBoundsMatch = PreviewStyleGetWindowRect(new WindowInteropHelper(handoff).Handle, out var handoffBounds) &&
                            handoffBounds.Equals(ownerBounds);
                        SampleHandoff(null, EventArgs.Empty);
                        CompositionTarget.Rendering += SampleHandoff;
                        handoff.Closed += (_, _) => CompositionTarget.Rendering -= SampleHandoff;
                    }
                    closed = true;
                };
                try
                {
                    const double zoom = 1.25;
                    var x = (main.ActualWidth - source.Width * zoom) / 2 - source.Left * zoom;
                    var y = statusBar ? main.ActualHeight - Math.Max(64, main.ActualHeight - source.Bottom - 40) - source.Bottom * zoom :
                        Math.Max(64, source.Top - 40) - source.Top * zoom;
                    var expected = new Matrix(zoom, 0, 0, zoom, x, y);
                    var scale = (ScaleTransform)modal.FindName("SceneScale");
                    var shift = (TranslateTransform)modal.FindName("SceneShift");
                    var shade = (Path)modal.FindName("SurroundShade");
                    InteractionAssert(modal.IsFocusMoving && scale.HasAnimatedProperties && shift.HasAnimatedProperties &&
                        shade.HasAnimatedProperties && modal.SceneTargetMatrix == expected,
                        "The editor did not animate the original 1.25× scene zoom toward the toolbar.");
                    WaitFor(() => !modal.IsFocusMoving, "The entrance animation did not finish.");
                    InteractionAssert(Math.Abs(scale.ScaleX - zoom) < .001 && Math.Abs(shift.Y - y) < .001 &&
                        Math.Abs(shade.Opacity - .85) < .001 && modal.SceneCaptureCount == 1,
                        "The scene did not settle at the original zoom, position and dimming.");

                    var image = (Image)modal.FindName("SceneImage");
                    InteractionAssert(image.Source is BitmapSource, "The focus scene did not capture the workspace.");
                    var scene = (BitmapSource)image.Source;
                    var center = PixelAt(scene, origin.X + host.ActualWidth / 2, origin.Y + host.ActualHeight / 2);
                    InteractionAssert(center.R > 130 && Math.Abs(center.R - center.G) < 10 && Math.Abs(center.R - center.B) < 10,
                        $"The focus scene did not contain the synthetic preview ({center}).");
                    if (framed)
                    {
                        var profile = DeviceFrameCatalog.Find("iPhone13,1")!;
                        var width = (int)Math.Round(host.ActualWidth);
                        var height = (int)Math.Round(host.ActualHeight);
                        var outer = PhoneFrameGeometry.ArtworkBounds(profile, 0, width, height);
                        var screen = PhoneFrameGeometry.ScreenBounds(profile, 0, width, height);
                        var bezel = Enumerable.Range((int)Math.Ceiling(screen.Right),
                                (int)Math.Floor(outer.Right) - (int)Math.Ceiling(screen.Right))
                            .Select(column => PixelAt(scene, origin.X + column, origin.Y + height / 2d))
                            .Any(pixel => pixel.R > 40 && Math.Abs(pixel.R - pixel.G) < 25 && Math.Abs(pixel.R - center.R) > 25);
                        InteractionAssert(bezel, "The device bezel was missing from the zoomed preview snapshot.");
                    }

                    PreviewStyleGetWindowRect(ownerHandle, out var focusedBounds);
                    PreviewStyleGetWindowRect(hwnd, out var focusedHostBounds);
                    InteractionAssert(focusedBounds.Equals(ownerBounds) && focusedHostBounds.Equals(hostBounds),
                        "Zooming the scene moved or resized a real window.");
                    if (output is not null)
                        SaveWindowRender(modal, System.IO.Path.Combine(output, statusBar ? "status-with-frame.png" :
                            framed ? "focus-with-frame.png" : "focus.png"));
                    pushFrame(72);
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
                    modal.SetItemVisible(item, !before.Items.Contains(item));
                    if (closeWindow)
                    {
                        modal.Close();
                        WaitFor(() => modal.IsFocusMoving, "The window close command skipped the exit animation.");
                    }
                    else if (framed) KeyboardCall(modal, "OnDone", modal, new RoutedEventArgs());
                    else KeyboardCall(modal, "OnCancel", modal, new RoutedEventArgs());
                    InteractionAssert(modal.IsFocusMoving && scale.HasAnimatedProperties && shift.HasAnimatedProperties &&
                        shade.HasAnimatedProperties && ReferenceEquals(scene, image.Source),
                        "Exit did not use the original reverse motion and the same scene snapshot.");
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    modal.Close();
                }
            };
            customize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(() => closed, "The toolbar editor did not close.");
            failure?.Throw();
            InteractionAssert(handoff is { IsHitTestVisible: false } && handoffImage?.Source is DrawingImage && handoffBoundsMatch,
                "Closing did not hand the return image to a click-through fade window.");
            WaitFor(() => handoff?.IsVisible == false, "The exit fade did not release its window.");
            InteractionAssert(exitOpacitySamples.FirstOrDefault() == 1 &&
                exitOpacitySamples.Where(opacity => opacity is > 0 and < 1).Distinct().Count() >= 2 &&
                exitOpacitySamples.Zip(exitOpacitySamples.Skip(1)).All(pair => pair.First >= pair.Second),
                $"The snapshot did not blend continuously into the live window. Samples {string.Join(',', exitOpacitySamples)}.");
            var applied = (PreviewToolbarSettings)KeyboardField(main, field);
            InteractionAssert(framed && !closeWindow ? applied.Items.Contains(item) != before.Items.Contains(item) : applied.Items.SequenceEqual(before.Items),
                "Done, Cancel or closing the window applied the wrong toolbar settings.");
        }
        Console.WriteLine("PASS toolbar focus: original zoom, dimming and bezel plus a continuous exit blend on Done, Cancel and window close.");
    }
}
