using System.IO;
using System.Text.Json;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Services;

internal static class FrameComponents
{
#if MIRRACT_MFG_PREVIEW
    internal static bool OfflineOnly => true;
    internal static string CacheRoot => Path.Combine(AppContext.BaseDirectory, "Components", "FrameGeneration");
#else
    internal static bool OfflineOnly => false;
    internal static string CacheRoot => Path.Combine(UpdateSettingsStore.UserDataDirectory, "Components", "FrameGeneration");
#endif
    internal static ComponentDescriptor Package { get; } = ReadPackage();

    private static ComponentDescriptor ReadPackage()
    {
        using var stream = typeof(FrameComponents).Assembly.GetManifestResourceStream(
            "IPhoneMirror.App.Components.FrameGeneration.json")!;
        var package = JsonSerializer.Deserialize<ComponentDescriptor>(stream)!;
        if (package.Schema != 1 || !SemanticVersion.TryParse(package.Version, out _) ||
            !package.ReleaseTag.StartsWith('v') || !SemanticVersion.TryParse(package.ReleaseTag, out _) ||
            package.Name != $"Mirract-FrameGeneration-v{package.Version}-x64.zip" ||
            package.Url != (OfflineOnly ? "" :
                $"https://github.com/RayrenSX/iPhoneMirror/releases/download/{package.ReleaseTag}/{package.Name}") ||
            package.Sha256.Length != 64 || !package.Sha256.All(Uri.IsHexDigit) || package.Size is <= 0 or > 500_000_000)
            throw new InvalidDataException("Invalid frame generation package.");
        foreach (var file in package.Files) ComponentCache.ValidateRelativePath(file.Path);
        return package;
    }

    internal static string? FindInstalled(string cacheRoot) =>
        ComponentCache.FindVerifiedDirectory(Package, cacheRoot);

    internal static string? OfflinePackage()
    {
        // Also support a separately distributed ZIP alongside a portable build.
        var adjacent = Path.Combine(AppContext.BaseDirectory, Package.Name);
        var sibling = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Components", Package.Name));
        return File.Exists(adjacent) ? adjacent : File.Exists(sibling) ? sibling : null;
    }

    internal static async Task<string> InstallAsync(string cacheRoot, string? offlinePackage,
        GitHubReleaseClient client, bool allowMirrors, IProgress<UpdateDownloadProgress> progress,
        Action verifying, CancellationToken token)
    {
        using var cacheLock = await ComponentCache.AcquireCacheLockAsync(cacheRoot, token);
        if (FindInstalled(cacheRoot) is { } ready) return ready;
        string? downloaded = null;
        try
        {
            if (offlinePackage is null)
            {
                // Experimental builds use only a separately supplied, pinned archive.
                if (OfflineOnly) throw new FileNotFoundException("Missing offline frame generation archive.", Package.Name);
                var release = await client.ResolveFrameReleaseAsync(Package, allowMirrors, token);
                ComponentCache.EnsureNoLinks(Path.Combine(cacheRoot, "Downloads", release.TagName));
                var result = await client.DownloadAsync(release, progress, token, allowMirrors,
                    preferInstaller: false, stopOnOfficialNotFound: true);
                downloaded = result.Path;
            }
            verifying();
            await ComponentCache.ExtractAsync(offlinePackage ?? downloaded!, Package, cacheRoot, token);
            return FindInstalled(cacheRoot) ?? throw new InvalidDataException("Incomplete frame generation package.");
        }
        finally
        {
            if (downloaded is not null)
            {
                try { File.Delete(downloaded); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { DiagnosticLogger.ExceptionOnce("frames-cleanup", "components", "archive_cleanup_failed", e); }
            }
        }
    }
}
