namespace IPhoneMirror.App.Services;

internal readonly record struct BluetoothFollowReport(int Dx, int Dy, byte Buttons, int Wheel = 0);
