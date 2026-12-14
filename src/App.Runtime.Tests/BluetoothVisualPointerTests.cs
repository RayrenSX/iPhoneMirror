using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;

internal static class BluetoothVisualPointerTests
{
    internal static async Task RunAsync()
    {
        var before = Frame(70, 70);
        var after = Frame(98, 88);
        var detector = new BluetoothPointerMotionDetector();
        var acquired = detector.Detect(before, after, null, (28, 18));
        Check(acquired is not null && Near(acquired.Value.X, 98) &&
            Near(acquired.Value.Y, 88), "motion probe locates the actual new cursor");

        var appeared = detector.Detect(Frame(-100, -100), Frame(49, 35),
            null, (64, 40));
        Check(appeared is not null && Near(appeared.Value.X, 49) &&
            Near(appeared.Value.Y, 35),
            "a hidden iOS cursor can be acquired when it first appears");

        var next = Frame(112, 88);
        var tracked = detector.Detect(after, next, (acquired!.Value.X,
            acquired.Value.Y), (14, 0));
        Check(tracked is not null && Near(tracked.Value.X, 112) &&
            Near(tracked.Value.Y, 88), "subsequent observation follows actual frame motion");

        var overlapping = detector.Detect(Frame(84, 71), Frame(99, 77),
            (84, 71), (30, 4));
        Check(overlapping is not null, "overlapping pointer shapes remain detectable");

        var nearEdge = detector.Detect(Frame(14, 40), Frame(5, 40),
            (14, 40), (-18, 0));
        Check(nearEdge is not null && Near(nearEdge.Value.X, 5),
            "pointer tracking continues when the new cursor reaches an edge");

        var edgeRecovery = detector.Detect(Frame(155, 110, radius: 5),
            Frame(155, 86, radius: 5), (155, 110), (0, -24));
        Check(edgeRecovery is not null && Near(edgeRecovery.Value.Y, 86),
            "an inward recovery move remains visible after right-edge clipping");
        var inwardProbe = BluetoothVisualPointerSynchronizer.SelectRecoveryProbe(
            160, 120, (155, 110), (0.95, 0.95));
        Check(inwardProbe == (0, -24),
            "recovery moves only the dominant axis toward the frame interior");
        Check(BluetoothVisualPointerSynchronizer.SelectRecoveryProbe(
                160, 120, (100, 60), (0.98, 0.5)) == (-32, 0),
            "a stale last-known position cannot force an outward probe at a right-edge target");
        Check(BluetoothVisualPointerSynchronizer.SelectInitialProbe(
                (0.9, 0.9)) == (-64, -40),
            "initial acquisition near the right/bottom edge probes inward");
        Check(!BluetoothVisualPointerSynchronizer.IsInsideGainLearningArea(
                150, 157, 160) &&
            BluetoothVisualPointerSynchronizer.IsInsideGainLearningArea(
                70, 90, 160),
            "edge-clipped movement cannot corrupt the learned HID gain");
        Check(!BluetoothVisualPointerSynchronizer.IsPlausibleLearnedMotion(
                (96.9, 451.8), new(49.9, 484.8, 0.5), (-48, 33),
                0.5, 0.5, 4, 4) &&
            BluetoothVisualPointerSynchronizer.IsPlausibleLearnedMotion(
                (96.9, 451.8), new(72.9, 468.3, 0.5), (-48, 33),
                0.5, 0.5, 4, 4) &&
            !BluetoothVisualPointerSynchronizer.IsPlausibleLearnedMotion(
                (96.9, 451.8), new(49.9, 484.8, 0.94), (-48, 33),
                0.5, 0.5, 4, 4),
            "glass-button jumps are rejected even when detector confidence is high");
        Check(!BluetoothVisualPointerSynchronizer.IsPlausibleLearnedMotion(
                (88.6, 65.2), new(32.5, 37.8, 0.97), (-26, -43),
                0.495, 0.502, 8, 8) &&
            BluetoothVisualPointerSynchronizer.IsPlausibleLearnedMotion(
                (88.6, 65.2), new(68.0, 37.8, 0.97), (-26, -43),
                0.495, 0.502, 8, 8) &&
            BluetoothVisualPointerSynchronizer.IsPlausibleLearnedMotion(
                (152, 80), new(144, 80, 0.9), (-96, 0),
                0.5, 0.5, 8, 8),
            "a false high-confidence jump is blocked without rejecting faster or edge-clipped motion");
        Check(!BluetoothVisualPointerSynchronizer.IsPlausibleLearnedMotion(
                (188.3, 117.3), new(64.7, 196.7, 0.98), (-76, 96),
                0.745, 0.743, 2, 2) &&
            BluetoothVisualPointerSynchronizer.IsPlausibleLearnedMotion(
                (188.3, 117.3), new(131.7, 188.6, 0.98), (-76, 96),
                0.745, 0.743, 2, 2),
            "a confident UI jump is rejected after two gain samples without delaying real motion");
        Check(!BluetoothVisualPointerSynchronizer.IsReliableGainSample(
                0.50, 0.17, 8) &&
            BluetoothVisualPointerSynchronizer.IsReliableGainSample(
                0.50, 0.48, 8) &&
            BluetoothVisualPointerSynchronizer.IsReliableGainSample(
                1.0, 0.50, 0),
            "a partial or mismatched frame cannot collapse a learned HID gain");
        Check(BluetoothVisualPointerSynchronizer.IsRepeatedTentative(
                new(100, 80, 0.5), new(105.5, 75, 0.5)) &&
            !BluetoothVisualPointerSynchronizer.IsRepeatedTentative(
                new(100, 80, 0.5), new(107, 80, 0.5)),
            "confirmed low-confidence tracking tolerates frame jitter without accepting a new location");
        Check(BluetoothVisualPointerSynchronizer.CalculateCorrection(6.4, 0.49) == 8 &&
            BluetoothVisualPointerSynchronizer.CalculateCorrection(-6.4, 0.49) == -8 &&
            BluetoothVisualPointerSynchronizer.CalculateCorrection(30, 0.5) == 60 &&
            BluetoothVisualPointerSynchronizer.CalculateCorrection(80, 0.5) == 96,
            "near-target corrections are damped while long-distance speed is unchanged");
        Check(!BluetoothVisualPointerSynchronizer.IsPlausibleObservation(
            (199.9, 57), new(144.9, 78, 0.54), (-6, 24)) &&
            BluetoothVisualPointerSynchronizer.IsPlausibleObservation(
                (199.9, 57), new(196, 72, 0.8), (-6, 24)),
            "an unrelated gray circle cannot cause a 55-pixel horizontal jump after dx=-6");
        Check(!BluetoothVisualPointerSynchronizer.IsPlausibleObservation(
                (100, 80), new(111, 80, 0.65), (5, 0)) &&
            !BluetoothVisualPointerSynchronizer.IsPlausibleObservation(
                (100, 80), new(97, 80, 0.65), (5, 0)) &&
            BluetoothVisualPointerSynchronizer.IsPlausibleObservation(
                (100, 80), new(104, 80, 0.65), (5, 0)),
            "a small correction cannot accept a distant or opposite local-color candidate");
        Check(BluetoothVisualPointerSynchronizer.IsPlausibleRecoveryObservation(
                (100, 80), new(124, 86, 0.8)) &&
            !BluetoothVisualPointerSynchronizer.IsPlausibleRecoveryObservation(
                (200, 80), new(49, 34, 0.7)),
            "recovery allows uncertain near-edge motion but rejects a remote UI circle");

        var tiny = detector.Detect(Frame(80, 60, radius: 5),
            Frame(81, 60, radius: 5), (80, 60), (4, -1));
        Check(tiny is { Confidence: < 0.7 } && Near(tiny.Value.X, 81),
            "one-pixel local-color motion remains tentative until a second frame");

        var orangeAppeared = detector.Detect(
            Frame(-100, -100, orange: true, radius: 5),
            Frame(120, 60, orange: true, radius: 5), null, (-64, 40));
        Check(orangeAppeared is not null && Near(orangeAppeared.Value.X, 120),
            "a translucent phone pointer is acquired over an orange button");
        var orangeMoved = detector.Detect(
            Frame(120, 60, orange: true, radius: 5),
            Frame(112, 60, orange: true, radius: 5), (120, 60), (-12, 0));
        Check(orangeMoved is not null && Near(orangeMoved.Value.X, 112),
            "the pointer remains trackable while moving across orange");
        var orangeTiny = detector.Detect(
            Frame(120, 60, orange: true, radius: 5),
            Frame(119, 60, orange: true, radius: 5), (120, 60), (-4, 0));
        Check(orangeTiny is not null && Near(orangeTiny.Value.X, 119),
            "a one-pixel phone-pointer move on orange is observed: " +
            orangeTiny?.ToString());

        var grayIconMove = detector.Detect(GrayIconFrame(80, 60),
            GrayIconFrame(85, 60), (80, 60), (10, 0));
        Check(grayIconMove is not null && Near(grayIconMove.Value.X, 85) &&
            Near(grayIconMove.Value.Y, 60),
            "a translucent cursor remains located when it crosses a white icon on gray: " +
            grayIconMove?.ToString());
        var grayIconTiny = detector.Detect(GrayIconFrame(85, 60),
            GrayIconFrame(86, 60), (85, 60), (3, 0));
        Check(grayIconTiny is not null && Near(grayIconTiny.Value.X, 86) &&
            Near(grayIconTiny.Value.Y, 60),
            "a small correction remains visible on a white glyph: " +
            grayIconTiny?.ToString());
        var grayIconReverse = detector.Detect(GrayIconFrame(86, 60),
            GrayIconFrame(81, 60), (86, 60), (-10, 0));
        Check(grayIconReverse is not null && Near(grayIconReverse.Value.X, 81) &&
            Near(grayIconReverse.Value.Y, 60),
            "the cursor can leave a white glyph without jumping to the icon: " +
            grayIconReverse?.ToString());

        var textured = detector.Detect(Frame(70, 70, texture: true),
            Frame(92, 78, texture: true), (70, 70), (22, 8));
        Check(textured is not null && Near(textured.Value.X, 92) &&
            Near(textured.Value.Y, 78),
            "pointer tracking distinguishes the cursor over a detailed phone screen");

        var busyAnimated = detector.Detect(
            BusyAnimatedFrame(34, 39, animationPhase: 0),
            BusyAnimatedFrame(103, 78, animationPhase: 1),
            (34, 39), (96, 54));
        Check(busyAnimated is { Confidence: < 0.7 } &&
            Near(busyAnimated.Value.X, 103) &&
            Near(busyAnimated.Value.Y, 78),
            "guided change tracking keeps the pointer on a complex animated page: " +
            busyAnimated?.ToString());

        var unrelated = Frame(98, 88);
        Check(detector.Detect(after, unrelated, (98, 88), (14, 0)) is null,
            "no changed pixels cannot manufacture a position update");

        var staticCircleBefore = Frame(80, 60, radius: 5);
        var staticCircleAfter = Frame(80, 60, radius: 5);
        staticCircleAfter.Pixels[(30 * 160 + 30) * 4] = 255;
        Check(detector.Detect(staticCircleBefore, staticCircleAfter,
            (80, 60), (4, 0)) is null,
            "an unchanged gray UI circle is not a moving phone pointer");

        var ambiguousAfter = Frame(80, 60, radius: 5);
        for (var y = 54; y <= 66; ++y)
        for (var x = 114; x <= 126; ++x)
        {
            if ((x - 120) * (x - 120) + (y - 60) * (y - 60) > 25)
                continue;
            var offset = (y * 160 + x) * 4;
            ambiguousAfter.Pixels[offset] = 60;
            ambiguousAfter.Pixels[offset + 1] = 60;
            ambiguousAfter.Pixels[offset + 2] = 60;
            ambiguousAfter.Pixels[offset + 3] = 255;
        }
        var ambiguous = detector.Detect(Frame(80, 60, radius: 5),
            ambiguousAfter, (80, 60), (80, 0));
        Check(ambiguous is { Confidence: < 0.7 },
            "a newly appearing unrelated circle is not a confirmed pointer move");

        var reports = BluetoothVisualPointerSynchronizer.EncodeMove(63, -41, true);
        Check(reports.Sum(r => r.Dx) == 63 && reports.Sum(r => r.Dy) == -41 &&
            reports.All(r => Math.Abs(r.Dx) <= 16 && Math.Abs(r.Dy) <= 16 &&
                r.Buttons == 1),
            "small diagonal HID reports conserve the commanded move and held button");
        var regularSwipeEnd = BluetoothVisualPointerSynchronizer.SelectSwipeEnd(
            (0.25, 0.50), (0.65, 0.20));
        var systemSwipeEnd = BluetoothVisualPointerSynchronizer.SelectSwipeEnd(
            (0.50, 0.98), (0.54, 0.72));
        var bottomHorizontalEnd = BluetoothVisualPointerSynchronizer.SelectSwipeEnd(
            (0.20, 0.98), (0.70, 0.92));
        Check(Math.Abs(regularSwipeEnd.X - 0.55) < 0.0001 &&
            Math.Abs(regularSwipeEnd.Y - 0.275) < 0.0001 &&
            Math.Abs(systemSwipeEnd.X - 0.50) < 0.0001 &&
            Math.Abs(systemSwipeEnd.Y - 0.72) < 0.0001 &&
            Math.Abs(bottomHorizontalEnd.X - 0.575) < 0.0001 &&
            Math.Abs(bottomHorizontalEnd.Y - 0.935) < 0.0001,
            "bottom-up system gestures keep full vertical travel while ordinary swipes stay shortened");
        await CheckVisualCorrectionAsync();
        await CheckAcceleratedPointerAsync();
        await CheckOrangeButtonClickAsync();
        await CheckGrayIconClickAsync();
        await CheckSimpleSwipeAsync();
        await CheckSwipeReleasesOnTrackingLossAsync();
        await CheckConsecutiveClicksAsync();
        await CheckQueuedClicksAsync();
        await CheckClickDoesNotProbeAfterTrackingLossAsync();
        await CheckClickAfterPauseAsync(20, 60);
        await CheckClickAfterPauseAsync(65, 105);
        await CheckStationaryRecoveryAsync();
        await CheckDelayedFrameAfterFastMoveAsync();
        await CheckInlineRecoveryKeepsTrackingAsync();
        await CheckAutomaticRecoveryAtStationaryTargetAsync();
        await CheckInitialAcquisitionRetryAsync();
        await CheckTransportRestartAsync();
        Console.WriteLine("Visual pointer regressions passed.");
    }

    private static async Task CheckAcceleratedPointerAsync()
    {
        const int width = 497, height = 1080;
        long time = 0;
        VideoFrame Disc(int cx, int cy)
        {
            var pixels = new byte[width * height * 4];
            for (int y = Math.Max(0, cy - 11); y <= Math.Min(height - 1, cy + 11); ++y)
            for (int x = Math.Max(0, cx - 11); x <= Math.Min(width - 1, cx + 11); ++x)
                if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= 132)
                    pixels[(y * width + x) * 4 + 1] = 135;
            return new(width, height, width * 4, Interlocked.Increment(ref time), pixels);
        }

        var a = Disc(100, 180);
        var b = Disc(163, 225);
        Check(BluetoothPointerMotionDetector.MeasureFastMove(a, b, 7, 5) is { Gain: 9 } &&
            BluetoothPointerMotionDetector.MeasureFastMove(a, b, -7, 5) is null &&
            BluetoothPointerMotionDetector.MeasureFastMove(b, a, -7, -5) is null &&
            BluetoothPointerMotionDetector.MeasureFastMove(a, Disc(100, 180), 7, 5) is null,
            "accelerated pointer acquisition rejects unrelated motion, stale and unchanged frames");
        Check(BluetoothPointerMotionDetector.TrackFastMove(b, Disc(170, 225),
            (163, 225), (1, 0), 11.5, 9) is { X: 170, Y: 225 },
            "one-unit movement resolves the two overlapping discs");

        var drifted = BluetoothPointerMotionDetector.TrackFastMove(Disc(175, 940),
            Disc(332, 584), (175, 940), (11, -26), 12, 9);
        Check(drifted is { } located && Math.Abs(located.X - 332) < 1 &&
            Math.Abs(located.Y - 584) < 1, "a long accelerated diagonal tolerates modest lateral drift");
        Check(BluetoothPointerMotionDetector.TrackFastMove(Disc(175, 940),
            Disc(332, 584), (175, 940), (-11, -26), 12, 9) is null,
            "a distant disc outside the commanded path cannot confirm a move");

        // A portrait USB buffer can contain a landscape app. Exercise both
        // physical rotations with the ordinary, unmodified mouse mapping.
        foreach (int turn in new[] { 1, -1 })
        {
            int px = 240, py = 540, presses = 0;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var rotated = new BluetoothVisualPointerSynchronizer(
                () => Disc(px, py), (reports, ct) =>
                {
                    foreach (var report in reports)
                    {
                        if (report.Buttons != 0) ++presses;
                        px = Math.Clamp(px + turn * report.Dy * 9, 0, width - 1);
                        py = Math.Clamp(py - turn * report.Dx * 9, 0, height - 1);
                    }
                    return Task.FromResult(true);
                }, (dx, dy) => (dx, dy), message =>
                {
                    if (message == "follow_visual_settled") done.TrySetResult();
                });
            rotated.UpdateTarget(312d / (width - 1), 396d / (height - 1), null);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Check(presses == 0 && px == 312 && py == 396, "calibration corrects rotated mouse axes");
        }

        int phoneX = 0, phoneY = height - 1, clicks = 0, moves = 0;
        int minimumStep = 7;
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports, CancellationToken cancellation)
        {
            foreach (var report in reports)
            {
                cancellation.ThrowIfCancellationRequested();
                if (report.Buttons != 0) ++clicks;
                int step = Math.Max(Math.Abs(report.Dx), Math.Abs(report.Dy)) >= 5 ? 9 : minimumStep;
                phoneX = Math.Clamp(phoneX + report.Dx * step, 0, width - 1);
                phoneY = Math.Clamp(phoneY + report.Dy * step, 0, height - 1);
                ++moves;
            }
            return Task.FromResult(true);
        }
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var follow = new BluetoothVisualPointerSynchronizer(
            () => Disc(phoneX, phoneY), Send, (dx, dy) => (dx, dy), message =>
            {
                if (message == "follow_visual_settled") settled.TrySetResult();
                if (message.StartsWith("follow_visual_stalled")) stopped.TrySetResult();
            });
        follow.UpdateTarget(.52, .42, null);
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Check(Math.Abs(phoneX - .52 * (width - 1)) <= 3.5 &&
            Math.Abs(phoneY - .42 * (height - 1)) <= 3.5 && clicks == 0,
            "accelerated pointer leaves a clipped corner and reaches the actual requested point");
        minimumStep = 10;
        var start = moves;
        double x = (phoneX + 5d) / (width - 1), y = (double)phoneY / (height - 1);
        follow.UpdateTarget(x, y, true);
        follow.UpdateTarget(x, y, false);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await Task.Delay(150);
        Check(moves - start <= 4 && clicks == 0,
            "an unreachable target stops oscillating and does not click");
    }

    private static async Task CheckTransportRestartAsync()
    {
        var phoneX = 45;
        var phoneY = 50;
        var firstSend = true;
        long timestamp = 0;
        VideoFrame Capture() => Frame(phoneX, phoneY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (firstSend) { firstSend = false; return Task.FromResult(false); }
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(85.0 / 159, 70.0 / 119, null);
        for (var i = 0; i < 30 && firstSend; ++i) await Task.Delay(10);
        await Task.Delay(50);
        follow.UpdateTarget(85.0 / 159, 70.0 / 119, null);
        for (var i = 0; i < 180 &&
             (Math.Abs(phoneX - 85) > 4 || Math.Abs(phoneY - 70) > 4); ++i)
            await Task.Delay(20);
        Check(Math.Abs(phoneX - 85) <= 4 && Math.Abs(phoneY - 70) <= 4,
            "a new mouse event resumes a completed loop after a transient send failure: " +
            string.Join(" | ", logs.TakeLast(5)));
    }

    private static async Task CheckClickDoesNotProbeAfterTrackingLossAsync()
    {
        var phoneX = 30;
        var phoneY = 30;
        var ignoreFirstProbe = true;
        var clicks = 0;
        var sends = 0;
        long timestamp = 0;
        VideoFrame Capture() => Frame(phoneX, phoneY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            ++sends;
            if (ignoreFirstProbe)
            {
                ignoreFirstProbe = false;
                return Task.FromResult(true);
            }
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
                if (report.Buttons == 1 && report.Dx == 0 && report.Dy == 0)
                    ++clicks;
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(80.0 / 159, 60.0 / 119, null, (100, 100));
        for (var i = 0; i < 100 &&
             !logs.Contains("follow_visual_acquire_failed"); ++i)
            await Task.Delay(20);
        Check(logs.Contains("follow_visual_acquire_failed"),
            "the first unobserved probe leaves the pointer unacquired");
        var sendsAtLoss = sends;
        follow.UpdateTarget(80.0 / 159, 60.0 / 119, true, (100, 100));
        follow.UpdateTarget(80.0 / 159, 60.0 / 119, false, (100, 100));
        await Task.Delay(250);
        Check(sends == sendsAtLoss && clicks == 0,
            "a stationary click cannot send a pointer-moving recovery probe");
        follow.UpdateTarget(81.0 / 159, 60.0 / 119, null, (101, 100));
        for (var i = 0; i < 180 && !logs.Contains("follow_visual_settled"); ++i)
            await Task.Delay(20);
        Check(logs.Contains("follow_visual_settled") && clicks == 0,
            "moving after an unlocated click must reacquire without replaying the click");
        follow.UpdateTarget(81.0 / 159, 60.0 / 119, true, (101, 100));
        follow.UpdateTarget(81.0 / 159, 60.0 / 119, false, (101, 100));
        for (var i = 0; i < 180 && clicks == 0; ++i)
            await Task.Delay(20);
        Check(clicks == 1 && Math.Abs(phoneX - 81) <= 4 &&
            Math.Abs(phoneY - 60) <= 4,
            "a fresh click works once pointer tracking resumes: " +
            string.Join(" | ", logs.TakeLast(5)));
    }

    private static async Task CheckQueuedClicksAsync()
    {
        var phoneX = 30;
        var phoneY = 30;
        var clicks = 0;
        long timestamp = 0;
        VideoFrame Capture() => Frame(phoneX, phoneY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
                if (report.Buttons == 1 && report.Dx == 0 && report.Dy == 0)
                    ++clicks;
            }
            return Task.FromResult(true);
        }
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), _ => { });
        for (var i = 0; i < 3; ++i)
        {
            follow.UpdateTarget(80.0 / 159, 60.0 / 119, true);
            follow.UpdateTarget(80.0 / 159, 60.0 / 119, false);
        }
        for (var i = 0; i < 180 && clicks < 3; ++i)
            await Task.Delay(20);
        Check(clicks == 3 && Math.Abs(phoneX - 80) <= 4 &&
            Math.Abs(phoneY - 60) <= 4,
            "rapid clicks wait for alignment and are each delivered once");
    }

    private static async Task CheckOrangeButtonClickAsync()
    {
        var phoneX = 150;
        var phoneY = 70;
        var clicks = 0;
        var clickedAt = (X: -1, Y: -1);
        long timestamp = 0;
        VideoFrame Capture() => Frame(phoneX, phoneY,
            Interlocked.Increment(ref timestamp), radius: 5, orange: true);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
                if (report.Buttons == 1)
                {
                    ++clicks;
                    clickedAt = (phoneX, phoneY);
                }
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(140.0 / 159, 60.0 / 119, true, (150, 70));
        follow.UpdateTarget(140.0 / 159, 60.0 / 119, false, (150, 70));
        for (var i = 0; i < 180 && clicks == 0; ++i)
            await Task.Delay(20);
        Check(clicks == 1 && Math.Abs(clickedAt.X - 140) <= 4 &&
            Math.Abs(clickedAt.Y - 60) <= 4,
            "right-side orange pointer follows inward acquisition and clicks: " +
            $"phone={phoneX},{phoneY}; " + string.Join(" | ", logs.TakeLast(5)));
    }

    private static async Task CheckStationaryRecoveryAsync()
    {
        var phoneX = 30;
        var phoneY = 30;
        var visibleX = phoneX;
        var visibleY = phoneY;
        var freezeVideo = false;
        var movedReports = 0;
        var lastBatch = (Dx: 0, Dy: 0);
        long timestamp = 0;
        VideoFrame Capture() => Frame(visibleX, visibleY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            lastBatch = (reports.Sum(report => report.Dx),
                reports.Sum(report => report.Dy));
            foreach (var report in reports)
            {
                if (report.Dx != 0 || report.Dy != 0) ++movedReports;
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
            }
            if (!freezeVideo) { visibleX = phoneX; visibleY = phoneY; }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), message =>
            {
                logs.Add(message);
                if (message.StartsWith("follow_visual_acquired", StringComparison.Ordinal))
                    freezeVideo = true;
            });
        follow.UpdateTarget(100.0 / 159, 80.0 / 119, null, (100, 100));
        for (var i = 0; i < 100 && !logs.Contains("follow_visual_lost"); ++i)
            await Task.Delay(20);
        Check(logs.Contains("follow_visual_lost"),
            "a missing video observation is reported as lost");
        var reportsAtLoss = movedReports;
        await Task.Delay(450);
        Check(movedReports == reportsAtLoss,
            "a stationary mouse cannot trigger repeated right/down recovery probes");
        follow.UpdateTarget(126.0 / 159, 95.0 / 119, null, (100, 100));
        await Task.Delay(150);
        Check(movedReports == reportsAtLoss,
            "preview geometry changes cannot impersonate a real mouse move");
        follow.UpdateTarget(126.0 / 159, 95.0 / 119, null, (101, 100));
        for (var i = 0; i < 70 && movedReports == reportsAtLoss; ++i)
            await Task.Delay(20);
        Check(movedReports > reportsAtLoss,
            "a new mouse position permits another acquisition attempt");
        Check(lastBatch is (-32, 0) or (0, -24),
            "recovery after a real mouse move probes only one direction");
    }

    private static async Task CheckDelayedFrameAfterFastMoveAsync()
    {
        var phoneX = 30;
        var phoneY = 30;
        var visibleX = phoneX;
        var visibleY = phoneY;
        var sends = 0;
        long timestamp = 0;
        BluetoothVisualPointerSynchronizer? follow = null;
        VideoFrame Capture() => Frame(visibleX, visibleY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
            }
            if (++sends == 2)
            {
                follow!.UpdateTarget(25.0 / 159, 35.0 / 119, null,
                    (300, 200));
                _ = Task.Run(async () =>
                {
                    await Task.Delay(850);
                    visibleX = phoneX;
                    visibleY = phoneY;
                });
            }
            else
            {
                visibleX = phoneX;
                visibleY = phoneY;
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using (follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add))
        {
            follow.UpdateTarget(110.0 / 159, 85.0 / 119, null,
                (100, 100));
            for (var i = 0; i < 200 &&
                 (Math.Abs(phoneX - 25) > 4 || Math.Abs(phoneY - 35) > 4); ++i)
                await Task.Delay(20);
            Check(sends > 2 && Math.Abs(phoneX - 25) <= 4 &&
                Math.Abs(phoneY - 35) <= 4 &&
                !logs.Contains("follow_visual_lost"),
                "a delayed AirPlay frame is observed before losing a fast-moving target: " +
                string.Join(" | ", logs.TakeLast(5)));
        }
    }

    private static async Task CheckAutomaticRecoveryAtStationaryTargetAsync()
    {
        var phoneX = 30;
        var phoneY = 30;
        var visibleX = phoneX;
        var visibleY = phoneY;
        var freezeVideo = false;
        var sends = 0;
        long timestamp = 0;
        VideoFrame Capture() => Frame(visibleX, visibleY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
            }
            if (++sends == 2) freezeVideo = true;
            if (!freezeVideo) { visibleX = phoneX; visibleY = phoneY; }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), message =>
            {
                logs.Add(message);
                if (message == "follow_visual_lost") freezeVideo = false;
            });
        follow.UpdateTarget(118.0 / 159, 88.0 / 119, null, (100, 100));
        for (var i = 0; i < 200 &&
             (Math.Abs(phoneX - 118) > 4 || Math.Abs(phoneY - 88) > 4 ||
              !logs.Contains("follow_visual_lost")); ++i)
            await Task.Delay(20);
        Check(logs.Contains("follow_visual_lost") && sends > 2 &&
            Math.Abs(phoneX - 118) <= 4 && Math.Abs(phoneY - 88) <= 4,
            "one bounded probe resumes tracking while the mouse stays still: " +
            string.Join(" | ", logs.TakeLast(6)));
        var sendsAtTarget = sends;
        await Task.Delay(250);
        Check(sends == sendsAtTarget,
            "automatic recovery does not repeat once the stationary target is reached");
    }

    private static async Task CheckInlineRecoveryKeepsTrackingAsync()
    {
        var phoneX = 30;
        var phoneY = 30;
        var visibleX = phoneX;
        var visibleY = phoneY;
        var sends = 0;
        long timestamp = 0;
        VideoFrame Capture() => Frame(visibleX, visibleY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            ++sends;
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
            }
            // Hide exactly one correction from AirPlay. The next bounded
            // recovery move becomes visible from a fresh baseline.
            if (sends != 2) { visibleX = phoneX; visibleY = phoneY; }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(100.0 / 159, 80.0 / 119, null, (100, 100));
        for (var i = 0; i < 180 &&
             (!logs.Any(log => log.StartsWith("follow_visual_recovered",
                  StringComparison.Ordinal)) || Math.Abs(phoneX - 100) > 4 ||
              Math.Abs(phoneY - 80) > 4); ++i)
            await Task.Delay(20);
        Check(logs.Any(log => log.StartsWith("follow_visual_recovered",
                StringComparison.Ordinal)) &&
            !logs.Contains("follow_visual_lost") &&
            Math.Abs(phoneX - 100) <= 4 && Math.Abs(phoneY - 80) <= 4,
            "a fresh-frame visual recovery bridges one missed observation without dropping tracking: " +
            string.Join(" | ", logs.TakeLast(6)));
    }

    private static async Task CheckInitialAcquisitionRetryAsync()
    {
        var phoneX = 80;
        var phoneY = 60;
        var ignoreFirstProbe = true;
        var sends = 0;
        long timestamp = 0;
        VideoFrame Capture() => Frame(phoneX, phoneY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            ++sends;
            if (ignoreFirstProbe)
            {
                ignoreFirstProbe = false;
                return Task.FromResult(true);
            }
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(80.0 / 159, 60.0 / 119, null, (100, 100));
        for (var i = 0; i < 210 &&
             (!logs.Contains("follow_visual_acquire_failed") ||
              !logs.Any(log => log.StartsWith("follow_visual_acquired",
                  StringComparison.Ordinal)) ||
              Math.Abs(phoneX - 80) > 4 || Math.Abs(phoneY - 60) > 4); ++i)
            await Task.Delay(20);
        Check(logs.Contains("follow_visual_acquire_failed") &&
            logs.Any(log => log.StartsWith("follow_visual_acquired",
                StringComparison.Ordinal)) && sends > 2 &&
            Math.Abs(phoneX - 80) <= 4 && Math.Abs(phoneY - 60) <= 4,
            "one opposite probe can recover initial tracking without a second mouse move: " +
            string.Join(" | ", logs.TakeLast(5)));
    }

    private static async Task CheckClickAfterPauseAsync(int startY, int targetY)
    {
        var phoneX = 16;
        var phoneY = startY;
        var moves = 0;
        var clicks = 0;
        long timestamp = 0;
        VideoFrame Capture() => Frame(phoneX, phoneY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                if (report.Dx != 0 || report.Dy != 0) ++moves;
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
                if (report.Buttons == 1) ++clicks;
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(80.0 / 159, (double)targetY / 119, null,
            (100, 100));
        for (var i = 0; i < 100 &&
             (Math.Abs(phoneX - 80) > 3 || Math.Abs(phoneY - targetY) > 3 ||
              !logs.Any(log => log.StartsWith("follow_visual_acquired",
                  StringComparison.Ordinal))); ++i)
            await Task.Delay(20);
        Check(Math.Abs(phoneX - 80) <= 3 && Math.Abs(phoneY - targetY) <= 3 &&
            logs.Any(log => log.StartsWith("follow_visual_acquired",
                StringComparison.Ordinal)),
            "feedback reaches the target before the pause: " +
            $"startY={startY} targetY={targetY} phone={phoneX},{phoneY} " +
            string.Join(" | ", logs.TakeLast(5)));
        var movesBeforeClick = moves;
        await Task.Delay(700);
        follow.UpdateTarget(80.0 / 159, (double)targetY / 119, true,
            (100, 100));
        follow.UpdateTarget(80.0 / 159, (double)targetY / 119, false,
            (100, 100));
        for (var i = 0; i < 100 &&
             !logs.Any(log => log.StartsWith("follow_visual_click",
                 StringComparison.Ordinal)); ++i)
            await Task.Delay(20);
        Check(clicks == 1 && moves == movesBeforeClick &&
            logs.Any(log => log.StartsWith("follow_visual_click",
                StringComparison.Ordinal)),
            "a stationary click after a pause does not move the phone pointer: " +
            $"clicks={clicks} moves={moves}/{movesBeforeClick} logs={string.Join(" | ", logs.TakeLast(5))}");
    }

    private static async Task CheckConsecutiveClicksAsync()
    {
        var phoneX = 80;
        var phoneY = 60;
        var clicks = 0;
        long timestamp = 0;
        BluetoothVisualPointerSynchronizer? follow = null;
        VideoFrame Capture() => Frame(phoneX, phoneY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
                if (report.Buttons != 1 || report.Dx != 0 || report.Dy != 0)
                    continue;
                if (++clicks == 1)
                {
                    follow!.UpdateTarget(80.0 / 159, 60.0 / 119, true);
                    follow.UpdateTarget(80.0 / 159, 60.0 / 119, false);
                }
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using (follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add))
        {
            follow.UpdateTarget(80.0 / 159, 60.0 / 119, true);
            follow.UpdateTarget(80.0 / 159, 60.0 / 119, false);
            for (var i = 0; i < 180 && logs.Count(log =>
                    log.StartsWith("follow_visual_click", StringComparison.Ordinal)) < 2; ++i)
                await Task.Delay(20);
            Check(clicks == 2 && logs.Count(log =>
                    log.StartsWith("follow_visual_click", StringComparison.Ordinal)) >= 2,
                "a second click queued during the first click is not discarded: " +
                string.Join(" | ", logs.TakeLast(5)));
        }
    }

    private static async Task CheckVisualCorrectionAsync()
    {
        double phoneX = 22;
        double phoneY = 27;
        var sentClick = false;
        var movedWhilePressed = false;
        var ignoreFirstMoveBatch = true;
        var clickedAt = (X: 0.0, Y: 0.0);
        long frameNumber = 0;
        VideoFrame Capture() => Frame((int)Math.Round(phoneX),
            (int)Math.Round(phoneY), Interlocked.Increment(ref frameNumber));
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (ignoreFirstMoveBatch && reports.Any(report =>
                    report.Dx != 0 || report.Dy != 0))
            {
                ignoreFirstMoveBatch = false;
                return Task.FromResult(true);
            }
            foreach (var report in reports)
            {
                if (report.Buttons != 0 && (report.Dx != 0 || report.Dy != 0))
                    movedWhilePressed = true;
                // A nonlinear phone response deliberately differs from any
                // fixed HID-to-pixel ratio.
                phoneX = Math.Clamp(phoneX + Math.Sign(report.Dx) *
                    Math.Sqrt(Math.Abs(report.Dx)) * 2, 0, 159);
                phoneY = Math.Clamp(phoneY + Math.Sign(report.Dy) *
                    Math.Sqrt(Math.Abs(report.Dy)) * 2, 0, 119);
                if (report.Buttons == 1 && report.Dx == 0 && report.Dy == 0)
                {
                    sentClick = true;
                    clickedAt = (phoneX, phoneY);
                }
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(110.0 / 159, 75.0 / 119, true);
        follow.UpdateTarget(110.0 / 159, 75.0 / 119, false);
        for (var i = 0; i < 100 &&
             !logs.Contains("follow_visual_acquire_failed"); ++i)
            await Task.Delay(20);
        follow.UpdateTarget(109.0 / 159, 75.0 / 119, null);
        follow.UpdateTarget(110.0 / 159, 75.0 / 119, null);
        for (var i = 0; i < 180 && !logs.Contains("follow_visual_settled"); ++i)
            await Task.Delay(20);
        Check(logs.Contains("follow_visual_settled") && !sentClick,
            "a click made before tracking failed must not replay on a subsequent movement");
        follow.UpdateTarget(110.0 / 159, 75.0 / 119, true);
        follow.UpdateTarget(110.0 / 159, 75.0 / 119, false);
        for (var i = 0; i < 180 && !sentClick; ++i)
            await Task.Delay(20);
        Check(sentClick && Math.Abs(clickedAt.X - 110) <= 4 &&
            Math.Abs(clickedAt.Y - 75) <= 4,
            "feedback converges before a click despite nonlinear phone motion: " +
            $"phone={phoneX:F1},{phoneY:F1}; " + string.Join(" | ", logs.TakeLast(5)));
        Check(!movedWhilePressed && logs.Any(log =>
            log == "follow_visual_acquire_failed"),
            "a missed observation retries without requiring a BLE restart or held-button movement");

        follow.UpdateTarget(45.0 / 159, 45.0 / 119, null);
        for (var i = 0; i < 180 &&
             (Math.Abs(phoneX - 45) > 4 || Math.Abs(phoneY - 45) > 4); ++i)
            await Task.Delay(20);
        Check(Math.Abs(phoneX - 45) <= 4 && Math.Abs(phoneY - 45) <= 4,
            "a later target corrects from the measured position without accumulated drift: " +
            $"phone={phoneX:F1},{phoneY:F1}; " + string.Join(" | ", logs.TakeLast(5)));
    }

    private static async Task CheckGrayIconClickAsync()
    {
        double phoneX = 67;
        double phoneY = 60;
        var clickedAt = (X: -1.0, Y: -1.0);
        long frameNumber = 0;
        VideoFrame Capture() => GrayIconFrame((int)Math.Round(phoneX),
            (int)Math.Round(phoneY), Interlocked.Increment(ref frameNumber));
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx * 0.5, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy * 0.5, 0, 119);
                if (report.Buttons == 1 && report.Dx == 0 && report.Dy == 0)
                    clickedAt = (phoneX, phoneY);
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(86.0 / 159, 60.0 / 119, true, (100, 100));
        follow.UpdateTarget(87.0 / 159, 60.0 / 119, null, (102, 101));
        follow.UpdateTarget(87.0 / 159, 60.0 / 119, false, (102, 101));
        for (var i = 0; i < 180 && clickedAt.X < 0; ++i)
            await Task.Delay(20);
        Check(Math.Abs(clickedAt.X - 86) <= 4 &&
            Math.Abs(clickedAt.Y - 60) <= 4,
            "the phone pointer reaches a white glyph on gray before clicking: " +
            $"clicked={clickedAt}; " + string.Join(" | ", logs.TakeLast(6)));
    }

    private static async Task CheckSimpleSwipeAsync()
    {
        var phoneX = 20;
        var phoneY = 20;
        var pressedMoves = 0;
        var presses = 0;
        var releases = 0;
        var pressedAt = (X: -1, Y: -1);
        var releasedAt = (X: -1, Y: -1);
        long timestamp = 0;
        VideoFrame Capture() => Frame(phoneX, phoneY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
                if (report.Buttons == 1 && report.Dx == 0 &&
                    report.Dy == 0)
                {
                    ++presses;
                    pressedAt = (phoneX, phoneY);
                }
                if (report.Buttons == 1 &&
                    (report.Dx != 0 || report.Dy != 0)) ++pressedMoves;
                if (report.Buttons == 0 && report.Dx == 0 &&
                    report.Dy == 0)
                {
                    ++releases;
                    releasedAt = (phoneX, phoneY);
                }
            }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(40.0 / 159, 30.0 / 119, true, (40, 30));
        follow.UpdateTarget(100.0 / 159, 80.0 / 119, null, (100, 80));
        follow.UpdateTarget(100.0 / 159, 80.0 / 119, false, (100, 80));
        for (var i = 0; i < 200 &&
             !logs.Any(log => log.StartsWith("follow_visual_swipe_complete",
                 StringComparison.Ordinal)); ++i)
            await Task.Delay(20);
        Check(presses == 1 && releases == 1 && pressedMoves > 0 &&
            Math.Abs(pressedAt.X - 40) <= 4 &&
            Math.Abs(pressedAt.Y - 30) <= 4 &&
            Math.Abs(releasedAt.X - 85) <= 4 &&
            Math.Abs(releasedAt.Y - 68) <= 4 &&
            !logs.Any(log => log.StartsWith("follow_visual_click",
                StringComparison.Ordinal)),
            "a drag presses at its start and releases after 75 percent of the mouse drag: " +
            $"press={pressedAt} release={releasedAt} moves={pressedMoves}; " +
            string.Join(" | ", logs.TakeLast(6)));
    }

    private static async Task CheckSwipeReleasesOnTrackingLossAsync()
    {
        var phoneX = 20;
        var phoneY = 20;
        var visibleX = phoneX;
        var visibleY = phoneY;
        var freezeVideo = false;
        var releases = 0;
        long timestamp = 0;
        VideoFrame Capture() => Frame(visibleX, visibleY,
            Interlocked.Increment(ref timestamp), radius: 5);
        Task<bool> Send(IReadOnlyList<BluetoothFollowReport> reports,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var report in reports)
            {
                phoneX = Math.Clamp(phoneX + report.Dx, 0, 159);
                phoneY = Math.Clamp(phoneY + report.Dy, 0, 119);
                if (report.Buttons == 1 &&
                    (report.Dx != 0 || report.Dy != 0))
                    freezeVideo = true;
                if (report.Buttons == 0 && report.Dx == 0 &&
                    report.Dy == 0) ++releases;
            }
            if (!freezeVideo) { visibleX = phoneX; visibleY = phoneY; }
            return Task.FromResult(true);
        }
        var logs = new List<string>();
        await using var follow = new BluetoothVisualPointerSynchronizer(
            Capture, Send, (dx, dy) => (dx, dy), logs.Add);
        follow.UpdateTarget(40.0 / 159, 30.0 / 119, true, (40, 30));
        follow.UpdateTarget(100.0 / 159, 80.0 / 119, false, (100, 80));
        for (var i = 0; i < 180 && releases == 0; ++i)
            await Task.Delay(20);
        Check(freezeVideo && releases == 1 &&
            logs.Any(log => log == "follow_visual_swipe_cancelled reason=tracking_lost") &&
            !logs.Any(log => log.StartsWith("follow_visual_click",
                StringComparison.Ordinal)),
            "a swipe releases the HID button when AirPlay stops confirming motion: " +
            string.Join(" | ", logs.TakeLast(6)));
    }

    private static VideoFrame Frame(int cx, int cy, long? timestamp = null,
        bool texture = false, int radius = 9, bool orange = false)
    {
        const int width = 160;
        const int height = 120;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; ++y)
        for (var x = 0; x < width; ++x)
        {
            var dx = x - cx;
            var dy = y - cy;
            var offset = (y * width + x) * 4;
            if (texture)
            {
                var shade = (byte)((x * 19 + y * 31 + x * y * 7) % 160);
                pixels[offset] = shade;
                pixels[offset + 1] = (byte)(shade / 2);
                pixels[offset + 2] = (byte)(shade + 45);
            }
            else if (orange)
            {
                pixels[offset] = 0;
                pixels[offset + 1] = 145;
                pixels[offset + 2] = 255;
            }
            if (dx * dx + dy * dy > radius * radius) continue;
            if (orange)
            {
                pixels[offset] = 107;
                pixels[offset + 1] = 193;
                pixels[offset + 2] = 255;
            }
            else
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 60;
            pixels[offset + 3] = 255;
        }
        return new(width, height, width * 4, timestamp ?? cx + cy, pixels);
    }

    private static VideoFrame GrayIconFrame(int cx, int cy,
        long? timestamp = null)
    {
        const int width = 160;
        const int height = 120;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; ++y)
        for (var x = 0; x < width; ++x)
        {
            var background = x is >= 84 and <= 91 && y is >= 51 and <= 69
                ? 245 : 110;
            var insidePointer = (x - cx) * (x - cx) +
                (y - cy) * (y - cy) <= 25;
            var shade = insidePointer
                ? (byte)((background + 60) / 2)
                : (byte)background;
            var offset = (y * width + x) * 4;
            pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = shade;
            pixels[offset + 3] = 255;
        }
        return new(width, height, width * 4, timestamp ?? cx + cy, pixels);
    }

    private static VideoFrame BusyAnimatedFrame(int cx, int cy,
        int animationPhase)
    {
        const int width = 160;
        const int height = 120;
        const int radius = 8;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; ++y)
        for (var x = 0; x < width; ++x)
        {
            var tile = ((x / 11) + (y / 9) * 3) % 5;
            var b = 25 + tile * 28;
            var g = 45 + ((tile + 2) % 5) * 31;
            var r = 35 + ((tile + 4) % 5) * 34;
            // Several independent controls animate between the two AirPlay
            // frames and fragment the global difference mask.
            var movingStripe = y is >= 16 and <= 25 &&
                x >= 12 + animationPhase * 9 &&
                x <= 72 + animationPhase * 9;
            var movingCard = x is >= 18 and <= 58 &&
                y >= 82 - animationPhase * 5 &&
                y <= 107 - animationPhase * 5;
            var pulsingIcons = (x - 129) * (x - 129) +
                (y - (31 + animationPhase * 4)) *
                (y - (31 + animationPhase * 4)) <= 12 * 12;
            if (movingStripe || movingCard || pulsingIcons)
            {
                b = 205 - animationPhase * 45;
                g = 95 + animationPhase * 70;
                r = 220 - animationPhase * 30;
            }
            if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <=
                radius * radius)
            {
                // Approximate the translucent AssistiveTouch disc so its RGB
                // changes with each underlying tile.
                b = (b + 75) / 2;
                g = (g + 75) / 2;
                r = (r + 75) / 2;
            }
            var offset = (y * width + x) * 4;
            pixels[offset] = (byte)b;
            pixels[offset + 1] = (byte)g;
            pixels[offset + 2] = (byte)r;
            pixels[offset + 3] = 255;
        }
        return new(width, height, width * 4,
            animationPhase + cx + cy, pixels);
    }

    private static bool Near(double value, double expected) =>
        Math.Abs(value - expected) <= 2;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
