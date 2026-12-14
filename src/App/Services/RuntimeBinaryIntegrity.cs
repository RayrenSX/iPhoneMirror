using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace IPhoneMirror.App.Services;

internal static class RuntimeBinaryIntegrity
{
    private const int MaximumUsbTouchBridgeRuntimeFiles = 4096;
    private const int MaximumBridgeManifestBytes = 1024 * 1024;
    private static readonly IReadOnlyDictionary<string, string> WirelessHashes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["iPhoneMirror.AirPlayControl.dll"] =
                "85832a1f7805c20060b56ef48426db13831c7c2391e365dbe952e74cb0a70919",
            ["airplay2dll.dll"] =
                "1de23b0a1d7d9bddd545bf467269fbf5f6884a0b1b2c28f65e1331fc48862420",
            ["avcodec-58.dll"] =
                "ca12fe868993903fe36507e23030dd226b2c39f6c905610005f1aeeb2693c959",
            ["avutil-56.dll"] =
                "8da4b9ff2c577e935597f307eccaaca276b24084388385b2b10f535f7ac3fd27",
            ["dnssd.dll"] =
                "3f90b6b5cbac8d42a95a170e31e6c221b6e446ae49366b67620c1d52d5be635d",
            ["swresample-3.dll"] =
                "85226ae16655e83f00bec043df5c5096dd398d8b36a126baaea7d57417005309",
            ["swscale-5.dll"] =
                "7428b72f69bf9b26588b91b771fa17d49b2102f4972e6a97f95308ea32666542",
        };

    private const string FfmpegHash =
        "1326dde4c84ff1f96fe6b8916c5bed29e163e9b5dccf995f6f3db069d143ec5e";

    private static readonly Lazy<string[]?> AirPlayPhoneAudioTestHashes = new(() =>
    {
        using var stream = typeof(RuntimeBinaryIntegrity).Assembly.GetManifestResourceStream(
            "IPhoneMirror.App.Components.AirPlayPhoneAudioTest.sha256");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        var hashes = reader.ReadToEnd().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (hashes.Length != 2 || !hashes.All(IsSha256))
            throw new InvalidDataException("Invalid embedded AirPlay phone audio test hashes.");
        return hashes;
    });

    private static readonly Lazy<string> PublishedFfmpegHash = new(() =>
    {
        using var stream = typeof(RuntimeBinaryIntegrity).Assembly.GetManifestResourceStream(
            "IPhoneMirror.App.Components.Ffmpeg.sha256");
        if (stream is null) return FfmpegHash;
        using var reader = new StreamReader(stream);
        var hash = reader.ReadToEnd().Trim();
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid embedded FFmpeg integrity metadata.");
        return hash;
    });


    internal static bool VerifyWirelessDirectory(string directory,
        out string failure)
    {
        var testHashes = AirPlayPhoneAudioTestHashes.Value;
        foreach (var (name, expected) in WirelessHashes)
        {
            var hash = testHashes is null ? expected : name switch
            {
                "airplay2dll.dll" => testHashes[0],
                "dnssd.dll" => testHashes[1],
                _ => expected,
            };
            if (!VerifyFile(Path.Combine(directory, name), hash, out failure))
                return false;
        }
        failure = string.Empty;
        return true;
    }

    internal static bool IsTrustedFfmpeg(string path) =>
        VerifyFile(path, PublishedFfmpegHash.Value, out _);

    /// <summary>
    /// Checks the self-developed bridge's onedir payload before it is started.
    /// The manifest is produced next to the executable during packaging, so this
    /// detects a partial installer or a damaged upgrade before PyInstaller emits
    /// an opaque module-load error on a customer machine.
    /// </summary>
    internal static bool VerifyUsbTouchBridgeRuntime(string bridgePath,
        out string failure) =>
        CheckUsbTouchBridgeRuntime(bridgePath, repairPortableOverlay: false, out failure);

    internal static bool RepairPortableBridgeOverlay(string bridgePath, out string failure) =>
        CheckUsbTouchBridgeRuntime(bridgePath, repairPortableOverlay: true, out failure);

    private static bool CheckUsbTouchBridgeRuntime(string bridgePath,
        bool repairPortableOverlay, out string failure)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(bridgePath))
            {
                failure = "bridge executable path is empty";
                return false;
            }

            var executablePath = Path.GetFullPath(bridgePath);
            var directory = Path.GetDirectoryName(executablePath);
            if (string.IsNullOrWhiteSpace(directory) || !File.Exists(executablePath) ||
                !Path.GetFileName(executablePath).Equals("iUsbBridge.exe", StringComparison.OrdinalIgnoreCase))
            {
                failure = "iUsbBridge.exe is missing";
                return false;
            }

            if (repairPortableOverlay)
            {
                for (var ancestor = new DirectoryInfo(directory); ancestor is not null; ancestor = ancestor.Parent)
                    EnsureRegularRuntimeEntry(ancestor.FullName);
            }

            var manifestPath = Path.Combine(directory, "iUsbBridge.runtime.json");
            if (!File.Exists(manifestPath))
            {
                failure = "iUsbBridge.runtime.json is missing";
                return false;
            }

            EnsureRegularRuntimeEntry(executablePath);
            EnsureRegularRuntimeEntry(manifestPath);
            using var manifestStream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (manifestStream.Length > MaximumBridgeManifestBytes)
            {
                failure = "bridge runtime manifest exceeds the size limit";
                return false;
            }
            using var manifestDocument = JsonDocument.Parse(manifestStream);
            var root = manifestDocument.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schema", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var schemaVersion) ||
                schemaVersion != 1 ||
                !root.TryGetProperty("files", out var files) ||
                files.ValueKind != JsonValueKind.Array)
            {
                failure = "bridge runtime manifest has an unsupported schema";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var manifestFiles = new List<(string Path, string Hash)>();
            var count = 0;
            var hasExecutable = false;
            var hasInternalRuntime = false;
            foreach (var entry in files.EnumerateArray())
            {
                if (++count > MaximumUsbTouchBridgeRuntimeFiles ||
                    entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("path", out var pathProperty) ||
                    pathProperty.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("sha256", out var hashProperty) ||
                    hashProperty.ValueKind != JsonValueKind.String)
                {
                    failure = "bridge runtime manifest contains an invalid entry";
                    return false;
                }

                var relative = pathProperty.GetString();
                var expectedHash = hashProperty.GetString();
                if (!TryGetSafeRuntimePath(directory, relative, out var normalized,
                        out var filePath) || !IsSha256(expectedHash) ||
                    !seen.Add(normalized))
                {
                    failure = "bridge runtime manifest contains an unsafe file entry";
                    return false;
                }

                if (string.Equals(normalized, "iUsbBridge.exe",
                        StringComparison.OrdinalIgnoreCase))
                    hasExecutable = true;
                if (normalized.StartsWith("_internal\\", StringComparison.OrdinalIgnoreCase))
                    hasInternalRuntime = true;

                manifestFiles.Add((filePath, expectedHash!));
            }

            if (count == 0 || !hasExecutable || !hasInternalRuntime)
            {
                failure = "bridge runtime manifest does not describe a complete payload";
                return false;
            }

            // Upgrades must not leave an old DLL/plugin that can shadow a listed
            // dependency. Do not follow junctions while inspecting the payload.
            var internalDirectory = Path.Combine(directory, "_internal");
            seen.Remove("iUsbBridge.exe");
            var leftovers = repairPortableOverlay ? new List<string>() : null;
            var entries = 0;
            ValidateBridgeRuntimeTree(directory, internalDirectory, seen, leftovers, ref entries, 0);
            if (seen.Count != 0)
            {
                failure = "bridge runtime files do not match the manifest";
                return false;
            }

            // A regular portable launch should not need to hash the bridge.
            // If the previous updater left extra files, verify the entire new
            // payload before moving anything out of PyInstaller's search path.
            if (!repairPortableOverlay || leftovers!.Count != 0)
            {
                foreach (var (filePath, hash) in manifestFiles)
                    if (!VerifyFile(filePath, hash, out failure))
                        return false;
            }
            if (leftovers is { Count: > 0 })
            {
                // Keep the retired files beside the app on the same volume.
                var recovery = Path.Combine(directory, $"bridge-upgrade-backup-{Guid.NewGuid():N}");
                Directory.CreateDirectory(recovery);
                EnsureRegularRuntimeEntry(recovery);
                foreach (var relative in leftovers)
                {
                    var source = Path.Combine(directory, relative);
                    var destination = Path.Combine(recovery, relative);
                    EnsureRegularRuntimeEntry(source);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Move(source, destination);
                }
            }

            failure = string.Empty;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            JsonException or ArgumentException or NotSupportedException)
        {
            failure = $"bridge runtime could not be verified: {error.GetType().Name} " +
                $"(0x{error.HResult:X8}): {AppLog.Sanitize(error.Message)}";
            return false;
        }
    }

    private static bool TryGetSafeRuntimePath(string rootDirectory, string? relative,
        out string normalized, out string filePath)
    {
        normalized = string.Empty;
        filePath = string.Empty;
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Contains(':') || relative.Contains('\\') ||
            (relative != "iUsbBridge.exe" && !relative.StartsWith("_internal/", StringComparison.Ordinal)))
            return false;

        var segments = relative.Replace('/', '\\').Split('\\');
        if (segments.Length == 0 || segments.Any(segment =>
                string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
                segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return false;

        normalized = string.Join('\\', segments);
        var fullRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        filePath = Path.GetFullPath(Path.Combine(fullRoot, normalized));
        for (var item = new FileInfo(filePath).Directory; item is not null &&
             !item.FullName.Equals(fullRoot, StringComparison.OrdinalIgnoreCase); item = item.Parent)
            if (item.Exists) EnsureRegularRuntimeEntry(item.FullName);
        if (File.Exists(filePath)) EnsureRegularRuntimeEntry(filePath);
        return filePath.StartsWith(fullRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureRegularRuntimeEntry(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Bridge runtime cannot contain links.");
    }

    private static void ValidateBridgeRuntimeTree(string root, string directory,
        HashSet<string> expected, List<string>? leftovers, ref int entries, int depth)
    {
        if (depth > 64) throw new IOException("Bridge runtime directory nesting exceeds the limit.");
        EnsureRegularRuntimeEntry(directory);
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (++entries > MaximumUsbTouchBridgeRuntimeFiles * 2)
                throw new IOException("Bridge runtime contains too many entries.");
            EnsureRegularRuntimeEntry(entry.FullName);
            if (entry is DirectoryInfo)
                ValidateBridgeRuntimeTree(root, entry.FullName, expected, leftovers, ref entries, depth + 1);
            else
            {
                var relative = Path.GetRelativePath(root, entry.FullName);
                if (expected.Remove(relative)) continue;
                if (leftovers is null)
                    throw new IOException($"Bridge runtime contains an unlisted file: {relative}");
                leftovers.Add(relative);
            }
        }
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(character => (character is >= '0' and <= '9') ||
            (character is >= 'a' and <= 'f') || (character is >= 'A' and <= 'F'));

    private static bool VerifyFile(string path, string expected,
        out string failure)
    {
        try
        {
            if (!File.Exists(path))
            {
                failure = $"missing runtime binary: {Path.GetFileName(path)}";
                return false;
            }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                failure = $"runtime hash mismatch: {Path.GetFileName(path)}";
                return false;
            }
            failure = string.Empty;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            failure = $"runtime hash could not be read: {Path.GetFileName(path)}";
            return false;
        }
    }
}
