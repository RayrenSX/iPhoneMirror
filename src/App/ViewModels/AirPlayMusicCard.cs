using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.ViewModels;

internal sealed class AirPlayMusicCard : INotifyPropertyChanged
{
    private readonly Func<string, AirPlayMusicInfo?, AirPlayMusicInfo?> _read;
    private readonly Func<string, ulong, AirPlayMusicCommand, bool> _send;
    private readonly TimeProvider _clock;
    private string? _deviceId;
    private AirPlayMusicInfo? _track;
    private (bool Paused, long SentAt)? _pendingPlayback;

    internal AirPlayMusicCard(Func<string, AirPlayMusicInfo?, AirPlayMusicInfo?> read,
        Func<string, ulong, AirPlayMusicCommand, bool> send, TimeProvider? clock = null)
    {
        _read = read;
        _send = send;
        _clock = clock ?? TimeProvider.System;
        Previous = CreateCommand(AirPlayMusicCommand.Previous);
        PlayPause = CreateCommand(AirPlayMusicCommand.PlayPause);
        Next = CreateCommand(AirPlayMusicCommand.Next);
        Play = CreateCommand(AirPlayMusicCommand.Play);
        Pause = CreateCommand(AirPlayMusicCommand.Pause);
    }

    public string Title => _track?.Title ?? string.Empty;
    public string Artist => _track?.Artist ?? string.Empty;
    public BitmapSource? Artwork { get; private set; }
    public bool CanControl => _track?.CanControl == true;
    public bool CommandFailed { get; private set; }
    public bool IsPaused { get; private set; }
    public RelayCommand Previous { get; }
    public RelayCommand PlayPause { get; }
    public RelayCommand Next { get; }
    internal RelayCommand Play { get; }
    internal RelayCommand Pause { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal string? DeviceId => _deviceId;
    internal AirPlayMusicInfo? Track => _track;

    internal void Refresh(string? deviceId)
    {
        var sameDevice = string.Equals(_deviceId, deviceId, StringComparison.Ordinal);
        var previous = sameDevice ? _track : null;
        var track = deviceId is null ? null : _read(deviceId, previous);
        var sameSession = sameDevice && previous?.Generation == track?.Generation;
        var expired = _pendingPlayback is { } pending &&
            _clock.GetElapsedTime(pending.SentAt) >= TimeSpan.FromSeconds(2);
        if (sameSession && ReferenceEquals(track, previous) && !expired) return;

        var sameTrack = sameSession && previous?.Title == track?.Title && previous?.Artist == track?.Artist;
        if (sameTrack && previous?.Artwork is { } oldBytes && track?.Artwork is { } newBytes &&
            !ReferenceEquals(oldBytes, newBytes) && oldBytes.AsSpan().SequenceEqual(newBytes))
            track = track with { Artwork = oldBytes };
        var sameArtwork = sameTrack && ReferenceEquals(previous?.Artwork, track?.Artwork);
        var wasPaused = IsPaused;
        var hadError = CommandFailed;
        var couldControl = CanControl;
        _deviceId = deviceId;
        _track = track;
        if (!sameSession || !CanControl)
        {
            _pendingPlayback = null;
            CommandFailed = false;
            IsPaused = false;
        }
        if (track?.SenderPaused is { } paused)
        {
            if (_pendingPlayback is { } request && paused == request.Paused && previous?.SenderPaused != paused)
                _pendingPlayback = null;
            if (expired && _pendingPlayback is { } missed)
            {
                CommandFailed = missed.Paused != paused;
                _pendingPlayback = null;
            }
            if (_pendingPlayback is null) IsPaused = paused;
        }
        else if (expired) _pendingPlayback = null;

        if (!sameTrack || track?.Artwork is null) SetArtwork(null);
        // A sender can change songs, sessions or controls without supplying artwork.
        if (!sameTrack || couldControl != CanControl) Notify(nameof(Track));
        if (!sameSession || previous?.Title != track?.Title) Notify(nameof(Title));
        if (!sameSession || previous?.Artist != track?.Artist) Notify(nameof(Artist));
        if (wasPaused != IsPaused) Notify(nameof(IsPaused));
        if (hadError != CommandFailed) Notify(nameof(CommandFailed));
        if (couldControl != CanControl)
        {
            Notify(nameof(CanControl));
            Previous.NotifyCanExecuteChanged();
            PlayPause.NotifyCanExecuteChanged();
            Next.NotifyCanExecuteChanged();
        }
        if (!sameArtwork && track?.Artwork is { Length: > 0 } bytes)
            _ = LoadCoverAsync(deviceId!, track.Generation, bytes);
    }

    private RelayCommand CreateCommand(AirPlayMusicCommand command) => new(() =>
    {
        if (_deviceId is null || _track is not { CanControl: true } track) return;
        var paused = command switch
        {
            AirPlayMusicCommand.Play => false,
            AirPlayMusicCommand.Pause => true,
            AirPlayMusicCommand.PlayPause => !IsPaused,
            _ => (bool?)null,
        };
        // DACP senders may only provide a toggle. Use explicit commands when
        // the sender reports playback state so rapid clicks have a clear target.
        var outgoing = command == AirPlayMusicCommand.PlayPause && track.SenderPaused.HasValue
            ? paused == true ? AirPlayMusicCommand.Pause : AirPlayMusicCommand.Play
            : command;
        CommandFailed = !_send(_deviceId, track.Generation, outgoing);
        if (!CommandFailed && paused is { } target)
        {
            _pendingPlayback = (target, _clock.GetTimestamp());
            if (IsPaused != target)
            {
                IsPaused = target;
                Notify(nameof(IsPaused));
            }
        }
        Notify(nameof(CommandFailed));
    }, () => CanControl);

    private async Task LoadCoverAsync(string deviceId, ulong generation, byte[] bytes)
    {
        var image = await Task.Run(() => DecodeArtwork(bytes));
        // The sender may have switched tracks or the user may have selected another device.
        if (_deviceId != deviceId || _track?.Generation != generation ||
            !ReferenceEquals(_track.Artwork, bytes)) return;
        SetArtwork(image);
    }

    private void SetArtwork(BitmapSource? image)
    {
        if (ReferenceEquals(Artwork, image)) return;
        Artwork = image;
        Notify(nameof(Artwork));
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

    internal static BitmapSource? DecodeArtwork(byte[] bytes)
    {
        if (bytes.Length is 0 or > 2 * 1024 * 1024) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(stream,
                BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder) || decoder.Frames.Count == 0) return null;
            var width = decoder.Frames[0].PixelWidth;
            var height = decoder.Frames[0].PixelHeight;
            if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || (long)width * height > 16_777_216) return null;

            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (width >= height) image.DecodePixelWidth = Math.Min(width, 256);
            else image.DecodePixelHeight = Math.Min(height, 256);
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is FormatException or IOException or NotSupportedException
            or ArgumentException or InvalidOperationException or OverflowException or COMException)
        {
            return null;
        }
    }
}
