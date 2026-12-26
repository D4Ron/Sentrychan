using MediatR;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Events;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Sentrychan.Core.Data;

namespace Sentrychan.Core.Services;

/// <summary>What happened to an enqueue request. <see cref="Reason"/> is user-facing.</summary>
public sealed record EnqueueOutcome(bool Accepted, bool IsDuplicate, string? Reason)
{
    public static readonly EnqueueOutcome Started = new(true, false, null);
    public static readonly EnqueueOutcome Queued  = new(true, false, "waiting for a free download slot");
    /// <summary>In the queue, and tried again by itself: the site or the program didn't answer just now.</summary>
    public static EnqueueOutcome Later(string reason) => new(true, false, reason);
    public static EnqueueOutcome Duplicate(string reason) => new(false, true, reason);
    public static EnqueueOutcome Failed(string reason)    => new(false, false, reason);
}

/// <summary>
/// Everything about downloads goes through here. Every trigger — feeds, the inbox, a picked release, the
/// Search page, an imported torrent, a retry — adds one <see cref="DownloadJob"/>, and
/// <see cref="BalanceAsync"/> is the only thing that decides which of them run.
///
/// A job is one of: waiting (Pending), waiting because the user paused it (Pending + IsPaused),
/// running (Downloading — it holds one of the <see cref="MaxConcurrentKey"/> slots), Completed or Failed.
/// The limit used to be checked by whoever was adding a download, one at a time and without waiting for
/// each other, so "Download all", a restart, an engine recovery and a resumed pause all went past it.
/// </summary>
public class DownloadQueueManager : IDisposable
{
    private readonly IDownloadBackendRouter _router;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMediator _mediator;
    private readonly ILogger<DownloadQueueManager> _logger;

    // One change to the queue at a time: who runs is decided from a count, and two decisions made
    // from the same count are how the limit was passed.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _timer;

    /// <summary>AppConfigs key — how many downloads run at once. 0 = no limit.</summary>
    public const string MaxConcurrentKey = "MaxConcurrentDownloads";

    /// <summary>
    /// Used until the user picks their own. No limit used to be the default, and nine torrents sharing
    /// one line each get too little to finish — most "stalled" reports looked like that.
    /// </summary>
    public const int DefaultMaxConcurrent = 3;

    /// <summary>Set once the old "0 unless you typed something" setting has been replaced by the default.</summary>
    internal const string LimitAdoptedKey = "MaxConcurrentAdopted";

    /// <summary>
    /// Waits before another try at starting a download. The site being down for a minute, or the line for
    /// an hour, used to fail it at once — and by the next look the feed had moved on.
    /// </summary>
    internal static readonly TimeSpan[] StartAgainAfter =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20), TimeSpan.FromHours(1), TimeSpan.FromHours(3)];

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (int Tries, DateTime NotBefore)> _startTries = new();
    internal void ForgetWaits() { foreach (var (id, t) in _startTries) _startTries[id] = (t.Tries, DateTime.MinValue); }

    /// <summary>With less than this left on the download drive nothing new is started.</summary>
    internal const long LeastFreeSpace = 2L * 1024 * 1024 * 1024;

    /// <summary>Free bytes where downloads go, or null when that can't be told. Replaced in tests.</summary>
    internal Func<string, long?> FreeSpace { get; set; } = path =>
    {
        try { return Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root && !root.StartsWith(@"\\") ? new DriveInfo(root).AvailableFreeSpace : null; }
        catch (Exception) { return null; }
    };

    /// <summary>The queue changed — something was added, started, held, finished or removed.</summary>
    public event Action? Changed;

    private readonly IVideoFileLocator? _locator;
    private readonly Vault.VaultService? _vault;
    private readonly IReleaseProviders? _releases;
    private readonly ISecretModeService? _secretMode;

    public DownloadQueueManager(
        IDownloadBackendRouter router,
        IDbContextFactory<AppDbContext> dbFactory,
        IMediator mediator,
        ILogger<DownloadQueueManager> logger,
        IVideoFileLocator? locator = null,
        Vault.VaultService? vault = null,
        IReleaseProviders? releases = null,
        ISecretModeService? secretMode = null)
    {
        _router = router;
        _dbFactory = dbFactory;
        _mediator = mediator;
        _logger = logger;
        _locator = locator;
        _vault = vault;
        _releases = releases;
        _secretMode = secretMode;
    }

    /// <summary>
    /// Whether a download belongs in the vault rather than the library: it comes from an adult
    /// feed (as the source pack classifies it), belongs to a series marked adult, or is a
    /// standalone download started in secret mode. Decided per download, not by the current
    /// mode alone — the RSS monitor keeps downloading ordinary episodes in secret mode too.
    /// </summary>
    private async Task<bool> IsPrivateAsync(AppDbContext db, string url, int seriesId, CancellationToken ct)
    {
        if (_vault == null) return false;
        if (_releases?.IsAdultFeed(url) == true) return true;
        if (seriesId > 0)
            return await db.Series.AnyAsync(s => s.Id == seriesId && s.IsCensored, ct);
        return _secretMode?.IsSecretModeActive == true;
    }

    public static async Task<int> ReadLimitAsync(AppDbContext db, CancellationToken ct = default)
    {
        var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == MaxConcurrentKey, ct);
        return row != null && int.TryParse(row.Value, out var n) && n >= 0 ? n : DefaultMaxConcurrent;
    }

    private IDownloadBackend BackendOf(DownloadJob job) =>
        _router.All.FirstOrDefault(b => b.BackendType == job.Backend.ToString()) ?? _router.Active;

    /// <summary>
    /// An external program (a download manager, the browser) runs its own queue and tells us nothing, so
    /// the limit doesn't apply to what's handed to it.
    /// </summary>
    private static bool TakesASlot(DownloadJob job) => job.Backend is DownloadBackend.MonoTorrent or DownloadBackend.QBittorrent;

    /// <summary>
    /// Why a download would be a duplicate, or null if it wouldn't. Checked in order:
    /// the same release already in flight, the same episode already in flight, and a
    /// healthy copy of the episode already in the library. A damaged copy doesn't count —
    /// replacing it is the point.
    /// </summary>
    public async Task<string?> FindDuplicateAsync(
        string url, int seriesId, int episodeNumber, string seriesTitle, string? rssTitle,
        bool allowExistingFile = false, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // Only transfers we can vouch for count as in flight. A job handed to an external
        // downloader (FDM / browser) stays "Downloading" forever as far as we know — rows
        // months old — and must not block that episode for good.
        var recent = DateTime.UtcNow.AddDays(-1);
        var open = db.DownloadJobs.Where(j =>
            (j.Status == JobStatus.Downloading || j.Status == JobStatus.Pending) &&
            (j.Backend == DownloadBackend.MonoTorrent || j.Backend == DownloadBackend.QBittorrent || j.CreatedAt > recent));

        if (await open.AnyAsync(j => j.DownloadLink == url ||
                                     (rssTitle != null && rssTitle != "" && j.ExpectedFileName == rssTitle), ct))
            return "that release is already downloading";

        // Episode 0 is a batch or an unnumbered release — nothing per-episode to compare.
        if (seriesId <= 0 || episodeNumber <= 0) return null;

        if (await open.AnyAsync(j => j.SeriesId == seriesId && j.EpisodeNumber == episodeNumber, ct))
            return $"episode {episodeNumber} is already downloading";

        return allowExistingFile ? null : await FindInLibraryAsync(seriesId, episodeNumber, seriesTitle, ct);
    }

    /// <summary>A healthy copy of the episode in the library, as a reason not to download it.</summary>
    private async Task<string?> FindInLibraryAsync(int seriesId, int episodeNumber, string seriesTitle, CancellationToken ct)
    {
        if (seriesId <= 0 || episodeNumber <= 0 || _locator == null) return null;
        var existing = await _locator.FindVideoFileAsync(seriesTitle, episodeNumber, ct);
        return existing != null && !await Task.Run(() => VideoIntegrity.LooksIncomplete(existing, ct), ct)
            ? $"episode {episodeNumber} is already in your library" : null;
    }

    /// <summary>
    /// Adds a download and starts it if there's a free slot.
    ///
    /// Refuses duplicates (see <see cref="FindDuplicateAsync"/>): an episode arriving on two
    /// feeds, a double click, or a batch re-queuing what's already there used to download
    /// twice. <paramref name="allowExistingFile"/> is for a deliberate replacement, such as
    /// picking a v2 of an episode you have. <paramref name="via"/>: another program than the usual one.
    /// </summary>
    public async Task<EnqueueOutcome> EnqueueAsync(
        string url,
        int seriesId,
        int episodeNumber,
        string seriesTitle,
        string rssTitle,
        CancellationToken ct = default,
        bool allowExistingFile = false,
        IDownloadBackend? via = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            _logger.LogWarning("Enqueue ignored — empty download link for {Title}", seriesTitle);
            return EnqueueOutcome.Failed("no download link");
        }
        if (InstanceGuard.Paused)
            return EnqueueOutcome.Failed(InstanceGuard.PausedMessage);

        // Looks at the library on disk, so it's done before taking the queue's turn.
        if (!allowExistingFile && await FindInLibraryAsync(seriesId, episodeNumber, seriesTitle, ct) is { } have)
            return Refuse(have);

        await _gate.WaitAsync(ct);
        try
        {
            if (await FindDuplicateAsync(url, seriesId, episodeNumber, seriesTitle, rssTitle, allowExistingFile: true, ct) is { } duplicate)
                return Refuse(duplicate);

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var expectedName = string.IsNullOrWhiteSpace(rssTitle) ? null : rssTitle;

            // Private downloads are registered (in the vault's encrypted index) BEFORE the backend
            // sees them, so even the engine's first log line already knows to hide the name.
            var isPrivate = await IsPrivateAsync(db, url, seriesId, ct);
            if (isPrivate) await _vault!.MarkPrivateAsync([url, expectedName], ct);
            var logTitle = Vault.Privacy.Name(seriesTitle, url, expectedName);

            // This try replaces the ones that failed before it, and overrules an earlier "no".
            if (seriesId > 0 && episodeNumber > 0)
            {
                await db.DownloadJobs.Where(j => j.SeriesId == seriesId && j.EpisodeNumber == episodeNumber && j.Status == JobStatus.Failed)
                    .ExecuteDeleteAsync(ct);
                await db.SkippedDownloads.Where(s => s.SeriesId == seriesId && s.EpisodeNumber == episodeNumber).ExecuteDeleteAsync(ct);
            }

            var job = new DownloadJob
            {
                // 0 = standalone (not in library) — store NULL, an FK to Series id 0
                // would violate the constraint and kill the insert.
                SeriesId         = seriesId > 0 ? seriesId : null,
                EpisodeNumber    = episodeNumber,
                DownloadLink     = url,
                RssTitle         = isPrivate ? Vault.Privacy.Placeholder : rssTitle ?? string.Empty,
                ExpectedFileName = expectedName,
                Backend          = Enum.TryParse<DownloadBackend>((via ?? _router.Active).BackendType, ignoreCase: true, out var be) ? be : DownloadBackend.SystemDefault,
                Status           = JobStatus.Pending,
                CreatedAt        = DateTime.UtcNow,
                QueuedAt         = DateTime.UtcNow,
            };
            db.DownloadJobs.Add(job);
            await db.SaveChangesAsync(ct);

            await BalanceLockedAsync(ct);

            await using var after = await _dbFactory.CreateDbContextAsync(ct);
            var now = await after.DownloadJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == job.Id, ct);
            switch (now?.Status)
            {
                case null:
                    return EnqueueOutcome.Duplicate("that release is already downloading");
                case JobStatus.Pending when now.FailureReason is { Length: > 0 } why:
                    return EnqueueOutcome.Later(why);
                case JobStatus.Pending:
                    _logger.LogInformation("Queued {Title} Ep {Ep} — it starts when a slot frees", logTitle, episodeNumber);
                    return EnqueueOutcome.Queued;
                case JobStatus.Failed:
                    // Surface start failures — the user shouldn't have to discover a dead
                    // job by checking the Downloads tab.
                    var gone = now.FailureReason == ReleaseGoneException.Reason;
                    await _mediator.Publish(new MonitorStatusEvent(
                        MonitorStatus.Error,
                        ErrorMessage: gone
                            ? $"{logTitle} Ep {episodeNumber}: {ReleaseGoneException.Reason}"
                            : $"Download failed to start: {logTitle} Ep {episodeNumber} via {(via ?? _router.Active).Name}"), ct);
                    return EnqueueOutcome.Failed(gone ? "this release was taken down" : $"{(via ?? _router.Active).Name} couldn't start it");
                default:
                    _logger.LogInformation("Started {Title} Ep {Ep} via {Backend}", logTitle, episodeNumber, (via ?? _router.Active).Name);
                    return EnqueueOutcome.Started;
            }
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }

        EnqueueOutcome Refuse(string reason)
        {
            _logger.LogInformation("Not downloading {Title} Ep {Ep} again — {Reason}", Vault.Privacy.Name(seriesTitle, url, rssTitle), episodeNumber, reason);
            return EnqueueOutcome.Duplicate(reason);
        }
    }

    // ── Who runs ───────────────────────────────────────────────────

    /// <summary>
    /// Makes the running downloads match the limit: starts waiting ones while there are free slots,
    /// and puts the newest running ones back in line when there are too many (the limit was lowered).
    /// </summary>
    public async Task BalanceAsync(CancellationToken ct = default)
    {
        if (InstanceGuard.Paused) return;
        await _gate.WaitAsync(ct);
        try { await BalanceLockedAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Balancing the download queue failed"); }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private async Task BalanceLockedAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var open = (await db.DownloadJobs
                .Where(j => j.Status == JobStatus.Pending || j.Status == JobStatus.Downloading)
                .ToListAsync(ct))
            .OrderBy(j => j.QueueOrder).ThenBy(j => j.Id).ToList();
        if (open.Count == 0) return;

        var limit = await ReadLimitAsync(db, ct);
        var running = open.Where(j => j.Status == JobStatus.Downloading && TakesASlot(j)).ToList();

        // A slot is only taken by something the engine is really working on: a row left behind by a
        // crash, or a download that has finished and is being filed, mustn't keep others waiting.
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var backend in running.Select(BackendOf).Distinct().ToList())
        {
            try
            {
                foreach (var s in await backend.GetAllStatusAsync(ct))
                    if (s.State is BackendState.Downloading or BackendState.Checking or BackendState.Queued) live.Add(s.Handle);
            }
            catch (Exception ex) { _logger.LogDebug(ex, "No status from {Backend}", backend.Name); }
        }
        running = running.Where(j => j.TorrentHash != null && live.Contains(j.TorrentHash)).ToList();

        if (limit > 0)
            foreach (var extra in running.Skip(limit).ToList())
            {
                await StopAsync(extra, ct);
                running.Remove(extra);
                _logger.LogInformation("Held {Title}: {Limit} download(s) at a time", Vault.Privacy.Name(extra.RssTitle, extra.TorrentHash), limit);
            }

        var savePath = await ResolveSavePathAsync(db, ct);
        var full = FreeSpace(savePath) is { } free && free < LeastFreeSpace;
        var now = DateTime.UtcNow;
        foreach (var job in open.Where(j => j is { Status: JobStatus.Pending, IsPaused: false }).Except(running).ToList())
        {
            if (ct.IsCancellationRequested) break;
            var slot = TakesASlot(job);
            if (!full && job.FailureReason == NoRoom) job.FailureReason = null;
            if (slot && limit > 0 && running.Count >= limit) continue;
            if (slot && full)
            {
                job.FailureReason = NoRoom;
                continue;
            }
            if (_startTries.TryGetValue(job.Id, out var before) && before.NotBefore > now) continue;

            string? handle = null;
            var reason = $"{BackendOf(job).Name} couldn't start it. The link may be dead, or the site didn't answer.";
            var isPrivate = _vault?.IsPrivateDownload(job.DownloadLink) == true;
            try { handle = await BackendOf(job).ReviveAsync(job, savePath, ct); }
            catch (ReleaseGoneException) { reason = ReleaseGoneException.Reason; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Backend} couldn't start {Title}", BackendOf(job).Name, Vault.Privacy.Name(job.RssTitle, job.DownloadLink));
            }

            // Different link, same torrent (a magnet and a .torrent for one release): the backend
            // hands back the transfer it already has. One row per transfer.
            if (handle != null && open.Any(o => o != job && o.TorrentHash != null && handle.Equals(o.TorrentHash, StringComparison.OrdinalIgnoreCase)
                    && o.Status is JobStatus.Downloading or JobStatus.Pending))
            {
                _logger.LogInformation("Dropped {Title} — the same torrent is already in the queue", Vault.Privacy.Name(job.RssTitle, handle));
                db.DownloadJobs.Remove(job);
                open.Remove(job);
                continue;
            }

            if (handle == null)
            {
                var tries = before.Tries + 1;
                // A release that's gone won't come back, and another program isn't asked twice.
                if (slot && reason != ReleaseGoneException.Reason && tries <= StartAgainAfter.Length)
                {
                    var at = DateTime.UtcNow + StartAgainAfter[tries - 1];
                    _startTries[job.Id] = (tries, at);
                    job.FailureReason = $"It couldn't be started. Trying again at {at.ToLocalTime():HH:mm}.";
                    continue;
                }
                _startTries.TryRemove(job.Id, out _);
                job.Status = JobStatus.Failed;
                job.FailureReason = reason;
                continue;
            }
            _startTries.TryRemove(job.Id, out _);
            if (isPrivate) await _vault!.MarkPrivateAsync([handle], ct);
            job.TorrentHash = handle;
            job.Status = JobStatus.Downloading;
            job.FailureReason = null;
            job.MovedAt ??= DateTime.UtcNow; // the time spent waiting in line isn't held against it
            if (slot) running.Add(job);
            // Saved as it goes: starting one can take seconds, and a crash halfway through must not
            // leave torrents running that the database doesn't know.
            await db.SaveChangesAsync(ct);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Takes a job out of its slot, keeping what it has. The caller saves.</summary>
    private async Task StopAsync(DownloadJob job, CancellationToken ct)
    {
        if (job.TorrentHash is { } handle)
        {
            var backend = BackendOf(job);
            try
            {
                if (await backend.GetStatusAsync(handle, ct) is { } status) NoteProgress(job, status.ProgressPercent);
                await backend.HoldAsync(handle, ct);
            }
            catch (Exception ex) { _logger.LogWarning("Couldn't hold a download: {Message}", ex.Message); }
        }
        job.Status = JobStatus.Pending;
    }

    /// <summary>
    /// A download that has got nowhere for a while. When others are waiting it gives up its slot and
    /// goes to the back of the line, so three dead torrents can't block thirty good ones; it gets
    /// another try, with fresh connections, when its turn comes round.
    /// </summary>
    public async Task StepAsideAsync(string handle, CancellationToken ct = default)
    {
        await ChangeAsync(async db =>
        {
            if (await ReadLimitAsync(db, ct) == 0) return;
            var job = await db.DownloadJobs.FirstOrDefaultAsync(j => j.TorrentHash == handle && j.Status == JobStatus.Downloading, ct);
            if (job == null || !await db.DownloadJobs.AnyAsync(j => j.Status == JobStatus.Pending && !j.IsPaused, ct)) return;
            await StopAsync(job, ct);
            job.QueuedAt = DateTime.UtcNow;
            _logger.LogInformation("{Title} isn't getting anywhere — letting the next one go first", Vault.Privacy.Name(job.RssTitle, handle));
        }, ct);
    }

    private const string NoRoom = "Waiting: the drive for downloads is nearly full.";

    private static void NoteProgress(DownloadJob job, double percent)
    {
        // A hash check starts over at 0 and climbs back: only getting further than ever before counts.
        if (percent > job.Progress + 0.05) job.MovedAt = DateTime.UtcNow;
        job.Progress = Math.Max(job.Progress, percent);
    }

    /// <summary>A download that hasn't got any further in this long, with nobody sharing it, is dead.</summary>
    public static readonly TimeSpan DeadAfter = TimeSpan.FromHours(24);

    /// <summary>
    /// The episode a stalled download is for, once it has been stuck for so long that another release should
    /// be looked for; null while there's still hope, or when it isn't one episode of a library show.
    /// </summary>
    public async Task<DownloadJob?> FindDeadAsync(string handle, double percent, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var job = await db.DownloadJobs.Include(j => j.Series)
            .FirstOrDefaultAsync(j => j.TorrentHash == handle && (j.Status == JobStatus.Downloading || j.Status == JobStatus.Pending), ct);
        if (job == null) return null;
        NoteProgress(job, percent);
        await db.SaveChangesAsync(ct);
        return job is { Series: not null, EpisodeNumber: > 0, IsPaused: false } && DateTime.UtcNow - (job.MovedAt ?? job.CreatedAt) > DeadAfter ? job : null;
    }

    /// <summary>Another release takes the place of a dead one, at its place in the queue.</summary>
    public Task SwapAsync(int jobId, string link, string title, CancellationToken ct = default) => ChangeAsync(async db =>
    {
        if (await db.DownloadJobs.FirstOrDefaultAsync(j => j.Id == jobId && (j.Status == JobStatus.Downloading || j.Status == JobStatus.Pending), ct) is not { } job) return;
        if (job.TorrentHash is { } handle)
        {
            try { await BackendOf(job).RemoveAsync(handle, deleteData: true, ct); }
            catch (Exception ex) { _logger.LogWarning("Couldn't cancel a dead download: {Message}", ex.Message); }
        }
        var isPrivate = _vault?.IsPrivateDownload(job.DownloadLink) == true;
        if (isPrivate) await _vault!.MarkPrivateAsync([link, title], ct);
        (job.DownloadLink, job.RssTitle, job.ExpectedFileName) = (link, isPrivate ? Vault.Privacy.Placeholder : title, title);
        (job.TorrentHash, job.Status, job.FailureReason, job.Progress, job.MovedAt) = (null, JobStatus.Pending, null, 0, DateTime.UtcNow);
        _startTries.TryRemove(job.Id, out _);
        _logger.LogInformation("Nobody shares the old release any more — taking {Title} instead", Vault.Privacy.Name(title, link));
    }, ct);

    /// <summary>The engine gave a download up.</summary>
    public Task FailAsync(string handle, string reason, CancellationToken ct = default) => ChangeAsync(db =>
        db.DownloadJobs.Where(j => j.TorrentHash == handle && j.Status == JobStatus.Downloading)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Failed).SetProperty(j => j.FailureReason, reason), ct), ct);

    // ── What the user does ─────────────────────────────────────────

    public Task PauseAsync(IEnumerable<int> ids, CancellationToken ct = default) => ChangeAsync(async db =>
    {
        foreach (var job in await OpenJobsAsync(db, ids, ct))
        {
            if (job.Status == JobStatus.Downloading) await StopAsync(job, ct);
            job.IsPaused = true;
        }
    }, ct);

    /// <summary>Resumed downloads go to the front: asking for one to go on means now.</summary>
    public Task ResumeAsync(IEnumerable<int> ids, CancellationToken ct = default) => ChangeAsync(async db =>
    {
        var jobs = (await OpenJobsAsync(db, ids, ct)).Where(j => j.IsPaused).ToList();
        foreach (var job in jobs) { job.IsPaused = false; job.MovedAt = DateTime.UtcNow; _startTries.TryRemove(job.Id, out _); }
        await ToFrontAsync(db, jobs, ct);
    }, ct);

    /// <summary>Next in line; it starts when a slot frees.</summary>
    public Task MoveToTopAsync(int id, CancellationToken ct = default) => ChangeAsync(async db =>
        await ToFrontAsync(db, await OpenJobsAsync(db, [id], ct), ct), ct);

    /// <summary>Tries failed downloads again, from whatever they had.</summary>
    public Task RetryAsync(IEnumerable<int> ids, CancellationToken ct = default) => ChangeAsync(async db =>
    {
        var wanted = ids.ToHashSet();
        foreach (var job in await db.DownloadJobs.Where(j => wanted.Contains(j.Id) && j.Status == JobStatus.Failed).ToListAsync(ct))
        {
            job.Status = JobStatus.Pending;
            job.IsPaused = false;
            job.FailureReason = null;
            job.MovedAt = DateTime.UtcNow;
            _startTries.TryRemove(job.Id, out _);
            job.QueuedAt = DateTime.UtcNow;
            if (Enum.TryParse<DownloadBackend>(_router.Active.BackendType, true, out var backend)) job.Backend = backend;
        }
    }, ct);

    /// <summary>
    /// Takes downloads off the list. An unfinished one is cancelled and its partial files deleted;
    /// finished episodes stay where they were filed. An episode cancelled here isn't fetched again by
    /// the feeds — it can still be picked by hand.
    /// </summary>
    public Task RemoveAsync(IEnumerable<int> ids, CancellationToken ct = default) => ChangeAsync(async db =>
    {
        var wanted = ids.ToHashSet();
        var all = await db.DownloadJobs.ToListAsync(ct);
        var jobs = all.Where(j => wanted.Contains(j.Id)).ToList();
        var left = all.Where(j => !wanted.Contains(j.Id) && j is { SeriesId: not null, Status: not JobStatus.Failed })
            .Select(j => (j.SeriesId!.Value, j.EpisodeNumber)).ToHashSet();
        var noted = new HashSet<(int, int)>();
        foreach (var job in jobs)
        {
            var unfinished = job.Status != JobStatus.Completed;
            // Another row can be the same torrent (a repair of an episode that's listed as done). A failure
            // whose torrent did finish later has nothing left to cancel: those files aren't its own any more.
            if (unfinished && job.TorrentHash is { } handle &&
                !(job.Status == JobStatus.Failed && all.Any(j => j.TorrentHash == handle && j.Status == JobStatus.Completed)) &&
                !await db.DownloadJobs.AnyAsync(j => j.TorrentHash == handle && !wanted.Contains(j.Id) && j.Status != JobStatus.Completed, ct))
            {
                try { await BackendOf(job).RemoveAsync(handle, deleteData: true, ct); }
                catch (Exception ex) { _logger.LogWarning("Couldn't cancel a download in {Backend}: {Message}", job.Backend, ex.Message); }
            }
            if (job is { Status: JobStatus.Pending or JobStatus.Downloading, SeriesId: { } series, EpisodeNumber: > 0 } && noted.Add((series, job.EpisodeNumber)) &&
                !await db.SkippedDownloads.AnyAsync(s => s.SeriesId == series && s.EpisodeNumber == job.EpisodeNumber, ct))
                db.SkippedDownloads.Add(new SkippedDownload { SeriesId = series, EpisodeNumber = job.EpisodeNumber, IsPermanent = true });
            // The record of a finished one can be all that says the episode was had: what goes to the vault
            // doesn't move the show's progress. Without it the feeds would fetch the episode again.
            if (job is { Status: JobStatus.Completed, SeriesId: { } show, EpisodeNumber: > 0 } &&
                await db.Series.AnyAsync(s => s.Id == show && s.LastEpisodeNumber < job.EpisodeNumber, ct) &&
                !left.Contains((show, job.EpisodeNumber)) && noted.Add((show, job.EpisodeNumber)) &&
                !await db.SkippedDownloads.AnyAsync(s => s.SeriesId == show && s.EpisodeNumber == job.EpisodeNumber, ct))
                db.SkippedDownloads.Add(new SkippedDownload { SeriesId = show, EpisodeNumber = job.EpisodeNumber, IsPermanent = true });
            db.DownloadJobs.Remove(job);
        }
    }, ct);

    private static async Task<List<DownloadJob>> OpenJobsAsync(AppDbContext db, IEnumerable<int> ids, CancellationToken ct)
    {
        var wanted = ids.ToHashSet();
        return (await db.DownloadJobs.Where(j => j.Status == JobStatus.Pending || j.Status == JobStatus.Downloading).ToListAsync(ct))
            .Where(j => wanted.Contains(j.Id)).ToList();
    }

    private static async Task ToFrontAsync(AppDbContext db, IReadOnlyCollection<DownloadJob> jobs, CancellationToken ct)
    {
        if (jobs.Count == 0) return;
        var others = (await db.DownloadJobs.Where(j => j.Status == JobStatus.Pending).ToListAsync(ct)).Except(jobs).ToList();
        var first = others.Select(j => j.QueueOrder).DefaultIfEmpty(DateTime.UtcNow).Min();
        var i = jobs.Count;
        foreach (var job in jobs.OrderBy(j => j.QueueOrder)) job.QueuedAt = first.AddMilliseconds(-i--);
    }

    /// <summary>A change to the queue, made in turn, followed by working out who runs now.</summary>
    private async Task ChangeAsync(Func<AppDbContext, Task> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                await change(db);
                await db.SaveChangesAsync(ct);
            }
            if (!InstanceGuard.Paused) await BalanceLockedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Changing the download queue failed"); }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    // ── Startup ────────────────────────────────────────────────────

    /// <summary>
    /// Picks up where the last run left off. Only as many as the limit allows go back into the engine;
    /// all of them used to, whatever the setting said.
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                await AdoptDefaultLimitAsync(db, ct);
                var limit = await ReadLimitAsync(db, ct);
                var started = await db.DownloadJobs.Where(j => j.Status == JobStatus.Downloading).ToListAsync(ct);
                // Marked as running but never handed over (the app was closed in between): these sat in
                // the list as "downloading" for good.
                foreach (var lost in started.Where(j => TakesASlot(j) && j.TorrentHash == null)) lost.Status = JobStatus.Pending;
                // Another program never says it gave up: what it hasn't delivered in a month counted as
                // "downloading" for good, 58 of them in one library.
                foreach (var gone in started.Where(j => !TakesASlot(j) && DateTime.UtcNow - j.CreatedAt > OtherProgramWait))
                {
                    gone.Status = JobStatus.Failed;
                    gone.FailureReason = "Handed to another download program, and it never arrived.";
                }
                var running = started
                    .Where(j => TakesASlot(j) && j.TorrentHash != null).OrderBy(j => j.QueueOrder).ToList();
                if (limit > 0) foreach (var extra in running.Skip(limit)) extra.Status = JobStatus.Pending;
                await db.SaveChangesAsync(ct);
            }
            foreach (var backend in _router.All)
            {
                try { await backend.RestoreAsync(ct); }
                catch (Exception ex) { _logger.LogError(ex, "{Backend} couldn't pick up its downloads", backend.Name); }
            }
            await RequeueUnknownAsync(ct);
            await BalanceLockedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Starting the download queue failed"); }
        finally { _gate.Release(); }
        Changed?.Invoke();

        // Every change balances the queue itself; this catches what nothing announces (a torrent
        // removed in qBittorrent's own window).
        _timer ??= new Timer(_ => _ = BalanceAsync(), null, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(45));
    }

    /// <summary>
    /// What the built-in engine couldn't take back (its saved state is gone, the link no longer answers)
    /// goes through the queue again, which starts it afresh or says why it can't.
    /// </summary>
    private async Task RequeueUnknownAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var jobs = await db.DownloadJobs.Where(j => j.Status == JobStatus.Downloading && j.Backend == DownloadBackend.MonoTorrent).ToListAsync(ct);
        if (jobs.Count == 0) return;
        var known = (await BackendOf(jobs[0]).GetAllStatusAsync(ct)).Select(s => s.Handle).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs.Where(j => j.TorrentHash == null || !known.Contains(j.TorrentHash))) job.Status = JobStatus.Pending;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Saving Settings used to write "0" for a limit nobody had chosen, so an old 0 says nothing. It
    /// becomes the default once; a 0 set after that is the user's own.
    /// </summary>
    private static async Task AdoptDefaultLimitAsync(AppDbContext db, CancellationToken ct)
    {
        if (await db.AppConfigs.AnyAsync(c => c.Key == LimitAdoptedKey, ct)) return;
        db.AppConfigs.Add(new AppConfig { Key = LimitAdoptedKey, Value = "true" });
        var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == MaxConcurrentKey, ct);
        if (row?.Value is "0" or "") row.Value = DefaultMaxConcurrent.ToString();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>How long a download handed to another program may take before it's given up on.</summary>
    internal static readonly TimeSpan OtherProgramWait = TimeSpan.FromDays(30);

    public void Dispose() => _timer?.Dispose();

    /// <summary>Downloads land in the configured staging folder; the pipeline moves them to the library.</summary>
    private static async Task<string> ResolveSavePathAsync(AppDbContext db, CancellationToken ct)
    {
        var savePath = (await db.AppConfigs
            .FirstOrDefaultAsync(c => c.Key == "DownloadPath", ct))?.Value;
        if (string.IsNullOrWhiteSpace(savePath))
            savePath = Path.Combine(Path.GetTempPath(), "Sentrychan");
        try { Directory.CreateDirectory(savePath); } catch { /* best effort */ }
        return savePath;
    }
}
