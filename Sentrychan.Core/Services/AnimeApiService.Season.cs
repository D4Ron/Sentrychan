using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Models.Api;

namespace Sentrychan.Core.Services;

/// <summary>
/// A season's list, as fast as it can be shown: the stored copy whatever its age, else the names and
/// covers the title index already has, then AniList page by page. The page used to wait for all of it.
/// </summary>
public partial class AnimeApiService
{
    private readonly AniList.AniListCatalog? _catalog;

    // Airing times and episode counts move while a season is on; a finished one hardly changes.
    private static readonly TimeSpan LiveSeasonAge = TimeSpan.FromHours(3), OldSeasonAge = TimeSpan.FromDays(14);
    private static readonly TimeSpan SeasonKept = TimeSpan.FromDays(120);
    private const int MaxSeasonPages = 6;

    public async Task LoadSeasonAsync(AnimeSeason season, Action<SeasonList> onList, bool refresh = false, CancellationToken ct = default)
    {
        var now = DateTime.Now;
        var key = $"season2_{season.Year}_{season.Name}";

        if (!_memoryCache.TryGetValue(key, out SeasonList? stored) || stored == null)
            stored = await GetFromPersistentCacheAsync<SeasonList>(key, ct);
        if (stored is { Shows.Count: > 0 })
        {
            var recent = !refresh && DateTime.UtcNow - stored.FetchedUtc < (season.End > now ? LiveSeasonAge : OldSeasonAge);
            onList(stored with { IsComplete = recent });
            if (recent) return;
        }
        else if (FromCatalog(season) is { Count: > 0 } known)
        {
            stored = new SeasonList(known, [], DateTime.MinValue, false);
            onList(stored);
        }

        if (_aniList == null)
        {
            var plain = await GetSeasonalAnimeAsync(season.Year, season.Name, ct);
            onList(new SeasonList(plain, [], DateTime.UtcNow, true));
            return;
        }

        try
        {
            var shows = new List<AnimeResult>();
            for (var page = 1; page <= MaxSeasonPages; page++)
            {
                var (items, more) = await _aniList.Client.SeasonPageAsync(season.Year, season.Name, page, ct);
                shows.AddRange(items.Select(WithMalId));
                if (!more) break;
                onList(Merge(shows, stored));
            }

            List<AnimeResult> running = [];
            if (AnimeSeason.At(now) == season)
            {
                // Two weeks' grace: a season's early starters belong to it, not to the one before.
                var before = await _aniList.Client.RunningSinceBeforeAsync(season.Start.AddDays(-14), ct);
                var titles = shows.Select(s => s.Title).ToHashSet();
                running = [.. before.Select(WithMalId).Where(r => !titles.Contains(r.Title))];
            }

            var list = new SeasonList(shows, running, DateTime.UtcNow, true);
            if (shows.Count > 0)
            {
                _memoryCache.Set(key, list, MemoryCacheTtl);
                await SetPersistentCacheAsync(key, list, ct, SeasonKept);
            }
            onList(list);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("AniList season {Season} unavailable: {Message}", season.Title, ex.Message);
            if (stored != null) { onList(stored with { IsComplete = true }); return; }
            var fromMal = await GetSeasonalAnimeAsync(season.Year, season.Name, ct);
            if (fromMal.Count == 0) throw;
            onList(new SeasonList(fromMal, [], DateTime.UtcNow, true));
        }
    }

    // With a stored list on screen, only the fresh pages would make shows disappear for a moment.
    private static SeasonList Merge(List<AnimeResult> fresh, SeasonList? stored)
    {
        var have = fresh.Select(s => s.Title).ToHashSet();
        return new SeasonList([.. fresh, .. (stored?.Shows ?? []).Where(s => !have.Contains(s.Title))],
            stored?.Running ?? [], stored?.FetchedUtc ?? DateTime.UtcNow, false);
    }

    /// <summary>
    /// A show AniList can't be tied to a MyAnimeList id keeps the id 0: it belongs in the list, though it
    /// can't be followed yet.
    /// </summary>
    private AnimeResult WithMalId(AniList.AniListMedia m) =>
        AniList.AniListMapper.ToAnimeResult(m, _aniList!.MalIdFor(m) ?? 0, _aniList.MalIdFor);

    private List<AnimeResult> FromCatalog(AnimeSeason season) =>
        _aniList == null ? [] : (_catalog?.Items ?? [])
            .Where(m => m.SeasonYear == season.Year && string.Equals(m.Season, season.Name, StringComparison.OrdinalIgnoreCase) && m.Format != "MUSIC")
            .OrderByDescending(m => m.Popularity ?? 0)
            .Select(WithMalId)
            .ToList();
}
