using System.Text.RegularExpressions;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Library;

/// <summary>
/// Where the filing pipeline puts a finished download: the naming template applied to one
/// file, with the same rules as Tidy library so a later tidy finds nothing to change. Whatever
/// can't be named with confidence keeps its release name, inside the template's folders.
/// </summary>
public static class LibraryFiling
{
    private static readonly Regex InvalidFolderChars = new(@"[<>:""/\\|?*\x00-\x1F]", RegexOptions.Compiled);

    /// <summary>Where a file goes, and which episode of the series it was taken to be (null: not one of its episodes).</summary>
    public sealed record Placed(string Relative, bool Renamed, int? SeriesEpisode);

    /// <param name="series">The series the download belongs to.</param>
    /// <param name="showSeasons">Every tracked series; the ones sharing its base title share its folder.</param>
    /// <param name="fileName">The downloaded file's name.</param>
    /// <param name="season">The season it was downloaded as (series record, or the release title).</param>
    /// <param name="episode">The episode it was downloaded as, when the download said; else parsed from the name.</param>
    /// <returns>The path relative to the library, and whether the file name changes.</returns>
    public static (string Relative, bool Renamed) Destination(
        NamingTemplate naming, Series series, IEnumerable<Series> showSeasons, string fileName, int season, int? episode)
    {
        var placed = Place(naming, series, showSeasons, fileName, season, episode);
        return (placed.Relative, placed.Renamed);
    }

    /// <param name="seasonStated">
    /// The file itself says which season it is (its name, or the folder it came in). That wins over
    /// the series' own season: a batch of seasons 1 and 2 downloaded for season 1 must not file
    /// season 2's episode 14 as season 1's.
    /// </param>
    public static Placed Place(
        NamingTemplate naming, Series series, IEnumerable<Series> showSeasons, string fileName, int season, int? episode,
        bool seasonStated = false)
    {
        // "Don't tidy": the layout the app always used, name untouched.
        if (series.TidyExcluded)
            return new(Path.Combine(LegacyShowFolder(series.Title), $"Season {season}", fileName), false, episode);

        var me = TidySeries.From(series);
        var show = ShowOf(me, showSeasons);
        var ext = Path.GetExtension(fileName);

        if (series.IsMovie)
        {
            var movie = new EpisodeNaming(show.Title, show.YearOr(null) ?? series.Year, 0, null, ext, IsMovie: true);
            return Keep(naming, movie, fileName, series.KeepFileNames, null);
        }

        var parsed = ReleaseNameParser.Parse(fileName);
        if (parsed.IsSpecial) season = 0;
        var n = new EpisodeNaming(show.Title, show.YearOr(null), season, null, ext, parsed.Group, parsed.Resolution, parsed.Version);

        // Placed by its season family: its own season, and its episode continued through the parts
        // before it in that season. The episode is the series' own (what the download was for, or
        // what the matcher makes of the name — it may count straight through the whole show).
        if (me.Placement is { } place && !parsed.IsSpecial && !parsed.IsEpisodeRange
            && !(seasonStated && season != place.Season))
        {
            n = n with { Season = place.Season };
            var own = episode is > 0 ? episode
                : SeasonLayout.Resolver is { IsReady: true } r && ReleaseMatcher.Match(r, fileName, series) is (ReleaseVerdict.Yes, { } matched) ? matched
                : null;
            return own is { } e && place.EpisodeOffset is { } offset
                ? Keep(naming, n with { Episode = offset + e }, fileName, series.KeepFileNames, e)
                : new(Path.Combine(naming.RenderFolder(n), fileName), false, null);
        }

        var ep = episode is > 0 ? episode : parsed.Episode;
        if (ep is not { } number || parsed.IsEpisodeRange)
            return new(Path.Combine(naming.RenderFolder(n), fileName), false, null);

        var resolved = EpisodeNumbering.Resolve(season, number, parsed.HasExplicitSeasonEpisode, show.Totals, out _);
        if (resolved is not { } se)
            return new(Path.Combine(naming.RenderFolder(n), fileName), false, null);

        var ownSeason = me.Placement?.Season ?? SeasonSearch.EffectiveSeason(series.Title, series.SeasonNumber);
        return Keep(naming, n with { Season = se.Season, Episode = se.Episode }, fileName, series.KeepFileNames,
            se.Season == ownSeason ? se.Episode : null);
    }

    /// <summary>A season folder of the show the series belongs to, relative to the library ("Show (2016)/Season 00").</summary>
    public static string SeasonFolder(NamingTemplate naming, Series series, IEnumerable<Series> showSeasons, int season)
    {
        if (series.TidyExcluded) return Path.Combine(LegacyShowFolder(series.Title), $"Season {season}");
        var show = ShowOf(TidySeries.From(series), showSeasons);
        return naming.RenderFolder(new EpisodeNaming(show.Title, show.YearOr(null), season, null, ".mkv"));
    }

    private static LibraryShow ShowOf(TidySeries me, IEnumerable<Series> showSeasons)
    {
        var key = LibraryShows.KeyOf(me);
        return LibraryShows.Group(showSeasons.Select(TidySeries.From).Where(s => s.Id != me.Id).Append(me))
                           .First(s => s.Key == key);
    }

    private static Placed Keep(NamingTemplate naming, EpisodeNaming n, string fileName, bool keepFileName, int? seriesEpisode)
    {
        if (keepFileName || !naming.RenameFiles) return new(Path.Combine(naming.RenderFolder(n), fileName), false, seriesEpisode);
        var rendered = naming.Render(n);
        return new(rendered, !string.Equals(Path.GetFileName(rendered), fileName, StringComparison.Ordinal), seriesEpisode);
    }

    /// <summary>
    /// The top folder a series' episodes are filed under (relative to the library) — what a
    /// download would create, so a folder made ahead of time is the one the downloads go into.
    /// </summary>
    public static string ShowFolder(NamingTemplate naming, Series series, IEnumerable<Series> showSeasons)
    {
        var (relative, _) = Destination(naming, series, showSeasons, "placeholder.mkv", SeasonSearch.EffectiveSeason(series.Title, series.SeasonNumber), 1);
        return relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)[0];
    }

    private static readonly Regex FolderYear = new(@"\((\d{4})\)\s*$", RegexOptions.Compiled);

    /// <summary>
    /// A show already has a folder: that's where its files go, even when the name it would get now
    /// differs. Adding a show's first season gives it a year, and "Show" must not become "Show" and
    /// "Show (2017)". Folders whose years differ are different shows of one name.
    /// </summary>
    public static string InExistingShowFolder(string libraryPath, string relative)
    {
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], 2);
        if (parts.Length < 2) return relative;
        try
        {
            if (Directory.Exists(Path.Combine(libraryPath, parts[0]))) return relative;
            var keys = LibraryShows.FolderKeys(parts[0]).ToHashSet();
            var year = FolderYear.Match(parts[0]);
            var existing = Directory.EnumerateDirectories(libraryPath).Select(d => Path.GetFileName(d)!)
                .Where(n => !n.StartsWith('_') && !n.StartsWith('.') && LibraryShows.FolderKeys(n).Any(keys.Contains))
                .Where(n => !year.Success || FolderYear.Match(n) is not { Success: true } theirs || theirs.Value == year.Value)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            return existing == null ? relative : Path.Combine(existing, parts[1]);
        }
        catch (IOException) { return relative; }
    }

    /// <summary>The show folder the app used before naming templates: the base title, sanitised.</summary>
    public static string LegacyShowFolder(string seriesTitle) =>
        InvalidFolderChars.Replace(SeasonDetector.ExtractBaseTitle(seriesTitle), string.Empty).Trim();
}
