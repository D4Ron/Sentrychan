using System.Text.RegularExpressions;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Library;

/// <summary>What happens to one file of a batch download.</summary>
/// <param name="Relative">Destination under the library; null = left where it is (see Note).</param>
/// <param name="SeriesId">The tracked series it was filed as an episode of, if any.</param>
/// <param name="Episode">Its episode in that series' own numbering, if it is one.</param>
/// <param name="OutsideSeries">
/// It belongs to the show but isn't the series' own episode: another season, bonus material, a movie,
/// another cut. Filed in the show's folders; the series' progress and downloads don't count it.
/// </param>
/// <param name="OtherSeason">The later season it says it is, when that's why it's outside the series.</param>
/// <param name="NameEpisode">The episode number in its name.</param>
public sealed record BatchFile(string Source, string? Relative, bool Renamed, int? SeriesId, int? Episode, string? Note = null,
    bool OutsideSeries = false, int? OtherSeason = null, int? NameEpisode = null);

/// <summary>
/// Files a multi-file download — often several seasons, cuts and extras at once — as a whole,
/// so no file's place depends on the order the files happen to be in:
///  * each file's season comes from its own name, else from the folder it came in, else the series;
///  * openings, endings and other bonus material are never numbered as episodes (Extras);
///  * folders of movies, OVAs and specials go to Season 00 under their own names;
///  * another cut of the series (a director's cut) keeps its names in a folder of its own;
///  * two files that would get the same name both keep their release names instead of one
///    silently winning.
/// </summary>
public static class BatchFiling
{
    // Bonus material named as such: "ED 01v2", "Show - NCOP 2", "PV 3", "Creditless Opening". OP/ED only in
    // capitals and at the end of the name, so a title merely containing the letters doesn't count.
    private static readonly Regex ExtraName = new(
        @"(?:^|[\s_\-])(?:NC\s?)?(?:OP|ED|PV|CM)\s*\d{0,2}(?:v\d)?$|(?i:(?:^|[\s_\-])(?:Menu|Trailer|Teaser|Preview)\s*\d{0,2}$|\b(?:NCOP|NCED|Creditless|Non-?Credit)\b)",
        RegexOptions.Compiled);

    private static readonly Regex SpecialWords = new(@"\b(?:OVAs?|OADs?|Movies?|Specials?|Film)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AlternateCut = new(@"\b(?:Director'?s\s+Cut|Extended\s+(?:Cut|Edition)|Recap)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Brackets = new(@"\[[^\]]*\]|\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex InvalidChars = new(@"[<>:""/\\|?*\x00-\x1F]", RegexOptions.Compiled);

    /// <summary>A folder in a show that isn't a season: bonus material, specials, another cut.</summary>
    public static bool IsSideFolder(string folder)
    {
        var name = Clean(folder);
        return TidyPlanner.ExtrasFolder.IsMatch(name) || TidyPlanner.SpecialFolder.IsMatch(name) || AlternateCut.IsMatch(name);
    }

    /// <param name="series">The series the download was for.</param>
    /// <param name="showSeasons">Every tracked series (a file of another tracked season is filed as that one).</param>
    /// <param name="batchRoot">The download's own folder; the folders between it and a file describe the file.</param>
    /// <param name="files">The batch's video files.</param>
    /// <param name="trustMatch">
    /// The season family already placed these files in this series, so what they say about seasons
    /// doesn't move them: a split show's "S2" can be its folder's season 1. Bonus material still is what it is.
    /// </param>
    public static IReadOnlyList<BatchFile> Plan(
        NamingTemplate naming, Series series, IReadOnlyList<Series> showSeasons, string? batchRoot, IEnumerable<string> files,
        bool trustMatch = false)
    {
        var showKey = LibraryShows.KeyOf(TidySeries.From(series));
        var siblings = showSeasons.Where(s => s.Id != series.Id && LibraryShows.KeyOf(TidySeries.From(s)) == showKey).ToList();
        var ownSeason = TidySeries.From(series).EffectiveSeason;
        string Folder(int season) => LibraryFiling.SeasonFolder(naming, series, showSeasons, season);
        var showFolder = LibraryFiling.ShowFolder(naming, series, showSeasons);

        var plan = new List<BatchFile>();
        foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            var bare = Path.GetFileNameWithoutExtension(file);
            var dirs = FoldersBetween(batchRoot, file);
            var parsed = ReleaseNameParser.Parse(name);

            if (parsed.IsExtra || ExtraName.IsMatch(Brackets.Replace(bare, " ").Trim()) || dirs.Any(d => TidyPlanner.ExtrasFolder.IsMatch(Clean(d))))
            {
                plan.Add(new(file, Path.Combine(showFolder, "Extras", name), false, null, null, "bonus material", OutsideSeries: true));
                continue;
            }

            if (dirs.Select(Clean).Prepend(bare).FirstOrDefault(AlternateCut.IsMatch) is { } cut)
            {
                var label = dirs.Select(Clean).LastOrDefault(AlternateCut.IsMatch) ?? AlternateCut.Match(cut).Value;
                plan.Add(new(file, Path.Combine(showFolder, Safe(label), name), false, null, null, "another cut of the show", OutsideSeries: true));
                continue;
            }

            if (!series.IsMovie && !parsed.IsSpecial && (parsed.IsMovie || dirs.Any(d => TidyPlanner.SpecialFolder.IsMatch(Clean(d)) || SpecialWords.IsMatch(Clean(d)))))
            {
                plan.Add(new(file, Path.Combine(Folder(0), name), false, null, null, "a movie or special", OutsideSeries: true));
                continue;
            }

            int? nameSeason = parsed.IsSpecial ? 0 : parsed.Season;
            int? dirSeason = null;
            foreach (var d in dirs.AsEnumerable().Reverse())
            {
                var c = Clean(d);
                var m = TidyPlanner.SeasonFolder.Match(c);
                if (m.Success) { dirSeason = int.Parse(m.Groups[1].Value); break; }
                if (SeasonDetector.HasSeasonIndicator(c)) { dirSeason = SeasonDetector.DetectSeason(c); break; }
            }
            if (!trustMatch && nameSeason != null && dirSeason != null && nameSeason != dirSeason)
            {
                plan.Add(new(file, Path.Combine(Folder(ownSeason), name), false, null, null,
                    $"its folder says season {dirSeason} but its name says season {nameSeason}"));
                continue;
            }

            var stated = trustMatch ? null : nameSeason ?? dirSeason;
            var season = stated ?? ownSeason;
            var otherSeason = stated is { } said && said != ownSeason;
            var episode = parsed.IsEpisodeRange ? null : parsed.Episode;
            // A season the user tracks as its own series is filed as that series: the part it falls in,
            // when the season has several, and numbered as that part's episode.
            var row = otherSeason ? PartFor(siblings, season, episode) ?? series : series;
            if (row != series && episode is { } shown && TidySeries.From(row).EpisodeOffset is > 0 and var offset) episode = shown - offset;
            var placed = LibraryFiling.Place(naming, row, showSeasons, name, season, episode, seasonStated: stated != null);
            plan.Add(new(file, placed.Relative, placed.Renamed, placed.SeriesEpisode is null ? null : row.Id, placed.SeriesEpisode,
                otherSeason ? $"season {season} of the show"
                    : placed.SeriesEpisode is null && !placed.Renamed ? "no episode number it could be filed under" : null,
                OutsideSeries: otherSeason, OtherSeason: otherSeason ? season : null, NameEpisode: parsed.IsEpisodeRange ? null : parsed.Episode));
        }

        return ResolveClashes(plan);
    }

    private static Series? PartFor(IEnumerable<Series> siblings, int season, int? episode)
    {
        var parts = siblings.Where(r => TidySeries.From(r).EffectiveSeason == season)
            .OrderBy(r => TidySeries.From(r).EpisodeOffset ?? int.MaxValue).ToList();
        return parts.LastOrDefault(r => (TidySeries.From(r).EpisodeOffset ?? 0) < (episode ?? 1)) ?? parts.FirstOrDefault();
    }

    /// <summary>
    /// Two files of one download headed for the same name means the numbering was read wrong for at
    /// least one of them; guessing which is how a season's episodes got replaced by another's. Every
    /// file of such a clash keeps its release name, and one that still clashes keeps its folder too.
    /// </summary>
    private static List<BatchFile> ResolveClashes(List<BatchFile> plan)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var clashing = plan.Where(f => f.Relative != null)
                .GroupBy(f => f.Relative!, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .SelectMany(g => g).ToHashSet();
            if (clashing.Count == 0) break;

            plan = plan.Select(f =>
            {
                if (!clashing.Contains(f)) return f;
                var folder = Path.GetDirectoryName(f.Relative!)!;
                var name = Path.GetFileName(f.Source);
                var relative = pass == 0
                    ? Path.Combine(folder, name)
                    : Path.Combine(folder, Safe(Clean(Path.GetFileName(Path.GetDirectoryName(f.Source)!))), name);
                return f with
                {
                    Relative = relative, Renamed = false, SeriesId = null, Episode = null,
                    Note = "another file of this download would have had the same name, so both kept their release names",
                };
            }).ToList();
        }

        // Still clashing (same release name in the same source folder can't happen; this is a guard).
        var left = plan.Where(f => f.Relative != null).GroupBy(f => f.Relative!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).SelectMany(g => g.Skip(1)).ToHashSet();
        return plan.Select(f => left.Contains(f) ? f with { Relative = null, Note = "couldn't be given a name of its own" } : f).ToList();
    }

    /// <summary>The folder directly under <paramref name="root"/> a file sits in; null for a file in the root itself.</summary>
    public static string? TopFolder(string? root, string file)
    {
        var dirs = FoldersBetween(root, file);
        return dirs.Length == 0 ? null : Path.Combine(root!, dirs[0]);
    }

    private static string[] FoldersBetween(string? root, string file)
    {
        if (string.IsNullOrEmpty(root)) return [];
        var dir = Path.GetDirectoryName(file);
        if (dir == null) return [];
        var rel = Path.GetRelativePath(root, dir);
        return rel == "." || rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)
            ? [] : rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>"[Group] Show Season 02 (1080p)" → "Show Season 02".</summary>
    private static string Clean(string folder) => Regex.Replace(Brackets.Replace(folder, " "), @"\s{2,}", " ").Trim(' ', '-', '_', '.');

    private static string Safe(string name)
    {
        var s = InvalidChars.Replace(name, string.Empty).Trim().TrimEnd('.');
        return s.Length == 0 ? "Other" : s;
    }
}
