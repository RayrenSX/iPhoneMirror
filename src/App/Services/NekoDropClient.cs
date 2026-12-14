using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace IPhoneMirror.App.Services;

internal static class NekoDropClient
{
    internal const string ReleasePage = "https://github.com/zheznanohana/nekodrop/releases";
    internal static Version MinimumVersion { get; } = new(2, 8, 0);
    private const string InstallKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{6C1F2E7A-4B8E-4E57-9C61-5E2B1D0A9F31}_is1";

    internal static string? FindExecutable(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return IsSupportedExecutable(configuredPath) ? configuredPath : null;

        foreach (var root in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hive = RegistryKey.OpenBaseKey(root, view);
            using var registration = hive.OpenSubKey(InstallKey);
            if (registration?.GetValue("InstallLocation") is not string directory || !Path.IsPathFullyQualified(directory)) continue;
            var executable = Path.Combine(directory, "nekodrop.exe");
            if (IsSupportedExecutable(executable)) return executable;
        }
        foreach (var directory in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") })
        {
            var executable = Path.Combine(directory, "NekoDrop", "nekodrop.exe");
            if (IsSupportedExecutable(executable)) return executable;
        }
        return null;
    }

    private static bool IsSupportedExecutable(string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetFileName(path), "nekodrop.exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path)) return false;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            return new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart) >= MinimumVersion;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static ProcessStartInfo CreateStartInfo(
        string executable, IReadOnlyList<string> files, bool showHistory = false)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
        };
        if (showHistory)
        {
            start.ArgumentList.Add("nekodrop:history");
        }
        else if (files.Count > 0)
        {
            start.ArgumentList.Add("--send");
            foreach (var path in files)
            {
                if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Expected an absolute file path.", nameof(files));
                start.ArgumentList.Add(path);
            }
        }
        return start;
    }
}
