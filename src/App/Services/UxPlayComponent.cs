using System.IO;
using System.IO.Compression;
using static IPhoneMirror.App.Services.ComponentCache;
using System.Security.Cryptography;
using System.Text.Json;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Services;

internal static class UxPlayComponent
{
    private const string InstalledDescriptorName = "installed-component.dat";
    private static readonly byte[] DescriptorProtectionPurpose =
        System.Text.Encoding.UTF8.GetBytes("iPhoneMirror.UxPlay.ComponentDescriptor.v1");
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private static readonly Lazy<ComponentDescriptor?> BundledDescriptor = new(ReadDescriptor);
    private static readonly Lazy<ComponentDescriptor?> SavedDescriptor = new(() => ReadInstalledDescriptor(CacheRoot));
    private static ComponentDescriptor? _installedDescriptor;
    internal static ComponentDescriptor? Descriptor => SelectDescriptor(
        Volatile.Read(ref _installedDescriptor) ?? SavedDescriptor.Value, BundledDescriptor.Value);
    internal static ReleaseInfo? DownloadRelease { get; private set; }
    internal static string CacheRoot => Path.Combine(UpdateSettingsStore.UserDataDirectory,
        "Components", "UxPlay");

    // An application upgrade may require a newer host/IPC version. Keep offline
    // use for current components, but let the normal unavailable-component flow
    // fetch an update when the saved component predates this application's bundle.
    internal static ComponentDescriptor? SelectDescriptor(ComponentDescriptor? installed,
        ComponentDescriptor? bundled) => installed is null ? bundled : bundled is null ? installed :
        SemanticVersion.Parse(installed.Version) < SemanticVersion.Parse(bundled.Version) ? bundled : installed;

    private static ComponentDescriptor? ReadDescriptor()
    {
        using var stream = typeof(UxPlayComponent).Assembly.GetManifestResourceStream(
            "IPhoneMirror.App.Components.UxPlay.json");
        if (stream is null) return null;
        var value = JsonSerializer.Deserialize<ComponentDescriptor>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (value is null) throw new InvalidDataException("Missing UxPlay component metadata.");
        ValidateDescriptor(value);
        return value;
    }

    internal static void ValidateDescriptor(ComponentDescriptor descriptor)
    {
        if (descriptor.Schema != 1 || !SemanticVersion.TryParse(descriptor.Version, out _) ||
            descriptor.Size is <= 0 or > 200_000_000 || !IsHash(descriptor.Sha256) ||
            !ReleaseParser.IsUxPlayAssetName(descriptor.Name, $"v{descriptor.Version}") ||
            (descriptor.ReleaseTag != $"v{descriptor.Version}" && descriptor.ReleaseTag != $"uxplay-v{descriptor.Version}") ||
            descriptor.Url != $"https://github.com/RayrenSX/iPhoneMirror/releases/download/{descriptor.ReleaseTag}/{descriptor.Name}" ||
            descriptor.Files is null || descriptor.Files.Length is < 2 or > 1024)
            throw new InvalidDataException("Invalid UxPlay component metadata.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in descriptor.Files)
        {
            if (file is null) throw new InvalidDataException("Invalid UxPlay component file.");
            ValidateRelativePath(file.Path);
            if (!paths.Add(file.Path) || file.Size < 0 || file.Size > 200_000_000 || !IsHash(file.Sha256))
                throw new InvalidDataException("Invalid UxPlay component file.");
            total = checked(total + file.Size);
        }
        if (paths.Any(path => paths.Any(other => other.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("Conflicting UxPlay component paths.");
        if (total > 600_000_000 || !paths.Contains("uxplay.exe") ||
            !paths.Contains(WirelessReceiverConfiguration.UxPlayExecutableName))
            throw new InvalidDataException("Incomplete UxPlay component metadata.");
    }

    private static bool IsHash(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);

    internal static string? FindInstalledExecutable()
    {
        var descriptor = Descriptor;
        return descriptor is null ? null : FindInstalledExecutable(descriptor, CacheRoot, verifyHashes: false);
    }

    // Availability polling may reuse hashes for unchanged files. Every launch/probe
    // forces a fresh hash check, including after an earlier successful probe.
    internal static bool VerifyForLaunch(string executable)
    {
        var descriptor = Descriptor;
        if (descriptor is null) return true;
        var directory = Path.Combine(CacheRoot, descriptor.Sha256.ToLowerInvariant());
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(executable)),
                Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase)) return true;
        return FindInstalledExecutable(descriptor, CacheRoot) is not null;
    }

    internal static string? FindInstalledExecutable(ComponentDescriptor descriptor, string cacheRoot,
        bool verifyHashes = true)
    {
        ValidateDescriptor(descriptor);
        var directory = FindVerifiedDirectory(descriptor, cacheRoot, verifyHashes);
        return directory is null ? null : Path.Combine(directory, WirelessReceiverConfiguration.UxPlayExecutableName);
    }

    internal static async Task InstallAsync(IProgress<UpdateDownloadProgress> progress,
        Action installing, CancellationToken cancellationToken)
    {
        using var client = new GitHubReleaseClient(downloadRoot: Path.Combine(CacheRoot, "Downloads"));
        var descriptor = await InstallLatestAsync(CacheRoot, client, progress, installing, cancellationToken,
            minimumDescriptor: BundledDescriptor.Value);
        Volatile.Write(ref _installedDescriptor, descriptor);
    }

    internal static async Task<ComponentDescriptor> InstallLatestAsync(string cacheRoot,
        GitHubReleaseClient client, IProgress<UpdateDownloadProgress> progress,
        Action installing, CancellationToken cancellationToken, bool allowMirrorFallback = true,
        ComponentDescriptor? minimumDescriptor = null)
    {
        await InstallGate.WaitAsync(cancellationToken);
        try
        {
            DownloadRelease = null;
            var release = await client.GetLatestUxPlayAsync(allowMirrorFallback, cancellationToken);
            DownloadRelease = release;
            var asset = release.ZipAsset!;
            if (minimumDescriptor is not null &&
                release.Version < SemanticVersion.Parse(minimumDescriptor.Version))
                throw new System.Net.Http.HttpRequestException(
                    "The component required by this application has not been published.",
                    null, System.Net.HttpStatusCode.NotFound);
            using var cacheLock = await AcquireCacheLockAsync(cacheRoot, cancellationToken);
            var archivePath = Path.Combine(cacheRoot, "Archives", asset.Sha256!.ToLowerInvariant() + ".zip");
            var cached = await ReadVerifiedArchiveDescriptorAsync(archivePath, release, cancellationToken);
            // The embedded manifest remains a trusted migration path for existing
            // caches. Never reuse a file list supplied by local, editable metadata.
            if (cached is null && BundledDescriptor.Value is { } bundled &&
                bundled.Size == asset.Size && string.Equals(bundled.Sha256, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                var current = bundled with { Version = release.TagName[1..], Release = release.TagName,
                    Name = asset.Name, Url = asset.DownloadUri.AbsoluteUri };
                if (await Task.Run(() => FindInstalledExecutable(current, cacheRoot), cancellationToken) is not null)
                    cached = current;
            }
            if (cached is not null)
            {
                if (await Task.Run(() => FindInstalledExecutable(cached, cacheRoot), cancellationToken) is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    installing();
                    await Task.Run(() => ExtractVerifiedCoreAsync(archivePath, cached, cacheRoot,
                        cancellationToken), cancellationToken);
                }
                await SaveInstalledDescriptorAsync(cached, cacheRoot, cancellationToken);
                LogState("uxplay_runtime_ready", cached, ("source", "verified_cache"));
                return cached;
            }
            EnsureNoLinks(Path.Combine(cacheRoot, "Downloads", release.TagName));
            await client.CheckComponentAvailabilityAsync(asset, cancellationToken);
            var downloaded = await client.DownloadAsync(release, progress, cancellationToken,
                allowMirrorFallback, preferInstaller: false, stopOnOfficialNotFound: true);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                installing();
                // The release digest authenticates the complete ZIP. Build the
                // per-file receipt from those verified bytes, not an old build's manifest.
                var descriptor = await Task.Run(() => DescribeDownloadedAsync(downloaded, cancellationToken), cancellationToken);
                await Task.Run(() => ExtractVerifiedCoreAsync(downloaded.Path, descriptor, cacheRoot,
                    cancellationToken), cancellationToken);
                EnsureNoLinks(Path.GetDirectoryName(archivePath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
                EnsureRegularFile(archivePath);
                File.Move(downloaded.Path, archivePath, overwrite: true);
                await SaveInstalledDescriptorAsync(descriptor, cacheRoot, cancellationToken);
                LogState("uxplay_runtime_ready", descriptor, ("source", "latest_release"));
                return descriptor;
            }
            finally
            {
                try { File.Delete(downloaded.Path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { DiagnosticLogger.Exception("components", "uxplay_archive_cleanup_failed", error); }
            }
        }
        finally { InstallGate.Release(); }
    }

    private static async Task<ComponentDescriptor?> ReadVerifiedArchiveDescriptorAsync(string archivePath,
        ReleaseInfo release, CancellationToken cancellationToken)
    {
        try
        {
            EnsureNoLinks(Path.GetDirectoryName(archivePath)!);
            EnsureRegularFile(archivePath);
            if (!File.Exists(archivePath)) return null;
            var asset = release.ZipAsset!;
            return await Task.Run(() => DescribeDownloadedAsync(new DownloadedUpdate(
                release, asset, archivePath, true, asset.Sha256), cancellationToken), cancellationToken);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            DiagnosticLogger.Exception("components", "uxplay_cached_archive_invalid", error);
            return null;
        }
    }

    internal static async Task<ComponentDescriptor> DescribeDownloadedAsync(DownloadedUpdate downloaded,
        CancellationToken cancellationToken)
    {
        if (!downloaded.HashVerified || !IsHash(downloaded.VerifiedSha256))
            throw new InvalidDataException("UxPlay package requires a verified release checksum.");
        await using var input = new FileStream(downloaded.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != downloaded.Asset.Size || input.Length > 200_000_000 ||
            !Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken))
                .Equals(downloaded.VerifiedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("UxPlay package checksum failed.");
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var files = zip.Entries.Select(entry => new ComponentFile(entry.FullName, entry.Length,
            new string('0', 64))).ToArray();
        var descriptor = new ComponentDescriptor(1, downloaded.Release.TagName[1..], downloaded.Asset.Name,
            downloaded.Asset.DownloadUri.AbsoluteUri, input.Length, downloaded.VerifiedSha256!, files,
            downloaded.Release.TagName);
        // Validate all paths and expansion limits before decompressing any entry.
        ValidateDescriptor(descriptor);
        for (var index = 0; index < files.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = zip.Entries[index];
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("Unexpected UxPlay package entry.");
            await using var source = entry.Open();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long length = 0;
            int count;
            while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
            {
                length += count;
                if (length > entry.Length) throw new InvalidDataException("UxPlay entry exceeds its declared size.");
                hash.AppendData(buffer, 0, count);
            }
            if (length != entry.Length) throw new InvalidDataException("Incomplete UxPlay entry.");
            files[index] = files[index] with { Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() };
        }
        return descriptor;
    }

    internal static ComponentDescriptor? ReadInstalledDescriptor(string cacheRoot)
    {
        try
        {
            EnsureNoLinks(cacheRoot);
            var path = Path.Combine(cacheRoot, InstalledDescriptorName);
            EnsureRegularFile(path);
            if (!File.Exists(path)) return null;
            using var input = File.OpenRead(path);
            if (input.Length is <= 0 or > 1024 * 1024)
                throw new InvalidDataException("Invalid installed UxPlay metadata.");
            var protectedBytes = new byte[(int)input.Length];
            input.ReadExactly(protectedBytes);
            var bytes = ProtectedData.Unprotect(protectedBytes, DescriptorProtectionPurpose, DataProtectionScope.CurrentUser);
            var descriptor = JsonSerializer.Deserialize<ComponentDescriptor>(bytes)
                ?? throw new InvalidDataException("Missing installed UxPlay metadata.");
            ValidateDescriptor(descriptor);
            return descriptor;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            DiagnosticLogger.Exception("components", "uxplay_installed_metadata_invalid", error);
            return null;
        }
    }

    private static async Task SaveInstalledDescriptorAsync(ComponentDescriptor descriptor, string cacheRoot,
        CancellationToken cancellationToken)
    {
        EnsureNoLinks(cacheRoot);
        var temporary = Path.Combine(cacheRoot, ".metadata-" + Guid.NewGuid().ToString("N"));
        try
        {
            // DPAPI detects modifications to the offline receipt. It is local
            // storage protection, not a publisher signature; online cache reuse
            // independently rebuilds the file list from the release-verified ZIP.
            var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(descriptor),
                DescriptorProtectionPurpose, DataProtectionScope.CurrentUser);
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.Combine(cacheRoot, InstalledDescriptorName);
            EnsureRegularFile(destination);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void EnsureRegularFile(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) &&
            (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("UxPlay metadata and archives must be regular files.");
    }

    internal static async Task InstallAsync(ComponentDescriptor descriptor, string cacheRoot,
        GitHubReleaseClient client, IProgress<UpdateDownloadProgress> progress,
        Action installing, CancellationToken cancellationToken, bool allowMirrorFallback = true)
    {
        ValidateDescriptor(descriptor);
        await InstallGate.WaitAsync(cancellationToken);
        try
        {
            using var cacheLock = await AcquireCacheLockAsync(cacheRoot, cancellationToken);
            // Explicit installation/repair must not reuse polling's metadata-only cache.
            // Hashing a complete runtime must not block the dialog's UI thread.
            if (await Task.Run(() => FindInstalledExecutable(descriptor, cacheRoot), cancellationToken) is not null)
            {
                LogState("uxplay_runtime_ready", descriptor, ("source", "verified_cache"));
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoLinks(cacheRoot);
            Directory.CreateDirectory(cacheRoot);
            var downloadRoot = Path.Combine(cacheRoot, "Downloads");
            EnsureNoLinks(Path.Combine(downloadRoot, descriptor.ReleaseTag));
            SemanticVersion.TryParse(descriptor.Version, out var version);
            var asset = new ReleaseAsset(descriptor.Name, new Uri(descriptor.Url), descriptor.Size, descriptor.Sha256);
            var release = new ReleaseInfo(descriptor.ReleaseTag, "UxPlay", string.Empty,
                DateTimeOffset.MinValue, version, version.IsPrerelease, null, asset, null);
            LogState("uxplay_component_download_started", descriptor, ("retry_count", 0));
            await client.CheckComponentAvailabilityAsync(asset, cancellationToken);
            var downloaded = await client.DownloadAsync(release, progress, cancellationToken,
                allowMirrorFallback, preferInstaller: false, stopOnOfficialNotFound: true);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                installing();
                LogState("uxplay_extraction_started", descriptor);
                await Task.Run(() => ExtractVerifiedCoreAsync(downloaded.Path, descriptor, cacheRoot,
                    cancellationToken), cancellationToken);
                LogState("uxplay_runtime_ready", descriptor, ("source", "download"));
            }
            finally
            {
                try { File.Delete(downloaded.Path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { DiagnosticLogger.Exception("components", "uxplay_archive_cleanup_failed", error); }
            }
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("components", "uxplay_component_failed", error,
                ("version", descriptor.Version), ("architecture", "x64"),
                ("release", descriptor.ReleaseTag), ("asset", descriptor.Name),
                ("http_status", (error as System.Net.Http.HttpRequestException)?.StatusCode),
                ("request_url", DiagnosticLogger.DownloadUrl(new Uri(descriptor.Url))));
            throw;
        }
        finally { InstallGate.Release(); }
    }

    private static void LogState(string name, ComponentDescriptor descriptor,
        params (string Key, object? Value)[] fields) => DiagnosticLogger.Info("components", name,
            [("version", descriptor.Version), ("architecture", "x64"), ("platform", "Windows"),
             ("release", descriptor.ReleaseTag), ("asset", descriptor.Name),
             ("download_url", DiagnosticLogger.DownloadUrl(new Uri(descriptor.Url))), .. fields]);

    internal static async Task ExtractVerifiedAsync(string archivePath, ComponentDescriptor descriptor,
        string cacheRoot, CancellationToken cancellationToken)
    {
        using var cacheLock = await AcquireCacheLockAsync(cacheRoot, cancellationToken);
        await ExtractVerifiedCoreAsync(archivePath, descriptor, cacheRoot, cancellationToken);
    }

    private static async Task ExtractVerifiedCoreAsync(string archivePath, ComponentDescriptor descriptor,
        string cacheRoot, CancellationToken cancellationToken)
    {
        ValidateDescriptor(descriptor);
        await ComponentCache.ExtractAsync(archivePath, descriptor, cacheRoot, cancellationToken);
        LogState("uxplay_runtime_installed", descriptor, ("verified_files", descriptor.Files.Length));
    }
}
