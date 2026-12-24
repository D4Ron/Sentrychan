namespace Sentrychan.Core.Interfaces;

/// <summary>Structured fields extracted from a release/file name.</summary>
public record ParsedRelease(
    string Title,
    int? Episode,
    int Season,
    string? ReleaseGroup,
    string? Resolution,
    bool IsBatch)
{
    /// <summary>"Part 2", "Cour 2": which part of its season it says it is.</summary>
    public int? Part { get; init; }
    /// <summary>Only the part said a season: <see cref="Season"/> repeats it, and the season itself isn't stated.</summary>
    public bool SeasonIsPart { get; init; }

    /// <summary>Title with the season marker restored for display ("Mushoku Tensei · S2").</summary>
    public string DisplayTitle => Season > 1 ? $"{Title} S{Season}" : Title;
}

/// <summary>An anime entry resolved from the offline database.</summary>
public record ResolvedAnime(
    int MalId,
    string CanonicalTitle,
    int? Episodes,
    string? PictureUrl,
    string? ThumbnailUrl,
    int? Year,
    string? AnimeSeason,
    string? Status = null,    // FINISHED / ONGOING / UPCOMING
    string? Type = null);     // TV / MOVIE / OVA / ONA / SPECIAL

/// <summary>
/// Anime name recognition: parses release names into structured fields
/// (AnitomySharp) and maps titles to canonical anime entries using the
/// manami-project anime-offline-database (all synonyms, MAL ids, posters —
/// fully offline after the initial download), topped up from AniList for what came after it.
/// </summary>
public interface ITitleResolverService
{
    /// <summary>True once the offline database is downloaded, parsed and indexed.</summary>
    bool IsReady { get; }

    /// <summary>Download (or refresh) and index the offline database. Safe to call repeatedly.</summary>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>Tokenize a release/file name into structured fields. Works without the DB.</summary>
    ParsedRelease ParseRelease(string releaseName);

    /// <summary>
    /// Full resolution: parse the release name, then look the title up in the
    /// offline database (exact synonym match first, fuzzy fallback).
    /// Returns null when nothing matches confidently.
    /// </summary>
    ResolvedAnime? ResolveRelease(string releaseName);

    /// <summary>Look up an already-clean title. Null when nothing matches confidently.</summary>
    ResolvedAnime? ResolveTitle(string title, int season = 1);

    /// <summary>The offline database's entry for a MAL id — year and type for library naming. Null when unknown or not ready.</summary>
    ResolvedAnime? GetByMalId(int malId) => null;

    /// <summary>
    /// The show <paramref name="malId"/> belongs to, as MAL splits it: every TV/ONA entry sharing its
    /// base title (cours, parts and seasons), in airing order. Release groups often number such a
    /// show straight through ("Bleach - Sennen Kessen Hen - 48") while MAL starts each cour at 1;
    /// the chain is what turns one into the other. Just the entry itself when nothing shares it.
    /// </summary>
    IReadOnlyList<ResolvedAnime> GetSeasonChain(int malId) =>
        GetByMalId(malId) is { } self ? [self] : [];

    /// <summary>
    /// Free-text search over the offline database — every title/synonym is matched,
    /// ranked by relevance. Powers Add Series without depending on Jikan's flaky
    /// search endpoint. Returns up to <paramref name="limit"/> results.
    /// </summary>
    List<ResolvedAnime> Search(string query, int limit = 20);

    /// <summary>The AniList id of a MyAnimeList entry, when the database knows it. Null when not.</summary>
    int? AniListIdForMal(int malId) => null;

    /// <summary>
    /// The MyAnimeList id an AniList show is, checked: AniList gives a split show's later parts the
    /// first part's id, so its own <c>idMal</c> is only taken when nothing else claims that id.
    /// </summary>
    int? MalIdFor(Services.AniList.AniListMedia media) => media.IdMal is > 0 ? media.IdMal : null;
}
