using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Interop;
using static IPhoneMirror.App.Interop.PreviewWindowProperties;

namespace IPhoneMirror.App.Controls;

internal sealed class NativePreviewHost : HwndHost
{
    private const int WmNcHitTest = 0x0084;
    private const int WmMouseMove = 0x0200;
    private const uint PmRemove = 0x0001;
    private const int WmEraseBackground = 0x0014;
    private const int WmPaint = 0x000F;
    private const int HtTransparent = -1;
    private const int WsChild = 0x40000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsClipChildren = 0x02000000;
    private const int GwlStyle = -16;
    private const int WsExNoRedirectionBitmap = 0x00200000;
    private const int WmPreviewGeometryChanged = 0x8140;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoCopyBits = 0x0100;
    private nint _window;
    private nint _arrangingFrameGeometry;
    private bool _presentationVisible;
    private byte _capturedMouseButtons;
    private (int Left, int Top, int Right, int Bottom)? _appliedClip;
    private (int X, int Y, int Width, int Height)? _appliedPosition;

    internal FrameButtonInput FrameButtons { get; } = new();
    internal bool CapturePointerInput { get; set; }
    private readonly NativePreviewMouse _windowMouse = new();
    internal bool BluetoothWindowMouseEnabled { get; set; }
    internal bool CaptureTouchInput { get; set; }
    internal bool SuppressMouseMove { get; set; }
    // Raw Input owns button and wheel transitions while Bluetooth control is
    // active. Suppress legacy messages that leak from the child HWND so a
    // duplicate up/down cannot overwrite the HID button state.
    internal bool SuppressLegacyMouseButtons { get; set; }

    internal void ReleasePointerCapture()
    {
        FrameButtons.Cancel();
        _capturedMouseButtons = 0;
        // WM_CAPTURECHANGED may transfer capture to the title-bar move loop.
        // Releasing the new owner's capture here would interrupt window dragging.
        if (_window != 0 && GetCapture() == _window) _ = ReleaseCapture();
    }
    internal nint WindowHandle => _window;

    internal (uint Width, uint Height)? FrameDimensions
    {
        get
        {
            if (_window == 0) return null;
            var geometry = _arrangingFrameGeometry != 0 &&
                GetPropW(_window, PendingPreviewGeometry) == _arrangingFrameGeometry
                ? _arrangingFrameGeometry : GetPropW(_window, AppliedPreviewGeometry);
            var packed = unchecked((uint)geometry.ToInt64());
            return packed > ushort.MaxValue ? (packed >> 16, packed & 0xFFFF) : null;
        }
    }

    internal static void EnableParentPainting(nint window)
    {
        var style = GetWindowLongW(window, GwlStyle);
        if ((style & WsClipChildren) != 0)
            _ = SetWindowLongW(window, GwlStyle, style & ~WsClipChildren);
    }

    internal static void KeepParentPainting(nint styleIndex, nint styleChange)
    {
        if (styleIndex != GwlStyle || styleChange == 0) return;
        // STYLESTRUCT stores oldStyle followed by newStyle, both DWORDs.
        var proposed = Marshal.ReadInt32(styleChange, sizeof(int));
        if ((proposed & WsClipChildren) != 0)
            Marshal.WriteInt32(styleChange, sizeof(int), proposed & ~WsClipChildren);
    }

    internal event EventHandler<PreviewPointerEventArgs>? PointerInput;
    internal event EventHandler<PreviewKeyboardEventArgs>? KeyboardInput;
    internal event Action<string[]>? FilesDropped;
    internal event Action<(uint Width, uint Height)?>? FrameGeometryChanged;

    public NativePreviewHost()
    {
        // Ancestor bounds can change without changing this HWND's size (for
        // example a sidebar reveal or a NavigationView width transition).
        LayoutUpdated += (_, _) => UpdateWindowRegion();
        FrameButtons.FocusPreview = () =>
        {
            if (GetFocus() == _window) return;
            Focus();
            SetFocus(_window);
        };
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        // Keep WPF's HwndHost automation provider, which owns the interop
        // child. Forward logical focus (including UIA SetFocus) to the HWND
        // that actually receives keyboard input and focus-loss releases.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
            new Action(() =>
            {
                // Finish WPF/UIA's focus transaction before handing focus to
                // the HWND. Synchronous handoff makes UIA report a failure.
                if (_window != 0 && IsKeyboardFocused) SetFocus(_window);
            }));
    }

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetFocus();

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _window = CreateWindowExW(WsExNoRedirectionBitmap, "STATIC", string.Empty,
            WsChild | WsClipSiblings | WsClipChildren,
            0, 0, 1, 1, hwndParent.Handle, 0, 0, 0);
        if (_window == 0) throw new InvalidOperationException(
            LocalizationService.Get("PreviewChildCreateFailed"));
        _ = SetPropW(_window, MainPreviewProperty, 1);
        ResetFrameGeometry(_window);
        NativeTouchInput.RegisterTouchWindow(_window);
        NativeFileDrop.DragAcceptFiles(_window, true);
        if (!Activate())
        {
            _ = RemovePropW(_window, MainPreviewProperty);
            _ = RemovePropW(_window, AppliedPreviewGeometry);
            DestroyWindow(_window);
            _window = 0;
            throw new InvalidOperationException(LocalizationService.Get("PreviewRendererAttachFailed"));
        }
        if (_presentationVisible) _ = ShowWindow(_window, SwShowNoActivate);
        return new HandleRef(this, _window);
    }

    /// <summary>
    /// Makes this host the single native preview target.  The native renderer
    /// intentionally owns one swap chain, so main/fullscreen/OBS windows hand
    /// ownership to each other instead of rendering the same frame twice.
    /// </summary>
    internal bool Activate()
    {
        if (_window == 0) return false;
        return PreviewAttachmentCoordinator.Activate(_window);
    }

    /// <summary>
    /// Stops and removes the renderer targeting this HWND while retaining the
    /// WPF host so it can be activated again when the main preview returns.
    /// </summary>
    internal void Deactivate()
    {
        if (_window == 0) return;
        PreviewAttachmentCoordinator.Deactivate(_window);
    }

    internal bool ForceRefresh()
    {
        if (_window == 0) return false;
        // Prefer a cheap re-present of the newest decoded frame. Older core
        // builds do not expose that entry point, so retain reattachment as a
        // compatibility fallback.
        return PreviewAttachmentCoordinator.Refresh(_window);
    }

    internal void SetPresentationVisible(bool visible)
    {
        if (_presentationVisible == visible) return;
        _presentationVisible = visible;
        if (!visible && BluetoothWindowMouseEnabled)
            PointerInput?.Invoke(this, new PreviewPointerEventArgs(PreviewPointerKind.Reset, 0, 0, 0, 0));
        if (_window != 0) _ = ShowWindow(_window, visible ? SwShowNoActivate : SwHide);
    }

    protected override void OnWindowPositionChanged(System.Windows.Rect rcBoundingBox)
    {
        // The default HwndHost move preserves client pixels. During a sidebar
        // transition those pixels belong to the previous DComp/WPF geometry,
        // leaving a second phone outline until both surfaces repaint.
        var position = ((int)rcBoundingBox.X, (int)rcBoundingBox.Y,
            Math.Max(0, (int)rcBoundingBox.Width), Math.Max(0, (int)rcBoundingBox.Height));
        if (_window != 0 && _appliedPosition != position &&
            SetWindowPos(_window, 0, position.Item1, position.Item2, position.Item3, position.Item4,
                SwpNoZOrder | SwpNoActivate | SwpNoCopyBits))
            _appliedPosition = position;
        UpdateWindowRegion();
    }

    private void UpdateWindowRegion()
    {
        if (_window == 0) return;
        // A dispatcher callback can enter on a different DPI context from
        // the HWND. Use the same physical coordinates for WPF and Win32.
        var previousDpi = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(_window));
        try
        {
            if (GetClientRect(_window, out var rect))
                ApplyWindowRegion(Math.Max(1, rect.Right - rect.Left),
                    Math.Max(1, rect.Bottom - rect.Top));
        }
        finally
        {
            if (previousDpi != 0) _ = SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private void ApplyWindowRegion(int width, int height)
    {
        // DirectComposition owns the antialiased silhouette. The native region
        // only constrains the child to rectangular ancestor bounds.
        var bounds = GetAncestorClip(width, height);
        (int Left, int Top, int Right, int Bottom)? clip =
            bounds == (0, 0, width, height) ? null : bounds;
        if (_appliedClip == clip) return;
        if (clip is null)
        {
            if (SetWindowRgn(_window, 0, true) != 0) _appliedClip = null;
            return;
        }
        var region = CreateRectRgn(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        if (region == 0) return;
        // SetWindowRgn owns the region after success.
        if (SetWindowRgn(_window, region, true) == 0) _ = DeleteObject(region);
        else _appliedClip = clip;
    }

    private (int Left, int Top, int Right, int Bottom) GetAncestorClip(int width, int height)
    {
        var left = 0; var top = 0; var right = width; var bottom = height;
        if (!GetWindowRect(_window, out var nativeBounds) || PresentationSource.FromVisual(this) is null)
            return (left, top, right, bottom);
        for (var ancestor = VisualTreeHelper.GetParent(this); ancestor is not null;
            ancestor = VisualTreeHelper.GetParent(ancestor))
        {
            if (ancestor is not FrameworkElement { ClipToBounds: true } element) continue;
            var first = element.PointToScreen(new Point());
            var last = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            left = Math.Max(left, (int)Math.Round(first.X - nativeBounds.Left));
            top = Math.Max(top, (int)Math.Round(first.Y - nativeBounds.Top));
            right = Math.Min(right, (int)Math.Round(last.X - nativeBounds.Left));
            bottom = Math.Min(bottom, (int)Math.Round(last.Y - nativeBounds.Top));
        }
        left = Math.Clamp(left, 0, width); top = Math.Clamp(top, 0, height);
        return (left, top, Math.Clamp(right, left, width), Math.Clamp(bottom, top, height));
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        FrameButtons.Cancel();
        PreviewAttachmentCoordinator.Unregister(hwnd.Handle);
        if (hwnd.Handle != 0)
        {
            _ = RemovePropW(hwnd.Handle, MainPreviewProperty);
            _ = RemovePropW(hwnd.Handle, PendingPreviewGeometry);
            _ = RemovePropW(hwnd.Handle, AppliedPreviewGeometry);
            DestroyWindow(hwnd.Handle);
        }
        _window = 0;
        _arrangingFrameGeometry = 0;
        _windowMouse.OnLeave();
        _appliedClip = null;
        _appliedPosition = null;
    }

    protected override nint WndProc(nint hwnd, int message, nint wParam, nint lParam,
        ref bool handled)
    {
        if (message == WmPreviewGeometryChanged)
        {
            var pending = GetPropW(hwnd, PendingPreviewGeometry);
            if (pending != 0 && pending != _arrangingFrameGeometry &&
                pending != GetPropW(hwnd, AppliedPreviewGeometry))
            {
                var previousDimensions = FrameDimensions;
                // A rapid reversal must also wait while this layout is in flight.
                _ = SetPropW(hwnd, AppliedPreviewGeometry, 1);
                _arrangingFrameGeometry = pending;
                FrameGeometryChanged?.Invoke(previousDimensions);
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (hwnd != _window || _arrangingFrameGeometry != pending) return;
                    if (GetPropW(hwnd, PendingPreviewGeometry) == pending)
                    {
                        // Finish the queued width fit and move the child HWND before presentation.
                        UpdateLayout();
                        UpdateWindowPos();
                        _ = SetPropW(hwnd, AppliedPreviewGeometry, pending);
                    }
                    _arrangingFrameGeometry = 0;
                });
            }
            handled = true;
            return 0;
        }
        if (message == NativeFileDrop.Message)
        {
            var paths = NativeFileDrop.Read(wParam);
            FilesDropped?.Invoke(paths);
            handled = true;
            return 0;
        }
        if (message == 0x0046 && lParam != 0) // WM_WINDOWPOSCHANGING
        {
            // SetWindowRgn also issues a position transaction. Cover that path
            // as well as explicit host moves so it cannot retain stale pixels.
            DisableClientPixelCopy(lParam);
        }
        if (message == NativePreviewMouse.WmMouseLeave)
        {
            _windowMouse.OnLeave();
            if (BluetoothWindowMouseEnabled)
                PointerInput?.Invoke(this, new PreviewPointerEventArgs(PreviewPointerKind.Reset, 0, 0, 0, 0));
        }
        if (message == NativeTouchInput.WmTouch)
        {
            var (width, height) = GetClientSize();
            var (sourceWidth, sourceHeight) = FrameDimensions.GetValueOrDefault();
            NativeTouchInput.Dispatch(hwnd, wParam, lParam, CapturePointerInput && CaptureTouchInput,
                width, height, sourceWidth, sourceHeight, 0, input =>
                {
                    if (input.Kind == PreviewPointerKind.TouchDown) { Focus(); SetFocus(hwnd); }
                    PointerInput?.Invoke(this, input);
                });
            handled = true;
            return 0;
        }
        if (CapturePointerInput && CaptureTouchInput && NativeTouchInput.IsPromotedMouseMessage(message))
        {
            handled = true;
            return 0;
        }
        if (_capturedMouseButtons == 0 && FrameButtons.Handle(hwnd, message, wParam, lParam, ref handled))
            return message == 0x0020 ? 1 : 0;
        if (message == WmNcHitTest)
        {
            if (CapturePointerInput)
            {
                handled = true;
                return 1; // HTCLIENT
            }
            // Let the borderless top-level native preview own drag/resize hit
            // testing even though this native child covers the whole client.
            handled = true;
            return HtTransparent;
        }
        if (message == 0x0020 && CapturePointerInput) // WM_SETCURSOR
        {
            // Consuming this message also owns the cursor shape. Otherwise a
            // resize/hand cursor from the previous surface remains in use.
            // Setting the shape leaves Bluetooth's visibility state intact.
            NativeCursor.SetArrow();
            handled = true;
            return 1;
        }
        if (CapturePointerInput)
        {
            // Button-up clears our mask before ReleaseCapture synchronously
            // sends WM_CAPTURECHANGED. That is a completed click, not a reset.
            if (message == 0x0215 && _capturedMouseButtons == 0 && !BluetoothWindowMouseEnabled)
            {
                handled = true;
                return 0;
            }
            if (message is 0x0008 or 0x001F or 0x0215) // focus/capture lost
            {
                ReleasePointerCapture();
                PointerInput?.Invoke(this, new PreviewPointerEventArgs(
                    PreviewPointerKind.Reset, 0, 0, 0, 0));
                KeyboardInput?.Invoke(this, new PreviewKeyboardEventArgs(
                    PreviewKeyboardKind.Reset, 0));
            }
            switch (message)
            {
                case WmMouseMove:
                    if (SuppressMouseMove)
                    {
                        handled = true;
                        return 0;
                    }
                    if (BluetoothWindowMouseEnabled) _windowMouse.TrackLeave(hwnd);
                    else lParam = DrainQueuedMouseMoves(_window, wParam, lParam);
                    RaiseMouseInput(PreviewPointerKind.Move, lParam, 0, 0,
                        NativePreviewMouse.PressedButtons(wParam));
                    handled = true;
                    return 0;
                case 0x0201: // WM_LBUTTONDOWN
                case 0x0204: // WM_RBUTTONDOWN
                case 0x0207: // WM_MBUTTONDOWN
                case 0x020B: // WM_XBUTTONDOWN
                case 0x0203 when BluetoothWindowMouseEnabled || CaptureTouchInput: // WM_LBUTTONDBLCLK
                case 0x0206 when BluetoothWindowMouseEnabled || CaptureTouchInput: // WM_RBUTTONDBLCLK
                case 0x0209 when BluetoothWindowMouseEnabled: // WM_MBUTTONDBLCLK
                    // STATIC children do not take keyboard focus on click.
                    // Restore both WPF and native focus after a toolbar/editor
                    // interaction before dispatching this preview input.
                    // Re-focusing an already focused HWND through WPF briefly
                    // blurs it and retires held shortcut modifiers (e.g. Ctrl).
                    if (GetFocus() != _window)
                    {
                        Focus();
                        SetFocus(_window);
                    }
                    if (SuppressLegacyMouseButtons)
                    {
                        handled = true;
                        return message is 0x020B or 0x020C ? 1 : 0;
                    }
                    if (BluetoothWindowMouseEnabled) _windowMouse.TrackLeave(hwnd);
                    else
                    {
                        var firstButton = _capturedMouseButtons == 0;
                        _capturedMouseButtons |= MouseButtonFromMessage(message, wParam);
                        if (firstButton) _ = SetCapture(_window);
                    }
                    RaiseMouseInput(PreviewPointerKind.ButtonDown, lParam, MouseButtonFromMessage(message, wParam), mouseKeys: wParam);
                    handled = true;
                    return message is 0x020B or 0x020C ? 1 : 0;
                case 0x0202: // WM_LBUTTONUP
                case 0x0205: // WM_RBUTTONUP
                case 0x0208: // WM_MBUTTONUP
                case 0x020C: // WM_XBUTTONUP
                    if (SuppressLegacyMouseButtons)
                    {
                        handled = true;
                        return message is 0x020B or 0x020C ? 1 : 0;
                    }
                    _capturedMouseButtons = (byte)(_capturedMouseButtons & ~MouseButtonFromMessage(message, wParam));
                    RaiseMouseInput(PreviewPointerKind.ButtonUp, lParam, MouseButtonFromMessage(message, wParam));
                    if (!BluetoothWindowMouseEnabled && _capturedMouseButtons == 0) _ = ReleaseCapture();
                    handled = true;
                    return message is 0x020B or 0x020C ? 1 : 0;
                case 0x020A: // WM_MOUSEWHEEL
                    if (SuppressLegacyMouseButtons)
                    {
                        handled = true;
                        return 0;
                    }
                    if (!NativePreviewMouse.TryGetWheelClientPosition(hwnd, lParam, out lParam))
                        break;
                    if (BluetoothWindowMouseEnabled) _windowMouse.TrackLeave(hwnd);
                    RaiseMouseInput(PreviewPointerKind.Wheel, lParam, 0, (short)((long)wParam >> 16),
                        NativePreviewMouse.PressedButtons(wParam));
                    handled = true;
                    return 0;
                case 0x0100: // WM_KEYDOWN
                case 0x0104: // WM_SYSKEYDOWN
                    KeyboardInput?.Invoke(this, new PreviewKeyboardEventArgs(
                        PreviewKeyboardKind.Down, (int)wParam,
                        (int)(((long)lParam >> 16) & 0x1FF))
                    {
                        MessageTime = PreviewKeyboardEventArgs.ReadMessageTime(),
                        IsRepeat = ((long)lParam & (1L << 30)) != 0,
                    });
                    handled = true;
                    return 0;
                case 0x0102 when (((long)lParam >> 16) & 0xFF) == 0: // Posted WM_CHAR (no physical scan code).
                    KeyboardInput?.Invoke(this, new PreviewKeyboardEventArgs(
                        PreviewKeyboardKind.Text, 0) { Text = ((char)wParam).ToString() });
                    handled = true;
                    return 0;
                case 0x0101: // WM_KEYUP
                case 0x0105: // WM_SYSKEYUP
                    KeyboardInput?.Invoke(this, new PreviewKeyboardEventArgs(
                        PreviewKeyboardKind.Up, (int)wParam,
                        (int)(((long)lParam >> 16) & 0x1FF)) { MessageTime = PreviewKeyboardEventArgs.ReadMessageTime() });
                    handled = true;
                    return 0;
            }
        }
        if (message is WmPaint or WmEraseBackground)
        {
            // A STATIC child can paint into its parent's redirection surface.
            // Leave that surface visible through the composition's alpha.
            if (message == WmPaint) _ = ValidateRect(hwnd, 0);
            handled = true;
            return message == WmEraseBackground ? 1 : 0;
        }
        return base.WndProc(hwnd, message, wParam, lParam, ref handled);
    }

    private static short GetSignedLowWord(nint value) => unchecked((short)((long)value & 0xFFFF));
    private static short GetSignedHighWord(nint value) => unchecked((short)(((long)value >> 16) & 0xFFFF));
    private static byte MouseButtonFromMessage(int message, nint wParam) => message switch
    {
        0x0201 or 0x0202 or 0x0203 => 1,
        0x0204 or 0x0205 or 0x0206 => 2,
        0x020B or 0x020C => ((wParam.ToInt64() >> 16) & 0xffff) == 1 ? (byte)8 : (byte)16,
        _ => 4,
    };

    private void RaiseMouseInput(PreviewPointerKind kind, nint position, byte button, int wheel = 0,
        byte? windowsButtons = null, nint mouseKeys = 0)
    {
        if (PointerInput is not { } handler) return;
        var (width, height) = GetClientSize();
        var (sourceWidth, sourceHeight) = FrameDimensions.GetValueOrDefault();
        handler(this, new PreviewPointerEventArgs(kind, GetSignedLowWord(position), GetSignedHighWord(position),
            button, wheel, width, height, sourceWidth, sourceHeight) { WindowsButtons = windowsButtons, MouseKeys = mouseKeys });
    }

    private (int Width, int Height) GetClientSize()
    {
        if (_window == 0 || !GetClientRect(_window, out var rect)) return (1, 1);
        return (Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top));
    }

    private static nint DrainQueuedMouseMoves(nint hwnd, nint buttonState, nint currentLParam)
    {
        var latest = currentLParam;
        var queued = new NativeMessage();
        var drained = 0;
        // A queued hover must not overwrite a directly delivered drag. Never
        // coalesce across a button transition, even when Windows is busy.
        while (drained++ < 64 && PeekMessageW(ref queued, hwnd, WmMouseMove, 0x020E, 0) &&
            queued.Message == WmMouseMove && queued.WParam == buttonState &&
            PeekMessageW(ref queued, hwnd, WmMouseMove, WmMouseMove, PmRemove))
            latest = queued.LParam;
        return latest;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(int exStyle, string className, string windowName,
        int style, int x, int y, int width, int height, nint parent, nint menu,
        nint instance, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left;
        internal int Top;
        internal int Right;
        internal int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeWindowPosition
    {
        internal nint Window, InsertAfter;
        internal int X, Y, Width, Height;
        internal uint Flags;
    }

    internal static void DisableClientPixelCopy(nint windowPosition, bool resizeOnly = false)
    {
        if (windowPosition == 0) return;
        var position = Marshal.PtrToStructure<NativeWindowPosition>(windowPosition);
        // A pure top-level move keeps all client geometry unchanged. Let DWM
        // move its retained surface; invalidating that surface on every mouse
        // move adds repaint work without preventing any stale resize pixels.
        if (resizeOnly && (position.Flags & 0x0001) != 0) return; // SWP_NOSIZE
        position.Flags |= SwpNoCopyBits;
        Marshal.StructureToPtr(position, windowPosition, false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        internal nint Hwnd;
        internal uint Message;
        internal nint WParam;
        internal nint LParam;
        internal uint Time;
        internal int PointX;
        internal int PointY;
        internal uint Private;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern nint GetWindowDpiAwarenessContext(nint window);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter,
        int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ValidateRect(nint window, nint rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(nint window, int index, int value);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(ref NativeMessage message, nint window,
        uint minMessage, uint maxMessage, uint removeMessage);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint value);

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();
}

internal enum PreviewPointerKind { Move, ButtonDown, ButtonUp, Wheel, Reset, TouchDown, TouchMove, TouchUp }
internal sealed class PreviewPointerEventArgs : EventArgs
{
    internal PreviewPointerEventArgs(PreviewPointerKind kind, short x, short y,
        byte button, int wheel, int surfaceWidth = 1, int surfaceHeight = 1,
        uint sourceWidth = 0, uint sourceHeight = 0, int rotation = 0)
        : this(kind, (int)x, (int)y, button, wheel, surfaceWidth, surfaceHeight,
            sourceWidth, sourceHeight, rotation, 0, 0) { }

    internal PreviewPointerEventArgs(PreviewPointerKind kind, int x, int y,
        byte button, int wheel, int surfaceWidth, int surfaceHeight,
        uint sourceWidth, uint sourceHeight, int rotation,
        uint touchId, nint sourceWindow) =>
        (Kind, X, Y, Button, Wheel, SurfaceWidth, SurfaceHeight, SourceWidth,
            SourceHeight, Rotation, TouchId, SourceWindow) = (kind, x, y, button, wheel, surfaceWidth,
            surfaceHeight, sourceWidth, sourceHeight, rotation, touchId, sourceWindow);
    internal uint TouchId { get; }
    internal nint SourceWindow { get; }
    internal PreviewPointerKind Kind { get; }
    internal int X { get; }
    internal int Y { get; }
    internal byte Button { get; }
    internal byte? WindowsButtons { get; init; }
    // WM_LBUTTONDOWN contains the original modifier snapshot even if taking
    // focus has just reset a deferred keyboard shortcut candidate.
    internal nint MouseKeys { get; init; }
    internal int Wheel { get; }
    internal int SurfaceWidth { get; }
    internal int SurfaceHeight { get; }
    internal uint SourceWidth { get; }
    internal uint SourceHeight { get; }
    internal int Rotation { get; }
}
internal enum PreviewKeyboardKind { Down, Up, Reset, Text }
internal sealed class PreviewKeyboardEventArgs : EventArgs
{
    internal PreviewKeyboardEventArgs(PreviewKeyboardKind kind, int virtualKey,
        int scanCode = 0) => (Kind, VirtualKey, ScanCode) = (kind, virtualKey, scanCode);
    internal PreviewKeyboardKind Kind { get; }
    internal int VirtualKey { get; }
    internal int ScanCode { get; }
    internal string? Text { get; init; }
    internal uint? MessageTime { get; init; }
    internal bool IsRepeat { get; init; }
    internal static uint ReadMessageTime() => unchecked((uint)GetMessageTime());
    [DllImport("user32.dll")]
    private static extern int GetMessageTime();
}
