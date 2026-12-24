using Microsoft.EntityFrameworkCore;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Library;

/// <summary>What has been watched of one season.</summary>
/// <param name="Seen">Episodes watched to the end.</param>
/// <param name="Started">The episode left in the middle, when that was the last thing done here.</param>
public sealed record WatchState(IReadOnlySet<int> Seen, int? Started, DateTime LastAt)
{
    public static readonly WatchState None = new(new HashSet<int>(), null, DateTime.MinValue);

    /// <summary>
    /// The episode to watch now: the one left in the middle, else the one after the last one watched.
    /// Null when that's past the end.
    /// </summary>
    public int? Next(int? total)
    {
        if (Started is { } open) return open;
        // After the furthest one, not the first gap: someone who starts at episode 5 isn't sent back to 1.
        var next = Seen.Count == 0 ? 1 : Seen.Max() + 1;
        return total is > 0 && next > total ? null : next;
    }

    public int Left(int? total) => total is > 0 and var n ? Math.Max(0, n - Seen.Count(e => e >= 1 && e <= n)) : 0;
}

/// <summary>Where someone is in a show: which season, and which of its episodes to watch now.</summary>
public sealed record WatchPlace(Series Season, int Episode, bool IsStarted);

/// <summary>
/// What has been watched, kept apart from what has been downloaded. The app used to have one number for
/// both (<see cref="Series.LastEpisodeNumber"/>): every download marked its episode as watched, and
/// nothing noticed an episode actually being played.
/// </summary>
public static class WatchProgress
{
    /// <summary>Past this much of an episode, only its ending is left.</summary>
    public const double SeenAt = 0.88;

    /// <summary>Notes that an episode was begun, or watched to the end. One row per episode; the latest wins.</summary>
    public static async Task RecordAsync(AppDbContext db, int seriesId, int episode, bool seen, DateTime? at = null, CancellationToken ct = default)
    {
        if (seriesId <= 0 || episode <= 0) return;
        var rows = await db.WatchHistory
            .Where(w => w.SeriesId == seriesId && (w.Source == WatchSource.Started || w.Source == WatchSource.Seen)
                        && (w.EpisodeNumber == episode || w.Source == WatchSource.Started))
            .ToListAsync(ct);

        // Only one episode of a season is ever open: starting another gives up on the one before.
        db.WatchHistory.RemoveRange(rows.Where(w => w.Source == WatchSource.Started && (w.EpisodeNumber != episode || seen)));
        var source = seen ? WatchSource.Seen : WatchSource.Started;
        var row = rows.FirstOrDefault(w => w.EpisodeNumber == episode && w.Source == source);
        if (row == null) db.WatchHistory.Add(row = new WatchHistoryEntry { SeriesId = seriesId, EpisodeNumber = episode, Source = source });
        row.WatchedAt = at ?? DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>"I've watched up to here": this episode and everything before it.</summary>
    public static async Task SeenUpToAsync(AppDbContext db, int seriesId, int episode, CancellationToken ct = default)
    {
        var have = await db.WatchHistory.Where(w => w.SeriesId == seriesId && w.Source == WatchSource.Seen).Select(w => w.EpisodeNumber).ToListAsync(ct);
        var now = DateTime.UtcNow;
        db.WatchHistory.AddRange(Enumerable.Range(1, episode).Except(have)
            .Select(e => new WatchHistoryEntry { SeriesId = seriesId, EpisodeNumber = e, Source = WatchSource.Seen, WatchedAt = now }));
        db.WatchHistory.RemoveRange(db.WatchHistory.Where(w => w.SeriesId == seriesId && w.Source == WatchSource.Started && w.EpisodeNumber <= episode));
        await db.SaveChangesAsync(ct);
    }

    public static async Task NotSeenAsync(AppDbContext db, int seriesId, int episode, CancellationToken ct = default)
    {
        db.WatchHistory.RemoveRange(db.WatchHistory.Where(w =>
            w.SeriesId == seriesId && w.EpisodeNumber == episode && (w.Source == WatchSource.Seen || w.Source == WatchSource.Started)));
        await db.SaveChangesAsync(ct);
    }

    public static async Task<IReadOnlyDictionary<int, WatchState>> LoadAsync(AppDbContext db, CancellationToken ct = default) =>
        (await db.WatchHistory.AsNoTracking()
            .Where(w => w.Source == WatchSource.Seen || w.Source == WatchSource.Started)
            .Select(w => new { w.SeriesId, w.EpisodeNumber, w.Source, w.WatchedAt }).ToListAsync(ct))
        .GroupBy(w => w.SeriesId)
        .ToDictionary(g => g.Key, g =>
        {
            var last = g.Max(w => w.WatchedAt);
            var open = g.Where(w => w.Source == WatchSource.Started && w.WatchedAt == last).Select(w => (int?)w.EpisodeNumber).FirstOrDefault();
            return new WatchState(g.Where(w => w.Source == WatchSource.Seen).Select(w => w.EpisodeNumber).ToHashSet(), open, last);
        });

    /// <summary>
    /// Where someone is in a show, over all its seasons: in the season they last watched, or at the start
    /// of the one after it when that one is done. Null for a show never started, or watched to its end.
    /// </summary>
    /// <param name="seasons">Oldest first.</param>
    public static WatchPlace? PlaceIn(IReadOnlyList<Series> seasons, IReadOnlyDictionary<int, WatchState> states)
    {
        var at = -1;
        for (var i = 0; i < seasons.Count; i++)
            if (states.TryGetValue(seasons[i].Id, out var s) && (at < 0 || s.LastAt >= states[seasons[at].Id].LastAt)) at = i;
        if (at < 0) return null;

        for (var i = at; i < seasons.Count; i++)
        {
            var state = states.GetValueOrDefault(seasons[i].Id) ?? WatchState.None;
            if (state.Next(seasons[i].TotalEpisodes) is { } episode)
                return new WatchPlace(seasons[i], episode, state.Started == episode);
        }
        return null;
    }
}
