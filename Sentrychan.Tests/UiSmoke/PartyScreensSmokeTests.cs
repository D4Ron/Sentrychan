using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Party;
using Sentrychan.UI.Controls;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;

namespace Sentrychan.Tests.UiSmoke;

/// <summary>
/// The watch party page end to end but for the picture: one person opens a room on this network,
/// another joins with the code, they get ready, start, talk and leave.
/// </summary>
public sealed class PartyScreensSmokeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-party-").FullName;

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    private sealed class NoFiles : IVideoFileLocator
    {
        public Task<string?> FindVideoFileAsync(string seriesTitle, int episodeNumber, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<Dictionary<int, string>> FindVideoFilesAsync(string seriesTitle, int maxEpisode, CancellationToken ct = default) => Task.FromResult(new Dictionary<int, string>());
        public Task<List<string>> FindAllVideoFilesAsync(string seriesTitle, CancellationToken ct = default) => Task.FromResult(new List<string>());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>Episodes 3 and 4 are here: a few seconds of silence each.</summary>
    private sealed class TwoEpisodes(string root) : IVideoFileLocator
    {
        public const int Seconds = 12;

        public Task<string?> FindVideoFileAsync(string seriesTitle, int episodeNumber, CancellationToken ct = default)
        {
            if (episodeNumber is not (3 or 4)) return Task.FromResult<string?>(null);
            var path = Path.Combine(root, $"Night Patrol {episodeNumber:00}.wav");
            if (!File.Exists(path))
            {
                using var w = new BinaryWriter(File.Create(path));
                const int rate = 8000, size = rate * 2 * Seconds;
                w.Write("RIFF"u8); w.Write(36 + size); w.Write("WAVEfmt "u8); w.Write(16);
                w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
                w.Write("data"u8); w.Write(size); w.Write(new byte[size]);
            }
            return Task.FromResult<string?>(path);
        }

        public Task<Dictionary<int, string>> FindVideoFilesAsync(string seriesTitle, int maxEpisode, CancellationToken ct = default) => Task.FromResult(new Dictionary<int, string>());
        public Task<List<string>> FindAllVideoFilesAsync(string seriesTitle, CancellationToken ct = default) => Task.FromResult(new List<string>());
    }

    private async Task<PartyViewModel> Person(string name, bool isPrivate = false, IVideoFileLocator? files = null)
    {
        var factory = new Factory(Path.Combine(_root, name + ".db"));
        await using (var db = factory.CreateDbContext())
        {
            db.Database.Migrate();
            db.Series.Add(new Series { MalId = 1, Title = "Night Patrol", LastEpisodeNumber = 3 });
            db.Series.Add(new Series { MalId = 2, Title = "Nobody Must Know", IsCensored = true });
            await db.SaveChangesAsync();
        }
        return new PartyViewModel(factory, files ?? new NoFiles(), new PartyBeacon(NullLogger<PartyBeacon>.Instance), new AccountViewModel(), null, NullLogger<PartyViewModel>.Instance)
        {
            MyName = name, IsPrivateMode = () => isPrivate,
        };
    }

    private static async Task Until(Func<bool> done, string what, int seconds = 5)
    {
        for (var i = 0; i < seconds * 40 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(25); }
        Assert.True(done(), what);
    }

    private static void Capture(Window window, string name)
    {
        for (var i = 0; i < 6; i++) Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, name + ".png"));
    }

    [AvaloniaFact]
    public async Task Two_people_meet_start_talk_and_part()
    {
        var host = await Person("Aki");
        await host.VisitAsync();
        host.MyName = "Aki";
        Assert.Equal(["Night Patrol"], host.Shows.Select(s => s.Title));   // the private one isn't offered
        Assert.Equal(3, host.Episode);
        host.IsLocal = true;

        var window = new Window { Width = 1146, Height = 806, Content = new Panel { Children = { new PartyView { DataContext = host }, new DialogHost() } } };
        window.Show();
        Capture(window, "party-door");

        host.StartPartyCommand.Execute().Subscribe();
        await Until(() => host.InRoom, "the room opens");
        Assert.Equal("Start", host.BeginText);

        var guest = await Person("Mio");
        await guest.JoinAsync("not a code");
        Assert.Contains("isn't a party code", guest.Notice);
        await guest.JoinAsync(host.InviteText);
        Assert.True(guest.InRoom, guest.Notice);
        await Until(() => host.Seats.Count == 2 && guest.Seats.Count == 2, "both see each other");
        Assert.Equal("Night Patrol, episode 3", guest.RoomTitle);
        // The same colours for the same person on both screens.
        Assert.Equal(host.Seats.OrderBy(s => s.Id).Select(s => s.Variant), guest.Seats.OrderBy(s => s.Id).Select(s => s.Variant));

        guest.ReadyCommand.Execute().Subscribe();
        await Until(() => host.BeginText == "Everyone's ready. Start!", "the host sees they're ready");
        guest.SayText = "popcorn's done";
        guest.SendCommand.Execute().Subscribe();
        await Until(() => host.Lines.Any(l => l.Text == "popcorn's done" && l.Who == "Mio"), "the host reads it");
        guest.ReactCommand.Execute("キター!!").Subscribe();
        await Until(() => host.Seats.Any(s => s.Bubble == "キター!!"), "the shout shows over their seat");
        Capture(window, "party-room");

        Assert.False(guest.CanControl);
        host.BeginCommand.Execute().Subscribe();
        await Until(() => guest.IsCountdown, "the countdown reaches the guest");
        Capture(window, "party-countdown");
        await Until(() => guest.IsWatching && host.IsWatching, "it starts");
        await Until(() => host.TimeText is "0:01" or "0:02", "the clock runs");
        Capture(window, "party-watching");

        await host.LeaveAsync();
        await Until(() => !guest.InRoom, "the room closes when the host leaves");
        Assert.NotNull(guest.Notice);
        window.Close();
        host.ShutDown();
        guest.ShutDown();
    }

    /// <summary>What floats over the video, drawn over a stand-in for it.</summary>
    [AvaloniaFact]
    public async Task In_full_screen_the_talk_and_the_shouts_are_over_the_picture()
    {
        var host = await Person("Aki");
        await host.VisitAsync();
        host.MyName = "Aki";
        host.IsLocal = true;
        host.StartPartyCommand.Execute().Subscribe();
        await Until(() => host.InRoom, "the room opens");
        var guest = await Person("Mio");
        await guest.JoinAsync(host.InviteText);
        await Until(() => host.Seats.Count == 2, "both are in");
        host.BeginCommand.Execute().Subscribe();
        await Until(() => host.IsWatching && guest.IsWatching, "it starts");

        var overlay = new PartyOverlay { DataContext = host };
        var window = new Window { Width = 1280, Height = 720, Background = Avalonia.Media.Brushes.DarkSlateBlue, Content = overlay };
        window.Show();
        host.IsCinema = true;
        guest.SayText = "wait, he knew the whole time??";
        guest.SendCommand.Execute().Subscribe();
        guest.ReactCommand.Execute("キター!!").Subscribe();
        await Until(() => host.Floating.Any(l => l.Text.StartsWith("wait")), "the line floats");
        await Until(() => overlay.FindControl<Canvas>("Shouts")!.Children.Count == 1, "the shout flies");
        await Task.Delay(500);
        Capture(window, "party-cinema");
        window.Close();
        await host.LeaveAsync();
        host.ShutDown();
        guest.ShutDown();
    }

    /// <summary>With a real player: to the end, a break, the next episode, and back into it after its end.</summary>
    [AvaloniaFact]
    public async Task One_episode_leads_to_the_next()
    {
        Sentrychan.UI.Services.VideoSupport.Initialize();
        if (!Sentrychan.UI.Services.VideoSupport.IsAvailable) return; // Linux without VLC

        var host = await Person("Aki", files: new TwoEpisodes(_root));
        await host.VisitAsync();
        host.MyName = "Aki";
        (host.IsLocal, host.ShareFile) = (true, true);
        await Until(() => host.FileLine?.EndsWith(".wav") == true, "the episode is here");
        host.StartPartyCommand.Execute().Subscribe();
        await Until(() => host.InRoom && host.HasVideo, "the room opens with it");
        var guest = await Person("Mio");
        await guest.JoinAsync(host.InviteText);
        await Until(() => guest.HasVideo, "the guest plays the host's copy");
        Assert.False(guest.CanShift); // it's the same copy
        host.BeginCommand.Execute().Subscribe();
        await Until(() => host.Player.Position > 1 && guest.Player.Position > 1, "both play", 15);
        guest.ReactCommand.Execute("キター!!").Subscribe();
        host.ReactCommand.Execute("キター!!").Subscribe();
        await host.SeekToAsync(800);

        await Until(() => host.RoomTitle.EndsWith("episode 4") && guest.HasVideo && host.HasVideo, "the next one is up", 15);
        Assert.True(host.StartsByItself);
        Assert.False(guest.StartsByItself); // only the host can stop the clock
        Assert.StartsWith("Starts by itself in 0:", guest.LobbyHint);
        Assert.Equal("× 2", Assert.Single(host.Moments).Count);
        Show(host, "party-next");

        host.BeginCommand.Execute().Subscribe(); // no need to sit out the break
        await Until(() => host.Player.Position > 1 && guest.Player.Position > 1, "episode 4 plays", 15);
        Assert.Empty(host.Moments);
        guest.ReactCommand.Execute("うぅ…").Subscribe();
        host.ReactCommand.Execute("うぅ…").Subscribe();
        await host.SeekToAsync(800);
        await Until(() => host.ShowOver && guest.ShowOver, "it ends, and there is no episode 5", 15);
        await Task.Delay(500);
        Assert.True(host.ShowOver);
        Show(host, "party-over");

        await host.SeekToAsync(300);
        await Until(() => host.Player is { HasEnded: false, Position: > 4 and < 9 } && guest.Player is { HasEnded: false, Position: > 4 and < 9 }, "that part again, for both", 15);
        await host.LeaveAsync();
        host.ShutDown();
        guest.ShutDown();

        static void Show(PartyViewModel vm, string name)
        {
            var window = new Window { Width = 1146, Height = 806, Content = new PartyView { DataContext = vm } };
            window.Show();
            Capture(window, name);
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task A_private_room_goes_with_the_private_mode()
    {
        var host = await Person("Kei", isPrivate: true);
        await host.VisitAsync();
        Assert.Equal(["Nobody Must Know"], host.Shows.Select(s => s.Title));
        host.IsLocal = true;
        host.StartPartyCommand.Execute().Subscribe();
        await Until(() => host.InRoom, "the room opens");
        host.LeavePrivateRoom();
        await Until(() => host.AtDoor, "it's gone");
        host.ShutDown();
    }
}
