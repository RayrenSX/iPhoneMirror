using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using IPhoneMirror.App.Localization;

namespace IPhoneMirror.App.Services;

internal sealed record CompactLaunchOptions(bool Enabled, string? DeviceId, bool AutomationBackground = false)
{
    internal bool IsCompactProjection => Enabled && !AutomationBackground;

    internal static CompactLaunchOptions Parse(IReadOnlyList<string> arguments)
    {
        var enabled = false;
        var background = false;
        string? device = null;
        for (var index = 0; index < arguments.Count; ++index)
        {
            if (arguments[index] == "--automation-background") { enabled = true; background = true; }
            else if (arguments[index] == "--compact") enabled = true;
            else if (arguments[index] == "--device")
            {
                if (++index >= arguments.Count || string.IsNullOrWhiteSpace(arguments[index]) ||
                    arguments[index].StartsWith("--", StringComparison.Ordinal) || device is not null)
                    throw new ArgumentException(LocalizationService.Get("CompactLaunchInvalidArguments"));
                device = arguments[index];
                enabled = true;
            }
        }
        return new(enabled, device, background);
    }

    internal int SelectDevice(IReadOnlyList<string> availableIds)
    {
        if (DeviceId is null) return availableIds.Count == 1 ? 0 : -1;
        for (var index = 0; index < availableIds.Count; ++index)
            if (string.Equals(DeviceId, availableIds[index], StringComparison.OrdinalIgnoreCase)) return index;
        return -1;
    }

    internal static string QuoteArgument(string value)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { ++slashes; continue; }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
            result.Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    internal static string CreateDesktopShortcut(string deviceId, string displayName) =>
        CreateShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), deviceId, displayName);

    internal static string CreateShortcut(string desktop, string deviceId, string displayName)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path is unavailable.");
        if (string.IsNullOrEmpty(desktop)) throw new DirectoryNotFoundException("Desktop directory is unavailable.");
        var safeName = DeviceFileName.Label(displayName).TrimEnd('.');
        var stem = "Mirract - " + (safeName.Length == 0 ? "iPhone" : safeName);
        var destination = Path.Combine(desktop, stem + ".lnk");
        for (var suffix = 2; File.Exists(destination); ++suffix)
            destination = Path.Combine(desktop, $"{stem} ({suffix}).lnk");
        // WScript.Shell can convert a Unicode path through the system code page.
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(executable);
            link.SetWorkingDirectory(Path.GetDirectoryName(executable)!);
            link.SetArguments("--compact --device " + QuoteArgument(deviceId));
            link.SetDescription(displayName);
            link.SetIconLocation(executable, 0);
            ((IPersistFile)link).Save(destination, true);
            return destination;
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(IntPtr path, int size, IntPtr findData, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription(IntPtr text, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory(IntPtr path, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments(IntPtr args, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out ushort key);
        void SetHotkey(ushort key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation(IntPtr path, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
