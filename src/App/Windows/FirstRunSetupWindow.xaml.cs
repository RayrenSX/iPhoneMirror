using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Windows;

public partial class FirstRunSetupWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private readonly MainViewModel _main;
    private readonly FirstRunSetupStore _store;
    private FirstRunSetupState _state;
    private CancellationTokenSource? _operation;
    private bool _busy, _verified, _allowClose, _closed;
    private bool _advancing, _acceptFinalDiscovery;
    private UIElement? _focusBeforeExit;
    private bool _skipRequested;
    private bool _advanceCancelled;
    private readonly List<Button> _actions = [];
    private readonly bool _previewOnly;
    private readonly CancellationTokenSource _lifetime = new();
    internal bool StartRequested { get; private set; }
    internal Func<bool, CancellationToken, Task<IReadOnlyList<DeviceViewModel>>> ScanDevicesAsync { get; set; }
    internal FirstRunSetupState State => _state;

    internal FirstRunSetupWindow(MainViewModel main, FirstRunSetupStore? store = null, bool rerun = false, bool previewOnly = false)
    {
        _previewOnly = previewOnly;
        _main = main; _store = store ?? new(); _state = _store.Load();
        ScanDevicesAsync = main.SetupScanAsync;
        CheckRuntime = new() { WiredIdentitiesAsync = async token => (await ScanDevicesAsync(false, token)).Select(d => d.Udid).ToArray() };
        ApplyWirelessPreferences = _main.SetupApplyWirelessPreferencesAsync;
        if (rerun && _state.Disposition == SetupDisposition.Completed)
            _state = new() { PreferencesApplied = true };
        InitializeComponent();
        HeaderTitle.SizeChanged += (_, _) => UpdateProgressLayout();
        SizeChanged += (_, _) => UpdateProgressLayout();
        // Restoring setup drafts is part of the setup workflow. Claim its
        // ownership before applying preferences so a general settings warning
        // cannot open against a setup window that has not been shown yet.
        _main.SetupActive = true;
        if (_state.Disposition == SetupDisposition.InProgress)
        {
            if (_state.WirelessBackendDraft is { } backend && _main.WirelessReceiverBackends.FirstOrDefault(v => v.Backend == backend) is { } backendOption)
                _main.SelectedWirelessReceiverBackend = backendOption;
            if (_state.WirelessProfileDraft is { } profileId)
                _main.SelectedWirelessDisplayProfile = WirelessReceiverConfiguration.ProfileForSavedId(profileId);
        }
        Loaded += (_, _) =>
        {
            // Show a usable page even when remembering first-run progress fails.
            // Opening setup resumes its pages directly; no configuration audit runs here.
            var rememberFirstDisplay = !_previewOnly && _state.Disposition == SetupDisposition.New;
            if (rememberFirstDisplay) _state.Disposition = SetupDisposition.InProgress;
            Enter();
            if (rememberFirstDisplay) Save();
        };
        Closing += OnClosing;
        Closed += (_, _) => { _closed = true; StopNoticeCountdown(); StopDiscovery(); _lifetime.Cancel(); _operation?.Cancel(); StopAssessmentAnimations(); ReleaseSetupOwnership(); };
        LocalizationService.RefreshWhenLanguageChanges(this, () =>
        {
            if (_assessmentVisible) { if (_assessing) RefreshAssessmentLabels(); else RenderAssessment(); return; }
            var verified = _verified; var status = Status.Text; var details = Details.Text;
            var help = HelpText.Text; var helpVisibility = Help.Visibility;
            // Keep the same controls, focus and animation clocks during language changes.
            RefreshLabels();
            Body.Children.OfType<Controls.DonationPaymentPanel>().FirstOrDefault()?.RefreshLanguage();
            _verified = verified; Status.Text = LocalizationService.RefreshText(status);
            Details.Text = LocalizationService.RefreshText(details); HelpText.Text = LocalizationService.RefreshText(help);
            Help.Visibility = helpVisibility; UpdateNavigation();
        });
    }
    private static string L(string key) => LocalizationService.Get(key);
    private static TextBlock Text(string key, double size = 14)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 12) };
        text.SetResourceReference(TextBlock.FontSizeProperty, $"FontSize{size:0}");
        text.SetResourceReference(TextBlock.TextProperty, key); return text;
    }
    private Button Action(string key, Func<Task> action, Panel? parent = null)
    {
        var button = new Button { Margin = new(0, 6, 0, 6), HorizontalAlignment = HorizontalAlignment.Stretch };
        button.SetResourceReference(ContentProperty, key);
        button.Click += async (_, _) =>
        { try { await action(); } catch (Exception error) { Failure(error); } };
        (parent ?? Body).Children.Add(button); _actions.Add(button); return button;
    }
    private void Enter(int direction = 1)
    {
        StopNoticeCountdown();
        StopDiscovery();
        _verified = false;
        Render(); Scroller.ScrollToTop();
        AnimatePage(direction);
        if (!_previewOnly && _state.Step is (SetupStep.Connection or SetupStep.Devices)) StartDiscovery();
        if (!_previewOnly && _state.Step is (SetupStep.ReDetection or SetupStep.Validation))
            _ = RunAsync(false);
    }
    private void RefreshLabels()
    {
        if (_assessmentVisible) { RefreshAssessmentLabels(); return; }
        PageSymbol.Visibility = _state.Step == SetupStep.Environment ? Visibility.Collapsed : Visibility.Visible;
        var combinedBinding = _state.Step == SetupStep.Profile && _state.Usage == SetupUsage.MirrorAndControl;
        Heading.Text = L(combinedBinding ? "DeviceBindingTitle" : _state.Step == SetupStep.Completed && _state.HasSkippedSteps ? "SetupTitlePartial" : "SetupTitle" + _state.Step);
        Description.Text = _state.Step switch
        {
            SetupStep.Environment => string.Empty,
            SetupStep.NekoDrop => LocalizationService.Format("SetupHintNekoDrop", NekoDropClient.MinimumVersion),
            _ => L(combinedBinding ? "SetupToolsCombinedBindingHint" : _state.Step == SetupStep.Completed && _state.HasSkippedSteps
                ? "SetupHintPartial" : "SetupHint" + _state.Step)
        };
        PageSymbol.Data = Symbol(_state.Step switch
        {
            SetupStep.Welcome or SetupStep.Usage or SetupStep.Display => "spark", SetupStep.MirrorConnection => "monitor",
            SetupStep.Preferences => "language", SetupStep.ApplicationMode => "monitor", SetupStep.Appearance => "sun",
            SetupStep.FreeSoftwareNotice => "shield",
            SetupStep.SupportAuthor => "heart",
            SetupStep.NekoDrop => "file-transfer",
            SetupStep.ControlIntroduction or SetupStep.WiredControl => "game",
            SetupStep.WirelessIntroduction or SetupStep.Wireless or SetupStep.WirelessControl or SetupStep.WirelessBackend => "wireless",
            SetupStep.BluetoothIntroduction or SetupStep.Bluetooth => "bluetooth", SetupStep.Environment or SetupStep.WiredDecoder => "settings",
            SetupStep.Profile => "link", SetupStep.DeviceComplete or SetupStep.Completed => "check",
            SetupStep.WiredDisplay or SetupStep.WirelessDisplay => "image", SetupStep.WiredFrameRate => "bolt",
            SetupStep.Validation => "search", _ => "phone"
        });
        DeviceLabel.Text = _state.Usage != SetupUsage.WirelessOnly && _state.CurrentDevice is { } device && _state.DeviceSteps.Contains(_state.Step)
            ? LocalizationService.Format("SetupDeviceProgress", _state.DeviceIndex + 1, _state.Devices.Count, device.Name) : "";
        if (_state.IsWiredDisplayStep && _state.Devices.ElementAtOrDefault(_state.DisplayDeviceIndex) is { } displayDevice)
            DeviceLabel.Text = LocalizationService.Format("SetupDeviceProgress", _state.DisplayDeviceIndex + 1, _state.Devices.Count, displayDevice.Name);
        if (_smartSetup && _activeTask?.DeviceId is { } taskDevice && _state.Devices.FirstOrDefault(d => SetupAssessment.SameDevice(d.Id, taskDevice)) is { } targetDevice)
            DeviceLabel.Text = targetDevice.Name;
        DeviceLabel.Visibility = string.IsNullOrEmpty(DeviceLabel.Text) ? Visibility.Collapsed : Visibility.Visible;
        if (_state.Step is SetupStep.Connection or SetupStep.Devices) UpdateDeviceCount();
        DrawProgress();
    }
    private void Render()
    {
        if (_state.Step != SetupStep.FreeSoftwareNotice) StopNoticeCountdown();
        if (_assessmentVisible) { RenderAssessment(); return; }
        Scroller.VerticalScrollBarVisibility = _state.Step == SetupStep.SupportAuthor
            ? ScrollBarVisibility.Visible : ScrollBarVisibility.Auto;
        Page.SetResourceReference(MaxWidthProperty, "SetupPageMaxWidth"); Scroller.VerticalContentAlignment = VerticalAlignment.Top;
        PageSymbol.Width = PageSymbol.Height = 30; PageSymbol.Margin = new(0, 0, 0, 10);
        PageSymbol.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "MutedTextBrush");
        Description.Margin = new(0, 10, 0, 20); Description.MinHeight = 0; PromptPanel.Visibility = Visibility.Visible;
        RefreshLabels(); Body.Children.Clear(); PromptPanel.Children.Clear(); _actions.Clear();
        Status.Text = Details.Text = ""; Help.Visibility = Visibility.Collapsed;
        switch (_state.Step)
        {
            case SetupStep.Welcome: WelcomeChoices(); break;
            case SetupStep.Preferences: Preferences(); break;
            case SetupStep.FreeSoftwareNotice: FreeSoftwareNotice(); break;
            case SetupStep.SupportAuthor: SupportAuthor(); break;
            case SetupStep.ApplicationMode: ApplicationModeChoices(); break;
            case SetupStep.Appearance: AppearanceChoices(); break;
            case SetupStep.NekoDrop: NekoDropSetup(); break;
            case SetupStep.Usage:
                UsageChoices(); break;
            case SetupStep.MirrorConnection: MirrorConnectionChoices(); break;
            case SetupStep.ControlIntroduction:
            case SetupStep.WirelessIntroduction:
            case SetupStep.BluetoothIntroduction:
                ControlIntroduction(); break;
            case SetupStep.Connection:
            case SetupStep.Devices:
                DeviceInventory();
                _verified = _previewOnly && _state.Devices.Count > 0;
                break;
            case SetupStep.Environment:
            case SetupStep.Profile:
            case SetupStep.Wireless:
            case SetupStep.Bluetooth:
                RenderToolHandoff(_state.Step == SetupStep.Environment); break;
            case SetupStep.WiredControl:
                Body.Children.Add(Text("SetupCheckBridgeRepair"));
                Action("SetupRetry", () => AdvancePendingTasksAsync());
                break;
            case SetupStep.ControlReadiness:
                Body.Children.Add(Text("SetupCheckControlHint"));
                Action("SetupRetry", () => AdvancePendingTasksAsync());
                break;
            case SetupStep.Display: DisplaySettings(); break;
            case SetupStep.WirelessBackend:
            case SetupStep.WirelessDisplay:
            case SetupStep.WiredDisplay:
            case SetupStep.WiredFrameRate:
            case SetupStep.WiredDecoder:
                DisplayChoices(); break;
            case SetupStep.DeviceComplete:
            case SetupStep.Completed:
                Summary(); _verified = _state.Step == SetupStep.DeviceComplete
                    ? _state.CurrentDevice is { } current && _state.DeviceComplete(current)
                    : true;
                if (_state.Step == SetupStep.Completed && _state.HasSavedDevices) Action("SetupLaterMain", () => FinishAsync(false));
                break;
        }
        if (_state.Step is SetupStep.ReDetection or SetupStep.Validation)
            Action("SetupRetry", () => RunAsync(false));
        if (_smartSetup && _activeTask?.Checks.FirstOrDefault(c => c.NeedsAttention) is { } check)
        {
            Status.Text = L("SetupState" + check.State);
            var reason = check.DetailKey is { } key ? L(key) : check.Detail;
            if (!string.IsNullOrWhiteSpace(reason)) Status.Text += " · " + reason;
        }
        Page.Margin = new Thickness(16, 6, 16, 12);
        Heading.SetResourceReference(TextBlock.FontSizeProperty,
            _state.Step == SetupStep.Welcome ? "FontSize32" : "FontSize28");
        UpdateNavigation();
    }
    private void DrawProgress()
    {
        var stages = Enum.GetValues<SetupCategory>();
        int active = Array.IndexOf(stages, _state.Category);
        StepIndicator.Children.Clear(); StepIndicator.ColumnDefinitions.Clear();
        for (var i = 0; i < stages.Length; i++)
        {
            if (i > 0)
            {
                StepIndicator.ColumnDefinitions.Add(new() { Width = new GridLength(12) });
                var line = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 17, 0, 0) };
                line.SetResourceReference(Border.BackgroundProperty, "BorderSoftBrush");
                Grid.SetColumn(line, i * 2 - 1); StepIndicator.Children.Add(line);
            }
            StepIndicator.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var panel = new StackPanel();
            var mark = new TextBlock { Text = i == active ? "●" : i < active ? "✓" : "○", FontSize = 18, TextAlignment = TextAlignment.Center };
            mark.SetResourceReference(TextBlock.ForegroundProperty, i == active ? "AccentBrush" : "MutedTextBrush"); panel.Children.Add(mark);
            var stage = new TextBlock { Text = L("SetupStage" + stages[i]), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
                FontWeight = i == active ? FontWeights.SemiBold : FontWeights.Normal, Margin = new(0, 4, 0, 0) };
            stage.SetResourceReference(TextBlock.FontSizeProperty, "FontSize13"); panel.Children.Add(stage);
            Grid.SetColumn(panel, i * 2); StepIndicator.Children.Add(panel);
        }
        CompactStage.Text = $"{active + 1}/{stages.Length}  {L("SetupStage" + _state.Category)}";
        UpdateProgressLayout();
    }

    private void UpdateProgressLayout()
    {
        var compact = ActualWidth < HeaderTitle.FontSize * 34 || ActualHeight < HeaderTitle.FontSize * 24;
        StepIndicator.Visibility = !_assessmentVisible && !compact ? Visibility.Visible : Visibility.Collapsed;
        CompactStage.Visibility = !_assessmentVisible && compact ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ArrangeFooter()
    {
        // Reclaim the columns of unavailable actions so long labels can wrap at word boundaries.
        var buttons = new[] { Previous, CancelOperation, Skip, Next };
        var hasButton = false;
        for (var i = 0; i < buttons.Length; i++)
        {
            var visible = buttons[i].Visibility == Visibility.Visible;
            SetupFooter.ColumnDefinitions[2 * i].Width = visible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            if (i > 0) SetupFooter.ColumnDefinitions[2 * i - 1].Width = new GridLength(visible && hasButton ? 8 : 0);
            hasButton |= visible;
        }
    }
    private void UpdateNavigation()
    {
        if (_assessmentVisible) { UpdateAssessmentNavigation(); return; }
        Next.Visibility = Visibility.Visible;
        Previous.IsEnabled = !_busy && !_advancing && _state.Step != SetupStep.Welcome;
        Previous.Visibility = _state.Step == SetupStep.Welcome ? Visibility.Collapsed : Visibility.Visible;
        Skip.Visibility = _state.CanSkip ? Visibility.Visible : Visibility.Collapsed;
        Skip.IsEnabled = !_skipRequested;
        CancelOperation.Visibility = _busy || _discovery is not null ? Visibility.Visible : Visibility.Collapsed;
        CancelOperation.IsEnabled = !_skipRequested && (_busy ? _operation?.IsCancellationRequested == false : _discovery?.IsCancellationRequested == false);
        Skip.SetResourceReference(ContentProperty, _state.Step == SetupStep.Welcome ? "SetupDefer" : "SetupSkip");
        Next.SetResourceReference(ContentProperty, _state.Step == SetupStep.Welcome ? "SetupBegin" : _state.Step == SetupStep.Completed ? _state.HasSavedDevices ? "SetupStartMirror" : "SetupLaterMain" : "WizardNext");
        Next.IsEnabled = !_busy && !_advancing && (_verified || _state.IsChoiceStep);
        BusyBar.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        AnimateActivity();
        // Once a task starts, use this space for its inline device prompt.
        Body.Visibility = _busy && !_toolActive ? Visibility.Collapsed : Visibility.Visible;
        Body.IsEnabled = !_refreshingTask && !_selectingTask;
        DetailsExpander.Visibility = string.IsNullOrWhiteSpace(Details.Text) ? Visibility.Collapsed : Visibility.Visible;
        Status.Visibility = string.IsNullOrWhiteSpace(Status.Text) ? Visibility.Collapsed : Visibility.Visible;
        foreach (var action in _actions) action.IsEnabled = !_busy && !_advancing &&
            (_state.Step is not (SetupStep.Connection or SetupStep.Devices) || _discovery is null || _discovery.IsCancellationRequested);
        if (_refreshingTask || _selectingTask)
        {
            Previous.IsEnabled = Next.IsEnabled = Skip.IsEnabled = false;
            foreach (var action in _actions) action.IsEnabled = false;
            if (_refreshingTask) { CancelOperation.Visibility = Visibility.Visible; CancelOperation.IsEnabled = _assessmentCancellation?.IsCancellationRequested == false; }
        }
        UpdateNoticeNavigation();
        ArrangeFooter();
    }
    private bool Save()
    {
        _state.WirelessBackendDraft = _main.SelectedWirelessReceiverBackend.Backend;
        _state.WirelessProfileDraft = _main.SelectedWirelessDisplayProfile.Id;
        try { _store.Save(_state); return true; }
        catch (Exception error) { Status.Text = L("SetupSaveFailed"); Status.Visibility = Visibility.Visible; Details.Text = error.Message; DetailsExpander.Visibility = Visibility.Visible; return false; }
    }
    private async void NextClick(object sender, RoutedEventArgs e)
    {
        if (!Next.IsEnabled) return;
        if (_state.Step == SetupStep.Welcome) _state.QuickSetup = false;
        try { await AdvanceAsync(); }
        catch (Exception error) { if (!_closed) Failure(error); }
    }
    private async Task AdvanceAsync()
    {
        if (_assessmentVisible) { await ContinueAssessmentAsync(); return; }
        if (_advancing || _busy || _refreshingTask || _selectingTask || _closed || !NoticeCanContinue) return;
        _advancing = true; UpdateNavigation();
        try
        {
            if (_state.Step == SetupStep.Completed) { await FinishAsync(true); return; }
            if (_state.Step == SetupStep.NekoDrop && !SaveNekoDropPreference()) return;
            if (_state.Step is SetupStep.Connection or SetupStep.Devices)
            {
                // Accept the in-flight scan before committing the device queue.
                _acceptFinalDiscovery = true;
                await _discoveryTask;
                _acceptFinalDiscovery = false;
                if (_closed) return;
                if (_skipRequested) { _skipRequested = false; SkipCurrentStep(); return; }
                if (_advanceCancelled || !_verified) return;
            }
            if (_state.Step == SetupStep.WirelessBackend)
            {
                var originalStep = _state.Step;
                await RunOperationAsync(EnsureReceiverComponentAsync);
                if (_closed || !_verified || _state.Step != originalStep) return;
                if (!_main.SetupSaveWirelessPreferences()) throw new IOException(L("SetupSaveFailed"));
            }
            if (_state.Step == SetupStep.ApplicationMode)
            {
                var mode = _state.PrepareApplicationModeDraft(_main.SelectedApplicationDisplayMode);
                _main.SelectedApplicationDisplayMode = mode;
                if (_main.SelectedApplicationDisplayMode != mode)
                    throw new IOException(L("SetupSaveFailed"));
            }
            if (_state.IsChoiceStep && _state.Step is not (SetupStep.ApplicationMode or SetupStep.NekoDrop) &&
                Application.Current is App app && !app.SaveUpdateSettings())
                throw new IOException(L("SetupSaveFailed"));
            _state.Disposition = SetupDisposition.InProgress;
            if (_state.Step == SetupStep.Welcome && _state.QuickSetup)
            {
                _state.GlobalOutcomes[SetupStep.Usage] = SetupOutcome.Verified;
                if (_state.Usage != SetupUsage.MirrorAndControl)
                    _state.GlobalOutcomes[SetupStep.MirrorConnection] = SetupOutcome.Verified;
            }
            if (_state.Step == SetupStep.MirrorConnection) _state.GlobalOutcomes[SetupStep.Usage] = SetupOutcome.Verified;
            if (_state.Step == SetupStep.ControlIntroduction)
            {
                _state.WirelessEnabled ??= true; _state.BluetoothEnabled ??= true; _state.UsbControlEnabled ??= true;
            }
            if (_state.IsChoiceStep || _state.Step is SetupStep.Connection or SetupStep.Devices || IsToolStep(_state.Step) && _verified)
                _state.Record(SetupOutcome.Verified);
            Navigate();
        }
        catch (Exception error) { if (!_closed) Failure(error); }
        finally
        {
            _acceptFinalDiscovery = false; _advancing = false;
            if (_closed) ReleaseSetupOwnership();
            else
            {
                if (!_previewOnly && !_assessmentVisible && !_refreshingTask && !_advanceCancelled && _state.Step is (SetupStep.Connection or SetupStep.Devices) && _discovery is null) StartDiscovery();
                UpdateNavigation();
            }
            _advanceCancelled = false;
        }
    }
    private void Navigate(bool backwards = false)
    {
        if (_smartSetup && backwards) { ShowAssessmentSummary(); return; }
        if (_smartSetup && !backwards && !ContinueSetupSubflow())
        {
            if (Save()) _ = AdvancePendingTasksAsync();
            return;
        }
        var checkpoint = System.Text.Json.JsonSerializer.Serialize(_state);
        if (backwards) _state.Previous(); else _state.Next();
        if (Save()) Enter(backwards ? -1 : 1);
        else _state = System.Text.Json.JsonSerializer.Deserialize<FirstRunSetupState>(checkpoint)!;
    }
    private void PreviousClick(object sender, RoutedEventArgs e)
    { if (_busy || _advancing || _refreshingTask || _selectingTask) return; Navigate(backwards: true); }
    private void SkipClick(object sender, RoutedEventArgs e)
    {
        if (!NoticeCanContinue) return;
        if (_refreshingTask || _selectingTask) return;
        if (_assessmentVisible)
        {
            if (!_assessing)
            {
                var previous = _state.Disposition;
                if (previous == SetupDisposition.New) _state.Disposition = SetupDisposition.Deferred;
                if (Save()) { _allowClose = true; Close(); } else _state.Disposition = previous;
            }
            return;
        }
        if (!_state.CanSkip || _skipRequested || _closed) return;
        if (_busy)
        {
            _skipRequested = true;
            _operation?.Cancel(); Status.Text = L("SetupCancelling"); UpdateNavigation(); return;
        }
        if (_advancing)
        {
            _skipRequested = true; StopDiscovery();
            Status.Text = L("SetupCancelling"); UpdateNavigation(); return;
        }
        SkipCurrentStep();
    }
    private void CancelOperationClick(object sender, RoutedEventArgs e)
    {
        if (_assessmentVisible || _refreshingTask) { _assessmentCancellation?.Cancel(); _toolCancellation?.Cancel(); return; }
        if (_busy) _operation?.Cancel();
        else { _advanceCancelled = _advancing; _verified = false; StopDiscovery(); }
        Status.Text = L(_busy ? "SetupCancelling" : "SetupCancelled");
        Status.Visibility = Visibility.Visible; UpdateNavigation();
    }
    private void SkipCurrentStep()
    {
        if (!NoticeCanContinue) return;
        if (_smartSetup)
        {
            var snapshot = System.Text.Json.JsonSerializer.Serialize(_state);
            var taskKey = _activeTask?.Key ?? new SetupTask(_state.Step, CurrentTaskDeviceId(), []).Key;
            _state.Record(SetupOutcome.Skipped);
            if (Save()) { _deferredTasks.Add(taskKey); _ = AdvancePendingTasksAsync(skip: true); }
            else _state = System.Text.Json.JsonSerializer.Deserialize<FirstRunSetupState>(snapshot)!;
            return;
        }
        if (_state.Step == SetupStep.Welcome)
        {
            var previousDisposition = _state.Disposition;
            _state.Disposition = SetupDisposition.Deferred;
            if (Save()) { _allowClose = true; Close(); }
            else _state.Disposition = previousDisposition;
            return;
        }
        StopDiscovery();
        var checkpoint = System.Text.Json.JsonSerializer.Serialize(_state);
        _state.Skip();
        if (Save()) Enter();
        else
        {
            _state = System.Text.Json.JsonSerializer.Deserialize<FirstRunSetupState>(checkpoint)!;
            UpdateNavigation();
        }
    }
    private Task RunAsync(bool install) => RunOperationAsync(async token =>
    {
        switch (_state.Step)
        {
            case SetupStep.Environment:
                await OpenStandaloneToolAsync(true, token);
                await VerifyStandaloneToolAsync(true, token);
                break;
            case SetupStep.ReDetection:
                await PollAsync(async () => (await ScanDevicesAsync(false, token)).Any(d =>
                    !string.IsNullOrWhiteSpace(d.Udid) && IPhoneFilterDriverService.NormalizeSerial(d.Udid) == IPhoneFilterDriverService.NormalizeSerial(Target)), token);
                var identified = _main.Devices.First(d => !d.IsWireless &&
                    IPhoneFilterDriverService.NormalizeSerial(d.Udid) == IPhoneFilterDriverService.NormalizeSerial(Target));
                _state.CurrentDevice!.Id = identified.Udid; _state.CurrentDevice.Name = identified.DisplayName;
                RefreshLabels(); break;
            case SetupStep.Profile:
            case SetupStep.Wireless:
            case SetupStep.Bluetooth:
                await OpenStandaloneToolAsync(false, token);
                await VerifyStandaloneToolAsync(false, token);
                break;
            case SetupStep.Validation:
                if (!_main.SetupSaveVideoPreferences(_state.Devices.Select(d => d.Id))) throw new IOException(L("SetupSaveFailed"));
                if (_state.UsesWirelessMirroring) _state.WirelessRestarted |= await ApplyWirelessPreferences(token);
                if (_state.GlobalOutcomes.GetValueOrDefault(SetupStep.Display) != SetupOutcome.Skipped)
                    _state.GlobalOutcomes[SetupStep.Display] = SetupOutcome.Verified;
                await ValidateAsync(token); break;
        }
        token.ThrowIfCancellationRequested(); _state.Record(SetupOutcome.Verified);
        if (!Save()) { _state.Outcomes.Remove(_state.Step); throw new IOException(L("SetupSaveFailed")); }
    });
    private string Target => _state.CurrentDevice?.Id ?? throw new InvalidOperationException(L("SetupDeviceLost"));
    private async Task RunOperationAsync(Func<CancellationToken, Task> operation)
    {
        if (_busy || _closed) return;
        _busy = true; _verified = false; Help.Visibility = Visibility.Collapsed; Details.Text = "";
        _state.Outcomes.Remove(_state.Step);
        var checkpoint = System.Text.Json.JsonSerializer.Serialize(_state);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _operation = cancellation;
        if (!IsToolStep(_state.Step)) cancellation.CancelAfter(TimeSpan.FromMinutes(12));
        Status.Text = L("SetupWorking"); UpdateNavigation();
        try
        {
            // Keep ownership until the operation and its cleanup have actually ended.
            await operation(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!_closed) { _verified = true; if (!Status.Text.Contains(L("SetupDriverReplug"), StringComparison.Ordinal)) Status.Text = L("SetupVerified"); }
        }
        catch (OperationCanceledException)
        { _state = System.Text.Json.JsonSerializer.Deserialize<FirstRunSetupState>(checkpoint)!; if (!_closed) Status.Text = L("SetupCancelled"); }
        catch (Exception error)
        { _state = System.Text.Json.JsonSerializer.Deserialize<FirstRunSetupState>(checkpoint)!; cancellation.Cancel(); if (!_closed) Failure(error); }
        finally
        {
            _busy = false; _operation = null;
            if (_closed) ReleaseSetupOwnership();
            else
            {
                PromptPanel.Children.Clear(); DownloadProgress.Visibility = Visibility.Collapsed;
                if (_skipRequested) { _skipRequested = false; SkipCurrentStep(); }
                UpdateNavigation();
            }
        }
    }
    private void ReleaseSetupOwnership()
    {
        if (_closed && !_busy && !_advancing && !_assessing && !_refreshingTask && !_selectingTask && _discovery is null) _main.SetupActive = false;
    }
    private async Task PollAsync(Func<Task<bool>> probe, CancellationToken token)
    {
        var timer = Stopwatch.StartNew(); var attempt = 0;
        while (timer.Elapsed < TimeSpan.FromSeconds(75))
        {
            token.ThrowIfCancellationRequested();
            Status.Text = LocalizationService.Format("SetupChecking", ++attempt, (int)(75 - timer.Elapsed.TotalSeconds));
            var pending = probe();
            bool found;
            try { found = await pending.WaitAsync(TimeSpan.FromSeconds(25), token); }
            catch
            {
                // Native probes cannot always be interrupted. Keep ownership
                // until they settle, so a late result cannot touch the next page.
                try { await pending; } catch { }
                throw;
            }
            token.ThrowIfCancellationRequested();
            if (found) return;
            await Task.Delay(1200, token);
        }
        throw new TimeoutException(L("SetupTimeout"));
    }
    private void Failure(Exception error)
    {
        Status.Text = error.Message == L("SetupToolsIncomplete") || error.Message == L("SetupDriverReplug")
            ? error.Message : L("SetupFailed");
        Status.Visibility = Visibility.Visible;
        Details.Text += error.Message + "\n";
        DetailsExpander.Visibility = Visibility.Visible;
        HelpText.Text = L(_state.Step switch
        {
            SetupStep.Environment => "SetupHelpDriver", SetupStep.Wireless or SetupStep.WirelessBackend => "SetupHelpWireless",
            SetupStep.Bluetooth => "SetupHelpBluetooth", SetupStep.WiredControl or SetupStep.WirelessControl => "SetupHelpControl",
            _ => "SetupHelpDevice"
        });
        if (_state.Step == SetupStep.WirelessBackend)
            HelpText.Text = L(error switch
            {
                System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } => "UxPlayDownloadNotFound",
                InvalidDataException => "UxPlayDownloadIntegrityFailed",
                IOException or UnauthorizedAccessException => "UxPlayDownloadStorageFailed",
                _ => "SetupHelpWireless"
            });
        Help.Visibility = Visibility.Visible;
        DiagnosticLogger.Exception("setup", "step_failed", error);
    }
    private async Task FinishAsync(bool start)
    {
        if (_fullSetup)
        {
            _fullSetup = false;
            await CheckSettingsAsync();
            return;
        }
        var wireless = _state.Usage == SetupUsage.WirelessOnly;
        var savedIds = _state.Devices.Where(d => wireless ? _state.HasSavedDevices :
            d.Outcomes.GetValueOrDefault(SetupStep.Profile) == SetupOutcome.Verified)
            .Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var requestMirroring = start && savedIds.Count > 0;
        IEnumerable<DeviceViewModel> devices = _main.Devices;
        if (requestMirroring)
        {
            Status.Text = L("SetupScanning");
            Status.Visibility = Visibility.Visible;
            devices = await ScanDevicesAsync(wireless, _lifetime.Token);
            if (_closed) return;
        }
        var candidate = devices.FirstOrDefault(d => savedIds.Contains(d.Udid) && !d.IsDisconnected && !d.IsPairedNetwork);
        if (requestMirroring && candidate is null)
        {
            Status.Text = L(wireless ? "SetupReconnectAirPlayToStart" : "SetupReconnectUsbToStart");
            Status.Visibility = Visibility.Visible;
            return;
        }
        var previousDisposition = _state.Disposition;
        _state.Disposition = SetupDisposition.Completed;
        if (Save())
        {
            if (candidate is not null) _main.SetupSelect(candidate.Udid);
            StartRequested = requestMirroring; _allowClose = true; Close();
        }
        else _state.Disposition = previousDisposition;
    }
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        if (Application.Current is App { IsSystemSessionEnding: true })
        { _state.Disposition = SetupDisposition.InProgress; Save(); _operation?.Cancel(); return; }
        e.Cancel = true;
        if (ExitPanel.Visibility != Visibility.Visible)
        {
            _focusBeforeExit = SetupContent.IsKeyboardFocusWithin ? Keyboard.FocusedElement as UIElement : null;
            // Keep the current page measured while excluding it from keyboard
            // navigation, UI Automation and pointer input behind the prompt.
            SetupContent.IsEnabled = false;
            SetupContent.Visibility = Visibility.Hidden;
            ExitPanel.Visibility = Visibility.Visible;
        }
        // Move focus after WPF has cancelled the close and arranged the prompt.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!_closed && ExitPanel.IsVisible && !ExitPanel.IsKeyboardFocusWithin)
                ContinueSetupButton.Focus();
        });
    }
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ExitPanel.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            ResumeSetup();
            return;
        }
        base.OnPreviewKeyDown(e);
    }
    private void ContinueClick(object sender, RoutedEventArgs e) => ResumeSetup();
    private void ResumeSetup()
    {
        ExitPanel.Visibility = Visibility.Collapsed;
        SetupContent.Visibility = Visibility.Visible;
        SetupContent.IsEnabled = true;
        var previous = _focusBeforeExit;
        _focusBeforeExit = null;
        if (previous is { IsEnabled: true, IsVisible: true } && previous.Focus()) return;
        if (!Next.Focus()) SetupCloseButton.Focus();
    }
    private void ExitClick(object sender, RoutedEventArgs e)
    {
        var previous = _state.Disposition;
        _state.Disposition = SetupDisposition.InProgress;
        if (!Save()) { _state.Disposition = previous; ResumeSetup(); Status.BringIntoView(); return; }
        _operation?.Cancel();
        _allowClose = true; Close();
    }
}
