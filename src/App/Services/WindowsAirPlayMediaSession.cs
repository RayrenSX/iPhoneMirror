using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Threading;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.ViewModels;
using Windows.Media;
using Windows.Storage.Streams;

namespace IPhoneMirror.App.Services;

internal sealed class WindowsAirPlayMediaSession : IDisposable
{
    private sealed record Sender(string DeviceId, ulong Generation);

    private readonly nint _window;
    private readonly Dispatcher _dispatcher;
    private readonly AirPlayMusicCard _music;
    private readonly RelayCommand _stop;
    private SystemMediaTransportControls? _controls;
    private Sender? _sender;
    private byte[]? _artwork;
    private RandomAccessStreamReference? _thumbnail;

    internal WindowsAirPlayMediaSession(nint window, Dispatcher dispatcher, AirPlayMusicCard music, RelayCommand stop)
    {
        _window = window;
        _dispatcher = dispatcher;
        _music = music;
        _stop = stop;
        _music.PropertyChanged += OnMusicChanged;
        Update();
    }

    private void OnMusicChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName) ||
            args.PropertyName is nameof(AirPlayMusicCard.Track) or nameof(AirPlayMusicCard.Artwork) or nameof(AirPlayMusicCard.IsPaused))
            Update();
    }

    private void Update()
    {
        try
        {
            if (_music.DeviceId is not { } device || _music.Track is not { } track)
            {
                Clear();
                return;
            }

            if (_controls is null)
            {
                _controls = SystemMediaTransportControlsInterop.GetForWindow(_window);
                _controls.ButtonPressed += OnButtonPressed;
            }

            var sender = new Sender(device, track.Generation);
            if (sender != _sender) Volatile.Write(ref _sender, sender);
            var artwork = _music.Artwork is null ? null : track.Artwork;
            if (!ReferenceEquals(_artwork, artwork))
            {
                _thumbnail = artwork is null ? null : CreateThumbnail(artwork);
                _artwork = artwork;
            }

            var display = _controls.DisplayUpdater;
            display.Type = MediaPlaybackType.Music;
            display.MusicProperties.Title = string.IsNullOrWhiteSpace(track.Title)
                ? LocalizationService.Get("WirelessMusicStreaming") : track.Title;
            display.MusicProperties.Artist = track.Artist;
            display.Thumbnail = _thumbnail;
            display.Update();

            // Windows only surfaces a media session with at least one usable action.
            // Stopping reception works even when the sender offers no remote controls.
            _controls.IsStopEnabled = true;
            _controls.IsPlayEnabled = track.CanControl;
            _controls.IsPauseEnabled = track.CanControl;
            _controls.IsPreviousEnabled = track.CanControl;
            _controls.IsNextEnabled = track.CanControl;
            _controls.PlaybackStatus = _music.IsPaused ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Playing;
            _controls.IsEnabled = true;
        }
        catch (Exception error) when (IsShellError(error))
        {
            DiagnosticLogger.ExceptionOnce("smtc-update", "airplay", "system_media_update_failed", error);
        }
    }

    private static RandomAccessStreamReference CreateThumbnail(byte[] artwork)
    {
        var stream = new InMemoryRandomAccessStream();
        stream.WriteAsync(artwork.AsBuffer()).AsTask().GetAwaiter().GetResult();
        stream.Seek(0);
        return RandomAccessStreamReference.CreateFromStream(stream);
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        if (Volatile.Read(ref _sender) is not { } target) return;
        var command = args.Button switch
        {
            SystemMediaTransportControlsButton.Stop => _stop,
            SystemMediaTransportControlsButton.Play => _music.Play,
            SystemMediaTransportControlsButton.Pause => _music.Pause,
            SystemMediaTransportControlsButton.Previous => _music.Previous,
            SystemMediaTransportControlsButton.Next => _music.Next,
            _ => null,
        };
        if (command is null) return;

        _ = _dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(_sender, target) && command.CanExecute(null)) command.Execute(null);
        });
    }

    private void Clear()
    {
        if (_sender is null) return;
        Volatile.Write(ref _sender, null);
        _artwork = null;
        _thumbnail = null;
        if (_controls is null) return;
        _controls.IsEnabled = false;
        _controls.PlaybackStatus = MediaPlaybackStatus.Closed;
        _controls.DisplayUpdater.ClearAll();
        _controls.DisplayUpdater.Update();
    }

    public void Dispose()
    {
        _music.PropertyChanged -= OnMusicChanged;
        try
        {
            Clear();
            if (_controls is not null) _controls.ButtonPressed -= OnButtonPressed;
        }
        catch (Exception error) when (IsShellError(error))
        {
            DiagnosticLogger.ExceptionOnce("smtc-clear", "airplay", "system_media_clear_failed", error);
        }
    }

    private static bool IsShellError(Exception error) => error is COMException or InvalidCastException or InvalidOperationException;
}
