using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

internal partial class OcrWorkflowWindow
{
    private int RepeatCount => Forever.IsChecked == true ? 0 :
        int.TryParse(Rounds.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= 9999 ? count : -1;
    private double RepeatGap => RepeatCount == 1 ? 0 :
        double.TryParse(Gap.Text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) &&
        seconds is >= 0 and <= 300 ? seconds : -1;
    private bool ValidRepeat => RepeatCount >= 0 && RepeatGap >= 0;

    private readonly SemaphoreSlim _confirmGate = new(1);
    private bool _closed;
    private bool _running;
    private readonly Queue<SavedWorkflow> _queued = new();
    private int _stopGeneration;

    internal Task RunAsync(int? test) => ExecuteWorkflowAsync(test, null);

    internal async Task RunSavedAsync(SavedWorkflow saved)
    {
        // Hotkeys may arrive while the initial preview is loading. Stop also
        // cancels these pending requests, even if a refresh swallows cancellation.
        var generation = _stopGeneration;
        await _refresh;
        if (_closed || generation != _stopGeneration || _cancel?.IsCancellationRequested == true) return;
        if (_running)
        {
            if (_queued.Count < 30 && !_queued.Any(item => item.Id == saved.Id)) _queued.Enqueue(saved);
            return;
        }
        await ExecuteWorkflowAsync(null, saved);
    }

    private async Task ExecuteWorkflowAsync(int? test, SavedWorkflow? saved)
    {
        if (_closed || _cancel != null) return;
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        _running = true;
        ClearResult();
        SetBusy(cts);
        ActiveWorkflow.Text = saved?.Name ?? "";
        ActiveWorkflow.Visibility = saved is null ? Visibility.Collapsed : Visibility.Visible;
        var editorPreview = Preview.Source;
        var editorGeometry = (_width, _height, _orientation);
        var editorDevice = DeviceLabel.Text;
        var restoreEditorPreview = false;
        try
        {
            LoadLibrary();
            if (saved != null && _library != null && !saved.SameRevision(_saved.FirstOrDefault(s => s.Id == saved.Id)))
                throw new InvalidOperationException(L("FlowLibraryChanged"));
            var plan = saved?.Plan ?? Read(test);
            var work = WorkflowLibrary.Expand(plan, test == null && saved?.ConfirmTaps == true,
                saved?.Id ?? _profile, _saved);
            // Loop preferences belong to a manual run in this window. Hotkeys,
            // OCR tests and nested calls never inherit an unattended loop.
            var repeat = test == null && saved == null ? RepeatCount : 1;
            var gap = repeat == 1 ? 0 : RepeatGap;
            if (repeat < 0 || gap < 0) throw new InvalidOperationException(L("FlowRepeatError"));
            if (repeat != 1 && work.Any(item => item.Step.EndsConnection))
                throw new InvalidOperationException(L("FlowRepeatPower"));
            var targetIds = test != null || _fixedDevice != null ? [] : saved?.Targets ?? _targets.ToArray();
            var selected = targetIds.Length != 0 ? null : saved is null ? _source : _resolve();
            var devices = _devices();
            var targets = targetIds.Length == 0
                ? [(selected?.Name ?? L("FlowCurrentDevice"), selected)]
                : targetIds.Select(id => (devices.FirstOrDefault(device => string.Equals(device.Id, id, StringComparison.OrdinalIgnoreCase))?.Name ?? id,
                    _resolveDevice(id))).ToArray();
            // A shortcut or a second device's confirmation can temporarily take
            // over the draft's preview. Never leave that device available for picking.
            restoreEditorPreview = !_inLibrary && (saved is not null || targetIds.Length > 1);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            targets = targets.Where(target => target.Item2?.PhysicalId is not { } id || seen.Add(id)).ToArray();
            if (targets.Length == 0) throw new InvalidOperationException(L("FlowNoDevice"));

            var results = new (string? Message, bool Error)[targets.Length];
            void Progress(int target, string message, bool error = false)
            {
                if (_closed) return;
                results[target] = (targets.Length == 1 ? message : $"{targets[target].Item1}  ·  {message}", error);
                Status.Inlines.Clear();
                foreach (var result in results)
                {
                    if (result.Message is null) continue;
                    if (Status.Inlines.Count > 0) Status.Inlines.Add(new LineBreak());
                    var line = new System.Windows.Documents.Run(result.Message);
                    line.SetResourceReference(ForegroundProperty, result.Error ? "ErrorBrush" : "MutedTextBrush");
                    Status.Inlines.Add(line);
                }
                Status.ToolTip = Status.Text;
            }
            using var gestures = new KeyboardMappingExecutor();
            var tasks = targets.Select((target, i) => RunDeviceAsync(target.Item2, work, test, i == 0, saved is null, gestures, repeat, gap,
                (message, error) => Progress(i, message, error), token)).ToArray();
            await Task.WhenAll(tasks);
            if (cts.IsCancellationRequested) _queued.Clear();
        }
        catch (Exception error) { if (!_closed) Report(error.Message, true); }
        finally
        {
            _running = false;
            _confirmation = null;
            if (!_closed)
            {
                SetBusy(null);
                if (restoreEditorPreview)
                {
                    Preview.Source = editorPreview;
                    (_width, _height, _orientation) = editorGeometry;
                    Surface.Width = Preview.Width = _width;
                    Surface.Height = Preview.Height = _height;
                    Placeholder.Visibility = editorPreview is null ? Visibility.Visible : Visibility.Collapsed;
                    DeviceLabel.Text = editorDevice;
                    Hit.Width = 0;
                    DrawRange();
                }
                if (_inLibrary)
                {
                    ClearPreview();
                    ShowRunPreview(false);
                    PopulateLibrary();
                }
                else if (_source is { } source)
                {
                    if (!source.HasFrameSource() && _width != 0) ClearPreview();
                    else if (test == null && _width != 0 && _queued.Count == 0)
                    {
                        Hit.Width = 0;
                        _ = FollowPlaybackAsync(source, settling: true);
                    }
                }
                UpdateActions();
            }
        }

        if (!_closed && _queued.TryDequeue(out var next)) await ExecuteWorkflowAsync(null, next);
    }

    private async Task RunDeviceAsync(WorkflowSource? source, List<WorkflowRunStep> work, int? test,
        bool showPreview, bool markEditor, KeyboardMappingExecutor gestures, int repeat, double gap,
        Action<string, bool> report, CancellationToken token)
    {
        var prefix = "";
        var acquired = false;
        try
        {
            if (source is null) throw new InvalidOperationException(L(_inLibrary ? "MappingNoDevice" : "FlowNoDevice"));
            acquired = _sessions.Acquire(source.PhysicalId);
            if (!acquired) throw new InvalidOperationException(L("FlowDeviceBusy"));
            void Verify()
            {
                token.ThrowIfCancellationRequested();
                if (!source.Current()) throw new InvalidOperationException(L("FlowChanged"));
            }
            async Task<VideoFrame> Capture()
            {
                Verify();
                if (!source.HasFrameSource()) throw new InvalidOperationException(L("ScreenshotNoFrame"));
                var frame = await Task.Run(source.Capture, token).WaitAsync(token);
                Verify();
                return frame is { } picture && source.HasFrameSource() ? picture :
                    throw new InvalidOperationException(L("ScreenshotNoFrame"));
            }

            Verify();
            // Resolve all required transports before dispatching the first action on this device.
            var commands = new WorkflowCommand?[work.Count];
            for (int i = 0; i < work.Count; i++)
            {
                var entry = work[i].Step;
                if (entry.IsRecognition || entry.Action == WorkflowAction.Wait || entry.Touch || entry.Pinch) continue;
                commands[i] = source.Command?.Invoke(entry, () => !token.IsCancellationRequested);
                if (commands[i]?.Current() != true)
                    throw new InvalidOperationException(entry.Action == WorkflowAction.Paste
                        ? LocalizationService.Format("FlowPasteUnavailable", i + 1)
                        : LocalizationService.Format("FlowUnavailableStep", i + 1, StepLabel(entry)));
            }

            var firstFrame = work.Any(entry => entry.NeedsFrame) ? await Capture() : (VideoFrame?)null;
            var needsTouch = test is null && work.Any(step => step.NeedsTouch);
            var touch = needsTouch && firstFrame is { } frame ? source.Touch(frame.Width, frame.Height) : null;
            if (needsTouch && touch is null)
                throw new InvalidOperationException(L("MappingControlNotReady"));
            var pinch = work.Any(step => step.Step.Pinch) && firstFrame is { } pinchFrame ?
                source.Pinch?.Invoke(pinchFrame.Width, pinchFrame.Height) : null;
            if (work.Any(step => step.Step.Pinch) && pinch is null)
                throw new InvalidOperationException(L("FlowPinchUnavailable"));
            if (showPreview && firstFrame is { } initial && _confirmation == null) Present(initial, source.Name);
            if (showPreview && test == null && source.HasFrameSource() &&
                (firstFrame != null || markEditor) && work.Any(entry => !entry.Step.IsRecognition))
                _ = FollowPlaybackAsync(source);

            string roundLabel = "";
            for (long round = 1; ; round++)
            {
                roundLabel = repeat == 1 ? "" : LocalizationService.Format("FlowRound", round, repeat == 0 ? "∞" : repeat.ToString()) + "  ·  ";
                for (int i = 0; i < work.Count; ++i)
                    await ExecuteStep(i);
                token.ThrowIfCancellationRequested();
                if (test != null) return;
                if (round == repeat) break;
                report(roundLabel + L("FlowGap") + $" · {gap:0.###}", false);
                await WaitFor(TimeSpan.FromSeconds(gap));
                // Yield even for a zero-gap workflow of synchronous commands.
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
            report(roundLabel + $"{work.Count}/{work.Count}  ·  " + L("FlowDone"), false);

            async Task WaitFor(TimeSpan delay)
            {
                var waiting = Stopwatch.StartNew();
                while (waiting.Elapsed < delay)
                {
                    var remaining = Math.Max(1, (delay - waiting.Elapsed).TotalMilliseconds);
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(250, remaining)), token);
                    Verify();
                    if (touch?.IsCurrent() == false || pinch?.IsCurrent() == false)
                        throw new InvalidOperationException(L("FlowChanged"));
                }
            }

            async Task ExecuteStep(int i)
            {
                Verify();
                var entry = work[i];
                var step = entry.Step;
                int row = test ?? entry.Row ?? -1;
                if (showPreview && markEditor && row >= 0) MarkStep(row);
                var label = step.IsRecognition ? step.Value : StepLabel(step);
                if (label.Length > 40) label = label[..40] + "…";
                var index = test is int single ? $"{single + 1}/{Steps.Items.Count}" : $"{i + 1}/{work.Count}";
                prefix = roundLabel + $"{index}  ·  {label}  ·  ";
                if (showPreview && _confirmation == null) Hit.Width = 0;
                if (step.IsRecognition)
                {
                    var watch = Stopwatch.StartNew();
                    var timeout = TimeSpan.FromSeconds(entry.Plan.Timeout);
                    var failure = L(test != null ? "FlowMiss" : "FlowTimeoutError");
                    while (true)
                    {
                        if (test is null && watch.Elapsed >= timeout) throw new TimeoutException(failure);
                        report(prefix + L("FlowWaiting"), false);
                        var picture = await Capture();
                        var result = await MatchAsync(picture, entry, token);
                        Verify();
                        if (showPreview && _confirmation == null)
                        {
                            Present(picture, source.Name);
                            if (result.Label is { } hit) ShowRect(Hit, hit.Bounds);
                        }
                        if (result.Label is { } match)
                        {
                            if (test != null) { report(prefix + L("FlowFound"), false); return; }
                            if (!entry.ConfirmTap) break;
                            if (!SameGeometry(picture, firstFrame!) || !touch!.IsCurrent())
                                throw new InvalidOperationException(L("FlowChanged"));
                            report(prefix + L("FlowAwaitingConfirmation"), false);
                            await ConfirmAsync(source.Name, LocalizationService.Format("FlowConfirmLabel", match.Text), picture, match.Bounds,
                                () => source.HasFrameSource() && touch.IsCurrent(), async () =>
                                {
                                    var fresh = await Capture();
                                    if (!SameGeometry(fresh, picture) || (await MatchAsync(fresh, entry, token)).Label != match ||
                                        !touch.IsCurrent() || !IsActive) throw new InvalidOperationException(L("FlowChanged"));
                                    var center = match.Bounds;
                                    await SendGestureAsync(gestures, new(Guid.NewGuid(), MappedTouchAction.Tap,
                                        (center.X + center.Width / 2) / fresh.Width, (center.Y + center.Height / 2) / fresh.Height, 0, 0, 65), touch, token);
                                }, token);
                            await Task.Delay(400, token);
                            break;
                        }
                        failure = result.Ambiguous ? L("FlowMultiple") : result.Partial is { } partial ?
                            LocalizationService.Format("FlowPartial", partial) : L(test != null ? "FlowMiss" : "FlowTimeoutError");
                        if (test != null) { report(prefix + failure, true); return; }
                        var remaining = timeout - watch.Elapsed;
                        if (remaining <= TimeSpan.Zero) throw new TimeoutException(failure);
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(850, remaining.TotalMilliseconds)), token);
                    }
                }
                else if (step.Action == WorkflowAction.Wait)
                {
                    report(prefix + L("FlowExecuting"), false);
                    await WaitFor(step.WaitDuration);
                }
                else if (step.Touch || step.Pinch)
                {
                    report(prefix + L("FlowExecuting"), false);
                    var picture = await Capture();
                    if (!SameGeometry(picture, firstFrame!)) throw new InvalidOperationException(L("FlowChanged"));
                    if (step.Pinch) await SendPinchAsync(pinch!, step, token);
                    else
                    {
                        if (!touch!.IsCurrent()) throw new InvalidOperationException(L("FlowChanged"));
                        await SendGestureAsync(gestures, step.Gesture()!, touch, token);
                    }
                }
                else
                {
                    var command = commands[i]!;
                    async Task Send()
                    {
                        Verify();
                        if (!command.Current() || !await command.Send(token))
                            throw new InvalidOperationException(L("FlowChanged"));
                        token.ThrowIfCancellationRequested();
                        if (step.Action != WorkflowAction.LockScreen && !step.EndsConnection && !command.Current())
                            throw new InvalidOperationException(L("FlowChanged"));
                    }
                    var needsConfirmation = step.EndsConnection || step.Action == WorkflowAction.LockScreen;
                    report(prefix + L(needsConfirmation ? "FlowAwaitingConfirmation" : "FlowExecuting"), false);
                    if (needsConfirmation)
                        await ConfirmAsync(source.Name, LocalizationService.Format("FlowConfirmAction", label), null, null,
                            command.Current, Send, token);
                    else await Send();
                }
            }

        }
        catch (OperationCanceledException)
        {
            report(prefix + L(token.IsCancellationRequested ? "FlowCancelled" : "FlowChanged"), !token.IsCancellationRequested);
        }
        catch (Exception error) { report(prefix + error.Message, true); }
        finally { if (acquired) _sessions.Release(source?.PhysicalId); }
    }

    private static bool SameGeometry(VideoFrame a, VideoFrame b) =>
        a.Width == b.Width && a.Height == b.Height && a.DeviceOrientationTurns == b.DeviceOrientationTurns;

    private static async Task<(OcrWorkflow.Label? Label, bool Ambiguous, string? Partial)> MatchAsync(
        VideoFrame frame, WorkflowRunStep entry, CancellationToken token)
    {
        var page = await Task.Run(() => ScreenTextRecognition.ReadPageAsync(frame, token, entry.Step.Value), token);
        var match = entry.Plan.Region.FindLabel(page, entry.Step.Value, frame.Width, frame.Height, entry.ConfirmTap,
            out var ambiguous, out var partial);
        return (match, ambiguous, partial);
    }

    private static async Task SendPinchAsync(PinchZoomRoute route, WorkflowStep step, CancellationToken token)
    {
        var gesture = step.Gesture()!;
        var wide = Math.Min(0.16, Math.Min(gesture.X, 1 - gesture.X) - 0.005);
        var narrow = Math.Min(0.035, wide / 2);
        var start = step.Action == WorkflowAction.PinchIn ? wide : narrow;
        var end = step.Action == WorkflowAction.PinchIn ? narrow : wide;
        var radius = start;
        if (!route.IsCurrent()) throw new InvalidOperationException(L("FlowChanged"));
        try
        {
            await route.SendAsync("down", gesture.X, gesture.Y, radius, token);
            var watch = Stopwatch.StartNew();
            while (radius != end)
            {
                await Task.Delay(16, token);
                if (!route.IsCurrent()) throw new InvalidOperationException(L("FlowChanged"));
                double position = Math.Min(1, watch.Elapsed.TotalMilliseconds / gesture.DurationMs);
                radius = position == 1 ? end : start + (end - start) * position;
                await route.SendAsync("move", gesture.X, gesture.Y, radius, token);
            }
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await route.SendAsync("up", gesture.X, gesture.Y, radius, release.Token);
        }
    }

    private static async Task SendGestureAsync(KeyboardMappingExecutor gestures, TouchGesture gesture,
        MappedTouchRoute route, CancellationToken token)
    {
        if (!await gestures.ExecuteGestureAsync(gesture, route, token))
            throw new InvalidOperationException(L("MappingControlNotReady"));
    }

    private async Task ConfirmAsync(string name, string message, VideoFrame? frame, Rect? highlight,
        Func<bool> current, Func<Task> action, CancellationToken token)
    {
        await _confirmGate.WaitAsync(token);
        try
        {
            if (!current()) throw new InvalidOperationException(L("FlowChanged"));
            if (frame is { } picture) Present(picture, name);
            if (highlight is { } bounds) ShowRect(Hit, bounds); else Hit.Width = 0;
            ConfirmMessage.Text = $"{name}  ·  {message}";
            ConfirmMessage.Visibility = Visibility.Visible;
            _confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Confirm.Content = L(frame is null ? "FlowConfirmProceed" : "FlowAccept");
            Confirm.Visibility = Visibility.Visible;
            while (!_confirmation.Task.IsCompleted)
            {
                await Task.WhenAny(_confirmation.Task, Task.Delay(200, token));
                token.ThrowIfCancellationRequested();
                if (!current()) throw new InvalidOperationException(L("FlowChanged"));
            }
            if (!IsActive || !current()) throw new InvalidOperationException(L("FlowChanged"));
            token.ThrowIfCancellationRequested();
            await action();
        }
        finally
        {
            ConfirmMessage.Visibility = Visibility.Collapsed;
            Confirm.Visibility = Visibility.Collapsed;
            _confirmation = null;
            _confirmGate.Release();
        }
    }
}
