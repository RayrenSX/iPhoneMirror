using System.Windows;
using System.Windows.Input;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

internal partial class OcrWorkflowWindow
{
    private WorkflowRecorder? _recording;
    private readonly System.Diagnostics.Stopwatch _recordClock = new();
    private WorkflowStep[] _beforeRecording = [];
    private MappedTouchRoute? _liveRoute;
    private string? _recordError;
    private bool _discardRecording;
    private bool _editorPressed;
    private sealed class PendingMove
    {
        internal (double X, double Y) Point;
    }
    private PendingMove? _pendingMove;
    private Task _writing = Task.CompletedTask;
    private (double X, double Y) _lastPoint;

    private async void StartRecording(object sender, RoutedEventArgs e)
    {
        if (_cancel != null || _closed || Steps.Items.Count >= 30) return;
        if (_fixedDevice == null && _targets.Count > 1) { Report(L("FlowRecordSingle"), true); return; }
        if (_source?.HasFrameSource() != true || _width == 0) await (_refresh = RefreshAsync());
        if (_closed || _cancel != null) return;
        if (_source is not { } source || _width == 0 || !source.HasFrameSource())
        {
            Report(L("FlowNoDevice"), true);
            return;
        }
        if (source.Touch(_width, _height) is not { } route || !route.IsCurrent())
        {
            Report(L("MappingControlNotReady"), true);
            return;
        }
        if (_sessions.Recording(route.Target) || !_sessions.Acquire(source.PhysicalId))
        {
            Report(L("FlowDeviceBusy"), true);
            return;
        }
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        _beforeRecording = Entries;
        _discardRecording = false;
        _recordError = null;
        _liveRoute = route;
        _recording = new(30 - _beforeRecording.Length);
        _recordClock.Restart();
        _sessions.Listen(route.Target, MirrorInput);
        CancelPick();
        SetBusy(cts);
        Stop.Focus();
        Surface.IsHitTestVisible = false;
        Steps.IsEnabled = true;
        Steps.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(Steps, KeyboardNavigationMode.None);
        StepTools.Visibility = RangeTools.Visibility = RefreshButton.Visibility = Visibility.Collapsed;
        RecordingBadge.Visibility = Visibility.Visible;
        Hit.Width = Region.Width = 0;
        Discard.Visibility = Visibility.Visible;
        Stop.SetResourceReference(ContentProperty, "StopRecordingOnly");
        EmptySteps.Visibility = Visibility.Collapsed;
        RecordingHint.SetResourceReference(VisibilityProperty, "InterfaceDescriptionsVisibility");
        Report(LocalizationService.Format("FlowRecording", source.Name, 0));
        try
        {
            var orientation = _orientation;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!route.IsCurrent()) throw new OperationCanceledException();
                var frame = await Task.Run(source.Capture, token).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (frame is not { } picture || !route.IsCurrent() || picture.Width != _width ||
                    picture.Height != _height || picture.DeviceOrientationTurns != orientation)
                    throw new OperationCanceledException();
                WriteLiveFrame(picture);
                Surface.IsHitTestVisible = true;
                await Task.Delay(IsActive ? 66 : 200, token);
            }
        }
        catch (OperationCanceledException) { if (!token.IsCancellationRequested) _recordError = "FlowChanged"; }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("workflow", "record_preview_failed", error);
            _recordError = "FlowChanged";
        }
        finally
        {
            // Disable input before awaiting the final release. A late frame
            // or another mouse down must never start a new contact here.
            Surface.IsHitTestVisible = false;
            _recordClock.Stop();
            _sessions.Stop(route.Target);
            StopCurrent();
            if (Surface.IsMouseCaptured) Surface.ReleaseMouseCapture();
            await _writing;
            _sessions.Release(source.PhysicalId);
            var count = _recording.Count;
            _recording = null;
            _liveRoute = null;
            if (!_closed)
            {
                Steps.IsHitTestVisible = true;
                Steps.ClearValue(KeyboardNavigation.TabNavigationProperty);
                StepTools.Visibility = RangeTools.Visibility = RefreshButton.Visibility = Visibility.Visible;
                RecordingBadge.Visibility = Visibility.Collapsed;
                if (_discardRecording) SetSteps(_beforeRecording);
                if (_recordError == "FlowChanged") ClearPreview();
                EmptySteps.Visibility = Steps.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                Discard.Visibility = RecordingHint.Visibility = Visibility.Collapsed;
                Stop.SetResourceReference(ContentProperty, "FlowStop");
                SetBusy(null);
                if (_recordError != null) Report(L(_recordError), true);
                else if (_discardRecording) Report(L("RecordingDiscarded"));
                else Report(LocalizationService.Format("FlowRecorded", count));
                if (_source == source && source.HasFrameSource())
                    _ = FollowPlaybackAsync(source, settling: true);
            }
            _beforeRecording = [];
        }
    }

    private void DiscardRecording(object sender, RoutedEventArgs e)
    {
        if (_cancel?.IsCancellationRequested != false) return;
        _discardRecording = true;
        Cancel(sender, e);
    }

    private void MirrorInput(string action, double x, double y)
    {
        if (_editorPressed)
        {
            if (action is "down" or "multi") RecordSample("multi", x, y);
            return;
        }
        if (action == "reset") { _recording?.ResetContact(); return; }
        RecordSample(action, x, y);
    }

    private void RecordSample(string action, double x, double y)
    {
        if (_recording is not { } recorder || _cancel is not { IsCancellationRequested: false } cts) return;
        if (_liveRoute?.IsCurrent() != true) _recordError = "FlowChanged";
        else if (action == "multi" || action == "down" && recorder.Pressed) _recordError = "FlowRecordSingle";
        else
        {
            if (recorder.Sample(action, x, y, _recordClock.ElapsedMilliseconds))
            {
                SetSteps([.. _beforeRecording, .. recorder.Steps]);
                UpdateProfileLabel();
                StepScroll.ScrollToEnd();
                Report(LocalizationService.Format("FlowRecording", _source!.Name, recorder.Count));
                if (!recorder.Full) return;
                _recordError = "FlowRecordingFull";
            }
            else if (recorder.ErrorKey != null) _recordError = recorder.ErrorKey;
            else return;
        }
        cts.Cancel();
    }

    private void EditorInput(string action, MouseEventArgs e)
    {
        if (_liveRoute == null || _cancel == null || _cancel.IsCancellationRequested) return;
        var point = ClampToSurface(e.GetPosition(Surface));
        RecordEditorPoint(action, point.X / _width, point.Y / _height);
    }

    private void RecordEditorPoint(string action, double x, double y)
    {
        if (_liveRoute == null || _cancel == null || _cancel.IsCancellationRequested) return;
        if (action == "down" && _recording?.Pressed == true)
        {
            RecordSample("multi", x, y);
            return;
        }
        if (action != "down" && !_editorPressed) return;
        _editorPressed = action != "up";
        _lastPoint = _liveRoute.Transform(x, y);
        if (action == "move" && _pendingMove != null) _pendingMove.Point = _lastPoint;
        else
        {
            _pendingMove = action == "move" ? new PendingMove { Point = _lastPoint } : null;
            _writing = WriteContactAsync(_writing, _liveRoute, action, _lastPoint, _cancel.Token, _pendingMove);
        }
        RecordSample(action, x, y);
    }

    private void EndEditorContact()
    {
        if (!_editorPressed || _liveRoute == null) return;
        _editorPressed = false;
        _recording?.ResetContact();
        _writing = WriteContactAsync(_writing, _liveRoute, "up", _lastPoint, default);
    }

    // Preserve ordering when mouse messages arrive faster than the transport.
    // A release must still reach the captured session after Stop or focus loss.
    private async Task WriteContactAsync(Task previous, MappedTouchRoute route, string action,
        (double X, double Y) point, CancellationToken token, PendingMove? move = null)
    {
        await previous;
        if (move != null)
        {
            if (_pendingMove == move) _pendingMove = null;
            point = move.Point;
        }
        try
        {
            if (action == "up")
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await route.SendAsync(action, point.X, point.Y, timeout.Token);
            }
            else if (!token.IsCancellationRequested)
                await route.SendAsync(action, point.X, point.Y, token);
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            _recordError = "FlowChanged";
            _cancel?.Cancel();
        }
    }
}
