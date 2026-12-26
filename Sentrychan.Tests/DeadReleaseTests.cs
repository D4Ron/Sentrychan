using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core.Data;
using Sentrychan.Core.Events;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;
using Sentrychan.Tests.UiSmoke;

namespace Sentrychan.Tests;

/// <summary>Uploads get taken down: between being seen and being fetched, a release can be gone.</summary>
public sealed class DeadReleaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-dead-").FullName;
    private readonly HttpListener _site = new();
    private readonly string _url;
    private readonly HashSet<string> _up = [];

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    public class Ear : DispatchProxy
    {
        public readonly List<object> Heard = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            lock (Heard) Heard.Add(args![0]!);
            return Task.CompletedTask;
        }
    }

    private sealed class Shelf(params ReleaseResult[] releases) : IReleaseProvider
    {
        public string ProviderName => "Shelf";
        public bool SupportsSearch => true;
        public Task<List<ReleaseResult>> SearchAsync(string query, string? quality, bool secretMode, CancellationToken ct) =>
            Task.FromResult(releases.ToList());
    }

    public DeadReleaseTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        _url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        _site.Prefixes.Add(_url);
        _site.Start();
        _ = Task.Run(async () =>
        {
            while (_site.IsListening)
            {
                HttpListenerContext call;
                try { call = await _site.GetContextAsync(); } catch { return; }
                var path = call.Request.Url!.AbsolutePath.Trim('/');
                call.Response.StatusCode = path == "feed" || _up.Contains(path) ? 200 : path == "busy" ? 503 : 404;
                call.Response.ContentType = "application/rss+xml";
                if (path == "feed")
                    call.Response.OutputStream.Write(Encoding.UTF8.GetBytes("<rss version=\"2.0\"><channel><title>f</title><link>http://example.test/</link><description>d</description></channel></rss>"));
                call.Response.Close();
            }
        });
    }

    public void Dispose()
    {
        _site.Close();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>A check in which episode 5's wait for a preferred group has just run out.</summary>
    private async Task<(List<NewEpisodeFoundEvent> Taken, string? Waits)> CheckAsync(params ReleaseResult[] elsewhere)
    {
        var factory = new Factory(Path.Combine(_root, Guid.NewGuid() + ".db"));
        await using (var db = factory.CreateDbContext())
        {
            db.Database.Migrate();
            db.RssFeeds.RemoveRange(db.RssFeeds);
            db.RssFeeds.Add(new RssFeed { Url = _url + "feed", IsEnabled = true });
            db.Series.Add(new Series { MalId = 7, Title = "Some Show", LastEpisodeNumber = 4, AiringStatus = "Currently Airing", AutoDownload = true, MonitoringState = MonitoringState.Active });
            Set(db, ReleaseGroupPolicy.GroupsKey, "GroupA");
            Set(db, ReleaseGroupPolicy.SightingsKey, ReleaseGroupPolicy.WriteSightings(new()
            {
                ["7:5"] = new(DateTime.UtcNow.AddHours(-13), "[GroupC] Some Show - 05 (1080p).mkv", _url + "seen"),
            }, DateTime.UtcNow));
            await db.SaveChangesAsync();
        }

        var mediator = DispatchProxy.Create<IMediator, Ear>();
        var releases = new ReleaseProviders(NullLogger<ReleaseProviders>.Instance);
        releases.Add(new Shelf(elsewhere));
        using var queue = new DownloadQueueManager(SeriesDetailSmokeTests.Stub<IDownloadBackendRouter>.Create(), factory, mediator, NullLogger<DownloadQueueManager>.Instance);
        using var monitor = new RssMonitorService(factory, mediator, queue, new EpisodeNormalizer(),
            SeriesDetailSmokeTests.Stub<ITitleResolverService>.Create(), releases, NullLogger<RssMonitorService>.Instance);
        await monitor.ManualCheckAsync();

        var heard = ((Ear)(object)mediator).Heard;
        Assert.DoesNotContain(heard.OfType<MonitorStatusEvent>(), e => e.ErrorMessage != null);
        await using var after = factory.CreateDbContext();
        return (heard.OfType<NewEpisodeFoundEvent>().ToList(), after.AppConfigs.Find(ReleaseGroupPolicy.SightingsKey)?.Value);

        static void Set(AppDbContext db, string key, string value)
        {
            if (db.AppConfigs.Find(key) is { } row) row.Value = value;
            else db.AppConfigs.Add(new AppConfig { Key = key, Value = value });
        }
    }

    /// <summary>A check with an empty feed, in which everything has to be found by searching.</summary>
    private async Task<(int[] Taken, string? List)> CatchUpAsync(Action<Series> with, Action<AppDbContext>? also = null)
    {
        var factory = new Factory(Path.Combine(_root, Guid.NewGuid() + ".db"));
        await using (var db = factory.CreateDbContext())
        {
            db.Database.Migrate();
            db.RssFeeds.RemoveRange(db.RssFeeds);
            db.RssFeeds.Add(new RssFeed { Url = _url + "feed", IsEnabled = true });
            var series = new Series { MalId = 7, Title = "Some Show", LastEpisodeNumber = 4, AiringStatus = "Currently Airing", AutoDownload = true, MonitoringState = MonitoringState.Active };
            with(series);
            db.Series.Add(series);
            await db.SaveChangesAsync();
            also?.Invoke(db);
            await db.SaveChangesAsync();
        }
        var mediator = DispatchProxy.Create<IMediator, Ear>();
        var releases = new ReleaseProviders(NullLogger<ReleaseProviders>.Instance);
        releases.Add(new Shelf(Enumerable.Range(1, 40).Select(e => Release($"[GroupD] Some Show - {e:00} (1080p).mkv", $"e{e}")).ToArray()));
        using var queue = new DownloadQueueManager(SeriesDetailSmokeTests.Stub<IDownloadBackendRouter>.Create(), factory, mediator, NullLogger<DownloadQueueManager>.Instance);
        using var monitor = new RssMonitorService(factory, mediator, queue, new EpisodeNormalizer(),
            SeriesDetailSmokeTests.Stub<ITitleResolverService>.Create(), releases, NullLogger<RssMonitorService>.Instance);
        await monitor.ManualCheckAsync();
        await using var after = factory.CreateDbContext();
        return (((Ear)(object)mediator).Heard.OfType<NewEpisodeFoundEvent>().Select(e => e.EpisodeNumber).Order().ToArray(),
            after.AppConfigs.Find(CatchUp.ListKey)?.Value);
    }

    [Fact]
    public async Task Episodes_that_came_and_went_while_the_app_was_off_are_searched_for()
    {
        var (taken, _) = await CatchUpAsync(s => (s.NextEpisode, s.NextEpisodeAt) = (8, DateTime.UtcNow.AddDays(2)));
        Assert.Equal([5, 6, 7], taken);
    }

    [Fact]
    public async Task Only_what_has_aired_is_searched_for()
    {
        // Broadcast an hour ago: it's given time to turn up in the feeds.
        var (taken, _) = await CatchUpAsync(s => (s.NextEpisode, s.NextEpisodeAt) = (6, DateTime.UtcNow.AddHours(-1)));
        Assert.Equal([5], taken);
    }

    [Fact]
    public async Task A_show_that_ended_last_week_still_gets_its_last_episode()
    {
        var (taken, _) = await CatchUpAsync(s =>
            (s.NextEpisode, s.NextEpisodeAt, s.TotalEpisodes, s.AiringStatus) = (5, DateTime.UtcNow.AddDays(-6), 5, "Finished Airing"));
        Assert.Equal([5], taken);
    }

    [Fact]
    public async Task A_show_that_ended_long_ago_or_is_joined_in_the_middle_is_not_filled_up()
    {
        Assert.Empty((await CatchUpAsync(s =>
            (s.NextEpisode, s.NextEpisodeAt, s.TotalEpisodes, s.AiringStatus) = (12, DateTime.UtcNow.AddDays(-200), 12, "Finished Airing"))).Taken);
        Assert.Empty((await CatchUpAsync(s => (s.NextEpisode, s.NextEpisodeAt) = (800, DateTime.UtcNow.AddDays(2)))).Taken);
    }

    [Fact]
    public async Task What_was_declined_stays_declined_and_the_switch_turns_it_off()
    {
        var (taken, _) = await CatchUpAsync(s => (s.NextEpisode, s.NextEpisodeAt) = (7, DateTime.UtcNow.AddDays(2)),
            db => db.SkippedDownloads.Add(new SkippedDownload { SeriesId = db.Series.Single().Id, EpisodeNumber = 5 }));
        Assert.Equal([6], taken);
        Assert.Empty((await CatchUpAsync(s => (s.NextEpisode, s.NextEpisodeAt) = (7, DateTime.UtcNow.AddDays(2)),
            db => db.AppConfigs.Add(new AppConfig { Key = CatchUp.EnabledKey, Value = "false" }))).Taken);
    }

    [Fact]
    public void Searches_for_a_missed_episode_get_rarer_and_end()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var list = new CatchUp();
        list.Note(7, 5, now);
        Assert.Equal([(7, 5)], list.Due(now));
        var tries = 0;
        for (var t = now; t < now.AddDays(60); t = t.AddMinutes(15))
        {
            list = new CatchUp(list.Save()); // it lasts through restarts
            list.Note(7, 5, t);
            if (!list.IsDue(7, 5, t)) continue;
            list.Tried(7, 5, t);
            tries++;
        }
        Assert.Equal(CatchUp.GiveUpAfter, tries);
        Assert.Empty(new CatchUp("not json").Due(now));
    }

    private ReleaseResult Release(string title, string path) => new() { Title = title, TorrentUrl = _url + path };

    [Fact]
    public async Task A_release_that_is_still_there_is_taken_when_the_wait_ends()
    {
        _up.Add("seen");
        var (taken, _) = await CheckAsync(Release("[GroupD] Some Show - 05 (1080p).mkv", "other"));
        Assert.Equal(_url + "seen", Assert.Single(taken).DownloadLink);
    }

    [Fact]
    public async Task One_taken_down_meanwhile_makes_way_for_another_of_the_same_episode()
    {
        var (taken, _) = await CheckAsync(
            Release("[GroupC] Some Show - 05 (1080p).mkv", "seen"),
            Release("[GroupD] Some Show - 06 (1080p).mkv", "next"),
            Release("[GroupD] Some Show - 05 (1080p).mkv", "other"));
        var ep = Assert.Single(taken);
        Assert.Equal((5, _url + "other"), (ep.EpisodeNumber, ep.DownloadLink));
    }

    [Fact]
    public async Task With_no_other_release_nothing_is_started_and_the_wait_begins_afresh()
    {
        var (taken, waits) = await CheckAsync(Release("[GroupC] Some Show - 05 (1080p).mkv", "seen"));
        Assert.Empty(taken);
        Assert.Empty(ReleaseGroupPolicy.ReadSightings(waits));
    }

    [Fact]
    public async Task Only_a_plain_no_counts_as_taken_down()
    {
        _up.Add("there");
        Assert.True(await ReleaseLink.IsGoneAsync(_url + "nothing"));
        Assert.False(await ReleaseLink.IsGoneAsync(_url + "there"));
        Assert.False(await ReleaseLink.IsGoneAsync(_url + "busy"));
        Assert.False(await ReleaseLink.IsGoneAsync("magnet:?xt=urn:btih:abc"));
        Assert.False(await ReleaseLink.IsGoneAsync("http://127.0.0.1:1/closed"));
    }

    [Fact]
    public void A_dead_link_is_left_alone_but_the_episode_can_be_had_from_elsewhere()
    {
        var job = new DownloadJob { EpisodeNumber = 5, DownloadLink = "dead", Status = JobStatus.Failed, FailureReason = ReleaseGoneException.Reason, CreatedAt = DateTime.UtcNow };
        var ledger = EpisodeLedger.From(new Series { LastEpisodeNumber = 4 }, [job], [], DateTime.UtcNow);
        Assert.False(ledger.Settled(5));
        Assert.True(ledger.IsGone("dead"));
        Assert.False(ledger.IsGone("other"));
        Assert.Equal(5, ledger.Next);
    }
}
