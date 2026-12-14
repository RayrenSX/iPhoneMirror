using IPhoneMirror.App.Localization;
using System.Globalization;

namespace IPhoneMirror.App.Services;

public sealed record BluetoothClientInfo(string Id, string Name, string Address,
    DateTimeOffset? SubscribedAt, string? BoundDeviceName = null) : System.ComponentModel.INotifyPropertyChanged
{
    // UI event subscriptions are not device data and must not change Selector identity.
    public bool Equals(BluetoothClientInfo? other) => other is not null &&
        Id == other.Id && Name == other.Name && Address == other.Address &&
        SubscribedAt == other.SubscribedAt && BoundDeviceName == other.BoundDeviceName;
    public override int GetHashCode() => HashCode.Combine(Id, Name, Address, SubscribedAt, BoundDeviceName);
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    internal void NotifyLanguageChanged() => PropertyChanged?.Invoke(this, new(null));
    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? LocalizationService.Get("BluetoothClientUnknownName") : Name;
    public string IdentifierText => string.IsNullOrWhiteSpace(Address)
        ? Id : LocalizationService.Format("BluetoothClientAddressFormat", Address);
    // A Windows BLE connection alone says nothing about subscriptions to our HID reports.
    public bool IsSubscribed => SubscribedAt.HasValue;
    public bool IsBound => !string.IsNullOrWhiteSpace(BoundDeviceName);
    public bool CanBind => IsSubscribed && !IsBound && !string.IsNullOrWhiteSpace(Id);
    public string ConnectionTimeText => SubscribedAt is { } time
        ? LocalizationService.Format("BluetoothClientConnectionTimeFormat",
            time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture))
        : LocalizationService.Get(IsBound ? "BluetoothClientWaitingReconnect" : "BluetoothClientConnectedOnly");
    public string BindingText => IsBound
        ? LocalizationService.Format("BluetoothClientBoundToFormat", BoundDeviceName!)
        : string.Empty;

    internal static IReadOnlyList<BluetoothClientInfo> MergeDiscovery(
        IEnumerable<BluetoothClientInfo> subscribed, IEnumerable<(string Id, string Name)> connected)
    {
        // A phone can subscribe to multiple characteristics. Never merge on a friendly
        // name, which can be shared by multiple phones or an unrelated accessory.
        var clients = new Dictionary<string, BluetoothClientInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in subscribed)
            if (!string.IsNullOrWhiteSpace(client.Id)) clients.TryAdd(client.Id, client);
        foreach (var (id, name) in connected)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (!clients.TryGetValue(id, out var existing))
                clients.Add(id, new BluetoothClientInfo(id, name, string.Empty, null));
            else if (string.IsNullOrWhiteSpace(existing.Name) && !string.IsNullOrWhiteSpace(name))
                clients[id] = existing with { Name = name };
        }
        return clients.Values.ToArray();
    }
}
