using System.Collections.Concurrent;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core.Cleanup;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;
using Sentrychan.Tests.UiSmoke;

namespace Sentrychan.Tests;

/// <summary>The download queue against a stand-in engine: the limit holds whatever starts, stops or restarts.</summary>
public sealed class DownloadQueueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-queue-").FullName;
    private readonly Factory _factory;
    private readonly FakeEngine _engine = new();
    private readonly DownloadQueueManager _queue;

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    private sealed class FakeEngine : IDownloadBackend, IDownloadBackendRouter
    {
        public readonly ConcurrentDictionary<string, BackendState> Torrents = new();
        public int Peak;
        public bool Refuse, Gone;
        public readonly List<string> Removed = [];
        public string Name => "Engine";
        public string BackendType => "MonoTorrent";
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public async Task<string?> AddAsync(string url, string savePath, string? name, CancellationToken ct = default)
        {
            await Task.Delay(5, ct);
            if (Gone) throw new ReleaseGoneException();
            if (Refuse) return null;
            var handle = url.Split("btih:")[^1];
            Torrents[handle] = BackendState.Downloading;
            Peak = Math.Max(Peak, Running);
            return handle;
        }
        public int Running => Torrents.Values.Count(s => s == BackendState.Downloading);
        public Task<BackendStatus?> GetStatusAsync(string h, CancellationToken ct = default) =>
            Task.FromResult(Torrents.TryGetValue(h, out var s) ? new BackendStatus { Handle = h, State = s, ProgressPercent = 40 } : null);
        public Task<List<BackendStatus>> GetAllStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(Torrents.Select(t => new BackendStatus { Handle = t.Key, State = t.Value }).ToList());
        public Task PauseAsync(string h, CancellationToken ct = default) { Torrents[h] = BackendState.Paused; return Task.CompletedTask; }
        public Task ResumeAsync(string h, CancellationToken ct = default) { Torrents[h] = BackendState.Downloading; Peak = Math.Max(Peak, Running); return Task.CompletedTask; }
        public Task RemoveAsync(string h, bool deleteData, CancellationToken ct = default) { Torrents.TryRemove(h, out _); Removed.Add(h); return Task.CompletedTask; }
#pragma warning disable CS0067
        public event Action<BackendCompletionEvent>? DownloadCompleted;
#pragma warning restore CS0067
        public IDownloadBackend Active => this;
        public string ActiveBackendType => BackendType;
        public IReadOnlyList<IDownloadBackend> All => [this];
        public Task SetActiveAsync(string backend, CancellationToken ct = default) => Task.CompletedTask;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    public DownloadQueueTests()
    {
        _factory = new Factory(Path.Combine(_root, "t.db"));
        using var db = _factory.CreateDbContext();
        db.Database.Migrate();
        db.AppConfigs.Add(new AppConfig { Key = "DownloadPath", Value = Path.Combine(_root, "dl") });
        db.Series.Add(new Series { Id = 1, MalId = 1, Title = "Show" });
        db.SaveChanges();
        _queue = new DownloadQueueManager(_engine, _factory, SeriesDetailSmokeTests.Stub<IMediator>.Create(), NullLogger<DownloadQueueManager>.Instance);
    }

    public void Dispose()
    {
        _queue.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private void Limit(int n)
    {
        using var db = _factory.CreateDbContext();
        if (db.AppConfigs.Find(DownloadQueueManager.MaxConcurrentKey) is { } row) row.Value = n.ToString();
        else db.AppConfigs.Add(new AppConfig { Key = DownloadQueueManager.MaxConcurrentKey, Value = n.ToString() });
        db.SaveChanges();
    }

    private Task<EnqueueOutcome> Add(int ep) => _queue.EnqueueAsync($"magnet:?xt=urn:btih:t{ep}", 1, ep, "Show", $"[Grp] Show - {ep:00}.mkv");

    private List<DownloadJob> Jobs() { using var db = _factory.CreateDbContext(); return db.DownloadJobs.AsNoTracking().OrderBy(j => j.EpisodeNumber).ToList(); }
    private DownloadJob Job(int ep) => Jobs().Single(j => j.EpisodeNumber == ep);

    [Fact]
    public async Task What_the_engine_lost_is_started_again_instead_of_sitting_there()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.DownloadJobs.Add(new DownloadJob { SeriesId = 1, EpisodeNumber = 1, RssTitle = "never handed over", DownloadLink = "magnet:?xt=urn:btih:t1", Status = JobStatus.Downloading, Backend = DownloadBackend.MonoTorrent });
            db.DownloadJobs.Add(new DownloadJob { SeriesId = 1, EpisodeNumber = 2, RssTitle = "unknown to the engine", DownloadLink = "magnet:?xt=urn:btih:t2", TorrentHash = "t2", Status = JobStatus.Downloading, Backend = DownloadBackend.MonoTorrent });
            db.SaveChanges();
        }
        await _queue.StartAsync();
        Assert.Equal(["t1", "t2"], _engine.Torrents.Keys.Order());
        Assert.All(Jobs(), j => Assert.Equal(JobStatus.Downloading, j.Status));
    }

    [Fact]
    public async Task Everything_added_at_once_still_keeps_to_the_limit()
    {
        var outcomes = await Task.WhenAll(Enumerable.Range(1, 12).Select(Add));

        Assert.Equal(DownloadQueueManager.DefaultMaxConcurrent, _engine.Peak);
        Assert.Equal(DownloadQueueManager.DefaultMaxConcurrent, outcomes.Count(o => o == EnqueueOutcome.Started));
        Assert.Equal(12 - DownloadQueueManager.DefaultMaxConcurrent, Jobs().Count(j => j.Status == JobStatus.Pending));
    }

    [Fact]
    public async Task Changing_the_limit_holds_or_starts_downloads_at_once()
    {
        for (var ep = 1; ep <= 6; ep++) await Add(ep);
        Limit(1);
        await _queue.BalanceAsync();
        Assert.Equal(1, _engine.Running);
        Assert.Equal(JobStatus.Downloading, Job(1).Status); // the first one in line keeps its slot
        Assert.Equal(40, Job(2).Progress);                  // and a held one remembers how far it was

        Limit(0);
        await _queue.BalanceAsync();
        Assert.Equal(6, _engine.Running);
    }

    [Fact]
    public async Task A_finished_download_makes_room_for_the_next_in_line()
    {
        for (var ep = 1; ep <= 5; ep++) await Add(ep);
        _engine.Torrents.TryRemove("t2", out _); // done; being filed
        await _queue.BalanceAsync();
        Assert.Equal(JobStatus.Downloading, Job(4).Status);
        Assert.Equal(JobStatus.Pending, Job(5).Status);
    }

    [Fact]
    public async Task A_restart_picks_up_only_as_many_as_the_limit()
    {
        Limit(0);
        for (var ep = 1; ep <= 6; ep++) await Add(ep);
        Limit(2);
        using (var db = _factory.CreateDbContext()) { db.AppConfigs.Add(new AppConfig { Key = DownloadQueueManager.LimitAdoptedKey, Value = "true" }); db.SaveChanges(); }
        await _queue.StartAsync();
        Assert.Equal(2, Jobs().Count(j => j.Status == JobStatus.Downloading));
    }

    [Fact]
    public async Task What_another_program_never_delivered_stops_counting_as_downloading()
    {
        await using (var db = _factory.CreateDbContext())
        {
            DownloadJob Job(string name, DownloadBackend by, int daysAgo) => new()
            {
                RssTitle = name, Backend = by, Status = JobStatus.Downloading, CreatedAt = DateTime.UtcNow.AddDays(-daysAgo), TorrentHash = name,
            };
            db.DownloadJobs.AddRange(Job("old", DownloadBackend.FDM, 40), Job("recent", DownloadBackend.FDM, 3), Job("ours", DownloadBackend.MonoTorrent, 40));
            await db.SaveChangesAsync();
        }
        _engine.Torrents["ours"] = BackendState.Downloading;

        await _queue.StartAsync();

        await using var after = _factory.CreateDbContext();
        var jobs = await after.DownloadJobs.ToDictionaryAsync(j => j.RssTitle);
        Assert.Equal(JobStatus.Failed, jobs["old"].Status);
        Assert.False(string.IsNullOrEmpty(jobs["old"].FailureReason));
        Assert.Equal(JobStatus.Downloading, jobs["recent"].Status);
        Assert.Equal(JobStatus.Downloading, jobs["ours"].Status);
    }

    [Fact]
    public async Task An_old_zero_nobody_chose_becomes_the_default_once()
    {
        Limit(0);
        await _queue.StartAsync();
        using (var db = _factory.CreateDbContext()) Assert.Equal(DownloadQueueManager.DefaultMaxConcurrent, await DownloadQueueManager.ReadLimitAsync(db));
        Limit(0);
        await _queue.StartAsync();
        using (var db = _factory.CreateDbContext()) Assert.Equal(0, await DownloadQueueManager.ReadLimitAsync(db));
    }

    [Fact]
    public async Task A_stalled_download_lets_the_next_one_go_first_but_only_if_someone_is_waiting()
    {
        for (var ep = 1; ep <= 3; ep++) await Add(ep);
        await _queue.StepAsideAsync("t1");
        Assert.Equal(JobStatus.Downloading, Job(1).Status);

        await Add(4);
        await _queue.StepAsideAsync("t1");
        Assert.Equal(JobStatus.Pending, Job(1).Status);
        Assert.Equal(JobStatus.Downloading, Job(4).Status);
        Assert.Equal(3, _engine.Running);
    }

    [Fact]
    public async Task A_paused_download_frees_its_slot_and_goes_first_when_resumed()
    {
        for (var ep = 1; ep <= 5; ep++) await Add(ep);
        await _queue.PauseAsync([Job(1).Id]);
        Assert.True(Job(1).IsPaused);
        Assert.Equal(JobStatus.Downloading, Job(4).Status);

        await _queue.ResumeAsync([Job(1).Id]);
        Assert.Equal(3, _engine.Running); // it waits for a slot instead of going past the limit
        _engine.Torrents.TryRemove("t2", out _);
        await _queue.BalanceAsync();
        Assert.Equal(JobStatus.Downloading, Job(1).Status);
        Assert.Equal(JobStatus.Pending, Job(5).Status);
    }

    [Fact]
    public async Task Move_to_top_puts_a_download_next_in_line()
    {
        for (var ep = 1; ep <= 6; ep++) await Add(ep);
        await _queue.MoveToTopAsync(Job(6).Id);
        _engine.Torrents.TryRemove("t1", out _);
        await _queue.BalanceAsync();
        Assert.Equal(JobStatus.Downloading, Job(6).Status);
        Assert.Equal(JobStatus.Pending, Job(4).Status);
    }

    [Fact]
    public async Task Deleting_everything_cancels_what_runs_and_the_feeds_leave_it_alone()
    {
        for (var ep = 1; ep <= 5; ep++) await Add(ep);
        await _queue.RemoveAsync(Jobs().Select(j => j.Id));
        Assert.Empty(Jobs());
        Assert.Empty(_engine.Torrents);
        using var db = _factory.CreateDbContext();
        var ledger = await EpisodeLedger.LoadAsync(db, db.Series.Single());
        Assert.True(ledger.Settled(5));
        Assert.False(ledger.Has(5));

        await Add(5); // asked for by hand again
        Assert.True((await EpisodeLedger.LoadAsync(db, db.Series.Single())).Has(5));
        Assert.Empty(db.SkippedDownloads.Where(s => s.EpisodeNumber == 5));
    }

    private void Put(params DownloadJob[] jobs)
    {
        using var db = _factory.CreateDbContext();
        db.DownloadJobs.AddRange(jobs);
        db.SaveChanges();
    }

    [Fact]
    public async Task Deleting_the_record_of_an_episode_you_had_does_not_bring_it_back()
    {
        // Filed into the vault: the show's progress never moved, so the record is all there is.
        Put(new DownloadJob { SeriesId = 1, EpisodeNumber = 4, Status = JobStatus.Completed, FinalFilePath = "vault" },
            new DownloadJob { SeriesId = 1, EpisodeNumber = 4, Status = JobStatus.Completed, FinalFilePath = "vault" });
        await _queue.RemoveAsync(Jobs().Select(j => j.Id));
        using var db = _factory.CreateDbContext();
        Assert.True((await EpisodeLedger.LoadAsync(db, db.Series.Single())).Settled(4));
        Assert.Single(db.SkippedDownloads);
    }

    [Fact]
    public async Task Removing_an_old_failure_leaves_the_finished_torrent_alone()
    {
        Put(new DownloadJob { SeriesId = 1, EpisodeNumber = 1, Status = JobStatus.Failed, TorrentHash = "same", Backend = DownloadBackend.MonoTorrent },
            new DownloadJob { SeriesId = 1, EpisodeNumber = 1, Status = JobStatus.Completed, TorrentHash = "same", Backend = DownloadBackend.MonoTorrent });
        await _queue.RemoveAsync(Jobs().Where(j => j.Status == JobStatus.Failed).Select(j => j.Id));
        Assert.Empty(_engine.Removed);
        Assert.Equal(JobStatus.Completed, Assert.Single(Jobs()).Status);
    }

    [Fact]
    public void Quick_clean_picks_what_is_over_and_no_longer_needed()
    {
        var now = DateTime.UtcNow;
        var here = Path.Combine(_root, "here.mkv");
        File.WriteAllText(here, "x");
        var gone = Path.Combine(_root, "gone.mkv");
        DownloadJob Made(int id, JobStatus status, int days, string? path = null, int ep = 0) =>
            new() { Id = id, SeriesId = 1, EpisodeNumber = ep, Status = status, CreatedAt = now.AddDays(-days), FinalFilePath = path };
        DownloadJob[] jobs =
        [
            Made(1, JobStatus.Completed, 2, here),
            Made(2, JobStatus.Completed, 5, here),
            Made(3, JobStatus.Completed, 1, gone),
            Made(4, JobStatus.Completed, 40, "vault"),
            Made(5, JobStatus.Completed, 3, "vault"),
            Made(6, JobStatus.Failed, 1, ep: 7),
            Made(7, JobStatus.Failed, 1, ep: 8), Made(8, JobStatus.Completed, 1, "vault", ep: 8),
            Made(9, JobStatus.Failed, 200),
            Made(10, JobStatus.Pending, 200), Made(11, JobStatus.Downloading, 200),
        ];
        jobs[9].IsPaused = true;

        var stale = DownloadRecords.FindStale(jobs, _root, now);
        Assert.Equal(new Dictionary<int, StaleReason>
        {
            [2] = StaleReason.ListedTwice, [3] = StaleReason.FileGone, [4] = StaleReason.OldFinish,
            [7] = StaleReason.Superseded, [9] = StaleReason.OldFailure,
        }, stale.OrderBy(s => s.Key).ToDictionary());

        // The library's drive dropped out: its files aren't gone, they can't be seen.
        Assert.DoesNotContain(3, DownloadRecords.FindStale(jobs, Path.Combine(_root, "unplugged"), now).Keys);
    }

    [Fact]
    public async Task A_download_that_cannot_start_says_why_and_can_be_retried()
    {
        _engine.Refuse = true;
        // The site may only be down for a minute: it stays in the queue and says when it's tried again.
        Assert.True((await Add(1)).Accepted);
        Assert.Equal(JobStatus.Pending, Job(1).Status);
        Assert.StartsWith("It couldn't be started. Trying again at", Job(1).FailureReason);

        // Not hammered: another look round in the same minute doesn't use a try up.
        for (var i = 0; i < 9; i++) await _queue.BalanceAsync();
        Assert.Equal(JobStatus.Pending, Job(1).Status);
        for (var i = 0; i < DownloadQueueManager.StartAgainAfter.Length; i++) { _queue.ForgetWaits(); await _queue.BalanceAsync(); }
        Assert.Equal(JobStatus.Failed, Job(1).Status);
        Assert.Contains("couldn't start it", Job(1).FailureReason);

        _engine.Refuse = false;
        await _queue.RetryAsync([Job(1).Id]);
        Assert.Equal(JobStatus.Downloading, Job(1).Status);
        Assert.Null(Job(1).FailureReason);
    }

    [Fact]
    public async Task Two_links_to_one_torrent_are_one_download()
    {
        await Add(1);
        var again = await _queue.EnqueueAsync("https://example.test/dl?x=btih:t1", 0, 0, "Other", "Other name");
        Assert.True(again.IsDuplicate);
        Assert.Single(Jobs());
    }

    [Fact]
    public async Task A_release_that_was_taken_down_says_so_and_another_one_can_follow_at_once()
    {
        _engine.Gone = true;
        Assert.Equal("this release was taken down", (await Add(5)).Reason);
        Assert.Equal((JobStatus.Failed, ReleaseGoneException.Reason), (Job(5).Status, Job(5).FailureReason));

        _engine.Gone = false;
        Assert.Equal(EnqueueOutcome.Started, await _queue.EnqueueAsync("magnet:?xt=urn:btih:other", 1, 5, "Show", "[Other] Show - 05.mkv"));
        Assert.Equal(JobStatus.Downloading, Job(5).Status); // in place of the dead one
    }

    [Fact]
    public async Task One_that_could_not_start_begins_by_itself_when_the_site_is_back()
    {
        _engine.Refuse = true;
        await Add(1);
        _engine.Refuse = false;
        _queue.ForgetWaits();
        await _queue.BalanceAsync();
        Assert.Equal((JobStatus.Downloading, null), (Job(1).Status, Job(1).FailureReason));
    }

    [Fact]
    public async Task Nothing_new_starts_on_a_full_drive()
    {
        long? free = 1;
        _queue.FreeSpace = _ => free;
        Assert.True((await Add(1)).Accepted);
        Assert.Equal(JobStatus.Pending, Job(1).Status);
        Assert.Contains("nearly full", Job(1).FailureReason);

        free = null; // a network folder doesn't say
        await _queue.BalanceAsync();
        Assert.Equal((JobStatus.Downloading, null), (Job(1).Status, Job(1).FailureReason));
    }

    [Fact]
    public async Task A_download_nobody_shares_any_more_is_replaced_and_keeps_its_place()
    {
        await Add(1);
        Assert.Null(await _queue.FindDeadAsync("t1", 40)); // it has only just begun
        using (var db = _factory.CreateDbContext())
        {
            db.DownloadJobs.Single().MovedAt = DateTime.UtcNow.AddDays(-2);
            db.SaveChanges();
        }
        Assert.NotNull(await _queue.FindDeadAsync("t1", 40));
        // Further than it ever was: somebody is sharing it after all.
        Assert.Null(await _queue.FindDeadAsync("t1", 55));

        await _queue.SwapAsync(Job(1).Id, "magnet:?xt=urn:btih:fresh", "[Other] Show - 01.mkv");
        var job = Assert.Single(Jobs());
        Assert.Equal(("fresh", JobStatus.Downloading, "[Other] Show - 01.mkv"), (job.TorrentHash, job.Status, job.RssTitle));
        Assert.Equal(["t1"], _engine.Removed);
        using var after = _factory.CreateDbContext();
        Assert.Empty(after.SkippedDownloads); // it wasn't the user who said no
    }

    // ── The ledger ─────────────────────────────────────────────────

    private static EpisodeLedger Ledger(int last, int? total, params (int Ep, JobStatus Status, string Title, int HoursAgo)[] jobs) =>
        EpisodeLedger.From(new Series { LastEpisodeNumber = last, TotalEpisodes = total },
            jobs.Select(j => new DownloadJob { EpisodeNumber = j.Ep, Status = j.Status, RssTitle = j.Title, CreatedAt = DateTime.UtcNow.AddHours(-j.HoursAgo) }),
            [], DateTime.UtcNow);

    [Fact]
    public void The_next_episode_is_the_one_after_what_is_already_downloading()
    {
        Assert.Equal(1152, Ledger(1151, null).Next);
        Assert.Equal(1154, Ledger(1151, null, (1152, JobStatus.Downloading, "", 0), (1153, JobStatus.Pending, "", 0)).Next);
        Assert.Equal(1, Ledger(-1, 12).Next);
        Assert.Equal(13, Ledger(0, 24, (0, JobStatus.Downloading, "[Grp] Show (01-12) [1080p]", 0)).Next);
    }

    [Fact]
    public void A_batch_on_its_way_covers_its_episodes()
    {
        Assert.True(Ledger(0, 12, (0, JobStatus.Downloading, "[Grp] Show S2 (BD 1080p)", 0)).Has(1));
        var part = Ledger(0, 24, (0, JobStatus.Pending, "[Grp] Show S2 - 01 ~ 12 [1080p]", 0));
        Assert.True(part.Has(12));
        Assert.False(part.Has(13));
        // Counted straight through from season 1: its numbers aren't ours, so it covers the season.
        Assert.True(Ledger(0, 12, (0, JobStatus.Pending, "[Grp] Show (13-24)", 0)).Has(3));
        Assert.True(Ledger(0, 12, (0, JobStatus.Pending, "[Grp] Show (2019-2021) [BD]", 0)).Has(3));
        Assert.False(Ledger(0, 12, (0, JobStatus.Completed, "[Grp] Show S2 (BD)", 0)).Has(3)); // done: its files say
    }

    [Fact]
    public void A_failed_download_rests_before_the_feeds_try_again()
    {
        Assert.True(Ledger(0, 12, (3, JobStatus.Failed, "", 1)).Settled(3));
        Assert.False(Ledger(0, 12, (3, JobStatus.Failed, "", 9)).Settled(3));
    }
}
