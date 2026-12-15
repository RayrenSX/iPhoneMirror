using IPhoneMirror.App.Localization;
using System.IO;
using System.Text.Json;

namespace IPhoneMirror.App.Updater;

internal sealed record ReleaseAsset(
    string Name,
    Uri DownloadUri,
    long Size,
    string? Sha256 = null);

internal sealed record ReleaseInfo(
    string TagName,
    string Name,
    string Body,
    DateTimeOffset PublishedAt,
    SemanticVersion Version,
    bool IsPrerelease,
    ReleaseAsset? InstallerAsset,
    ReleaseAsset? ZipAsset,
    ReleaseAsset? ChecksumAsset)
{
    internal Uri ReleaseUrl { get; init; } = new($"https://github.com/RayrenSX/iPhoneMirror/releases/tag/{TagName}");
    internal IReadOnlyDictionary<string, string> LocalizedNotes { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    internal ReleaseAsset? UxPlayAsset { get; init; }
    internal ReleaseAsset? FrameAsset { get; init; }

    internal ReleaseAsset? PreferredAsset => InstallerAsset ?? ZipAsset;

    internal ReleaseAsset? SelectAsset(bool preferInstaller) => preferInstaller
        ? InstallerAsset
        : ZipAsset;
}

internal enum ReleaseAssetRequirement { None, Application, Installer, Portable }

internal static class ReleaseParser
{
    private const string LocalizedNotesMarker = "<!-- iphonemirror-localized-notes:v1";
    private const int MaximumEncodedNotesLength = 64 * 1024;

    internal static ReleaseInfo? ParseLatest(string json, bool includeStable,
        bool includePrerelease, ReleaseAssetRequirement requiredAsset = ReleaseAssetRequirement.None)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 32,
        });
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException(LocalizationService.Get("UpdateReleaseListInvalid"));
        var releases = new List<ReleaseInfo>();
        var hasReleaseTag = false;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;
            var tag = GetOptionalString(element, "tag_name");
            if (string.IsNullOrWhiteSpace(tag)) continue;
            hasReleaseTag = true;
            if (GetBoolean(element, "draft")) continue;
            var prerelease = GetBoolean(element, "prerelease");
            if ((prerelease && !includePrerelease) || (!prerelease && !includeStable))
                continue;
            if (!SemanticVersion.TryParse(tag, out var version)) continue;
            var assets = ParseAssets(element);
            var installer = assets
                .Where(asset => IsInstallerExecutable(asset.Name))
                .OrderByDescending(InstallerScore)
                .FirstOrDefault();
            var zip = assets
                .Where(asset => asset.Name.EndsWith(".zip",
                    StringComparison.OrdinalIgnoreCase) &&
                    !asset.Name.Contains("-UxPlay-", StringComparison.OrdinalIgnoreCase) &&
                    !asset.Name.Contains("-FrameGeneration-", StringComparison.OrdinalIgnoreCase) &&
                    !asset.Name.Contains("symbols", StringComparison.OrdinalIgnoreCase) &&
                    !asset.Name.Contains("source", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(ZipScore)
                .FirstOrDefault();
            var checksum = assets.FirstOrDefault(asset =>
                asset.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                asset.Name.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase));
            if ((requiredAsset == ReleaseAssetRequirement.Application && installer is null && zip is null) ||
                (requiredAsset == ReleaseAssetRequirement.Installer && installer is null) ||
                (requiredAsset == ReleaseAssetRequirement.Portable && zip is null)) continue;
            var published = DateTimeOffset.TryParse(
                GetOptionalString(element, "published_at"), out var parsedPublished)
                ? parsedPublished : DateTimeOffset.MinValue;
            var body = GetOptionalString(element, "body") ?? string.Empty;
            var translatedNotes = ParseReleaseNotes(element, ref body);
            var releaseInfo = new ReleaseInfo(tag,
                GetOptionalString(element, "name") ?? tag,
                body,
                published, version, prerelease, installer, zip, checksum)
            {
                LocalizedNotes = translatedNotes,
                FrameAsset = assets.FirstOrDefault(asset =>
                    asset.Name.StartsWith("Mirract-FrameGeneration-v", StringComparison.Ordinal) &&
                    asset.Name.EndsWith("-x64.zip", StringComparison.Ordinal) &&
                    asset.DownloadUri.AbsoluteUri ==
                        $"https://github.com/RayrenSX/iPhoneMirror/releases/download/{tag}/{asset.Name}"),
                UxPlayAsset = assets.FirstOrDefault(asset =>
                    IsUxPlayAssetName(asset.Name, tag) &&
                    asset.DownloadUri.AbsoluteUri ==
                        $"https://github.com/RayrenSX/iPhoneMirror/releases/download/{tag}/{asset.Name}"),
            };
            if (Uri.TryCreate(GetOptionalString(element, "html_url"), UriKind.Absolute,
                    out var releaseUrl) && IsTrustedReleasePageUri(releaseUrl))
                releaseInfo = releaseInfo with { ReleaseUrl = releaseUrl };
            releases.Add(releaseInfo);
        }
        if (!hasReleaseTag && document.RootElement.GetArrayLength() > 0)
            throw new InvalidDataException(LocalizationService.Get("UpdateReleaseListInvalid"));
        return releases.OrderByDescending(release => release.Version).FirstOrDefault();
    }

    internal static bool IsUxPlayAssetName(string name, string tag) =>
        name == $"Mirract-UxPlay-{tag}-win-x64.zip" ||
        name == $"mirract-UxPlay-{tag}-win-x64.zip" ||
        name == $"iPhoneMirror-UxPlay-{tag}-win-x64.zip";

    private static Dictionary<string, string> ParseReleaseNotes(JsonElement release, ref string body)
    {
        var markerIndex = body.IndexOf(LocalizedNotesMarker, StringComparison.Ordinal);
        var encoded = markerIndex < 0 ? ReadOnlySpan<char>.Empty
            : body.AsSpan(markerIndex + LocalizedNotesMarker.Length);
        if (markerIndex >= 0) body = body[..markerIndex].TrimEnd();

        if (release.TryGetProperty("localized_notes", out var notesFromManifest) &&
            notesFromManifest.ValueKind == JsonValueKind.Object)
            return ParseLocalizedNotes(notesFromManifest);

        // GitHub returns the public Markdown as release metadata. Its hidden
        // comment carries the same notes as the fallback update manifest.
        var end = encoded.IndexOf("-->", StringComparison.Ordinal);
        if (end > 0)
        {
            encoded = encoded[..end].Trim();
            if (encoded.Length is > 0 and <= MaximumEncodedNotesLength)
            {
                try
                {
                    using var document = JsonDocument.Parse(Convert.FromBase64String(encoded.ToString()),
                        new JsonDocumentOptions { MaxDepth = 8 });
                    return ParseLocalizedNotes(document.RootElement);
                }
                catch (FormatException) { }
                catch (JsonException) { }
            }
        }
        return new(StringComparer.Ordinal);
    }

    private static Dictionary<string, string> ParseLocalizedNotes(JsonElement element)
    {
        var notes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object) return notes;

        foreach (var language in LocalizedReleaseNotes.TranslationLanguages)
        {
            var body = GetOptionalString(element, language);
            if (!string.IsNullOrWhiteSpace(body)) notes[language] = body.Trim();
        }
        return notes;
    }

    internal static string? FindExpectedSha256(string manifest, string assetName)
    {
        foreach (var rawLine in manifest.Split(['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var separator = line.IndexOfAny([' ', '\t']);
            if (separator != 64) continue;
            var hash = line[..separator];
            if (!hash.All(Uri.IsHexDigit)) continue;
            var name = line[separator..].TrimStart().TrimStart('*').Trim();
            if (name.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                return hash.ToLowerInvariant();
        }
        return null;
    }

    private static IReadOnlyList<ReleaseAsset> ParseAssets(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assetsElement) ||
            assetsElement.ValueKind != JsonValueKind.Array)
            return [];
        var assets = new List<ReleaseAsset>();
        foreach (var element in assetsElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;
            var name = GetOptionalString(element, "name");
            var url = GetOptionalString(element, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) ||
                Path.GetFileName(name) != name ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !IsTrustedGitHubAssetUri(uri) ||
                !Path.GetFileName(uri.LocalPath).Equals(name,
                    StringComparison.Ordinal))
                continue;
            if (name.Replace("x86_64", "x64", StringComparison.OrdinalIgnoreCase)
                .Split(['-', '_', '.']).Any(part =>
                part.ToLowerInvariant() is "arm" or "arm64" or "x86" or "win32" or "ia32")) continue;
            var size = element.TryGetProperty("size", out var sizeElement) &&
                sizeElement.ValueKind == JsonValueKind.Number &&
                sizeElement.TryGetInt64(out var parsedSize) ? parsedSize : 0;
            var digest = NormalizeSha256(GetOptionalString(element, "digest"));
            assets.Add(new ReleaseAsset(name, uri, Math.Max(0, size), digest));
        }
        return assets;
    }

    internal static bool IsTrustedGitHubAssetUri(Uri uri) =>
        uri.IsAbsoluteUri &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith(
            "/RayrenSX/iPhoneMirror/releases/download/",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsTrustedReleasePageUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith("/RayrenSX/iPhoneMirror/releases/tag/",
            StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeSha256(string? digest)
    {
        const string prefix = "sha256:";
        if (digest is null || !digest.StartsWith(prefix,
                StringComparison.OrdinalIgnoreCase))
            return null;
        var hash = digest[prefix.Length..];
        return hash.Length == 64 && hash.All(Uri.IsHexDigit)
            ? hash.ToLowerInvariant()
            : null;
    }

    private static int InstallerScore(ReleaseAsset asset)
    {
        var name = asset.Name;
        var score = 100;
        if (name.Contains("setup", StringComparison.OrdinalIgnoreCase)) score += 80;
        if (name.Contains("installer", StringComparison.OrdinalIgnoreCase)) score += 60;
        if (name.Contains("x64", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("win64", StringComparison.OrdinalIgnoreCase)) score += 30;
        return score;
    }

    private static bool IsInstallerExecutable(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        (name.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("installer", StringComparison.OrdinalIgnoreCase));

    private static int ZipScore(ReleaseAsset asset)
    {
        var score = 0;
        if (asset.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)) score += 30;
        if (asset.Name.Contains("latest", StringComparison.OrdinalIgnoreCase)) score -= 5;
        return score;
    }

    private static string? GetOptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool GetBoolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.True;
}
