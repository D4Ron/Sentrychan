using Sentrychan.Core.Models.Api;

namespace Sentrychan.Core.Interfaces;

/// <param name="Running">Shows still on air from earlier seasons; only asked for the season that's on now.</param>
/// <param name="IsComplete">false while more is on its way.</param>
public sealed record SeasonList(IReadOnlyList<AnimeResult> Shows, IReadOnlyList<AnimeResult> Running, DateTime FetchedUtc, bool IsComplete);

public interface IAnimeApiService
{
    Task<List<AnimeResult>> SearchAnimeAsync(string query, string? status = null,
        int limit = 12, CancellationToken ct = default);

    Task<AnimeResult?> GetAnimeByIdAsync(int malId,
        CancellationToken ct = default);

    Task<List<AnimeCharacter>> GetAnimeCharactersAsync(int malId,
        CancellationToken ct = default);

    Task<List<AnimeResult>> GetSeasonalAnimeAsync(int year, string season,
        CancellationToken ct = default);

    /// <summary>
    /// A season's shows, handed over as they come: what's stored at once, then the fresh list, the most
    /// popular first. <paramref name="onList"/> gets the whole list each time.
    /// </summary>
    /// <param name="refresh">Ask again even when what's stored is recent.</param>
    async Task LoadSeasonAsync(Models.AnimeSeason season, Action<SeasonList> onList, bool refresh = false, CancellationToken ct = default)
    {
        var shows = await GetSeasonalAnimeAsync(season.Year, season.Name, ct);
        onList(new SeasonList(shows, [], DateTime.UtcNow, IsComplete: true));
    }

    /// <summary>Anime broadcasting on a given weekday (Jikan /schedules). Lowercase day, e.g. "monday".</summary>
    Task<List<AnimeResult>> GetScheduleAsync(string day,
        CancellationToken ct = default);

    Task<List<AnimeResult>> GetAnimeRecommendationsAsync(int malId,
        CancellationToken ct = default);

    Task<string?> GetCachedImagePathAsync(string imageUrl,
        CancellationToken ct = default);

    Task<List<AnimeResult>> GetUserWatchingAsync(string username,
        CancellationToken ct = default);
}