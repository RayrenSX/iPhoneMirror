using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
    private static int RunPreviewWindowToggleTests(string output)
    {
        Directory.CreateDirectory(output);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(output, "toggle-settings.json")));
        SetApplicationDisplayMode(app, ApplicationDisplayMode.Complete);
        app.UpdateSettings.MirroringAutoControlMode = ReverseControlMode.None;
        app.UpdateSettings.PhoneFrameEnabled = false;
        var main = CreateWorkspaceTestWindow(app);
        var vm = (MainViewModel)main.DataContext;
        var manager = (MultiDevicePreviewManager)KeyboardField(main, "_secondaryMirrors");
        var core = (NativeCore)KeyboardField(vm, "_core");
        var sessions = (DeviceSessionManager)KeyboardField(vm, "_sessions");
        var host = (NativePreviewHost)main.FindName("MainPreviewHost");
        var detached = (Grid)main.FindName("IndependentPreviewSurface");
        var toolbar = (Button)main.FindName("QuickPreviewWindowButton");
        var sidebar = (Button)main.FindName("SidebarQuickPreviewWindowButton");
        var phone = DeviceViewModel.FromNative(new NativeDeviceInfo
        {
            Udid = "preview-toggle-fixture", Name = "Preview test", State = ConnectionState.Ready,
        }, DeviceAppearance.Unknown);
        using var session = core.CreateExternalSession(phone.Udid, false, 0).Handle ??
            throw new InvalidOperationException("Could not create the external preview session.");
        var frame = Enumerable.Repeat((byte)128, 360 * 720 * 3 / 2).ToArray();
        void Settle()
        {
            main.UpdateLayout();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(200));
        }
        void Click(Button button)
        {
            InteractionAssert(button.IsEnabled, $"Disabled action {button.Name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
        }
        void CheckLabel(string key)
        {
            var expected = LocalizationService.Get(key);
            foreach (var button in new[] { toolbar, sidebar })
                InteractionAssert(AutomationProperties.GetName(button) == expected && Equals(button.ToolTip, expected) &&
                    ((Panel)button.Content).Children.OfType<TextBlock>().Single().Text == expected,
                    $"Stale preview action on {button.Name}, expected {expected}.");
        }
        try
        {
            sessions.Set(new DeviceCaptureState { Udid = phone.Udid, Handle = session });
            KeyboardCall(vm, "SetSelectedDevice", phone, false);
            core.PushExternalFrame(session, 1, 360, 720, frame);
            KeyboardCall(vm, "ApplyCaptureStatus", core.GetDeviceSessionStatus(session));
            Settle();
            InteractionAssert(host.IsVisible && vm.HasMirroringVideo, "Missing initial video.");
            Click(toolbar);
            var first = manager.FindWindow(manager.GetWindowHandle(phone.Udid)) ??
                throw new InvalidOperationException("The toolbar did not detach the preview.");
            InteractionAssert(detached.IsVisible && !host.IsVisible, "Main preview stayed visible on detach.");
            InteractionAssert(first.GetCurrentLayout() is { Fixed: false }, "A fresh independent window must be movable.");
            InteractionAssert(UnfixGetWindowRect(first.Handle, out var bounds), "Missing independent window bounds.");
            var center = (nint)((((bounds.Top + bounds.Bottom) / 2) << 16) |
                (((bounds.Left + bounds.Right) / 2) & 0xffff));
            InteractionAssert(MappingSendMessage(first.Handle, 0x84, 0, center) == 2,
                "The picture must be draggable without reverse control.");
            Click(toolbar);
            InteractionAssert(first.Handle == 0 && !manager.IsOpen(phone) && host.IsVisible && !detached.IsVisible &&
                vm.CurrentSessionHandle == session.RawHandle, "Second toolbar click must restore the same active session.");
            CheckLabel("SeparateWindow");
            Click(sidebar);
            CheckLabel("ReturnToMainPreview");
            var same = manager.GetWindowHandle(phone.Udid);
            var reopen = manager.ShowAsync(phone);
            WaitReviewTask(reopen);
            InteractionAssert(reopen.Result.Success && manager.GetWindowHandle(phone.Udid) == same,
                "Explicit show requests must remain idempotent.");
            var restore = (Button)main.FindName("ReturnToMainPreviewButton");
            InteractionAssert(restore.IsVisible && restore.IsHitTestVisible, "Return button cannot be clicked.");
            Click(restore);
            core.PushExternalFrame(session, 1, 360, 720, frame);
            Settle();
            InteractionAssert(!manager.IsOpen(phone) && host.IsVisible && host.FrameDimensions == (360, 720),
                "Returning from the placeholder must restore the rendered video.");
            KeyboardCall(main, "OnProjectionSettingsRequested", phone.Udid);
            var settings = (Window)KeyboardField(main, "_projectionSettingsWindow");
            try
            {
                ((RadioButton)settings.FindName("ProjectionSettingsTab")).IsChecked = true;
                Settle();
                var action = Visuals(settings).OfType<Button>().Single(button =>
                    Equals(button.Content, LocalizationService.Get("SeparateWindow")));
                Click(action);
                InteractionAssert(Equals(action.Content, LocalizationService.Get("ReturnToMainPreview")),
                    "Standalone settings did not offer a return action.");
                Click(action);
                InteractionAssert(!manager.IsOpen(phone) && host.IsVisible, "Standalone settings could not restore video.");
            }
            finally { settings.Close(); }
            Click(toolbar);
            var locked = manager.FindWindow(manager.GetWindowHandle(phone.Udid))!;
            locked.ToggleFixedWindow();
            var router = (KeyboardInputRouter)KeyboardField(main, "_keyboardRouter");
            var foreground = KeyboardField(main, "_keyboardForegroundWindow");
            SetKeyboardField(main, "_keyboardForegroundWindow", (Func<nint>)(() => locked.Handle));
            try
            {
                var binding = router.Shortcuts.Match('P', KeyboardShortcut.Control | KeyboardShortcut.Shift);
                InteractionAssert(binding?.Name == "PreviewWindow", "The selected preview lost its toggle shortcut.");
                binding!.Execute();
                Settle();
                InteractionAssert(!manager.IsOpen(phone) && host.IsVisible, "Shortcut could not return a locked preview.");
            }
            finally { SetKeyboardField(main, "_keyboardForegroundWindow", foreground); }
            CheckLabel("SeparateWindow");
            Click(toolbar);
            var background = manager.GetWindowHandle(phone.Udid);
            InteractionAssert(manager.GetCurrentLayout(phone.Udid) is { Fixed: true },
                "Returning to the workspace changed an explicit window lock.");
            vm.BeginMediaCast(1);
            SetKeyboardField(main, "_mediaCastActive", true);
            Settle();
            CheckLabel("SeparateWindow");
            Click(toolbar);
            CheckLabel("ReturnToMainPreview");
            InteractionAssert(detached.IsVisible && KeyboardField(main, "_mediaCastPreviewWindow") is not null,
                "Media casting did not detach.");
            Click(sidebar);
            InteractionAssert(vm.IsMediaCasting && ((Grid)main.FindName("MediaCastSurface")).IsVisible &&
                KeyboardField(main, "_mediaCastPreviewWindow") is null && manager.GetWindowHandle(phone.Udid) == background,
                "Returning media must preserve playback and the other device window.");
            CheckLabel("SeparateWindow");
            Console.WriteLine("PASS toolbar, sidebar, placeholder, shortcut, lock history, session reuse, media return and source isolation.");
        }
        finally
        {
            manager.FindWindow(manager.GetWindowHandle(phone.Udid))?.Dispose();
            KeyboardCall(vm, "set_IsCapturing", false);
            SetKeyboardField(vm, "_selectedDevice", null);
            NativeCore.SelectPreviewSession(null);
            sessions.Remove(phone.Udid);
            CloseWorkspaceTestWindow(main);
            app.Shutdown();
        }
        return 0;
    }
}
