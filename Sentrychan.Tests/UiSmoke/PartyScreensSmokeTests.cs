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

    private async Task<PartyViewModel> Person(string name, bool isPrivate = false)
    {
        var factory = new Factory(Path.Combine(_root, name + ".db"));
        await using (var db = factory.CreateDbContext())
        {
            db.Database.Migrate();
            db.Series.Add(new Series { MalId = 1, Title = "Night Patrol", LastEpisodeNumber = 3 });
            db.Series.Add(new Series { MalId = 2, Title = "Nobody Must Know", IsCensored = true });
            await db.SaveChangesAsync();
        }
        return new PartyViewModel(factory, new NoFiles(), new PartyBeacon(NullLogger<PartyBeacon>.Instance), new AccountViewModel(), null, NullLogger<PartyViewModel>.Instance)
        {
            MyName = name, IsPrivateMode = () => isPrivate,
        };
    }

    private static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 200 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(25); }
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
