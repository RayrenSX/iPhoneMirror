using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace IPhoneMirror.App.Services;

internal sealed class VirtualJoystickConfig
{
    public bool Enabled { get; set; } = true;
    public int UpVirtualKey { get; set; } = 0x57;     // W
    public int DownVirtualKey { get; set; } = 0x53;   // S
    public int LeftVirtualKey { get; set; } = 0x41;   // A
    public int RightVirtualKey { get; set; } = 0x44;  // D
    public int? WalkModifierVirtualKey { get; set; }  // Optional walk modifier (null by default so Shift can be Dash in Genshin)
    public int? SprintModifierVirtualKey { get; set; }
    public double CenterX { get; set; } = 0.15;
    public double CenterY { get; set; } = 0.76;
    public double Radius { get; set; } = 0.085;
    public double WalkRadiusRatio { get; set; } = 0.45;
    public double SprintRadiusRatio { get; set; } = 1.25;
    public int SmoothingMs { get; set; } = 45;
    public int TickIntervalMs { get; set; } = 16;
    public double MicroJitter { get; set; } = 0;

    public void Validate()
    {
        CenterX = Math.Clamp(CenterX, 0.02, 0.98);
        CenterY = Math.Clamp(CenterY, 0.02, 0.98);
        Radius = Math.Clamp(Radius, 0.02, 0.35);
        WalkRadiusRatio = Math.Clamp(WalkRadiusRatio, 0.15, 0.95);
        SprintRadiusRatio = Math.Clamp(SprintRadiusRatio, 1.0, 1.8);
        SmoothingMs = Math.Clamp(SmoothingMs, 0, 250);
        TickIntervalMs = Math.Clamp(TickIntervalMs, 8, 50);
        MicroJitter = Math.Clamp(MicroJitter, 0.0, 0.01);
    }
}

internal sealed class RelativeMouseLookConfig
{
    public bool Enabled { get; set; } = true;
    public int ToggleVirtualKey { get; set; } = 0xC0;     // '~' / '`'
    public int? AltToggleVirtualKey { get; set; } = 0x71; // F2 backup (works even under Chinese IME)
    public double CenterX { get; set; } = 0.65;
    public double CenterY { get; set; } = 0.45;
    public double SafeZoneHalfWidth { get; set; } = 0.18;
    public double SafeZoneHalfHeight { get; set; } = 0.24;
    public double SensitivityX { get; set; } = 0.00055;
    public double SensitivityY { get; set; } = 0.00055;
    public bool InvertY { get; set; }
    public int TickIntervalMs { get; set; } = 8;
    public int EdgeResetDelayMs { get; set; } = 8;
    public int IdleReleaseMs { get; set; } = 120;

    public void Validate()
    {
        CenterX = Math.Clamp(CenterX, 0.1, 0.9);
        CenterY = Math.Clamp(CenterY, 0.1, 0.9);
        SafeZoneHalfWidth = Math.Clamp(SafeZoneHalfWidth, 0.05, 0.45);
        SafeZoneHalfHeight = Math.Clamp(SafeZoneHalfHeight, 0.05, 0.45);
        SensitivityX = Math.Clamp(SensitivityX, 0.00005, 0.01);
        SensitivityY = Math.Clamp(SensitivityY, 0.00005, 0.01);
        TickIntervalMs = Math.Clamp(TickIntervalMs, 4, 33);
        EdgeResetDelayMs = Math.Clamp(EdgeResetDelayMs, 2, 40);
        IdleReleaseMs = Math.Clamp(IdleReleaseMs, 0, 5000);
    }
}

internal sealed class VirtualJoystickController : IAsyncDisposable
{
    private readonly Func<MappedTouchRoute?> _routeFactory;
    private readonly object _stateLock = new();
    private VirtualJoystickConfig _config;

    private bool _upPressed;
    private bool _downPressed;
    private bool _leftPressed;
    private bool _rightPressed;
    private bool _walkHeld;
    private bool _sprintHeld;

    private double _currentX;
    private double _currentY;
    private double _targetX;
    private double _targetY;

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;

    internal VirtualJoystickController(Func<MappedTouchRoute?> routeFactory, VirtualJoystickConfig config)
    {
        _routeFactory = routeFactory ?? throw new ArgumentNullException(nameof(routeFactory));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _config.Validate();
    }

    internal void UpdateConfig(VirtualJoystickConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        lock (_stateLock) _config = config;
    }

    internal bool HandleKey(int virtualKey, bool isDown)
    {
        bool startLoop = false;
        bool stopLoop = false;

        lock (_stateLock)
        {
            if (!_config.Enabled) return false;

            bool matched = false;
            if (virtualKey == _config.UpVirtualKey) { _upPressed = isDown; matched = true; }
            else if (virtualKey == _config.DownVirtualKey) { _downPressed = isDown; matched = true; }
            else if (virtualKey == _config.LeftVirtualKey) { _leftPressed = isDown; matched = true; }
            else if (virtualKey == _config.RightVirtualKey) { _rightPressed = isDown; matched = true; }
            else if (_config.WalkModifierVirtualKey.HasValue && virtualKey == _config.WalkModifierVirtualKey.Value)
            {
                _walkHeld = isDown;
                if (HasDirectionLocked()) RecomputeTargetLocked();
                return false;
            }
            else if (_config.SprintModifierVirtualKey.HasValue && virtualKey == _config.SprintModifierVirtualKey.Value)
            {
                _sprintHeld = isDown;
                if (HasDirectionLocked()) RecomputeTargetLocked();
                return false;
            }

            if (!matched) return false;

            if (HasDirectionLocked())
            {
                RecomputeTargetLocked();
                if (_loopCts is null) startLoop = true;
            }
            else if (_loopCts is not null)
            {
                stopLoop = true;
            }
        }

        if (startLoop) StartLoop();
        else if (stopLoop) _ = ReleaseAsync(clearKeys: false);
        return true;
    }

    internal async Task ReleaseAsync(bool clearKeys = true)
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_stateLock)
        {
            if (clearKeys) _upPressed = _downPressed = _leftPressed = _rightPressed = _walkHeld = _sprintHeld = false;
            cts = _loopCts;
            task = _loopTask;
            _loopCts = null;
            _loopTask = null;
        }

        if (cts is not null) { try { cts.Cancel(); } catch { } }
        if (task is not null) { try { await task; } catch { } }
        cts?.Dispose();
    }

    private void StartLoop()
    {
        lock (_stateLock)
        {
            if (_loopCts is not null) return;
            _loopCts = new CancellationTokenSource();
            var ct = _loopCts.Token;
            _loopTask = RunLoopAsync(ct);
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var route = _routeFactory();
        if (route is null || !route.IsCurrent())
        {
            ClearLoopHandle(ct);
            return;
        }

        VirtualJoystickConfig cfg;
        double startX, startY;
        lock (_stateLock)
        {
            cfg = _config;
            var jx = cfg.MicroJitter > 0 ? (Random.Shared.NextDouble() * 2.0 - 1.0) * cfg.MicroJitter : 0.0;
            var jy = cfg.MicroJitter > 0 ? (Random.Shared.NextDouble() * 2.0 - 1.0) * cfg.MicroJitter : 0.0;
            startX = Math.Clamp(cfg.CenterX + jx, 0.0, 1.0);
            startY = Math.Clamp(cfg.CenterY + jy, 0.0, 1.0);
            _currentX = startX;
            _currentY = startY;
        }

        bool touchDown = false;
        double lastMappedX = startX, lastMappedY = startY;
        try
        {
            (lastMappedX, lastMappedY) = route.Transform(startX, startY);
            touchDown = true;
            await route.SendAsync("down", lastMappedX, lastMappedY, ct);

            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(cfg.TickIntervalMs));
            var sw = Stopwatch.StartNew();
            long lastMs = 0;

            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!route.IsCurrent()) break;
                long nowMs = sw.ElapsedMilliseconds;
                double dtMs = Math.Max(1.0, nowMs - lastMs);
                lastMs = nowMs;

                double nextX, nextY;
                bool changed;
                lock (_stateLock)
                {
                    if (!HasDirectionLocked()) break;
                    double alpha = _config.SmoothingMs <= 0 ? 1.0 : Math.Clamp(dtMs / _config.SmoothingMs, 0.15, 1.0);
                    nextX = _currentX + (_targetX - _currentX) * alpha;
                    nextY = _currentY + (_targetY - _currentY) * alpha;
                    changed = Math.Abs(nextX - _currentX) > 1e-4 || Math.Abs(nextY - _currentY) > 1e-4;
                    if (changed) { _currentX = nextX; _currentY = nextY; }
                }

                if (changed)
                {
                    (lastMappedX, lastMappedY) = route.Transform(nextX, nextY);
                    await route.SendAsync("move", lastMappedX, lastMappedY, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (touchDown)
            {
                try { await route.SendAsync("up", lastMappedX, lastMappedY, CancellationToken.None); }
                catch { }
            }
            ClearLoopHandle(ct);
        }
    }

    private void ClearLoopHandle(CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_loopCts?.Token == ct)
            {
                _loopCts?.Dispose();
                _loopCts = null;
                _loopTask = null;
            }
        }
    }

    private bool HasDirectionLocked()
    {
        int dx = (_rightPressed ? 1 : 0) - (_leftPressed ? 1 : 0);
        int dy = (_downPressed ? 1 : 0) - (_upPressed ? 1 : 0);
        return dx != 0 || dy != 0;
    }

    private void RecomputeTargetLocked()
    {
        double dx = (_rightPressed ? 1 : 0) - (_leftPressed ? 1 : 0);
        double dy = (_downPressed ? 1 : 0) - (_upPressed ? 1 : 0);
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len > 0) { dx /= len; dy /= len; }

        double r = _config.Radius;
        if (_walkHeld) r *= _config.WalkRadiusRatio;
        else if (_sprintHeld) r *= _config.SprintRadiusRatio;

        _targetX = Math.Clamp(_config.CenterX + dx * r, 0.0, 1.0);
        _targetY = Math.Clamp(_config.CenterY + dy * r, 0.0, 1.0);
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync();
}

internal sealed class RelativeMouseLookController : IAsyncDisposable
{
    private readonly Func<MappedTouchRoute?> _routeFactory;
    private readonly Action<bool, nint> _applyPlatformLock;
    private readonly RawMouseDeltaTracker _deltaTracker = new();
    private readonly object _stateLock = new();

    private RelativeMouseLookConfig _config;
    private bool _isLocked;
    private double _pendingDx;
    private double _pendingDy;
    private long _lastInputMs;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;

    internal bool IsLocked { get { lock (_stateLock) return _isLocked; } }

    internal RelativeMouseLookController(
        Func<MappedTouchRoute?> routeFactory,
        Action<bool, nint> applyPlatformLock,
        RelativeMouseLookConfig config)
    {
        _routeFactory = routeFactory ?? throw new ArgumentNullException(nameof(routeFactory));
        _applyPlatformLock = applyPlatformLock ?? throw new ArgumentNullException(nameof(applyPlatformLock));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _config.Validate();
    }

    internal void UpdateConfig(RelativeMouseLookConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        lock (_stateLock) _config = config;
    }

    internal bool HandleToggleKey(int virtualKey, bool isDown, nint previewHwnd)
    {
        lock (_stateLock)
        {
            if (!_config.Enabled) return false;
            bool matched = virtualKey == _config.ToggleVirtualKey ||
                           (_config.AltToggleVirtualKey.HasValue && virtualKey == _config.AltToggleVirtualKey.Value);
            if (!matched) return false;
        }

        if (isDown)
        {
            if (IsLocked) _ = UnlockAsync();
            else Lock(previewHwnd);
        }
        return true;
    }

    internal void Lock(nint previewHwnd)
    {
        lock (_stateLock)
        {
            if (!_config.Enabled || _isLocked) return;
            _isLocked = true;
            _pendingDx = 0;
            _pendingDy = 0;
            _deltaTracker.Reset();
            _lastInputMs = Environment.TickCount64;
            _loopCts = new CancellationTokenSource();
            var ct = _loopCts.Token;
            _loopTask = RunLoopAsync(ct);
        }

        _applyPlatformLock(true, previewHwnd);
    }

    private readonly HashSet<Task> _buttonReleases = [];
    private Task _previousReleases = Task.CompletedTask;

    internal async Task UnlockAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        Task releases;
        lock (_stateLock)
        {
            _isLocked = false;
            _pendingDx = 0;
            _pendingDy = 0;
            cts = _loopCts;
            task = _loopTask;
            _loopCts = null;
            _loopTask = null;
            if (_buttonReleases.Count != 0)
                _previousReleases = Task.WhenAll(_buttonReleases);
            releases = _previousReleases;
        }

        if (cts is not null)
        {
            _applyPlatformLock(false, 0);
            try { cts.Cancel(); } catch { }
            if (task is not null) { try { await task; } catch { } }
            cts.Dispose();
        }
        await releases;
    }

    internal async Task<bool> TapButtonAsync(GameButtonTarget target, KeyboardMappingExecutor executor)
    {
        CancellationToken token;
        Task previous;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock)
        {
            if (!_isLocked || _loopCts is null || !target.IsValid) return false;
            token = _loopCts.Token;
            previous = _previousReleases;
            _buttonReleases.Add(released.Task);
        }

        try
        {
            // Capture the route at press time. Only wait for earlier locks, never sibling taps.
            var route = _routeFactory();
            if (route is null) return false;
            await previous.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var tap = new TouchGesture(Guid.NewGuid(), MappedTouchAction.Tap, target.X, target.Y, target.X, target.Y, 0);
            return await executor.ExecuteGestureAsync(tap, route with { Transform = static (x, y) => (x, y) }, token);
        }
        finally
        {
            // The executor has finished its up attempt even on cancellation or failure.
            lock (_stateLock)
            {
                _buttonReleases.Remove(released.Task);
                released.SetResult();
            }
        }
    }

    internal void AccumulateRawMouse(nint device, ushort flags, int x, int y, int screenWidth, int screenHeight)
    {
        var (dx, dy) = _deltaTracker.Translate(device, flags, x, y, screenWidth, screenHeight);
        if (dx == 0 && dy == 0) return;

        lock (_stateLock)
        {
            if (!_isLocked) return;
            _pendingDx += dx;
            _pendingDy += dy;
            _lastInputMs = Environment.TickCount64;
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        int intervalMs;
        lock (_stateLock) intervalMs = _config.TickIntervalMs;

        MappedTouchRoute? activeRoute = null;
        double currentX = 0, currentY = 0;
        double lastMappedX = 0, lastMappedY = 0;

        async Task ReleaseActiveAsync()
        {
            if (activeRoute is null) return;
            var r = activeRoute;
            activeRoute = null;
            try { await r.SendAsync("up", lastMappedX, lastMappedY, CancellationToken.None); }
            catch { }
        }

        async Task<bool> BeginAtCenterAsync(RelativeMouseLookConfig cfg)
        {
            var r = _routeFactory();
            if (r is null || !r.IsCurrent()) return false;
            currentX = cfg.CenterX;
            currentY = cfg.CenterY;
            (lastMappedX, lastMappedY) = r.Transform(currentX, currentY);
            activeRoute = r;
            await r.SendAsync("down", lastMappedX, lastMappedY, ct);
            return true;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                double dx, dy;
                RelativeMouseLookConfig cfg;
                bool idleExpired = false;

                lock (_stateLock)
                {
                    if (!_isLocked) break;
                    cfg = _config;
                    dx = _pendingDx;
                    dy = _pendingDy;
                    _pendingDx = 0;
                    _pendingDy = 0;

                    if (dx == 0 && dy == 0 && activeRoute is not null && cfg.IdleReleaseMs > 0 &&
                        Environment.TickCount64 - _lastInputMs >= cfg.IdleReleaseMs)
                    {
                        idleExpired = true;
                    }
                }

                if (idleExpired)
                {
                    await ReleaseActiveAsync();
                    continue;
                }

                if (dx == 0 && dy == 0) continue;

                double travelX = dx * cfg.SensitivityX;
                double travelY = dy * cfg.SensitivityY * (cfg.InvertY ? -1.0 : 1.0);

                if (activeRoute is null || !activeRoute.IsCurrent())
                {
                    await ReleaseActiveAsync();
                    if (!await BeginAtCenterAsync(cfg)) continue;
                }

                double nextX = currentX + travelX;
                double nextY = currentY + travelY;
                double minX = Math.Clamp(cfg.CenterX - cfg.SafeZoneHalfWidth, 0.02, 0.98);
                double maxX = Math.Clamp(cfg.CenterX + cfg.SafeZoneHalfWidth, 0.02, 0.98);
                double minY = Math.Clamp(cfg.CenterY - cfg.SafeZoneHalfHeight, 0.02, 0.98);
                double maxY = Math.Clamp(cfg.CenterY + cfg.SafeZoneHalfHeight, 0.02, 0.98);

                if (nextX < minX || nextX > maxX || nextY < minY || nextY > maxY)
                {
                    await ReleaseActiveAsync();
                    if (cfg.EdgeResetDelayMs > 0) await Task.Delay(cfg.EdgeResetDelayMs, ct);
                    if (!await BeginAtCenterAsync(cfg)) continue;
                    nextX = Math.Clamp(cfg.CenterX + travelX, minX, maxX);
                    nextY = Math.Clamp(cfg.CenterY + travelY, minY, maxY);
                }

                currentX = nextX;
                currentY = nextY;
                (lastMappedX, lastMappedY) = activeRoute!.Transform(currentX, currentY);
                await activeRoute.SendAsync("move", lastMappedX, lastMappedY, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            await ReleaseActiveAsync();
            if (_loopCts?.Token == ct) _ = UnlockAsync();
        }
    }

    public async ValueTask DisposeAsync() => await UnlockAsync();
}
