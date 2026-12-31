using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPhoneMirror.App.Services;

[JsonConverter(typeof(PreviewToolbarSettingsConverter))]
internal sealed class PreviewToolbarSettings
{
    internal static readonly string[] DefaultItems = ["ReverseControlButton",
        "QuickPreviewWindowButton", "QuickScreenshotButton", "QuickFullScreenButton"];
    internal static readonly string[] AvailableItems = ["ReverseControlButton",
        "QuickMediaOutputButton", "QuickImageSettingsButton", "QuickPreviewWindowButton", "QuickScreenshotButton",
        "QuickCopyScreenTextButton", "QuickSendPreviewFilesButton", "QuickMarkersButton", "QuickFullScreenButton"];
    internal static readonly string[] StatusItems = ["Resolution", "FrameRate", "PreviewRate", "Latency", "Audio", "Battery", "Temperature"];
    internal bool IsStatusBar { get; init; }
    internal static PreviewToolbarSettings StatusDefaults() => new() { IsStatusBar = true, Items = StatusItems.ToList() };
    public List<string> Items { get; set; } = DefaultItems.ToList();
    public bool IconsOnly { get; set; }
    public PreviewToolbarSettings Clone() => new() { Items = Items.ToList(), IconsOnly = IconsOnly, IsStatusBar = IsStatusBar };
    internal PreviewToolbarSettings Normalize()
    {
        var defaults = IsStatusBar ? StatusItems : DefaultItems;
        var available = IsStatusBar ? StatusItems : AvailableItems;
        // Merge the three old entries in place. A deliberately empty toolbar stays empty.
        var valid = (Items ?? defaults.ToList())
            .Select(id => !IsStatusBar && id is ("UsbControlButton" or "WirelessControlButton" or "BluetoothControlButton")
                ? "ReverseControlButton" : id)
            .Where(id => available.Contains(id, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).ToList();
        if (Items is { Count: > 0 } && valid.Count == 0) valid = defaults.ToList();
        return new() { Items = valid, IconsOnly = IconsOnly, IsStatusBar = IsStatusBar };
    }
}

internal sealed class PreviewStatusBarSettingsConverter : PreviewToolbarSettingsConverter
{
    protected override bool IsStatusBar => true;
}

internal class PreviewToolbarSettingsConverter : JsonConverter<PreviewToolbarSettings>
{
    protected virtual bool IsStatusBar => false;

    public override PreviewToolbarSettings Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        var value = IsStatusBar ? PreviewToolbarSettings.StatusDefaults() : new PreviewToolbarSettings();
        if (root.ValueKind != JsonValueKind.Object) return value;
        if (root.TryGetProperty("IconsOnly", out var mode) && mode.ValueKind is JsonValueKind.True or JsonValueKind.False)
            value.IconsOnly = mode.GetBoolean();
        if (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            var ids = new List<string>();
            // Read the earlier experimental format once, flattening containers in
            // place. New saves contain only action IDs.
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var id = item.GetString()!;
                if (id.StartsWith("group:", StringComparison.Ordinal) && root.TryGetProperty("Groups", out var groups) &&
                    groups.ValueKind == JsonValueKind.Object && groups.TryGetProperty(id, out var children) && children.ValueKind == JsonValueKind.Array)
                    ids.AddRange(children.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
                else ids.Add(id);
            }
            // Saved layouts are explicit user choices. Only new/reset layouts
            // use DefaultItems; preserve extra actions, custom order and empty layouts.
            if (items.GetArrayLength() == 0 || ids.Count > 0) value.Items = ids;
        }
        return value.Normalize();
    }
    public override void Write(Utf8JsonWriter writer, PreviewToolbarSettings value, JsonSerializerOptions options)
    {
        var normalized = value.Normalize();
        writer.WriteStartObject(); writer.WriteBoolean("IconsOnly", normalized.IconsOnly);
        writer.WritePropertyName("Items"); JsonSerializer.Serialize(writer, normalized.Items, options); writer.WriteEndObject();
    }
}
