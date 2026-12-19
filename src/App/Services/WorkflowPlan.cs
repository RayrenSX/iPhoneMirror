using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows.Input;

namespace IPhoneMirror.App.Services;

internal enum WorkflowAction
{
    Text, Wait, Tap, DoubleTap, LongPress, Swipe, Paste, Key,
    SwipeBack, Home, AppSwitcher, ControlCenter, NotificationCenter, Dock, Siri,
    VolumeUp, VolumeDown, Mute, LockScreen, Wake, Launch, CloseApp, Restart, Shutdown, Call, PinchIn, PinchOut, TextTap,
}

[JsonConverter(typeof(WorkflowStepConverter))]
internal sealed record WorkflowStep(WorkflowAction Action = WorkflowAction.Text, string Value = "", string? Trace = null)
{
    internal bool IsRecognition => Action is WorkflowAction.Text or WorkflowAction.TextTap;
    internal bool Touch => Action is WorkflowAction.Tap or WorkflowAction.DoubleTap or WorkflowAction.LongPress or WorkflowAction.Swipe;
    internal bool Pinch => Action is WorkflowAction.PinchIn or WorkflowAction.PinchOut;
    internal bool AppCommand => Action is WorkflowAction.Launch or WorkflowAction.CloseApp;
    internal bool EndsConnection => Action is WorkflowAction.Restart or WorkflowAction.Shutdown;
    internal bool HasValue => IsRecognition || Action is WorkflowAction.Wait or WorkflowAction.Paste or
        WorkflowAction.Key or WorkflowAction.Call || AppCommand || Touch || Pinch;
    internal static string LabelKey(WorkflowAction action) => action switch
    {
        WorkflowAction.Text => "FlowWaitForText",
        WorkflowAction.TextTap => "FlowFindAndTap",
        WorkflowAction.Tap or WorkflowAction.DoubleTap or WorkflowAction.LongPress or WorkflowAction.Swipe => "MappingAction" + action,
        WorkflowAction.Mute or WorkflowAction.Wait or WorkflowAction.Paste or WorkflowAction.Key or WorkflowAction.Call or
            WorkflowAction.PinchIn or WorkflowAction.PinchOut or WorkflowAction.Wake => "FlowAction" + action,
        WorkflowAction.Launch => "DeviceHubPanelLaunch",
        WorkflowAction.CloseApp => "DeviceHubPanelCloseApp",
        WorkflowAction.Restart or WorkflowAction.Shutdown => "DeviceAction" + action,
        _ => "ShortcutSettings" + action,
    };

    internal bool Valid => Enum.IsDefined(Action) && (Trace is null || Action == WorkflowAction.Swipe) && Value is { Length: <= 1024 } &&
        !Value.Any(c => char.IsControl(c) && (Action != WorkflowAction.Paste || c is not ('\n' or '\r' or '\t'))) &&
        Action switch
        {
            WorkflowAction.Text or WorkflowAction.TextTap => !string.IsNullOrWhiteSpace(Value) && Value.Length <= 100,
            WorkflowAction.Paste => Value.Length > 0,
            WorkflowAction.Wait => WaitDuration > TimeSpan.Zero,
            WorkflowAction.Key => ParseKeys(Value, false) is not null,
            WorkflowAction.Launch or WorkflowAction.CloseApp => Value.Length <= 512 && Regex.IsMatch(Value, @"\A[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)+\z"),
            WorkflowAction.Call => Guid.TryParse(Value, out var id) && id != Guid.Empty,
            _ => Touch || Pinch ? Gesture() is { } gesture && (!Pinch || gesture.X is >= 0.05 and <= 0.95) : Value.Length == 0,
        };

    internal TimeSpan WaitDuration =>
        double.TryParse(Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) &&
        seconds is >= 0.001 and <= 300 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;

    internal TouchGesture? Gesture()
    {
        var fields = Value.Replace('，', ',').Split(',', StringSplitOptions.TrimEntries);
        int count = Action == WorkflowAction.Swipe ? 4 : 2;
        bool durationAllowed = Action is WorkflowAction.Swipe or WorkflowAction.LongPress || Pinch;
        if (fields.Length < count || fields.Length > count + (durationAllowed ? 1 : 0)) return null;
        var positions = new double[count];
        for (int i = 0; i < count; i++)
        {
            if (!double.TryParse(fields[i], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var position) ||
                position is not (>= 0 and <= 100)) return null;
            positions[i] = position / 100;
        }
        var duration = Action == WorkflowAction.LongPress ? 600 : 300;
        if (fields.Length > count && !Milliseconds(fields[count], 50, 10000, out duration)) return null;
        var action = Action switch
        {
            WorkflowAction.Tap => MappedTouchAction.Tap,
            WorkflowAction.DoubleTap => MappedTouchAction.DoubleTap,
            WorkflowAction.LongPress => MappedTouchAction.LongPress,
            _ => MappedTouchAction.Swipe,
        };
        var endX = count == 4 ? positions[2] : positions[0];
        var endY = count == 4 ? positions[3] : positions[1];
        var path = Trace == null ? null : WorkflowRecorder.Decode(Trace, positions[0], positions[1], endX, endY);
        if (Trace != null && path == null) return null;
        if (count == 4 && path == null && endX == positions[0] && endY == positions[1]) return null;
        return new(Guid.NewGuid(), action, positions[0], positions[1], endX, endY, duration, Path: path);
    }

    private static bool Milliseconds(string value, int min, int max, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= min && number <= max;

    internal static (uint Modifiers, uint Key)? ParseKeys(string value, bool windows)
    {
        var fields = value.Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0;
        for (int i = 0; i < fields.Length - 1; i++)
        {
            uint flag = fields[i].ToUpperInvariant() switch
            {
                "CTRL" or "CONTROL" => windows ? 2u : 1u,
                "SHIFT" => windows ? 4u : 2u,
                "ALT" or "OPTION" => windows ? 1u : 4u,
                "WIN" when windows => 8u,
                "CMD" or "COMMAND" when !windows => 8u,
                _ => 0u,
            };
            if (flag == 0 || (modifiers & flag) != 0) return null;
            modifiers |= flag;
        }
        var name = fields[^1].ToUpperInvariant();
        if (name.Length == 1 && char.IsAsciiDigit(name[0])) name = "D" + name;
        if (name is "ESC") name = "ESCAPE";
        if (name is "BACKSPACE") name = "BACK";
        if (name.Length == 0 || name.Contains(',') || !char.IsAsciiLetter(name[0]) || !Enum.TryParse<Key>(name, true, out var key) ||
            !Enum.IsDefined(key)) return null;
        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (windows)
            return (modifiers & 3) != 0 && (vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x70 and <= 0x87)
                ? (modifiers, (uint)vk) : null;
        return DeviceKeyMap.TryMapVirtualKey(vk, out var usage, out _) && usage > 0 ? (modifiers, usage) : null;
    }
}

internal sealed class WorkflowStepConverter : JsonConverter<WorkflowStep>
{
    public override WorkflowStep Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return new(Value: reader.GetString()!);
        using var doc = JsonDocument.ParseValue(ref reader);
        var item = doc.RootElement;
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("Action", out var action) ||
            action.ValueKind != JsonValueKind.String || action.GetString() is not { Length: > 0 } name ||
            !char.IsAsciiLetter(name[0]) || !Enum.TryParse<WorkflowAction>(name, false, out var parsed) || parsed.ToString() != name)
            throw new JsonException();
        var trace = item.TryGetProperty("Trace", out var data) ? data.GetString() : null;
        if (!item.TryGetProperty("Value", out var value)) return new(parsed, Trace: trace);
        if (value.ValueKind != JsonValueKind.String) throw new JsonException();
        return new(parsed, value.GetString()!, trace);
    }

    public override void Write(Utf8JsonWriter writer, WorkflowStep step, JsonSerializerOptions options)
    {
        if (step.Action == WorkflowAction.Text) { writer.WriteStringValue(step.Value); return; }
        writer.WriteStartObject();
        writer.WriteString("Action", step.Action.ToString());
        if (step.Value.Length > 0) writer.WriteString("Value", step.Value);
        if (step.Trace is not null) writer.WriteString("Trace", step.Trace);
        writer.WriteEndObject();
    }
}

internal sealed record WorkflowPlan(WorkflowStep[] Steps, int Timeout, double X, double Y, double Width, double Height)
{
    internal bool Valid => Steps is { Length: >= 1 and <= 30 } && Steps.All(s => s is { Valid: true }) &&
        Timeout is >= 1 and <= 300 && X >= 0 && Y >= 0 && Width > 0 && Height > 0 &&
        X + Width <= 1.000001 && Y + Height <= 1.000001;
    internal OcrWorkflow Region => new([], Timeout, X, Y, Width, Height);
}
