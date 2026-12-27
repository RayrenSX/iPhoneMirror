using System.Runtime.InteropServices;

namespace IPhoneMirror.App.Services;

// A child EDIT gives the active Windows IME a real input context and caret in
// both native and WPF previews. Never change the user's system input method.
internal sealed class ComputerImeHost : IDisposable
{
    private readonly SubclassProc _proc;
    private readonly Action<string> _commit;
    private nint _handle;
    private bool _accepting;
    internal nint Parent { get; }
    internal bool HasFocus => _handle != 0 && GetFocus() == _handle;
    internal bool Composing { get; private set; }

    internal ComputerImeHost(nint parent, Action<string> commit)
    {
        Parent = parent;
        _commit = commit;
        _proc = OnMessage;
        _handle = CreateWindowExW(0, "EDIT", "", 0x50000080, 16, 44, 1, 1, parent, 0, 0, 0);
        if (_handle != 0 && !SetWindowSubclass(_handle, _proc, 1, 0)) Dispose();
    }

    internal bool Focus()
    {
        if (_handle == 0) return false;
        if (!HasFocus) SetFocus(_handle);
        return _accepting = HasFocus;
    }

    private void Composition(bool visible)
    {
        if (Composing == visible) return;
        Composing = visible;
        SetWindowPos(_handle, 0, 0, 0, visible ? 192 : 1, visible ? 24 : 1, 0x12);
    }

    private nint OnMessage(nint hwnd, uint message, nint w, nint l, nuint id, nuint data)
    {
        switch (message)
        {
            case 0x0008: // WM_KILLFOCUS: do not confirm a partial syllable on blur.
                _accepting = false;
                Composition(false);
                break;
            case 0x010D: // WM_IME_STARTCOMPOSITION
                if (_accepting) Composition(true);
                break;
            case 0x010F when (l & 0x800) != 0: // WM_IME_COMPOSITION, GCS_RESULTSTR
                var context = ImmGetContext(hwnd);
                if (context == 0) break;
                try
                {
                    var length = ImmGetCompositionStringW(context, 0x800, null, 0);
                    if (_accepting && length is > 0 and <= 65536)
                    {
                        var text = new char[length / 2];
                        if (ImmGetCompositionStringW(context, 0x800, text, length) == length)
                            _commit(new string(text));
                    }
                }
                finally { ImmReleaseContext(hwnd, context); }
                // Do not let DefWindowProc synthesize a second WM_IME_CHAR.
                if ((l & 8) == 0) Composition(false);
                return 0;
            case 0x010E: // WM_IME_ENDCOMPOSITION
                Composition(false);
                break;
            case 0x0102: // WM_CHAR, including non-IME keyboard layouts
            case 0x0286: // WM_IME_CHAR for legacy input methods
                if (_accepting && !char.IsControl((char)w)) _commit(((char)w).ToString());
                return 0;
            case 0x0302: // Paste is owned by the device shortcut.
                return 0;
            case 0x0082: // WM_NCDESTROY
                _handle = 0;
                _accepting = false;
                break;
        }
        return DefSubclassProc(hwnd, message, w, l);
    }

    public void Dispose()
    {
        _accepting = false;
        if (_handle == 0) return;
        if (Composing)
        {
            var context = ImmGetContext(_handle);
            if (context != 0)
            {
                ImmNotifyIME(context, 0x15, 4, 0); // NI_COMPOSITIONSTR / CPS_CANCEL
                ImmReleaseContext(_handle, context);
            }
        }
        if (HasFocus) SetFocus(Parent);
        DestroyWindow(_handle);
        _handle = 0;
    }

    private delegate nint SubclassProc(nint hwnd, uint msg, nint w, nint l, nuint id, nuint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(int ex, string name, string text, int style, int x, int y, int width, int height, nint parent, nint menu, nint module, nint param);
    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, int flags);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nint w, nint l);
    [DllImport("imm32.dll")] private static extern nint ImmGetContext(nint hwnd);
    [DllImport("imm32.dll")] private static extern bool ImmReleaseContext(nint hwnd, nint context);
    [DllImport("imm32.dll")] private static extern bool ImmNotifyIME(nint context, int action, int index, int value);
    [DllImport("imm32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int ImmGetCompositionStringW(nint context, int index, [Out] char[]? buffer, int length);
}
