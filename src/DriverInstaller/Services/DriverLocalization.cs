using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace IPhoneMirror.DriverInstaller.Services;

internal static class DriverLocalization
{
    internal const string Chinese = "zh-CN";
    internal const string TraditionalChineseHongKong = "zh-HK";
    internal const string TraditionalChineseTaiwan = "zh-TW";
    internal const string English = "en-US";
    internal const string Japanese = "ja-JP";
    internal const string Spanish = "es-ES";
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "iPhoneMirror", "settings.json");

    internal static string Language { get; private set; } = English;
    internal static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo(English);

    internal static void Initialize(IReadOnlyList<string> arguments)
    {
        var settings = LoadInterfaceSettings(SettingsPath);
        var requested = ReadArgument(arguments) ?? settings?.Language;
        Language = ResolveLanguage(requested);
        Culture = CultureInfo.GetCultureInfo(Language);
        CultureInfo.CurrentCulture = Culture;
        CultureInfo.CurrentUICulture = Culture;
        CultureInfo.DefaultThreadCurrentCulture = Culture;
        CultureInfo.DefaultThreadCurrentUICulture = Culture;
        ApplyInterfaceFontFamily();
        ApplyDescriptionVisibility(settings);
    }

    internal static void RefreshDescriptionVisibility(string? settingsPath = null) =>
        ApplyDescriptionVisibility(LoadInterfaceSettings(settingsPath ?? SettingsPath));

    private static void ApplyDescriptionVisibility(UserSettings? settings)
    {
        if (Application.Current is not { } app) return;
        var hidden = settings is not null &&
            (settings.ApplicationDisplayMode is 1 or 2 || settings.HideInterfaceDescriptions != false);
        var visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        if (!Equals(app.Resources["InterfaceDescriptionsVisibility"], visibility))
            app.Resources["InterfaceDescriptionsVisibility"] = visibility;
    }

    internal static string Get(string key) =>
        Application.Current?.TryFindResource(key) as string ?? key;

    internal static string GetOrDefault(string key, string fallback) =>
        Application.Current?.TryFindResource(key) as string ?? fallback;

    internal static string Format(string key, params object?[] arguments) =>
        string.Format(Culture, Get(key), arguments);

    internal static ResourceDictionary CreateDictionary() => new()
    {
        Source = new Uri($"/{typeof(DriverLocalization).Assembly.GetName().Name};component/Localization/Strings.{Language}.xaml", UriKind.Relative),
    };

    internal static void ApplyInterfaceFontFamily()
    {
        if (Application.Current is null) return;
        var family = Language == Japanese
            ? new FontFamily("Segoe UI, Yu Gothic UI")
            : new FontFamily("Segoe UI, Microsoft YaHei UI");
        foreach (var dictionary in Application.Current.Resources.MergedDictionaries)
        {
            if (dictionary.Contains("AppFontFamily")) dictionary["AppFontFamily"] = family;
        }
    }


    internal static string LocalizeOperationResult(string message)
    {
        if (message is "ParentBindingComplete" or "ParentBindingRestartRequired" or
            "ParentResetRestartRequired" or "ParentResetComplete" or "ParentChangeRejected" or
            "ParentChangeRolledBack" or "ParentRollbackRestartRequired" or "ParentChangeRecoveryNeeded")
            return Get(message);
        // Translate only known application messages, never arbitrary device names,
        // paths, native diagnostics, or protocol fields.
        (string Prefix, string Key)[] messages =
        [
            ("The incorrect Apple parent device was removed. Reconnect the iPhone to rebind usbccgp.", "DriverParentRemoved"),
            ("Selected-device capture filter removed. Reconnect the device to complete unload.", "DriverFilterRemovedReconnect"),
            ("Selected-device capture filter installed. Reconnect the device to complete activation.", "DriverFilterInstalledReconnect"),
            ("Parent driver repair stopped after the removal request began. Reconnect the iPhone and review the operation log. ", "DriverParentRepairStopped"),
            ("Parent driver repair was rejected before any system change. ", "DriverParentRepairRejected"),
            ("Driver operation was rejected before any system change. ", "DriverOperationRejected"),
            ("Driver operation failed and all captured state was restored. ", "DriverOperationRolledBack"),
            ("Driver operation failed and rollback was incomplete. Review the operation log. ", "DriverOperationRollbackIncomplete"),
        ];
        foreach (var (prefix, key) in messages)
        {
            if (!message.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var translated = Get(key);
            if (translated == key) return message;
            var detail = message[prefix.Length..];
            return detail.Length == 0 ? translated
                : translated + "\n" + Format("DriverOperationDetailsFormat", detail);
        }
        return message;
    }

    private static string? ReadArgument(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index + 1 < arguments.Count; ++index)
            if (string.Equals(arguments[index], "--language", StringComparison.OrdinalIgnoreCase))
                return arguments[index + 1];
        return null;
    }

    private static UserSettings? LoadInterfaceSettings(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(path), SettingsJsonOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions SettingsJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static string ResolveLanguage(string? value)
    {
        if (value is not null && IsTaiwanTraditionalChinese(value))
            return TraditionalChineseTaiwan;
        if (string.Equals(value, Chinese, StringComparison.OrdinalIgnoreCase))
            return Chinese;
        if (string.Equals(value, Japanese, StringComparison.OrdinalIgnoreCase))
            return Japanese;
        if (value is not null && IsSpanishCulture(value))
            return Spanish;
        if (value is not null && IsTraditionalChinese(value))
            return TraditionalChineseHongKong;
        return string.Equals(value, English, StringComparison.OrdinalIgnoreCase)
            ? English
            : ResolveSystemLanguage();
    }

    private static string ResolveSystemLanguage() =>
        ResolveCultureName(CultureInfo.InstalledUICulture.Name);

    internal static string ResolveCultureName(string cultureName)
    {
        if (IsTaiwanTraditionalChinese(cultureName))
            return TraditionalChineseTaiwan;
        if (IsTraditionalChinese(cultureName))
            return TraditionalChineseHongKong;
        if (cultureName.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            return Japanese;
        if (IsSpanishCulture(cultureName))
            return Spanish;
        return cultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? Chinese : English;
    }

    private static bool IsSpanishCulture(string cultureName) =>
        cultureName.Equals("es", StringComparison.OrdinalIgnoreCase) ||
        cultureName.StartsWith("es-", StringComparison.OrdinalIgnoreCase);

    private static bool IsTaiwanTraditionalChinese(string cultureName) =>
        cultureName.Equals(TraditionalChineseTaiwan, StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-Hant-TW", StringComparison.OrdinalIgnoreCase);

    private static bool IsTraditionalChinese(string cultureName) =>
        cultureName.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-CHT", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals(TraditionalChineseHongKong,
            StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-MO", StringComparison.OrdinalIgnoreCase);

    private sealed record UserSettings(string? Language, bool? HideInterfaceDescriptions, int ApplicationDisplayMode);
}
