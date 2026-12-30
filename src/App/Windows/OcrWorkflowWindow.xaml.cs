using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using Microsoft.Win32;

namespace IPhoneMirror.App.Windows;

internal sealed record WorkflowSource(string Name, Func<VideoFrame?> Capture, Func<bool> Current,
    Func<uint, uint, MappedTouchRoute?> Touch, Func<WorkflowStep, Func<bool>, WorkflowCommand?>? Command = null,
    Func<bool>? FrameCurrent = null, string? PhysicalId = null,
    Func<uint, uint, PinchZoomRoute?>? Pinch = null)
{
    internal bool HasFrameSource() => Current() && FrameCurrent?.Invoke() != false;
}

internal sealed record WorkflowCommand(Func<bool> Current, Func<CancellationToken, Task<bool>> Send);
internal sealed record WorkflowDevice(string Id, string Name);
internal sealed record WorkflowDraft(WorkflowStep[] Steps, string Seconds, Rect Area, SavedWorkflow? Profile = null,
    string Hotkey = "", string[]? Targets = null);

internal partial class OcrWorkflowWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private sealed class Step(int number, int count, WorkflowStep value, string label)
    {
        public int Number => number;
        public WorkflowAction Action => value.Action;
        public WorkflowStep Value => new(Action, Text, value.Trace);
        public string Text { get; set; } = value.Value;
        public bool IsText => value.IsRecognition;
        public bool IsTouch => value.Touch || value.Pinch;
        public bool IsSwipe => Action == WorkflowAction.Swipe;
        public Visibility SwipeVisibility => IsSwipe ? Visibility.Visible : Visibility.Collapsed;
        public string SwipeLabel => SwipeSummary(Value);
        public string SwipeDetails => Value.Gesture() is { } g
            ? LocalizationService.Format("MappingSwipeSummary", g.X * 100, g.Y * 100, g.EndX * 100, g.EndY * 100, g.DurationMs)
            : L("FlowSwipeHint");
        public bool IsApp => value.AppCommand;
        public bool IsPaste => Action == WorkflowAction.Paste;
        public string Label => label;
        public string Help => HelpFor(Action);
        public static string HelpFor(WorkflowAction action) => action switch
        {
            WorkflowAction.TextTap => L("FlowFindAndTapHelp"),
            WorkflowAction.Text => L("FlowWaitForTextHelp"),
            WorkflowAction.Paste => L("FlowPasteHelp"),
            WorkflowAction.Swipe => L("FlowSwipeHint"),
            WorkflowAction.LongPress => L("FlowHoldHint"),
            WorkflowAction.PinchIn or WorkflowAction.PinchOut => L("FlowPinchHint"),
            WorkflowAction.Tap or WorkflowAction.DoubleTap => L("FlowCoordinateHint"),
            WorkflowAction.Wait => L("FlowWaitSecondsHint"),
            _ => HintFor(action),
        };
        public string Hint => HintFor(Action);
        private static string HintFor(WorkflowAction action) => action switch
        {
            WorkflowAction.LongPress => "50, 50, 600",
            WorkflowAction.Tap or WorkflowAction.DoubleTap => "50, 50",
            WorkflowAction.Launch or WorkflowAction.CloseApp => L("FlowBundleHint"),
            WorkflowAction.Wait => "0.5",
            WorkflowAction.PinchIn or WorkflowAction.PinchOut => "50, 50, 300",
            WorkflowAction.Key => L("FlowKeyHint"),
            WorkflowAction.Paste => L("FlowTextHint"),
            _ => L("FlowKeyword"),
        };
        public int MaxLength => IsText ? 100 : 1024;
        public TextWrapping InputWrapping => IsPaste ? TextWrapping.Wrap : TextWrapping.NoWrap;
        public double LabelWidth => value.HasValue && Action != WorkflowAction.Call ? 108 : double.PositiveInfinity;
        public Visibility InputVisibility => value.HasValue && !IsSwipe && Action != WorkflowAction.Call ? Visibility.Visible : Visibility.Collapsed;
        public bool CanMoveUp => Number > 1;
        public bool CanMoveDown => Number < count;
    }

    public static readonly DependencyProperty CanTestProperty =
        DependencyProperty.Register(nameof(CanTest), typeof(bool), typeof(OcrWorkflowWindow));
    public bool CanTest
    {
        get => (bool)GetValue(CanTestProperty);
        private set => SetValue(CanTestProperty, value);
    }

    private readonly string? _fixedDevice;
    private readonly WorkflowSessions _sessions;
    private readonly Func<WorkflowSource?> _resolve;
    private WorkflowSource? _source;
    private readonly System.Windows.Threading.DispatcherTimer _sourceWatch = new()
        { Interval = TimeSpan.FromMilliseconds(350) };
    private CancellationTokenSource? _cancel;
    private TaskCompletionSource? _confirmation;
    private Point? _anchor;
    private static readonly Rect Full = new(0, 0, 1, 1);
    private Rect _area = Full;
    private uint _width, _height;
    private int? _orientation;
    private WorkflowStep[] Entries => Steps.Items.Cast<Step>().Select(step => step.Value).ToArray();
    internal WorkflowDraft Draft => new(_discardRecording && _recording != null ? _beforeRecording : Entries,
        Seconds.Text, _area, _original, Hotkey.Text, [.. _targets]);
    private static string L(string name) => LocalizationService.Get(name);

    internal OcrWorkflowWindow(Func<WorkflowSource?> resolve, WorkflowDraft? draft = null,
        WorkflowLibrary? library = null, Func<WorkflowDevice[]>? devices = null,
        Func<string?, WorkflowSource?>? resolveDevice = null, Action<SavedWorkflow>? save = null, Action<Guid>? delete = null,
        Func<string?, CancellationToken, Task<WorkflowInstalledApp[]>>? listApps = null,
        string? fixedDevice = null, WorkflowSessions? sessions = null)
    {
        _fixedDevice = fixedDevice;
        _sessions = sessions ?? new();
        _resolve = resolve;
        _library = library;
        _devices = devices ?? (() => []);
        _resolveDevice = resolveDevice ?? (_ => resolve());
        _save = save;
        _delete = delete;
        _listApps = listApps;
        InitializeComponent();
        LibrarySearch.TextChanged += FilterLibrary;
        TargetsButton.IsEnabled = fixedDevice == null;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        if (draft != null)
        {
            Seconds.Text = draft.Seconds;
            _area = draft.Area;
            _original = draft.Profile;
            Hotkey.Text = draft.Hotkey;
            _targets.AddRange(draft.Targets ?? []);
        }
        SetPage(library != null);
        LoadLibrary();
        SetSteps(draft?.Steps ?? []);
        UpdateLibraryUi();
        DrawRange();
        Loaded += (_, e) => { if (!_inLibrary) RefreshFrame(this, e); };
        _sourceWatch.Tick += (_, _) => CheckSource();
        Closed += (_, _) => { _closed = true; _sourceWatch.Stop(); StopCurrent(); };
        LocalizationService.RefreshWhenLanguageChanges(this, () =>
        {
            UpdateLibraryUi();
            if (!_inLibrary && _cancel == null) SetSteps(Entries);
        });
    }

    private void CheckSource()
    {
        if (_running || _source == null || _source.HasFrameSource() || _width == 0 && _source.Current()) return;
        if (_recording != null) _recordError = "FlowChanged";
        StopCurrent();
        ClearPreview();
        Report(L("FlowChanged"), true);
        UpdateActions();
    }

    private void ClearPreview()
    {
        _previewGeneration++;
        _sourceWatch.Stop();
        SwipeLine.Clear();
        _source = null;
        _anchor = null;
        if (Surface.IsMouseCaptured) Surface.ReleaseMouseCapture();
        Preview.Source = null;
        _width = _height = 0;
        Surface.Width = Surface.Height = Hit.Width = 0;
        Placeholder.Visibility = Visibility.Visible;
        DeviceLabel.Text = "";
        MarkStep(null);
        _picking = null;
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void Report(string text, bool error = false)
    {
        Status.Text = text;
        Status.ToolTip = text;
        Status.SetResourceReference(ForegroundProperty, error ? "ErrorBrush" : "MutedTextBrush");
    }

    private void SetSteps(WorkflowStep[] values, int focus = -1)
    {
        AppPicker.IsOpen = false;
        _picking = null;
        Steps.ItemsSource = values.Select((step, i) => new Step(i + 1, values.Length, step, StepLabel(step))).ToArray();
        CountLabel.Text = $"{values.Length} / 30";
        AddActionButton.IsEnabled = _cancel == null && values.Length < 30;
        EmptySteps.Visibility = values.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResetStepHelp();
        if (IsLoaded) Steps.UpdateLayout();
        ClearResult();
        if (focus < 0 || values.Length == 0) return;
        var row = Steps.ItemContainerGenerator.ContainerFromIndex(Math.Min(focus, values.Length - 1)) as FrameworkElement;
        row?.BringIntoView();
        if (row is ContentPresenter swipeRow && row.DataContext is Step { IsSwipe: true } swipe)
        {
            if (System.Windows.Media.VisualTreeHelper.GetChildrenCount(swipeRow) > 0 &&
                System.Windows.Media.VisualTreeHelper.GetChild(swipeRow, 0) is FrameworkElement root)
                (root.FindName("SwipeButton") as Button)?.Focus();
            PreviewSwipe(swipe);
        }
        else if (row is ContentPresenter presenter && StepInput(presenter) is { IsVisible: true } input)
        {
            input.Focus();
            input.CaretIndex = input.Text.Length;
        }
    }

    private void ClearResult()
    {
        SwipeLine.Clear();
        Hit.Width = 0;
        MarkStep(null);
        if (_cancel == null)
        {
            ActiveWorkflow.Visibility = Visibility.Collapsed;
            UpdateActions(true);
        }
    }

    private bool ValidSeconds => int.TryParse(Seconds.Text, out var timeout) && timeout is >= 1 and <= 300;

    private void UpdateActions(bool explain = false)
    {
        var items = Entries;
        var invalid = Array.FindIndex(items, step => !step.Valid);
        var idle = _cancel == null;
        Rounds.IsEnabled = Forever.IsChecked != true;
        GapPanel.Visibility = RepeatCount == 1 ? Visibility.Collapsed : Visibility.Visible;
        RecordButton.IsEnabled = idle && items.Length < 30;
        TimeoutPanel.Visibility = items.Any(s => s.IsRecognition) || !ValidSeconds ? Visibility.Visible : Visibility.Collapsed;
        CanTest = idle && _source?.HasFrameSource() == true && _width > 0;
        ExportButton.IsEnabled = idle && items.Length != 0 && invalid < 0 && ValidSeconds;
        var hotkey = NeedsDeviceCopy ? "" : Hotkey.Text.Trim();
        var parsed = WorkflowStep.ParseKeys(hotkey, true);
        var validHotkey = hotkey.Length == 0 || parsed != null;
        var conflict = parsed != null && _saved.Any(item => item.Id != _profile &&
            item.Hotkey.Length > 0 && WorkflowStep.ParseKeys(item.Hotkey, true) == parsed);
        SaveAsButton.IsEnabled = ExportButton.IsEnabled && _save != null;
        SaveButton.IsEnabled = ExportButton.IsEnabled && validHotkey && !conflict && _save != null;
        var needsPreview = items.Any(s => s.IsRecognition || s.Touch || s.Pinch);
        Run.IsEnabled = ExportButton.IsEnabled && ValidRepeat && (_fixedDevice == null && _targets.Count > 1 ||
            (_source?.Current() == true && (!needsPreview || CanTest)));
        UpdateProfileLabel();
        if (!explain || _inLibrary) return;
        if (conflict) Report(LocalizationService.Format("FlowHotkeyUnavailable", hotkey), true);
        else if (!validHotkey && Hotkey.IsKeyboardFocusWithin) Report(L("FlowHotkeyHint"));
        else if (Hotkey.IsKeyboardFocusWithin && parsed != null) Report(L("FlowHotkeyCaptured"));
        else if (!ValidRepeat) Report(L("FlowRepeatError"), true);
        else if (items.Length == 0) Report("");
        else if (invalid >= 0)
        {
            var step = items[invalid];
            Report(StepError(step, invalid), !string.IsNullOrWhiteSpace(step.Value));
            MarkStep(invalid, scroll: false);
        }
        else if (!ValidSeconds) Report(L("FlowSecondsError"), true);
        else if (!validHotkey) Report(L("FlowHotkeyHint"), true);
        else if (!Run.IsEnabled) Report(L(_source == null ? "MappingNoDevice" : "FlowReady"));
        else Report("");
    }

    private static string StepError(WorkflowStep step, int index)
    {
        if (string.IsNullOrWhiteSpace(step.Value) && (step.IsRecognition || step.Action == WorkflowAction.Paste))
            return LocalizationService.Format(step.IsRecognition ? "FlowEmptyStep" : "FlowEmptyPaste", index + 1);
        var help = Step.HelpFor(step.Action);
        return $"{index + 1}  ·  {L(WorkflowStep.LabelKey(step.Action))}  ·  {help}";
    }

    private void ResetStepHelp()
    {
        var swipeOnly = Steps.Items.Cast<Step>().Any(step => step.IsSwipe) &&
            !Steps.Items.Cast<Step>().Any(step => step.IsText || step.IsTouch && !step.IsSwipe);
        StepHelp.SetResourceReference(TextBlock.TextProperty, swipeOnly ? "FlowSwipeHint" : "FlowStepHint");
        StepHelp.Visibility = _cancel == null && Steps.Items.Cast<Step>().Any(step => step.IsText || step.IsTouch)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StepFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { IsKeyboardFocused: true, DataContext: Step row })
        {
            StepHelp.Text = row.Help;
            StepHelp.Visibility = Visibility.Visible;
        }
        else ResetStepHelp();
    }

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && _cancel == null)
        {
            _picking = null;
            ClearResult();
        }
    }

    // Items can be regenerated during TextChanged, before the new template is attached.
    private static TextBox? StepInput(ContentPresenter row)
    {
        if (System.Windows.Media.VisualTreeHelper.GetChildrenCount(row) == 0) return null;
        var root = System.Windows.Media.VisualTreeHelper.GetChild(row, 0) as FrameworkElement;
        return root?.FindName("Phrase") as TextBox;
    }

    private TextBox? _marked;
    private void MarkStep(int? index, bool scroll = true)
    {
        _marked?.ClearValue(BorderBrushProperty);
        _marked = null;
        if (index is not int i || Steps.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter row) return;
        if (scroll) row.BringIntoView();
        if (StepInput(row) is not { IsVisible: true } input) return;
        _marked = input;
        input.SetResourceReference(BorderBrushProperty, "AccentBrush");
    }

    private void StepChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _cancel != null || sender is not TextBox { DataContext: Step row } box) return;
        if (!box.IsKeyboardFocused && row.Text == box.Text) return;
        _picking = null;
        row.Text = box.Text;
        ClearResult();
    }

    private static int Index(object sender) => ((Step)((FrameworkElement)sender).DataContext).Number - 1;

    private void StepKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ((Step)((FrameworkElement)sender).DataContext) is not { IsText: true } step) return;
        e.Handled = true;
        if (Steps.Items.Count >= 30) return;
        var list = Entries.ToList();
        int next = Index(sender) + 1;
        list.Insert(next, new(step.Action));
        SetSteps([.. list], next);
    }

    private void PasteSteps(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || !text.Contains('\n')) return;
        if (sender is not TextBox { DataContext: Step { IsText: true } step } box) return;
        e.CancelCommand();
        var replacement = box.Text[..box.SelectionStart] + text + box.Text[(box.SelectionStart + box.SelectionLength)..];
        var added = replacement.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var list = Entries.ToList();
        int i = Index(sender);
        if (added.Length == 0 || added.Any(v => v.Length > 100) || list.Count + added.Length > 31)
        { Report(L("FlowInvalid"), true); return; }
        list.RemoveAt(i);
        list.InsertRange(i, added.Select(value => new WorkflowStep(step.Action, value)));
        SetSteps([.. list], i + added.Length - 1);
    }

    private void DeleteStep(object sender, RoutedEventArgs e)
    {
        var i = Index(sender);
        SetSteps(Entries.Where((_, n) => i != n).ToArray(), i);
    }

    private void MoveUp(object sender, RoutedEventArgs e) => Move(Index(sender), -1);
    private void MoveDown(object sender, RoutedEventArgs e) => Move(Index(sender), 1);
    private void Move(int index, int delta)
    {
        var values = Entries;
        var target = index + delta;
        if (target < 0 || target >= values.Length) return;
        (values[index], values[target]) = (values[target], values[index]);
        SetSteps(values, target);
    }

    private void DrawRange()
    {
        var full = _area == Full;
        ClearButton.IsEnabled = !full && _cancel == null;
        RangeLabel.Text = full ? L("FlowFull") :
            $"{L("FlowArea")}  ·  {_area.Width:P0} × {_area.Height:P0}";
        if (full || _inLibrary) Region.Width = 0;
        else ShowRect(Region, new(_area.X * _width, _area.Y * _height, _area.Width * _width, _area.Height * _height));
    }

    private void ClearRegion(object sender, RoutedEventArgs e)
    {
        _area = Full;
        DrawRange();
        ClearResult();
    }

    private void LostRegion(object sender, MouseEventArgs e)
    {
        _anchor = null;
        if (_editorPressed) EndEditorContact();
    }

    private static void ShowRect(FrameworkElement mark, Rect rect)
    {
        Canvas.SetLeft(mark, rect.Left);
        Canvas.SetTop(mark, rect.Top);
        mark.Width = rect.Width;
        mark.Height = rect.Height;
    }

    private void BeginRegion(object sender, MouseButtonEventArgs e)
    {
        if (_recording != null)
        {
            if (_cancel?.IsCancellationRequested == false && Surface.CaptureMouse()) EditorInput("down", e);
            return;
        }
        if (_cancel != null) return;
        Hit.Width = 0;
        if (_picking == null && e.ClickCount == 2) { ClearRegion(sender, e); return; }
        ClearResult();
        _anchor = ClampToSurface(e.GetPosition(Surface));
        Surface.CaptureMouse();
    }

    private void MoveRegion(object sender, MouseEventArgs e)
    {
        if (_editorPressed) { EditorInput("move", e); return; }
        if (_anchor is not Point start) return;
        if (_picking is int index)
        {
            if (Steps.Items[index] is Step { IsSwipe: true })
                SwipeLine.Draw(start, ClampToSurface(e.GetPosition(Surface)));
            return;
        }
        var r = Rect.Intersect(new Rect(0, 0, _width, _height), new Rect(start, e.GetPosition(Surface)));
        if (r.IsEmpty || r.Width < 8 || r.Height < 8) return;
        _area = new(r.X / _width, r.Y / _height, r.Width / _width, r.Height / _height);
        DrawRange();
    }

    private void EndRegion(object sender, MouseButtonEventArgs e)
    {
        if (_editorPressed)
        {
            EditorInput("up", e);
            Surface.ReleaseMouseCapture();
            return;
        }
        if (_picking is { } index && _anchor is { } origin)
            ApplyGesturePick(index, origin, e.GetPosition(Surface));
        else
        {
            MoveRegion(sender, e);
            UpdateProfileLabel();
        }
        _anchor = null;
        Surface.ReleaseMouseCapture();
    }

    private static WorkflowStep Normalize(WorkflowStep step) =>
        step.IsRecognition ? step with { Value = step.Value.Trim() } : step;

    private WorkflowPlan Read(int? test = null)
    {
        var items = Entries;
        var invalid = test ?? Array.FindIndex(items, step => !step.Valid);
        if (invalid >= 0 && !items[invalid].Valid)
        {
            MarkStep(invalid);
            throw new InvalidDataException(StepError(items[invalid], invalid));
        }
        if (test is int i)
        {
            if (!items[i].IsRecognition) throw new InvalidDataException(L("FlowInvalid"));
            items = [items[i]];
        }
        var timeout = 1;
        if (test == null && (!int.TryParse(Seconds.Text, out timeout) || timeout is < 1 or > 300))
            throw new InvalidDataException(L("FlowSecondsError"));
        var plan = new WorkflowPlan(items.Select(Normalize).ToArray(), timeout, _area.X, _area.Y, _area.Width, _area.Height);
        return plan.Valid ? plan : throw new InvalidDataException(L("FlowInvalid"));
    }

    private void LoadJson(string json)
    {
        var flow = JsonSerializer.Deserialize<WorkflowPlan>(json);
        if (flow?.Valid != true) throw new InvalidDataException();
        if (!ReplaceDraft()) return;
        UseDraft(flow, null);
    }

    private void Import(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "JSON|*.json" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            if (new FileInfo(picker.FileName).Length > 256 * 1024) throw new InvalidDataException();
            LoadJson(File.ReadAllText(picker.FileName));
        }
        catch (Exception) { Report(L("FlowInvalid"), true); }
    }

    private void Export(object sender, RoutedEventArgs e)
    {
        try { ExportPlan(Read(), _original?.Name); }
        catch (Exception ex) { Report(ex.Message, true); }
    }

    private void ExportPlan(WorkflowPlan flow, string? name)
    {
        try
        {
            var fileName = string.Join("_", (name ?? "workflow").Split(Path.GetInvalidFileNameChars()));
            var picker = new SaveFileDialog { Filter = "JSON|*.json", FileName = fileName + ".json" };
            if (picker.ShowDialog(this) != true) return;
            File.WriteAllText(picker.FileName, JsonSerializer.Serialize(flow, WorkflowLibrary.JsonOptions));
            Report(L("FlowSaved"));
        }
        catch (Exception ex) { Report(ex.Message, true); }
    }

    private void SetBusy(CancellationTokenSource? cts)
    {
        _previewGeneration++;
        _cancel = cts;
        _picking = null;
        var idle = cts == null;
        LibraryPage.IsEnabled = Files.IsEnabled = LibraryTools.IsEnabled = Options.IsEnabled = RefreshButton.IsEnabled = Steps.IsEnabled = Surface.IsHitTestVisible = idle;
        AddActionButton.IsEnabled = idle && Steps.Items.Count < 30;
        Run.Visibility = idle && !_inLibrary ? Visibility.Visible : Visibility.Collapsed;
        Stop.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        Confirm.Visibility = Visibility.Collapsed;
        ResetStepHelp();
        UpdateActions();
        DrawRange();
    }

    private void WriteLiveFrame(VideoFrame frame)
    {
        ScreenshotService.ValidateFrame(frame);
        var bitmap = Preview.Source as WriteableBitmap;
        if (bitmap == null || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
            bitmap = new WriteableBitmap((int)frame.Width, (int)frame.Height, 96, 96, PixelFormats.Bgra32, null);
        bitmap.WritePixels(new Int32Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight), frame.Pixels, (int)frame.Stride, 0);
        if (Preview.Source != bitmap) Preview.Source = bitmap;
    }

    private void Present(VideoFrame frame, string? deviceName = null, bool live = false)
    {
        if (live) WriteLiveFrame(frame);
        else Preview.Source = ScreenshotService.CreateBitmap(frame);
        if (_inLibrary) ShowRunPreview(true);
        else if (IsLoaded && !_sourceWatch.IsEnabled) _sourceWatch.Start();
        _orientation = frame.DeviceOrientationTurns;
        Surface.Width = Preview.Width = _width = frame.Width;
        Surface.Height = Preview.Height = _height = frame.Height;
        Region.StrokeThickness = Hit.StrokeThickness = Math.Max(2, Math.Max(_width, _height) / 210d);
        SwipeLine.Width = _width;
        SwipeLine.Height = _height;
        Placeholder.Visibility = Visibility.Collapsed;
        DeviceLabel.Text = $"{deviceName ?? _source?.Name}  ·  {_width} × {_height}";
        DrawRange();
    }

    // A gesture can finish before the device has rendered its result. Sample
    // briefly after release without blocking Stop, manual refresh or a shortcut.
    private int _previewGeneration;
    private async Task FollowPlaybackAsync(WorkflowSource source, bool settling = false)
    {
        var generation = ++_previewGeneration;
        bool Active() => !_closed && generation == _previewGeneration && _cancel?.IsCancellationRequested != true &&
            _picking == null && _anchor == null;
        const int finalSamples = 3;
        for (var sample = 0; !settling || sample < finalSamples; sample++)
        {
            await Task.Delay(settling ? 120 + sample * 150 : IsActive ? 200 : 400);
            if (!Active() || !source.HasFrameSource()) return;
            // OCR owns the exact frame it highlights until the user responds.
            if (_confirmation != null || Hit.Width > 0) continue;
            try
            {
                var frame = await Task.Run(source.Capture);
                if (!Active() || !source.HasFrameSource()) return;
                if (_confirmation != null || Hit.Width > 0) continue;
                if (frame != null)
                {
                    Present(frame, source.Name, live: true);
                    continue;
                }
            }
            catch (Exception error)
            {
                if (!Active()) return;
                DiagnosticLogger.ExceptionOnce("workflow-preview", "workflow", "playback_preview_failed", error);
            }
            if (settling && sample == finalSamples - 1)
            {
                ClearPreview();
                UpdateActions();
            }
        }
    }

    private Task _refresh = Task.CompletedTask;

    private void RefreshFrame(object sender, RoutedEventArgs e)
    {
        if (_cancel == null) _refresh = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        using var cts = new CancellationTokenSource();
        SetBusy(cts);
        var refreshed = false;
        try
        {
            ClearPreview();
            var source = _fixedDevice != null || _targets.Count == 0 ? _resolve() : _resolveDevice(_targets[0]);
            if (source == null)
            {
                if (_fixedDevice != null) Report(L("FlowNoDevice"), true);
                else if (_targets.Count == 0) refreshed = true;
                else Report(LocalizationService.Format("FlowDisconnectedTarget", _targets[0]), true);
                return;
            }
            _source = source;
            DeviceLabel.Text = source.Name;
            _sourceWatch.Start();
            if (!source.HasFrameSource()) { refreshed = true; return; }
            var frame = await Task.Run(source.Capture, cts.Token).WaitAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!source.HasFrameSource()) throw new InvalidOperationException(L("FlowChanged"));
            if (frame == null) { Report(L("ScreenshotNoFrame")); return; }
            Present(frame);
            if (Steps.Items.Cast<Step>().Where(step => step.IsSwipe).ToArray() is [var onlySwipe])
                PreviewSwipe(onlySwipe);
            refreshed = true;
        }
        catch (Exception ex)
        {
            ClearPreview();
            Report(ex is OperationCanceledException ? L("FlowCancelled") : ex.Message);
        }
        finally { SetBusy(null); if (refreshed) UpdateActions(true); }
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        StopCurrent();
    }

    internal void StopCurrent()
    {
        _stopGeneration++;
        _queued.Clear();
        _cancel?.Cancel();
        EndEditorContact();
    }
    private void ConfirmClick(object sender, RoutedEventArgs e) => _confirmation?.TrySetResult();
    private async void Execute(object sender, RoutedEventArgs e) => await RunAsync(null);
    private async void TestStep(object sender, RoutedEventArgs e) => await RunAsync(Index(sender));

}
