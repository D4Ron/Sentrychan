using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Party;

public enum PlannedState
{
    Here,
    /// <summary>In the queue or downloading.</summary>
    Coming,
    /// <summary>It hasn't been shown yet.</summary>
    NotOut,
    /// <summary>Out, but no release was found so far. It's looked for again.</summary>
    NotFound,
    /// <summary>Missing, and nothing gets it: that's switched off, or there's no source to search.</summary>
    Missing,
}

public sealed record PlannedEpisode(int Number, PlannedState State, double Percent = 0, DateTime? AirsAt = null);

/// <summary>
/// Gets everything ready for a planned party: finds each episode on this computer, downloads what's
/// missing, the host's release if it can be had, and says in time when something won't be there.
/// </summary>
public class PartyPlanner(
    IDbContextFactory<AppDbContext> dbFactory, IVideoFileLocator locator, DownloadQueueManager queue, EpisodeFinder finder,
    ISeriesService series, ITitleResolverService titles, ILogger<PartyPlanner> logger) : BackgroundService
{
    /// <summary>How long a plan stays after its start: an evening runs late.</summary>
    private static readonly TimeSpan Lasts = TimeSpan.FromHours(8);
    /// <summary>From here on the host can open the room, and downloads for it go first.</summary>
    public static readonly TimeSpan DoorsOpen = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Hurry = TimeSpan.FromHours(6);
    private static readonly TimeSpan WarnAhead = TimeSpan.FromHours(3);
    private static readonly TimeSpan RemindAhead = TimeSpan.FromMinutes(15);

    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;
    /// <summary>Asks for a show's dates right after it was added for a party.</summary>
    public Func<int, Task>? RefreshShow { get; set; }

    /// <summary>Something about a plan changed. Raised on any thread.</summary>
    public event Action? Changed;
    /// <summary>The user should hear this about a plan.</summary>
    public event Action<PartyPlan, PlanNotice>? Notice;

    private readonly ConcurrentDictionary<int, IReadOnlyList<PlannedEpisode>> _states = new();
    private readonly ConcurrentDictionary<(string Plan, int Episode), (DateTime At, int Tries)> _searched = new();
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>Whether missing episodes can be got at all: that takes a source that can be searched.</summary>
    public bool CanFetch => finder.CanSearch;

    public IReadOnlyList<PlannedEpisode> EpisodesOf(PartyPlan plan) =>
        _states.GetValueOrDefault(plan.Id) ?? [];

    // ── Plans ──────────────────────────────────────────────────────

    public async Task<List<PartyPlan>> ListAsync(bool isPrivate, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.PartyPlans.AsNoTracking().Where(p => p.State == PartyPlanState.Open && p.IsPrivate == isPrivate)
            .OrderBy(p => p.StartsAt).ToListAsync(ct);
    }

    /// <summary>A party of mine. Give it a plan id to change one.</summary>
    public async Task<PartyPlan> SaveAsync(PartyPlan plan, CancellationToken ct = default)
    {
        plan.IsMine = true;
        plan.StartsAt = DateTime.SpecifyKind(plan.StartsAt, DateTimeKind.Utc);
        plan.LastEpisode = Math.Clamp(plan.LastEpisode, plan.FirstEpisode, plan.FirstEpisode + PartyInvite.MostEpisodes - 1);
        if (plan.PlanId.Length == 0) plan.PlanId = Guid.NewGuid().ToString("N")[..16];
        if (plan.Code.Length == 0) plan.Code = PartyCode.NewOnline().ToString();
        return await StoreAsync(plan, ct);
    }

    /// <summary>Someone's invitation. The same plan sent again brings its changes.</summary>
    /// <returns>Null when it was called off, or is one of my own.</returns>
    public async Task<PartyPlan?> AcceptAsync(PartyInvite invite, bool fetch, bool isPrivate, CancellationToken ct = default)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var known = await db.PartyPlans.AsNoTracking().FirstOrDefaultAsync(p => p.PlanId == invite.PlanId, ct);
            if (known?.IsMine == true) return null;
            if (invite.Off)
            {
                if (known != null) await EndAsync(known, PartyPlanState.Cancelled, ct);
                return null;
            }
        }
        return await StoreAsync(new PartyPlan
        {
            PlanId = invite.PlanId, Code = invite.Code, HostName = invite.Host, Title = invite.Title, MalId = invite.MalId,
            FirstEpisode = invite.First, LastEpisode = invite.Last, StartsAt = invite.StartsAt, Release = invite.Release,
            Fetch = fetch, IsPrivate = isPrivate,
        }, ct);
    }

    private async Task<PartyPlan> StoreAsync(PartyPlan plan, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.PartyPlans.FirstOrDefaultAsync(p => p.PlanId == plan.PlanId, ct) is { } known)
        {
            // Another evening, or other episodes: what was said about the old ones is said again.
            if (known.StartsAt != plan.StartsAt || known.FirstEpisode != plan.FirstEpisode || known.LastEpisode != plan.LastEpisode) known.Told = PlanNotice.None;
            (known.HostName, known.Title, known.MalId, known.FirstEpisode, known.LastEpisode) = (plan.HostName, plan.Title, plan.MalId, plan.FirstEpisode, plan.LastEpisode);
            (known.StartsAt, known.Release, known.Fetch, known.State, known.Code) = (plan.StartsAt, plan.Release, plan.Fetch, PartyPlanState.Open, plan.Code);
            plan = known;
        }
        else
        {
            plan.CreatedAt = Now();
            db.PartyPlans.Add(plan);
        }
        await db.SaveChangesAsync(ct);
        foreach (var key in _searched.Keys.Where(k => k.Plan == plan.PlanId).ToList()) _searched.TryRemove(key, out _);
        Changed?.Invoke();
        _ = Task.Run(() => CheckAsync(CancellationToken.None), CancellationToken.None);
        return plan;
    }

    public Task CancelAsync(PartyPlan plan, CancellationToken ct = default) => EndAsync(plan, PartyPlanState.Cancelled, ct);
    /// <summary>It took place.</summary>
    public Task CloseAsync(PartyPlan plan, CancellationToken ct = default) => EndAsync(plan, PartyPlanState.Over, ct);

    private async Task EndAsync(PartyPlan plan, PartyPlanState state, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.PartyPlans.Where(p => p.PlanId == plan.PlanId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, state), ct);
        plan.State = state;
        _states.TryRemove(plan.Id, out _);
        Changed?.Invoke();
    }

    public async Task SetFetchAsync(PartyPlan plan, bool fetch, CancellationToken ct = default)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            await db.PartyPlans.Where(p => p.PlanId == plan.PlanId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Fetch, fetch), ct);
        _ = Task.Run(() => CheckAsync(CancellationToken.None), CancellationToken.None);
    }

    // ── Getting ready ──────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(40), stoppingToken); // the queue picks up its torrents first
            using var minute = new PeriodicTimer(TimeSpan.FromMinutes(1));
            var round = 0;
            do
            {
                try
                {
                    // Every five minutes, every minute when one is about to start. In between only the clock is looked at.
                    await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
                    var soon = Now() + TimeSpan.FromHours(1);
                    var any = await db.PartyPlans.AnyAsync(p => p.State == PartyPlanState.Open, stoppingToken);
                    if (any && (round % 5 == 0 || await db.PartyPlans.AnyAsync(p => p.State == PartyPlanState.Open && p.StartsAt < soon, stoppingToken)))
                        await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "[Party] Looking after the plans failed"); }
                round++;
            }
            while (await minute.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    public async Task CheckAsync(CancellationToken ct = default)
    {
        await _turn.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            foreach (var plan in await db.PartyPlans.Where(p => p.State == PartyPlanState.Open).OrderBy(p => p.StartsAt).ToListAsync(ct))
            {
                if (Now() > plan.StartsAt + Lasts)
                {
                    plan.State = PartyPlanState.Over;
                    _states.TryRemove(plan.Id, out _);
                    continue;
                }
                try { _states[plan.Id] = await CheckAsync(plan, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "[Party] Checking a planned party failed"); }
                Tell(plan);
            }
            await db.SaveChangesAsync(ct);
        }
        finally { _turn.Release(); }
        Changed?.Invoke();
    }

    private async Task<IReadOnlyList<PlannedEpisode>> CheckAsync(PartyPlan plan, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entry = plan.MalId > 0
            ? await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.MalId == plan.MalId, ct)
            : await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Title == plan.Title, ct);
        var files = await locator.FindVideoFilesAsync(entry?.Title ?? plan.Title, plan.LastEpisode, ct);
        var wanted = Enumerable.Range(plan.FirstEpisode, plan.LastEpisode - plan.FirstEpisode + 1).ToList();
        var jobs = entry == null ? [] : await db.DownloadJobs.AsNoTracking()
            .Where(j => j.SeriesId == entry.Id && (j.Status == JobStatus.Pending || j.Status == JobStatus.Downloading)).ToListAsync(ct);

        var canFetch = plan.Fetch && finder.CanSearch && !InstanceGuard.Paused;
        // A show that isn't in the library is added for its episodes to have a home, but not followed.
        if (entry == null && canFetch && plan.MalId > 0 && wanted.Any(e => !files.ContainsKey(e))) entry = await AddShowAsync(plan, ct);

        var result = new List<PlannedEpisode>();
        foreach (var ep in wanted)
        {
            // The download first: its half-finished file can already be seen in the folder.
            if (jobs.FirstOrDefault(j => j.EpisodeNumber == ep) is { } job)
            {
                if (plan.StartsAt - Now() < Hurry && job.Status == JobStatus.Pending && !job.IsPaused && !_searched.ContainsKey((plan.PlanId, -ep)))
                {
                    _searched[(plan.PlanId, -ep)] = (Now(), 0); // to the front once: after that the user's order counts
                    await queue.MoveToTopAsync(job.Id, ct);
                }
                result.Add(new(ep, PlannedState.Coming, job.Progress));
            }
            else if (files.ContainsKey(ep)) result.Add(new(ep, PlannedState.Here, 100));
            else if (entry != null && AirInfo.LastAired(entry, Now()) is { } aired && ep > aired) result.Add(new(ep, PlannedState.NotOut, 0, AirInfo.At(entry, ep)));
            else if (entry == null || !canFetch) result.Add(new(ep, PlannedState.Missing));
            // A batch on its way may well hold it; that one ends first.
            else if (jobs.Any(j => j.EpisodeNumber == 0)) result.Add(new(ep, PlannedState.Coming, jobs.First(j => j.EpisodeNumber == 0).Progress));
            else result.Add(new(ep, await FetchAsync(db, plan, entry, ep, ct) ? PlannedState.Coming : PlannedState.NotFound));
        }
        return result;
    }

    private async Task<Series?> AddShowAsync(PartyPlan plan, CancellationToken ct)
    {
        if (!titles.IsReady || titles.GetByMalId(plan.MalId) is not { } known) return null;
        var added = await series.AddAsync(new Series
        {
            MalId = known.MalId, Title = known.CanonicalTitle, OriginalTitle = known.CanonicalTitle, PosterPath = known.PictureUrl ?? "",
            TotalEpisodes = known.Episodes, Year = known.Year, MediaType = known.Type, AiringStatus = AiringStatusNormalizer.Normalize(known.Status),
            MonitoringState = MonitoringState.Paused, IsCensored = plan.IsPrivate, AddedAt = DateTime.UtcNow,
        }, known.PictureUrl, ct);
        if (added.Id > 0 && RefreshShow != null)
        {
            try { await RefreshShow(added.Id).WaitAsync(TimeSpan.FromSeconds(20), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "[Party] No dates for a new show yet"); }
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == added.Id, ct);
    }

    private async Task<bool> FetchAsync(AppDbContext db, PartyPlan plan, Series entry, int episode, CancellationToken ct)
    {
        var key = (plan.PlanId, episode);
        var before = _searched.GetValueOrDefault(key);
        var pause = plan.StartsAt - Now() < Hurry ? TimeSpan.FromMinutes(20) : TimeSpan.FromHours(Math.Min(1 << Math.Min(before.Tries, 3), 6));
        if (before.Tries > 0 && Now() - before.At < pause) return false;
        _searched[key] = (Now(), before.Tries + 1);

        async Task<string> Config(string name, string fallback) =>
            (await db.AppConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Key == name, ct))?.Value is { Length: > 0 } v ? v : fallback;
        var (groups, mode) = ReleaseGroupPolicy.For(entry, ReleaseGroupPolicy.SplitGroups(await Config(ReleaseGroupPolicy.GroupsKey, "")),
            ReleaseGroupPolicy.ParseMode(await Config(ReleaseGroupPolicy.ModeKey, "")));

        var found = await finder.FindAsync(entry, episode, await Config("QualityPreference", "1080p"), groups, ct);
        // The host's release first: with the same copy everyone sees the same picture at the same second.
        // The 12-hour wait for a preferred group doesn't apply; the evening has a date.
        var hosts = plan.Release is { Length: > 0 } r ? EpisodeFinder.GroupOf(r) : "Unknown";
        foreach (var release in found.Where(f => mode != GroupMode.Only || groups.Count == 0 || ReleaseGroupPolicy.IsPreferred(EpisodeFinder.GroupOf(f.Title), groups))
                     .OrderByDescending(f => SameName(f.Title, plan.Release)).ThenByDescending(f => hosts != "Unknown" && EpisodeFinder.GroupOf(f.Title).Equals(hosts, StringComparison.OrdinalIgnoreCase))
                     .ThenByDescending(f => f.Seeders > 0).Take(3))
        {
            var outcome = await queue.EnqueueAsync(release.DownloadLink, entry.Id, episode, entry.Title, release.Title, ct, allowExistingFile: true);
            if (outcome.Accepted || outcome.IsDuplicate) return true;
        }
        return false;
    }

    private static bool SameName(string a, string? b) =>
        b != null && Path.GetFileNameWithoutExtension(a + ".x").Replace(".mkv", "").Equals(b.Replace(".mkv", "").Replace(".mp4", ""), StringComparison.OrdinalIgnoreCase);

    // ── What to say ────────────────────────────────────────────────

    private void Tell(PartyPlan plan)
    {
        var left = plan.StartsAt - Now();
        var episodes = _states.GetValueOrDefault(plan.Id) ?? [];
        var ready = episodes.Count > 0 && episodes.All(e => e.State == PlannedState.Here);

        // One thing at a time, the most pressing first; the rest is then no news any more.
        if (left <= TimeSpan.Zero) Say(PlanNotice.Starting, left > TimeSpan.FromMinutes(-30));
        else if (left <= RemindAhead) Say(PlanNotice.Soon, true);
        else if (!ready && left <= WarnAhead && episodes.Count > 0) Say(PlanNotice.Missing, true);
        // A plan made for tonight with everything here already: the page says so, no need to announce it.
        else if (ready) Say(PlanNotice.Ready, Now() - plan.CreatedAt > TimeSpan.FromMinutes(1));

        void Say(PlanNotice notice, bool aloud)
        {
            if (plan.Told.HasFlag(notice)) return;
            plan.Told |= notice;
            if (aloud) Notice?.Invoke(plan, notice);
        }
    }
}
