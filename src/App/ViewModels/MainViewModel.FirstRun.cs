using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private bool PersistDeviceVideoPreferences(DeviceCaptureState state)
    {
        if (System.Windows.Application.Current is not App app) return false;
        var updated = UpdateSettings.CopyDeviceSettings(app.UpdateSettings.DeviceVideoPreferences);
        updated[state.Udid] = DeviceVideoPreferences.From(state);
        if (!SaveDeviceVideoPreferences(app, updated))
        {
            SetSettingsStatus("SetupSaveFailed");
            return false;
        }
        return true;
    }
    internal bool SetupSaveVideoPreferences(IEnumerable<string> deviceIds)
    {
        if (System.Windows.Application.Current is not App app) return false;
        var updated = UpdateSettings.CopyDeviceSettings(app.UpdateSettings.DeviceVideoPreferences);
        foreach (var id in deviceIds)
        {
            if (!_sessions.TryGet(id, out var state) && Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, id)) is { } device)
                state = GetOrCreateDeviceState(device);
            if (state is not null) updated[id] = DeviceVideoPreferences.From(state);
        }
        return SaveDeviceVideoPreferences(app, updated);
    }

    private static bool SaveDeviceVideoPreferences(App app, Dictionary<string, DeviceVideoPreferences> updated) =>
        app.TrySetUpdatePreference(settings => settings.DeviceVideoPreferences,
            (settings, value) => settings.DeviceVideoPreferences = value, updated);

    internal bool SetupActive { get; set; }
    internal WirelessReceiverBackend ConfiguredWirelessBackend => _wireless.Backend;
    internal WirelessDisplayProfile ConfiguredWirelessProfile => _wireless.ConfiguredProfile;
    internal async Task<bool> SetupApplyWirelessPreferencesAsync(WirelessReceiverBackend backend,
        WirelessDisplayProfile profile, CancellationToken token)
    {
        await _coreGate.WaitAsync(token);
        try
        {
            var oldProfile = _wireless.ConfiguredProfile;
            var oldBackend = _wireless.Backend;
            var restarted = _wireless.Running && (_wireless.AppliedBackend != backend ||
                !_wireless.AppliedProfile.Matches(profile));
            bool SavePreferences() => PersistWirelessReceiverSettings(backend, profile, _wireless.ReceiverName);
            if (restarted)
            {
                var result = await _wireless.ApplyAndWaitAsync(_wireless.ReceiverName, profile,
                    backend, _wireless.RaopPort, token, () => PrepareWirelessRestartAsync(backend), SavePreferences);
                if (!result.Started) throw new System.IO.IOException(result.Error ??
                    Localization.LocalizationService.Get("SetupAirPlayFailed"));
            }
            else
            {
                token.ThrowIfCancellationRequested();
                if (!SavePreferences())
                    throw new System.IO.IOException(Localization.LocalizationService.Get("SetupSaveFailed"));
                _wireless.Backend = backend;
                _wireless.ConfiguredProfile = profile;
            }
            if (_selectedWirelessReceiverBackend == oldBackend || backend != oldBackend)
                SelectedWirelessReceiverBackend = WirelessReceiverConfiguration.GetBackendOption(backend);
            if (WirelessProfileDraft.Matches(oldProfile) || !profile.Matches(oldProfile))
            {
                WirelessProfileDraft = profile;
                OnPropertyChanged(nameof(SelectedWirelessDisplayProfile));
                OnPropertyChanged(nameof(SelectedWirelessFrameRate));
            }
            return restarted;
        }
        finally
        {
            _coreGate.Release();
            RefreshWirelessStatus();
        }
    }

    internal async Task<IReadOnlyList<DeviceViewModel>> SetupScanAsync(bool wireless, CancellationToken token)
    {
        await _coreGate.WaitAsync(token);
        try
        {
            var native = await Task.Run(() => wireless ? _core.GetWirelessDevices() : _core.GetDevices(true));
            token.ThrowIfCancellationRequested();
            var found = native.Select(DeviceViewModel.FromNative).Where(d => !d.IsMediaCast).ToArray();
            foreach (var old in Devices.Where(d => d.IsWireless == wireless && !d.IsMediaCast).ToArray())
                if (!found.Any(d => DeviceViewModel.UdidEquals(d.Udid, old.Udid))) Devices.Remove(old);
            foreach (var device in found)
            {
                var existing = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, device.Udid));
                if (existing is null) Devices.Add(device); else existing.UpdateFrom(device);
            }
            return Devices.Where(d => d.IsWireless == wireless && !d.IsMediaCast).ToArray();
        }
        finally { _coreGate.Release(); }
    }
    internal async Task<bool> SetupReceiverAsync(CancellationToken token)
    {
        await _coreGate.WaitAsync(token);
        try
        {
            // Device binding must not apply unrelated edits in either settings window.
            var result = await _wireless.ApplyAndWaitAsync(_wireless.ReceiverName,
                _wireless.ConfiguredProfile, _wireless.Backend, _wireless.RaopPort, token);
            RefreshWirelessStatus();
            return result.Started && _wireless.Ready;
        }
        finally { _coreGate.Release(); }
    }
    internal void SetupSelect(string udid)
    {
        SelectedDevice = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, udid));
        if (SelectedDevice is not null) _ = GetOrCreateDeviceState(SelectedDevice);
    }
}
