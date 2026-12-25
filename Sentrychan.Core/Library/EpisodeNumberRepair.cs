using Microsoft.EntityFrameworkCore;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Library;

/// <summary>
/// Puts right episode numbers recorded before releases that count straight through were understood:
/// "Show Season 2 - 181" noted as episode 181 of a 13-episode season, which then looked complete, so
/// episodes 12 and 13 were never fetched. Only numbers past the season's end are touched, and only when
/// the seasons before it say what they should be.
/// </summary>
public static class EpisodeNumberRepair
{
    /// <summary>Corrects the shows' progress and their downloads' numbers; the caller saves.</summary>
    public static async Task<List<(string Title, int Was, int Now)>> RunAsync(
        AppDbContext db, ITitleResolverService titles, IReadOnlyCollection<Series> shows, CancellationToken ct = default)
    {
        var changed = new List<(string, int, int)>();
        if (!titles.IsReady) return changed;
        foreach (var show in shows)
        {
            // One episode is the placeholder of a season that has only just started.
            if (show.TotalEpisodes is not (> 1 and var total)) continue;

            foreach (var job in await db.DownloadJobs.Where(j => j.SeriesId == show.Id && j.EpisodeNumber > total).ToListAsync(ct))
                if (ReleaseMatcher.Match(titles, job.RssTitle ?? "", show) is (ReleaseVerdict.Yes, { } own) && own >= 1 && own <= total)
                    job.EpisodeNumber = own;

            var last = show.LastEpisodeNumber;
            if (last <= total) continue;
            var fits = ReleaseMatcher.AbsoluteForms(titles, show, 0).Select(f => last - f.Number).Where(n => n >= 1 && n <= total).ToList();
            if (fits.Count == 0) continue;
            show.LastEpisodeNumber = fits.Max();
            changed.Add((show.Title, last, show.LastEpisodeNumber));
        }
        return changed;
    }
}
