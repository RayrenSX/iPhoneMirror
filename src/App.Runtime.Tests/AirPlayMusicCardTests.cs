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
        card.Next.Execute(null);
        InteractionAssert(card.CommandFailed && sent.Single() == ("airplay://first", 11UL, AirPlayMusicCommand.Next),
            "A rejected enqueue must fail immediately and not block retry.");

        current = current! with { Revision = 2, SenderPaused = true };
        card.Refresh("airplay://first");
        card.Play.Execute(null);
        InteractionAssert(card.IsPaused && sent[^1] == ("airplay://first", 11UL, AirPlayMusicCommand.Play),
            "Queuing a resume must not change the sender's paused state.");
        current = current with { Revision = 3, Artwork = png.ToArray() };
        card.Refresh("airplay://first");
        InteractionAssert(card.IsPaused && ReferenceEquals(firstArtwork, card.Artwork),
            "Stale pause flags and duplicate cover bytes must not flicker during resume.");
        current = current with { Revision = 4, SenderPaused = false };
        card.Refresh("airplay://first");
        card.PlayPause.Execute(null);
        card.PlayPause.Execute(null);
        InteractionAssert(!card.IsPaused && sent.Count == 3 && sent[^1].Item3 == AirPlayMusicCommand.PlayPause &&
            ReferenceEquals(firstArtwork, card.Artwork), "Two rapid clicks must send one toggle and wait for confirmation.");
        clock.Advance(TimeSpan.FromSeconds(3));
        card.Refresh("airplay://first");
        InteractionAssert(!card.IsPaused && card.CommandFailed, "A missing confirmation must reconcile with the sender.");
        current = current with { Revision = 5, TrackNumber = 1, Artist = "" };
        card.Refresh("airplay://first");
        card.Previous.Execute(null);
        current = current with { Revision = 6, Artist = "Artist" };
        card.Refresh("airplay://first");
        card.Previous.Execute(null);
        clock.Advance(TimeSpan.FromSeconds(3));
        card.Refresh("airplay://first");
        InteractionAssert(card.CommandFailed && sent.Count == 4, "Filling a missing artist cannot confirm a skip.");
        card.Previous.Execute(null);
        current = current with { Revision = 7, TrackNumber = 2 };
        card.Refresh("airplay://first");
        clock.Advance(TimeSpan.FromSeconds(3));
        card.Refresh("airplay://first");
        InteractionAssert(!card.CommandFailed && sent.Count == 5, "Different tracks can share a title and artist.");

        current = new(12, 1, "Two", "", null, false);
        card.Refresh("airplay://second");
        card.Previous.Execute(null);
        InteractionAssert(cached is null && card.Title == "Two" && card.Artist == "" &&
            card.Artwork is null && !card.CommandFailed && !card.PlayPause.CanExecute(null) && sent.Count == 5,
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

    // Opt-in only. Route a playing local playlist with at least two tracks to
    // this receiver from Control Center. Never log device IDs, tags or artwork.
    private static int RunAirPlayMusicLive(string host)
    {
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        using var core = new NativeCore();
        var start = core.StartWirelessReceiver("Mirract Audio Test", Path.GetFullPath(host), 1280, 720, 30);
        InteractionAssert(start.Success, start.Message);
        try
        {
            var sent = 0;
            var card = new AirPlayMusicCard(core.GetAirPlayMusic, (id, generation, command) =>
            {
                sent++;
                return core.SendAirPlayMusicCommand(id, generation, command);
            });
            void WaitFor(Func<bool> condition, int seconds, string stage)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (!condition())
                {
                    InteractionAssert(timer.Elapsed.TotalSeconds < seconds, "Timed out: " + stage);
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(150));
                }
                Console.WriteLine("PASS " + stage);
            }
            WaitFor(() => core.GetWirelessReceiverStatus().Ready, 20, "Mirract Audio Test ready");
            string? sender = null;
            WaitFor(() =>
            {
                var sources = core.GetDevices().Where(x => x.Udid.StartsWith("airplay://", StringComparison.Ordinal)
                    && core.GetAirPlayMusic(x.Udid, null) is not null).ToArray();
                InteractionAssert(sources.Length <= 1, "Multiple senders. Disconnect other senders before testing.");
                if (sources.Length == 0) return false;
                sender = sources[0].Udid;
                card.Refresh(sender);
                return card.Track is { SenderPaused: false, CanControl: true, TrackNumber: > 0 };
            }, 300, "one controllable sender playing with metadata");
            var generation = card.Track!.Generation;
            bool Refresh()
            {
                card.Refresh(sender);
                InteractionAssert(card.Track?.Generation == generation, "Sender session lost or replaced.");
                return !card.CommandFailed;
            }
            card.PlayPause.Execute(null);
            card.PlayPause.Execute(null);
            InteractionAssert(sent == 1, "Duplicate toggle was dispatched.");
            WaitFor(() => Refresh() && card.IsPaused, 6, "pause confirmed");
            AdvanceDispatcher(TimeSpan.FromSeconds(4));
            InteractionAssert(Refresh() && card.IsPaused && card.CanControl, "Pause lost the session or remote.");
            card.PlayPause.Execute(null);
            WaitFor(() => Refresh() && card.Track!.SenderPaused == false, 6, "resume confirmed");
            foreach (var command in new[] { card.Next, card.Previous })
            {
                var number = card.Track!.TrackNumber;
                command.Execute(null);
                WaitFor(() => Refresh() && card.Track!.TrackNumber != number, 6,
                    command == card.Next ? "next confirmed" : "previous confirmed");
            }
            return 0;
        }
        finally { core.StopWirelessReceiver(); }
    }

    private sealed class MusicTestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }
}
