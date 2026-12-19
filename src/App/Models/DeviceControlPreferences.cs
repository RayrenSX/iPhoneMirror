using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Models;

internal sealed record DeviceControlPreferences(double MouseSensitivity, double WheelSensitivity,
    int PortraitDirection, int LandscapeDirection, bool ReverseHorizontal, bool ReverseVertical)
{
    internal bool HasSameDirection(DeviceControlPreferences other) =>
        PortraitDirection == other.PortraitDirection && LandscapeDirection == other.LandscapeDirection &&
        ReverseHorizontal == other.ReverseHorizontal && ReverseVertical == other.ReverseVertical;

    internal static DeviceControlPreferences FromLegacy(UpdateSettings settings) => new(
        settings.BluetoothMouseSensitivity, settings.BluetoothWheelSensitivity,
        settings.BluetoothPortraitMouseDirection, settings.BluetoothLandscapeMouseDirection,
        settings.BluetoothMouseReverseHorizontal, settings.BluetoothMouseReverseVertical);

    // Absolute HID uses the panel's native axes. Only override default axes
    // when frame metadata confirms the opposite orientation of the iPad.
    internal DeviceControlPreferences ForTabletFrame(int? turns) => turns switch
    {
        2 when PortraitDirection == 0 => this with { PortraitDirection = 2 },
        1 when LandscapeDirection == 1 => this with { LandscapeDirection = 3 },
        _ => this,
    };

    internal DeviceControlPreferences Normalize() => this with
    {
        MouseSensitivity = double.IsFinite(MouseSensitivity) ? Math.Clamp(MouseSensitivity, 10, 1000) : 500,
        WheelSensitivity = double.IsFinite(WheelSensitivity) ? Math.Clamp(WheelSensitivity, 10, 1000) : 1000,
        PortraitDirection = Math.Clamp(PortraitDirection, 0, 3),
        LandscapeDirection = Math.Clamp(LandscapeDirection, 0, 3),
    };
}
