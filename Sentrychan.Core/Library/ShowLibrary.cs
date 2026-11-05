using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Library;

/// <summary>
/// A show and the seasons tracked under it. There is no show record: a season belongs to the show
/// whose key its title has, the key that names its library folder, so a card in the library and
/// a folder on disk can't disagree. Adding a season to the library adds it to its show.
/// </summary>
public sealed class ShowGroup
{
    public required string Key { get; init; }
    public required string Title { get; init; }

    /// <summary>Oldest season first.</summary>
    public required IReadOnlyList<Series> Seasons { get; init; }

    private static readonly TimeSpan NewFor = TimeSpan.FromDays(7);

    /// <summary>
    /// The season the show's card stands for and opens on: the one asked for, else what's airing,
    /// else what was just added, else the latest.
    /// </summary>
    public Series Lead(int? season = null) =>
        (season is { } wanted ? Seasons.FirstOrDefault(s => ShowLibrary.SeasonOf(s) == wanted) : null)
        ?? Seasons.LastOrDefault(s => AiringStatusNormalizer.Normalize(s.AiringStatus) == AiringStatusNormalizer.Airing)
        ?? Seasons.LastOrDefault(IsNew)
        ?? Seasons[^1];

    /// <summary>"S4 new", "3 seasons", or "S3" for a show tracked from a later season; null for a plain single season.</summary>
    public string? Badge
    {
        get
        {
            var count = Seasons.Select(ShowLibrary.SeasonOf).Distinct().Count();
            if (count > 1 && Seasons.LastOrDefault(IsNew) is { } added) return $"S{ShowLibrary.SeasonOf(added)} new";
            if (count > 1) return $"{count} seasons";
            return ShowLibrary.SeasonOf(Seasons[0]) is > 1 and var only ? $"S{only}" : null;
        }
    }

    private static bool IsNew(Series s) => DateTime.UtcNow - s.AddedAt <= NewFor;
}

public enum ShowSeasonKind { Season, Specials, Extras, Other }

/// <summary>One entry of a show's page: a season (tracked, known, or only found on disk) or a folder of other files.</summary>
/// <param name="Row">The tracked series, when it is one.</param>
/// <param name="Entry">The anime database's entry, when it knows this season.</param>
/// <param name="Offset">Where this part's episodes start in its season.</param>
/// <param name="Folders">Its folders on disk.</param>
public sealed record ShowSeasonItem(
    ShowSeasonKind Kind, string Label, int? Season, Series? Row, ResolvedAnime? Entry, int? Offset,
    int FilesOnDisk, IReadOnlyList<string> Folders);

public static class ShowLibrary
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".webm", ".flv" };

    public static string KeyOf(Series s) => LibraryShows.ShowKey(s.Title);
    public static int SeasonOf(Series s) => TidySeries.From(s).EffectiveSeason;

    /// <summary>Shows in the order their first season comes in. Adult and ordinary entries never share a card.</summary>
    public static List<ShowGroup> Group(IEnumerable<Series> rows) =>
        rows.GroupBy(s => (Key: KeyOf(s) is { Length: > 0 } k ? k : $"#{s.Id}", s.IsCensored))
            .Select(g =>
            {
                var seasons = g.OrderBy(SeasonOf).ThenBy(s => TidySeries.From(s).EpisodeOffset ?? int.MaxValue).ThenBy(s => s.Id).ToList();
                return new ShowGroup { Key = g.Key.Key, Title = LibraryShows.ShowTitle(seasons[0].Title), Seasons = seasons };
            })
            .ToList();

    /// <summary>
    /// A show's seasons from what's known of it: the database's season chain, what's tracked, and
    /// what's in its folders. Reads the disk when <paramref name="libraryPath"/> is given.
    /// </summary>
    public static IReadOnlyList<ShowSeasonItem> Seasons(
        Series from, IReadOnlyList<Series> all, ITitleResolverService? resolver, string? libraryPath)
    {
        var showKey = KeyOf(from);
        var rows = all.Where(s => KeyOf(s) == showKey).ToList();
        if (rows.All(s => s.Id != from.Id)) rows.Add(from);

        var items = new List<(int Season, int? Offset, Series? Row, ResolvedAnime? Entry)>();
        if (resolver is { IsReady: true })
        {
            // A chain can run through arcs with folders of their own, and a show can be tracked
            // under another title than the database's ("Link Click" for "Shiguang Dailiren").
            var chain = rows.Where(r => r.MalId > 0).Select(r => resolver.GetSeasonChain(r.MalId)).FirstOrDefault(c => c.Count >= 2) ?? [];
            var keys = new HashSet<string> { showKey };
            foreach (var row in rows)
                if (chain.FirstOrDefault(a => a.MalId == row.MalId) is { } own) keys.Add(LibraryShows.ShowKey(own.CanonicalTitle));

            foreach (var entry in chain.Where(a => keys.Contains(LibraryShows.ShowKey(a.CanonicalTitle))))
            {
                var row = rows.FirstOrDefault(r => r.MalId == entry.MalId);
                var place = SeasonLayout.Place(resolver, entry.MalId, row?.Title ?? from.Title, (row ?? from).SeparateParts);
                if (place == null) continue;
                items.Add((place.Season, place.EpisodeOffset, row, entry));
            }
        }
        foreach (var row in rows.Where(r => items.All(i => i.Row?.Id != r.Id)))
        {
            var t = TidySeries.From(row);
            items.Add((t.EffectiveSeason, t.EpisodeOffset, row, null));
        }

        var disk = libraryPath == null ? [] : ReadFolders(libraryPath, from.Title);
        foreach (var season in disk.Where(f => f.Season > 0).Select(f => f.Season!.Value).Distinct())
            if (items.All(i => i.Season != season)) items.Add((season, 0, null, null));

        var result = new List<ShowSeasonItem>();
        foreach (var group in items.OrderBy(i => i.Season).ThenBy(i => i.Offset ?? int.MaxValue).ThenBy(i => i.Row?.Id ?? 0).GroupBy(i => i.Season))
        {
            var folders = disk.Where(f => f.Season == group.Key).ToList();
            var part = 0;
            foreach (var i in group)
            {
                part++;
                // A season's files aren't told apart by part: they count on its first entry.
                result.Add(new(ShowSeasonKind.Season, part == 1 ? $"Season {i.Season}" : $"Season {i.Season} Part {part}",
                    i.Season, i.Row, i.Entry, i.Offset,
                    part == 1 ? folders.Sum(f => f.Files) : 0,
                    folders.Select(f => f.Path).ToList()));
            }
        }

        void Side(ShowSeasonKind kind, string label, IEnumerable<ShowFolder> found)
        {
            var folders = found.ToList();
            if (folders.Sum(f => f.Files) > 0)
                result.Add(new(kind, label, null, null, null, null, folders.Sum(f => f.Files), folders.Select(f => f.Path).ToList()));
        }
        Side(ShowSeasonKind.Specials, "Specials", disk.Where(f => f.Kind == ShowSeasonKind.Specials));
        foreach (var other in disk.Where(f => f.Kind == ShowSeasonKind.Other))
            Side(ShowSeasonKind.Other, Path.GetFileName(other.Path), [other]);
        Side(ShowSeasonKind.Extras, "Extras", disk.Where(f => f.Kind == ShowSeasonKind.Extras));
        return result;
    }

    private sealed record ShowFolder(string Path, int? Season, ShowSeasonKind Kind, int Files);

    private static List<ShowFolder> ReadFolders(string libraryPath, string title)
    {
        var found = new List<ShowFolder>();
        try
        {
            if (!Directory.Exists(libraryPath)) return found;
            foreach (var show in LibraryShows.Folders(libraryPath, SeasonDetector.ExtractBaseTitle(title)))
                foreach (var dir in Directory.EnumerateDirectories(show))
                {
                    var name = Path.GetFileName(dir);
                    if (name.StartsWith('.')) continue;
                    var files = VideosIn(dir).Count();
                    var season = TidyPlanner.SeasonFolder.Match(name) is { Success: true } m ? int.Parse(m.Groups[1].Value) : (int?)null;
                    var kind = season == 0 || TidyPlanner.SpecialFolder.IsMatch(name) ? ShowSeasonKind.Specials
                        : season != null ? ShowSeasonKind.Season
                        : TidyPlanner.ExtrasFolder.IsMatch(name) ? ShowSeasonKind.Extras
                        : ShowSeasonKind.Other;
                    found.Add(new(dir, season, kind, files));
                }
        }
        catch (IOException) { /* a drive that dropped shows what's known without its folders */ }
        catch (UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>The videos under a folder, its subfolders included.</summary>
    public static IEnumerable<string> VideosIn(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => VideoExtensions.Contains(Path.GetExtension(f)));

    /// <summary>
    /// A season, added to its show without following it: nothing downloads for it until the user
    /// switches monitoring on. It keeps the show's own settings, and the show's name when the show
    /// goes by another title than the database's, so it lands in the same folder.
    /// </summary>
    public static Series NewSeason(ResolvedAnime entry, int season, Series from)
    {
        var show = LibraryShows.ShowTitle(from.Title);
        var title = LibraryShows.ShowKey(entry.CanonicalTitle) == KeyOf(from) ? entry.CanonicalTitle
            : season <= 1 ? show : $"{show} S{season}";
        return new Series
        {
            MalId = entry.MalId,
            Title = title,
            OriginalTitle = entry.CanonicalTitle,
            PosterPath = entry.PictureUrl ?? string.Empty,
            TotalEpisodes = entry.Episodes,
            Year = entry.Year,
            MediaType = entry.Type,
            AiringStatus = AiringStatusNormalizer.Normalize(entry.Status),
            SeasonNumber = season,
            MonitoringState = MonitoringState.Paused,
            IsCensored = from.IsCensored,
            QualityPreference = from.QualityPreference,
            GroupMode = from.GroupMode,
            PreferredGroups = from.PreferredGroups,
            KeepFileNames = from.KeepFileNames,
            TidyExcluded = from.TidyExcluded,
            SeparateParts = from.SeparateParts,
            AutoCompleteEnabled = from.AutoCompleteEnabled,
        };
    }

    /// <summary>
    /// The not-yet-tracked database entry a file of this season belongs to: the part its name says, else
    /// the part its episode falls in. Null when the database doesn't know the season, or it's tracked.
    /// </summary>
    public static ResolvedAnime? EntryFor(
        ITitleResolverService resolver, Series from, IReadOnlyList<Series> all, int season, string fileName, int? episode)
    {
        var parts = Seasons(from, all, resolver, null)
            .Where(i => i.Kind == ShowSeasonKind.Season && i.Season == season && i.Entry != null).ToList();
        if (parts.Count == 0) return null;
        var pick = resolver.ResolveRelease(fileName) is { } named && parts.FirstOrDefault(i => i.Entry!.MalId == named.MalId) is { } byName
            ? byName
            : parts.LastOrDefault(i => (i.Offset ?? 0) < (episode ?? 1)) ?? parts[0];
        return pick.Row == null ? pick.Entry : null;
    }

    /// <summary>
    /// Seasons with files on disk that the library doesn't track yet join their shows, unfollowed. That's how
    /// a season put in the show's folder by hand, or filed before the show page existed, shows up.
    /// </summary>
    public static async Task<IReadOnlyList<Series>> AddSeasonsFoundOnDiskAsync(
        AppDbContext db, ITitleResolverService resolver, string libraryPath, CancellationToken ct = default)
    {
        var added = new List<Series>();
        if (!resolver.IsReady) return added;
        var all = await db.Series.ToListAsync(ct);
        foreach (var show in Group(all))
            foreach (var item in Seasons(show.Seasons[0], all, resolver, libraryPath))
            {
                if (item is not { Kind: ShowSeasonKind.Season, Row: null, Entry: { } entry, FilesOnDisk: > 0, Season: { } season }) continue;
                if (all.Any(s => s.MalId == entry.MalId)) continue;
                var row = NewSeason(entry, season, show.Seasons[0]);
                db.Series.Add(row);
                all.Add(row);
                added.Add(row);
            }
        if (added.Count > 0) await db.SaveChangesAsync(ct);
        return added;
    }
}

/// <summary>
/// Finding a show from what someone typed or a release is called. A card stands for a whole show now,
/// so a search has two questions to answer: which show, and which of its seasons.
/// </summary>
public static class ShowSearch
{
    /// <summary>Is this the show, and did the search name one of its seasons ("re zero season 4", "rezero s4")?</summary>
    public static bool Matches(ShowGroup show, string query, out int? season)
    {
        season = null;
        if (Hit(show, query.Trim())) return true;
        var (text, said) = Parse(query);
        if (said == null || !Hit(show, text)) return false;
        season = said;
        return true;
    }

    /// <summary>The tracked season a search means, for "that's already in your library".</summary>
    public static Series? Find(IEnumerable<Series> rows, string query)
    {
        var key = LibraryShows.Key(query);
        var (text, said) = Parse(query);
        var textKey = LibraryShows.Key(text);
        if (textKey.Length < 3) return null;
        return ShowLibrary.Group(rows)
            // A query can also be longer than the title: "Show 1080p" for "Show".
            .Where(s => Names(s).Any(n => n.Contains(textKey) || (n.Length >= 3 && key.Contains(n))))
            .OrderBy(s => Math.Abs(LibraryShows.Key(s.Title).Length - textKey.Length))
            .Select(s => s.Lead(said))
            .FirstOrDefault();
    }

    /// <summary>
    /// A release picked for a tracked season by its title alone. If it says it's another season, it
    /// goes to that season when tracked; otherwise it has no episode here and filing decides from the file.
    /// </summary>
    public static (Series Row, int? Episode) ForRelease(IReadOnlyList<Series> rows, Series matched, string releaseName, int? episode)
    {
        var said = ReleaseNameParser.Parse(releaseName).Season;
        if (said is not { } season || season == ShowLibrary.SeasonOf(matched)) return (matched, episode);
        var key = ShowLibrary.KeyOf(matched);
        return rows.FirstOrDefault(s => ShowLibrary.KeyOf(s) == key && ShowLibrary.SeasonOf(s) == season) is { } row
            ? (row, episode)
            : (matched, null);
    }

    // The season detector starts at 2 (an unmarked title is season 1), but a search can ask for the first.
    private static readonly Regex FirstSeason = new(@"\s+[Ss]0?1$", RegexOptions.Compiled);

    private static (string Text, int? Season) Parse(string query)
    {
        var q = query.Trim();
        if (FirstSeason.IsMatch(q)) return (FirstSeason.Replace(q, string.Empty), 1);
        return SeasonDetector.HasSeasonIndicator(q)
            ? (SeasonDetector.ExtractBaseTitle(q), SeasonDetector.DetectSeason(q))
            : (q, null);
    }

    private static bool Hit(ShowGroup show, string text)
    {
        if (text.Length == 0) return false;
        var key = LibraryShows.Key(text);
        return key.Length > 0
            ? Names(show).Any(n => n.Contains(key))
            : show.Seasons.Any(s => s.Title.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    // Punctuation-blind, so "rezero" and "re zero" find "Re:Zero", and every name of every season counts.
    private static IEnumerable<string> Names(ShowGroup show)
    {
        yield return LibraryShows.Key(show.Title);
        foreach (var s in show.Seasons)
        {
            yield return LibraryShows.Key(s.Title);
            if (!string.IsNullOrEmpty(s.OriginalTitle)) yield return LibraryShows.Key(s.OriginalTitle);
            if (!string.IsNullOrEmpty(s.TitleJapanese)) yield return LibraryShows.Key(s.TitleJapanese);
            foreach (var alt in Alternatives(s)) yield return LibraryShows.Key(alt);
            // A show tracked under another name still answers to the database's ("Link Click", "Shiguang Dailiren").
            if (SeasonLayout.Resolver is { IsReady: true } resolver && resolver.GetByMalId(s.MalId) is { } entry)
                yield return LibraryShows.Key(entry.CanonicalTitle);
        }
    }

    private static IEnumerable<string> Alternatives(Series s)
    {
        if (s.AlternativeTitlesJson is not { Length: > 2 } json) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
