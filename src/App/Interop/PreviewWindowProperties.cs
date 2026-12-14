using System.Runtime.InteropServices;

namespace IPhoneMirror.App.Interop;

internal static class PreviewWindowProperties
{
    internal const string MainPreviewProperty = "iPhoneMirrorMainPreview";
    internal const string PendingPreviewGeometry = "iPhoneMirrorPendingPreviewGeometry";
    internal const string AppliedPreviewGeometry = "iPhoneMirrorAppliedPreviewGeometry";

    internal static void ResetFrameGeometry(nint window)
    {
        if (GetPropW(window, MainPreviewProperty) == 0) return;
        _ = RemovePropW(window, PendingPreviewGeometry);
        _ = SetPropW(window, AppliedPreviewGeometry, 1);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetPropW(nint window, string name, nint value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint GetPropW(nint window, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint RemovePropW(nint window, string name);
}
