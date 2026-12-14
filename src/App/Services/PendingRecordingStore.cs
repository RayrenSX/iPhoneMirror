using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace IPhoneMirror.App.Services;

internal enum RecordingSaveResult { Saved, SavedWithRetainedCopy }

internal static class PendingRecordingStore
{
    private const string PartialSuffix = ".partial.mp4";

    internal static string DefaultDirectory => Path.Combine(
        Path.GetTempPath(), "iPhoneMirror", "PendingRecordings");

    internal static string CreatePath(string deviceName)
    {
        Directory.CreateDirectory(DefaultDirectory);
        var invalid = Path.GetInvalidFileNameChars();
        var label = string.Concat(deviceName.Take(60).Select(c => invalid.Contains(c) ? '_' : c)).Trim();
        return Path.Combine(DefaultDirectory,
            $"Mirract_{label}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.mp4");
    }

    internal static string CreateStagingPath(string completedPath)
    {
        var directory = Path.GetDirectoryName(completedPath);
        var name = Path.GetFileNameWithoutExtension(completedPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A complete recording path is required.",
                nameof(completedPath));
        return Path.Combine(directory, name + PartialSuffix);
    }

    // Omitting MOVEFILE_COPY_ALLOWED keeps a cross-volume move from writing directly
    // over an existing recording. Stage those copies beside the final destination.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existing, string destination, uint flags);

    internal static async Task<RecordingSaveResult> SaveAsync(string pendingPath, string savedPath)
    {
        var source = Path.GetFullPath(pendingPath);
        var destination = Path.GetFullPath(savedPath);
        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase) ||
            (source + ".finalized").Equals(destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a destination outside the pending recording file.");
        const uint replaceExisting = 1;
        const int notSameDevice = 17;
        if (!MoveFileExW(pendingPath, savedPath, replaceExisting))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != notSameDevice) throw new IOException("Unable to move the recording.", new Win32Exception(error));
            return await CopyAndDeleteAsync(pendingPath, savedPath);
        }
        RemoveOrphanMarker(pendingPath);
        return RecordingSaveResult.Saved;
    }

    internal static async Task<RecordingSaveResult> CopyAndDeleteAsync(string pendingPath, string savedPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(savedPath))!;
        var temporary = Path.Combine(directory, $".recording-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            await using (var source = new FileStream(pendingPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
            {
                created = true;
                await source.CopyToAsync(destination);
                await destination.FlushAsync();
            }
            try { File.Move(temporary, savedPath, overwrite: true); }
            catch (UnauthorizedAccessException error)
            {
                throw new IOException("Unable to replace the destination recording.", error);
            }
            created = false;
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
        // The destination is complete. A player or antivirus may keep the
        // original open, but retrying Save would replace a good recording.
        try { Discard(pendingPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogger.Exception("recording", "saved_source_cleanup_failed", error);
            return RecordingSaveResult.SavedWithRetainedCopy;
        }
        return RecordingSaveResult.Saved;
    }

    internal static void Discard(string pendingPath)
    {
        File.Delete(pendingPath);
        RemoveOrphanMarker(pendingPath);
    }

    internal static string PrepareStagingPath(string completedPath)
    {
        var staging = CreateStagingPath(completedPath);
        if (File.Exists(staging) && File.Exists(staging + ".finalized"))
            throw new IOException($"Save the retained recording before recording again: {staging}");
        File.Delete(staging + ".finalized");
        File.Delete(staging);
        return staging;
    }

    internal static string? ResolvePath(string? completedPath)
    {
        if (string.IsNullOrWhiteSpace(completedPath)) return null;
        var staging = CreateStagingPath(completedPath);
        if (File.Exists(staging) && File.Exists(staging + ".finalized")) return staging;
        return File.Exists(completedPath) ? completedPath : null;
    }

    internal static void PublishFinalized(string stagingPath, string destination)
    {
        // A marker distinguishes a fully muxed file from an interrupted MP4.
        // Keep it until the rename succeeds so a failed publish is recoverable.
        File.WriteAllText(stagingPath + ".finalized", string.Empty);
        File.Move(stagingPath, destination, overwrite: false);
        RemoveOrphanMarker(stagingPath);
    }

    private static void RemoveOrphanMarker(string sourcePath)
    {
        // Once the source MP4 is gone, an orphan marker cannot trigger recovery.
        try { File.Delete(sourcePath + ".finalized"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogger.Exception("recording", "finalized_marker_cleanup_failed", error);
        }
    }

    internal static string? FindLatest(string? directory = null) => FindCompleted(directory).FirstOrDefault();

    internal static IReadOnlyList<string> FindCompleted(string? directory = null)
    {
        directory ??= DefaultDirectory;
        if (!Directory.Exists(directory)) return [];
        try
        {
            return new DirectoryInfo(directory)
                .EnumerateFiles("*.mp4", SearchOption.TopDirectoryOnly)
                .Where(file => file.Length > 0 &&
                    (!file.Name.EndsWith(PartialSuffix,
                        StringComparison.OrdinalIgnoreCase) ||
                     File.Exists(file.FullName + ".finalized")))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => file.FullName)
                .ToArray();
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            DiagnosticLogger.Exception("recording", "pending_recording_scan_failed",
                error, ("directory", Path.GetFileName(directory)));
            return [];
        }
    }
}
