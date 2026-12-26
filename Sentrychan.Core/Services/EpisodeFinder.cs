using Microsoft.Extensions.Logging;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Services;

/// <summary>
/// Looks for the releases of one episode, for everything the app fetches by itself: an episode the feeds
/// missed, another copy in place of a dead one, the episodes of a planned party. Strict on purpose — what
/// can't be told to be this show and this episode is left out, since nobody looks at the result.
/// </summary>
public class EpisodeFinder(IReleaseProviders releases, ITitleResolverService titles, IEpisodeNormalizer normalizer, ILogger<EpisodeFinder>? logger = null)
{
    public bool CanSearch => releases.HasSearch;

    /// <summary>
    /// Whether a release is an episode of the series, and which one in the series' own numbering.
    /// Primary: the offline database's MAL ids, cour-aware (<see cref="ReleaseMatcher"/>) — a
    /// release resolving to a different show is a definite no, which is what stops "Season 2"
    /// releases matching the Season 1 entry. Fallback when the release can't be identified: titles.
    /// </summary>
    public (bool Matched, int? Episode) Match(string release, Series series)
    {
        var (verdict, episode) = ReleaseMatcher.Match(titles, release, series);
        return verdict switch
        {
            ReleaseVerdict.Yes => (true, episode),
            ReleaseVerdict.No => (false, null),
            _ => (TitleMatches(release, series), ReleaseMatcher.WithUserOffset(series,
                (titles.IsReady ? titles.ParseRelease(release).Episode : null) ?? normalizer.ExtractEpisodeNumber(release))),
        };
    }

    private bool TitleMatches(string release, Series series)
    {
        var all = new List<string> { series.Title };
        if (!string.IsNullOrEmpty(series.OriginalTitle)) all.Add(series.OriginalTitle);
        if (!string.IsNullOrEmpty(series.AlternativeTitlesJson))
        {
            var others = System.Text.Json.JsonSerializer.Deserialize<List<string>>(series.AlternativeTitlesJson);
            if (others != null) all.AddRange(others);
        }
        return all.Any(t => normalizer.MatchesTitle(release, t));
    }

    /// <summary>
    /// The releases of that episode in the wanted quality, best first: the user's groups in their order,
    /// then as the provider ranks them. Empty when there are none, or nothing to search with.
    /// </summary>
    public async Task<List<ReleaseResult>> FindAsync(
        Series series, int episode, string quality, IReadOnlyList<string> groups, CancellationToken ct = default)
    {
        if (!releases.HasSearch) return [];

        // A later season is often released under an earlier title, numbered straight through
        // ("Jujutsu Kaisen - 50", "Bleach - Sennen Kessen Hen - 48").
        var queries = ReleaseMatcher.AbsoluteForms(titles, series, episode).Select(f => $"{f.Item1} {f.Item2:D2}").Reverse()
            .Append($"{series.Title} {episode:D2}").Distinct().ToList();

        logger?.LogInformation("Searching for {Title} Ep {Ep}", Vault.Privacy.Name(series.Title), episode);
        var found = new List<ReleaseResult>();
        foreach (var query in queries)
            found.AddRange(await releases.SearchAsync(query, quality: null, secretMode: series.IsCensored, ct));
        var fits = Fitting(found);

        // A plain search lists the newest first, so an older episode can be pages down. The episode search
        // phrases it by season and group; it costs several requests, so only when the plain one came up empty.
        if (fits.Count == 0)
            fits = Fitting(await releases.FindEpisodeAsync(new EpisodeQuery(SeasonSearch.StripSeason(series.Title), episode)
                { Season = SeasonSearch.EffectiveSeason(series.Title, series.SeasonNumber) }, ct));

        return fits.OrderBy(r => ReleaseGroupPolicy.Rank(GroupOf(r.Title), groups)).ToList();

        List<ReleaseResult> Fitting(List<ReleaseResult> all) => all
            .Where(r => !string.IsNullOrEmpty(r.DownloadLink) && normalizer.MatchesQuality(r.Title, quality))
            .Where(r => Match(r.Title, series) is (true, var e) && e == episode)
            .DistinctBy(r => r.DownloadLink).ToList();
    }

    public static string GroupOf(string title)
    {
        var match = System.Text.RegularExpressions.Regex.Match(title, @"^\[(.*?)\]");
        return match.Success ? match.Groups[1].Value : "Unknown";
    }
}
