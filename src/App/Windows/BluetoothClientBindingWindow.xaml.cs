using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Windows;

public partial class BluetoothClientBindingWindow : IPhoneMirror.UI.Controls.RoundedWindow,
    INotifyPropertyChanged
{
    private BluetoothClientInfo? _selectedClient;
    private readonly Func<string, bool> _unbind;
    private readonly Func<Task<IReadOnlyList<BluetoothClientInfo>>> _refresh;
    private string? _preferredId;
    private readonly TaskCompletionSource<string?> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _isRefreshing;
    private bool _refreshPending;
    private bool _resultCompleted;

    public ObservableCollection<BluetoothClientInfo> Clients { get; } = [];
    private readonly string _targetName;
    public string TargetText => LocalizationService.Format("BluetoothClientBindingTargetFormat", _targetName);
    public BluetoothClientInfo? SelectedClient
    {
        get => _selectedClient;
        set
        {
            if (ReferenceEquals(_selectedClient, value)) return;
            _selectedClient = value;
            // Keep the chosen identity across disconnects and collection resets.
            if (value?.CanBind == true) _preferredId = value.Id;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanConfirm));
        }
    }
    public bool CanConfirm => !_isRefreshing && SelectedClient?.CanBind == true;
    public bool CanRefresh => !_isRefreshing;

    private BluetoothClientBindingWindow(Window owner, string targetName,
        IReadOnlyList<BluetoothClientInfo> clients, string? suggestedId,
        Func<Task<IReadOnlyList<BluetoothClientInfo>>> refresh,
        Func<string, bool> unbind)
    {
        _unbind = unbind;
        _refresh = refresh;
        _preferredId = suggestedId;
        _targetName = targetName;
        ReplaceClients(clients);
        Owner = owner;
        DataContext = this;
        InitializeComponent();
        Closed += OnClosed;
        LocalizationService.RefreshWhenLanguageChanges(this, () =>
        {
            OnPropertyChanged(nameof(TargetText));
            FeedbackText.Text = LocalizationService.RefreshText(FeedbackText.Text);
            foreach (var client in Clients) client.NotifyLanguageChanged();
        });
    }

    internal static string? Show(Window owner, string targetName,
        IReadOnlyList<BluetoothClientInfo> clients, string? suggestedId,
        Func<Task<IReadOnlyList<BluetoothClientInfo>>> refresh,
        Func<string, bool> unbind, INotifyPropertyChanged? statusSource)
    {
        var window = new BluetoothClientBindingWindow(owner, targetName, clients, suggestedId,
            refresh, unbind);
        if (statusSource is not null) statusSource.PropertyChanged += window.OnBluetoothStatusChanged;
        try
        {
            window.ShowDialog();
            return window._result.Task.GetAwaiter().GetResult();
        }
        finally
        {
            if (statusSource is not null) statusSource.PropertyChanged -= window.OnBluetoothStatusChanged;
        }
    }

    internal static void ShowDeveloperPreview(Window owner) =>
        new BluetoothClientBindingWindow(owner, "iPhone", [], null,
            () => Task.FromResult<IReadOnlyList<BluetoothClientInfo>>([]), _ => false).Show();

    // The Bluetooth control startup path must not enter a nested modal
    // dispatcher loop. Keep the window modeless and let callers await the
    // user's choice without blocking the main window.
    internal static Task<string?> ShowAsync(Window owner, string targetName,
        IReadOnlyList<BluetoothClientInfo> clients, string? suggestedId,
        Func<Task<IReadOnlyList<BluetoothClientInfo>>> refresh,
        Func<string, bool> unbind)
    {
        var window = new BluetoothClientBindingWindow(owner, targetName, clients,
            suggestedId, refresh, unbind);
        window.Show();
        return window._result.Task;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!CanConfirm) return;
        CompleteResult(SelectedClient?.Id);
        if (IsVisible) Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        CompleteResult(null);
        if (IsVisible) Close();
    }

    private void OnClosed(object? sender, EventArgs e) => CompleteResult(null);

    private void CompleteResult(string? value)
    {
        if (_resultCompleted) return;
        _resultCompleted = true;
        _result.TrySetResult(value);
    }

    private void OnUnbindClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BluetoothClientInfo client } ||
            !_unbind(client.Id)) return;
        var index = Clients.IndexOf(client);
        if (index < 0) return;
        var replacement = client with { BoundDeviceName = null };
        Clients[index] = replacement;
        if (ReferenceEquals(SelectedClient, client)) SelectedClient = null;
        e.Handled = true;
    }

    private async void OnBluetoothStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.BluetoothControlStatus) || !IsLoaded) return;
        // Several reports may subscribe together. One follow-up query catches a change
        // that arrived while a previous snapshot was still being resolved.
        if (_isRefreshing) _refreshPending = true;
        else await RefreshClientsAsync(showProgress: false);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (!_isRefreshing) await RefreshClientsAsync(showProgress: true);
    }

    private async Task RefreshClientsAsync(bool showProgress)
    {
        _isRefreshing = true;
        if (showProgress)
            FeedbackText.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "UiRefreshing");
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanConfirm));
        try
        {
            do
            {
                _refreshPending = false;
                var clients = await _refresh();
                if (!IsLoaded || _resultCompleted) return;
                if (_refreshPending) continue;
                ReplaceClients(clients);
                FeedbackText.Text = string.Empty;
            }
            while (_refreshPending);
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("bluetooth", "binding_client_refresh_failed", error);
            if (IsLoaded) FeedbackText.SetResourceReference(
                System.Windows.Controls.TextBlock.TextProperty, "UiBluetoothRefreshFailed");
        }
        finally
        {
            _isRefreshing = false;
            OnPropertyChanged(nameof(CanRefresh));
            OnPropertyChanged(nameof(CanConfirm));
        }
    }

    private void ReplaceClients(IReadOnlyList<BluetoothClientInfo> clients)
    {
        Clients.Clear();
        foreach (var client in clients) Clients.Add(client);
        // Never transfer a selection to another phone when the selected one disappears.
        SelectedClient = !string.IsNullOrWhiteSpace(_preferredId)
            ? Clients.FirstOrDefault(client => client.CanBind &&
                string.Equals(client.Id, _preferredId, StringComparison.OrdinalIgnoreCase))
            : Clients.Count(client => client.CanBind) == 1
                ? Clients.First(client => client.CanBind) : null;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
