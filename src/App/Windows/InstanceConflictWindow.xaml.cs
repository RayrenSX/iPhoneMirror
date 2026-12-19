using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

public partial class InstanceConflictWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private readonly SingleInstanceCoordinator? _coordinator;
    private readonly CancellationTokenSource _waiting = new();
    private bool _requestedShutdown;
    private bool _isClosingOtherInstances;
    private readonly bool _previewOnly;

    internal InstanceConflictWindow(SingleInstanceCoordinator coordinator,
        bool previewOnly = false)
    {
        _coordinator = coordinator;
        _previewOnly = previewOnly;
        InitializeComponent();
        LaunchingCopyText.Text = SingleInstanceCoordinator.DescribeCopy(Environment.ProcessPath, Environment.ProcessId);
        var copies = coordinator?.RunningCopies();
        if (string.IsNullOrEmpty(copies))
            RunningCopiesText.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "InstancePathUnavailable");
        else
            RunningCopiesText.Text = copies;
        LocalizationService.RefreshWhenLanguageChanges(this, () =>
            ErrorText.Text = LocalizationService.RefreshText(ErrorText.Text));
        if (_previewOnly)
        {
            CloseOtherInstancesButton.IsEnabled = false;
            CloseCurrentInstanceButton.IsEnabled = false;
        }
    }

    internal static void ShowDeveloperPreview(Window owner)
    {
        var window = new InstanceConflictWindow(null!, previewOnly: true)
        {
            Owner = owner,
        };
        window.Show();
    }

    internal bool ContinueWithCurrentInstance { get; private set; }

    private async void OnCloseOtherInstancesClick(object sender, RoutedEventArgs e) =>
        await SwitchAsync(force: false);

    private async void OnForceCloseClick(object sender, RoutedEventArgs e)
    {
        if (_previewOnly || _coordinator?.CanForceClose != true || _isClosingOtherInstances ||
            !_requestedShutdown || ForceCloseButton.Visibility != Visibility.Visible) return;
        var label = LocalizationService.Get("ForceCloseInstance");
        if (AppPromptWindow.ConfirmDestructive(label,
            LocalizationService.Get("ForceCloseInstanceWarning") + "\n\n" + RunningCopiesText.Text, label, this))
            await SwitchAsync(force: true);
    }

    private async Task SwitchAsync(bool force)
    {
        if (_previewOnly || _coordinator is null || _isClosingOtherInstances) return;
        var request = !_requestedShutdown;
        _requestedShutdown = true;
        SetBusy(true);
        try
        {
            if (force) _coordinator.ForceCloseDisplayedCopy();
            var result = await _coordinator.CloseOtherInstancesAsync(
                TimeSpan.FromSeconds(12), request, _waiting.Token);
            if (_waiting.IsCancellationRequested) return;
            if (result.Succeeded &&
                _coordinator.TryAcquirePrimaryInstance(TimeSpan.Zero))
            {
                DiagnosticLogger.Info("lifecycle", "instance_conflict_resolved",
                    ("action", "close_other"));
                ContinueWithCurrentInstance = true;
                DialogResult = true;
                return;
            }

            ShowCloseFailure(result.RemainingInstanceCount);
        }
        catch (OperationCanceledException) when (_waiting.IsCancellationRequested) { }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("lifecycle",
                "instance_conflict_close_failed", error);
            ShowCloseFailure(1);
        }
    }

    private void OnCloseCurrentClick(object sender, RoutedEventArgs e)
    {
        if (_previewOnly)
        {
            Close();
            return;
        }
        DiagnosticLogger.Info("lifecycle", "instance_conflict_resolved",
            ("action", "close_current"));
        ContinueWithCurrentInstance = false;
        DialogResult = false;
    }

    private void SetBusy(bool busy)
    {
        _isClosingOtherInstances = busy;
        CloseOtherInstancesButton.IsEnabled = !busy;
        CloseCurrentInstanceButton.SetResourceReference(ContentProperty, "CancelInstanceSwitch");
        ForceCloseButton.Visibility = !busy && _coordinator?.CanForceClose == true
            ? Visibility.Visible : Visibility.Collapsed;
        if (busy) ErrorText.Visibility = Visibility.Collapsed;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            BusyRotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850))
                {
                    RepeatBehavior = RepeatBehavior.Forever,
                });
        }
        else
        {
            BusyRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        }
    }

    private void ShowCloseFailure(int remainingInstanceCount)
    {
        CloseOtherInstancesButton.SetResourceReference(ContentProperty, "ContinueWaitingForInstance");
        ErrorText.Text = LocalizationService.Format(
            "CloseOtherInstancesFailedFormat", Math.Max(remainingInstanceCount, 1));
        DiagnosticLogger.Info("lifecycle", "instance_conflict_close_failed",
            ("remaining", remainingInstanceCount));
        ErrorText.Visibility = Visibility.Visible;
        SetBusy(false);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        _waiting.Cancel();
    }

}
