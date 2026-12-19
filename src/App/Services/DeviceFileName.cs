using System.IO;

namespace IPhoneMirror.App.Services;

internal static class DeviceFileName
{
    internal static string Label(string displayName)
    {
        // Windows paths and FFmpeg must agree on the exact UTF-16 name.
        const int limit = 60;
        var length = Math.Min(displayName.Length, limit);
        if (length < displayName.Length && char.IsSurrogatePair(displayName, length - 1))
            length--;
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(displayName.Take(length).Select(c => invalid.Contains(c) ? '_' : c)).Trim();
    }
}
