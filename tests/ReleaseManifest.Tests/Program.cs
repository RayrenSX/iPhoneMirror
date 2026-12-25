using System.Text.Json;
using System.Xml.Linq;
using IPhoneMirror.App.Updater;

// Use the shipping parser without starting WPF or rebuilding the application.
var project = XDocument.Load("src/App/iPhoneMirror.App.csproj");
var version = SemanticVersion.Parse(project.Descendants("Version").Single().Value.Trim());
var json = File.ReadAllText(args.Length == 0 ? "updates/releases.json" : args[0]);
var latest = ReleaseParser.ParseLatest(json, includeStable: true, includePrerelease: true);
if (latest?.PreferredAsset?.Sha256 is null || latest.Version > version)
    throw new InvalidDataException($"The latest update must have a digest and be no newer than {version}.");

using var document = JsonDocument.Parse(json);
var first = document.RootElement[0];
var selected = ReleaseParser.ParseLatest($"[{first.GetRawText()}]", true, true);
if (selected?.InstallerAsset?.Sha256 is null || selected.ZipAsset?.Sha256 is null ||
    selected.Version.IsPrerelease != selected.IsPrerelease || selected.Version > version)
    throw new InvalidDataException("The updater cannot use the new release on its declared channel.");
Console.WriteLine($"Verified {selected.TagName} and latest update {latest.TagName} for app {version}.");

// Only these two localization lookups are used by ReleaseParser.
namespace IPhoneMirror.App.Localization
{
    internal static class LocalizationService
    {
        internal static string Get(string key) => key;
    }
}

namespace IPhoneMirror.App.Updater
{
    internal static class LocalizedReleaseNotes
    {
        internal static readonly string[] TranslationLanguages = ["zh-CN", "zh-HK", "zh-TW", "ja-JP"];
    }
}
