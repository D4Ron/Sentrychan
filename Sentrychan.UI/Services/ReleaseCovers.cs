using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.UI.ViewModels;

namespace Sentrychan.UI.Services;

/// <summary>
/// Pictures for a list of releases, which come with a name and nothing else. What's known on this
/// computer comes first (the library's posters, the title database); only then is a name looked up online,
/// once per show and a few at most, so a search doesn't spend the requests the other pages need.
/// </summary>
public sealed class ReleaseCovers(IDbContextFactory<AppDbContext> dbFactory, ITitleResolverService? titles, IAnimeApiService? shows, IReleaseProviders? releases)
{
    private const int MostLookedUp = 10;
    // Titles nobody knows would be asked for again on every search.
    private readonly Dictionary<string, string?> _found = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Fills in the rows' covers as they're found. Ends quietly when cancelled.</summary>
    public async Task FindAsync(IReadOnlyList<ReleaseResultRowVm> rows, bool secretMode, CancellationToken ct)
    {
        try
        {
            var open = await Task.Run(() => AtHandAsync(rows, secretMode, ct), ct);
            foreach (var (row, cover) in open.Known) row.CoverUrl = cover;
            var asked = 0;
            foreach (var (title, same) in open.Unknown)
            {
                if (ct.IsCancellationRequested) return;
                if (!_found.TryGetValue(title, out var cover))
                {
                    if (++asked > MostLookedUp) continue;
                    cover = secretMode ? releases == null ? null : await releases.CoverFromTitleAsync(same[0].Title, ct) : await OnlineAsync(title, ct);
                    _found[title] = cover;
                }
                if (ct.IsCancellationRequested) return;
                foreach (var row in same) row.CoverUrl = cover;
            }
        }
        catch (Exception) { /* the list without its pictures */ }
    }

    private async Task<(List<(ReleaseResultRowVm Row, string Cover)> Known, List<(string Title, List<ReleaseResultRowVm> Rows)> Unknown)> AtHandAsync(
        IReadOnlyList<ReleaseResultRowVm> rows, bool secretMode, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var library = (await db.Series.AsNoTracking().Where(s => s.PosterPath != null && s.PosterPath != "").ToListAsync(ct))
            .Where(s => s.IsCensored == secretMode || secretMode).ToList();
        var known = new List<(ReleaseResultRowVm, string)>();
        var unknown = new Dictionary<string, List<ReleaseResultRowVm>>(StringComparer.OrdinalIgnoreCase);
        var byMal = library.Where(s => s.MalId > 0).GroupBy(s => s.MalId).ToDictionary(g => g.Key, g => g.First().PosterPath!);
        var byShow = library.GroupBy(s => LibraryShows.ShowKey(s.Title)).ToDictionary(g => g.Key, g => g.Last().PosterPath!);

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var show = titles?.ResolveRelease(row.Title);
            var name = titles?.ParseRelease(row.Title).Title ?? "";
            var cover = show != null && byMal.TryGetValue(show.MalId, out var mine) ? mine : show?.PictureUrl ?? show?.ThumbnailUrl;
            if (cover == null && name.Length > 0 && byShow.TryGetValue(LibraryShows.ShowKey(name), out var own)) cover = own;
            // A poster that was since cleared away shows as nothing at all.
            if (cover != null && !cover.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !File.Exists(cover)) cover = null;
            if (cover != null) known.Add((row, cover));
            else if (secretMode || name.Length > 2)
            {
                var key = secretMode ? row.Title : name;
                if (!unknown.TryGetValue(key, out var same)) unknown[key] = same = [];
                same.Add(row);
            }
        }
        return (known, unknown.Select(u => (u.Key, u.Value)).ToList());
    }

    private async Task<string?> OnlineAsync(string title, CancellationToken ct)
    {
        if (shows == null) return null;
        var results = await shows.SearchAnimeAsync(title, limit: 3, ct: ct);
        // The nearest of what it found, not whatever came first: a wrong picture is worse than none.
        return results.FirstOrDefault(r => r.Titles.Select(t => t.Title).Append(r.Title).Append(r.TitleEnglish).Any(t => t != null && IsLike(t, title)))?.LargeImageUrl;
    }

    internal static bool IsLike(string a, string b)
    {
        var (x, y) = (Words(a), Words(b));
        return x.Count > 0 && y.Count > 0 && x.Intersect(y).Count() >= 0.6 * Math.Max(x.Count, y.Count);
    }

    private static HashSet<string> Words(string text) =>
        new string(text.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
}
