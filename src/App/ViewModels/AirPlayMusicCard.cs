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
    // A null target waits for the sender to change tracks.
    private (bool? Paused, long SentAt)? _pendingCommand;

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
        var expired = _pendingCommand is { } pending &&
            _clock.GetElapsedTime(pending.SentAt) >= TimeSpan.FromSeconds(2);
        if (sameSession && ReferenceEquals(track, previous) && !expired) return;

        var metadataChanged = previous?.Title != track?.Title || previous?.Artist != track?.Artist;
        // Older receivers lack track numbers. Filling an empty tag or receiving
        // another cover for the current song is not evidence of a skip.
        static bool Changed(string before, string after) =>
            before.Length != 0 && after.Length != 0 && before != after;
        var switched = sameSession && previous is not null && track is not null &&
            (previous.TrackNumber != 0 && track.TrackNumber != 0
                ? previous.TrackNumber != track.TrackNumber
                : Changed(previous.Title, track.Title) || Changed(previous.Artist, track.Artist));
        var sameTrack = sameSession && !switched;
        if (sameTrack && previous?.Artwork is { } oldBytes && track?.Artwork is { } newBytes &&
            !ReferenceEquals(oldBytes, newBytes) && oldBytes.AsSpan().SequenceEqual(newBytes))
            track = track with { Artwork = oldBytes };
        var sameArtwork = sameTrack && ReferenceEquals(previous?.Artwork, track?.Artwork);
        var wasPaused = IsPaused;
        var hadError = CommandFailed;
        var couldControl = CanControl;
        _deviceId = deviceId;
        _track = track;
        IsPaused = track?.SenderPaused == true;
        if (!sameSession || !CanControl)
        {
            _pendingCommand = null;
            CommandFailed = false;
        }
        else if (_pendingCommand is { } request)
        {
            var confirmed = request.Paused is { } target
                ? track?.SenderPaused == target
                : switched;
            if (confirmed || expired)
            {
                CommandFailed = !confirmed;
                _pendingCommand = null;
            }
        }
        else if (!sameTrack || previous?.SenderPaused != track?.SenderPaused)
            CommandFailed = false;

        if (!sameTrack || track?.Artwork is null) SetArtwork(null);
        // A sender can change songs, sessions or controls without supplying artwork.
        if (!sameTrack || metadataChanged || couldControl != CanControl) Notify(nameof(Track));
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
        // Do not enqueue another toggle/skip or overwrite the outstanding
        // confirmation while the sender is still processing the first one.
        if (_pendingCommand is { } pending &&
            _clock.GetElapsedTime(pending.SentAt) < TimeSpan.FromSeconds(2)) return;
        var paused = command switch
        {
            AirPlayMusicCommand.Play => false,
            AirPlayMusicCommand.Pause => true,
            AirPlayMusicCommand.PlayPause => !IsPaused,
            _ => (bool?)null,
        };
        // The card is a toggle, even if the last status was stale. Windows
        // media controls can still request an explicit Play or Pause.
        CommandFailed = !_send(_deviceId, track.Generation, command);
        // Queued IPC and RTSP 200 do not confirm a change in the player.
        // Only Refresh publishes the sender's playback state and track.
        _pendingCommand = CommandFailed ? null : (paused, _clock.GetTimestamp());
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
