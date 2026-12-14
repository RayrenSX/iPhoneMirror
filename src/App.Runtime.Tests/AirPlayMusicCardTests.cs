using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunAirPlayMusicCardTests()
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96,
            PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 255 }, 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var png = stream.ToArray();
        InteractionAssert(AirPlayMusicCard.DecodeArtwork(png) is { IsFrozen: true, PixelWidth: 1 } &&
            AirPlayMusicCard.DecodeArtwork([1, 2, 3]) is null, "Valid and malformed covers must be handled independently.");

        AirPlayMusicInfo? current = new(11, 1, "One", "Artist", png, true);
        AirPlayMusicInfo? cached = null;
        var sent = new List<(string, ulong, AirPlayMusicCommand)>();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var clock = new MusicTestClock();
        var card = new AirPlayMusicCard((_, previous) =>
        {
            cached = previous;
            return current;
        }, (device, generation, command) =>
        {
            sent.Add((device, generation, command));
            return command != AirPlayMusicCommand.Next;
        }, clock);
        card.Refresh("airplay://first");
        for (var i = 0; i < 40 && card.Artwork is null; i++) AdvanceDispatcher(TimeSpan.FromMilliseconds(25));
        var firstArtwork = card.Artwork;
        InteractionAssert(firstArtwork is not null, "The cover must finish decoding.");
        card.Refresh("airplay://first");
        InteractionAssert(ReferenceEquals(cached, current) && card.Title == "One" &&
            card.Artist == "Artist" && card.PlayPause.CanExecute(null), "Music metadata and controls were not available.");
        card.PlayPause.Execute(null);
        card.Next.Execute(null);
        InteractionAssert(card.CommandFailed && sent.SequenceEqual([
            ("airplay://first", 11UL, AirPlayMusicCommand.PlayPause),
            ("airplay://first", 11UL, AirPlayMusicCommand.Next)]), "Commands must address the displayed sender generation.");

        current = current! with { Revision = 2, SenderPaused = true };
        card.Refresh("airplay://first");
        card.Play.Execute(null);
        InteractionAssert(!card.IsPaused && sent[^1] == ("airplay://first", 11UL, AirPlayMusicCommand.Play),
            "The resume icon must update as soon as the command is queued.");
        current = current with { Revision = 3, Artwork = png.ToArray() };
        card.Refresh("airplay://first");
        InteractionAssert(!card.IsPaused && ReferenceEquals(firstArtwork, card.Artwork),
            "Stale pause flags and duplicate cover bytes must not flicker during resume.");
        current = current with { Revision = 4, SenderPaused = false };
        card.Refresh("airplay://first");
        card.PlayPause.Execute(null);
        InteractionAssert(card.IsPaused && sent[^1].Item3 == AirPlayMusicCommand.Pause &&
            ReferenceEquals(firstArtwork, card.Artwork), "Pause must update immediately and preserve the cover.");
        clock.Advance(TimeSpan.FromSeconds(3));
        card.Refresh("airplay://first");
        InteractionAssert(!card.IsPaused && card.CommandFailed, "A missing confirmation must reconcile with the sender.");

        current = new(12, 1, "Two", "", null, false);
        card.Refresh("airplay://second");
        card.Previous.Execute(null);
        InteractionAssert(cached is null && card.Title == "Two" && card.Artist == "" &&
            card.Artwork is null && !card.CommandFailed && !card.PlayPause.CanExecute(null) && sent.Count == 4,
            "Another sender must not inherit artwork, errors, controls or a cached snapshot.");
        card.Refresh(null);
        InteractionAssert(card.Title == "" && card.Artwork is null && !card.CanControl,
            "Leaving an audio session must clear the card.");
        var trackUpdates = 0;
        card.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(AirPlayMusicCard.Track)) trackUpdates++; };
        current = new(13, 1, "No cover", "Artist", null, true);
        card.Refresh("airplay://first");
        card.Refresh("airplay://first");
        InteractionAssert(trackUpdates == 1, "A coverless song must publish once when playback starts.");
        current = current with { Revision = 2, Title = "Next song" };
        card.Refresh("airplay://first");
        current = current with { Revision = 3, CanControl = false };
        card.Refresh("airplay://first");
        current = current with { Generation = 14 };
        card.Refresh("airplay://first");
        card.Refresh("airplay://second");
        card.Refresh(null);
        InteractionAssert(trackUpdates == 6, "Windows media controls missed metadata, controls, sender or session changes.");
        Console.WriteLine("AirPlay music card tests passed.");
        return 0;
    }

    private sealed class MusicTestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }
}
