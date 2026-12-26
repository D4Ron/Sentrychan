using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Library;

/// <summary>
/// Which episodes of a series are spoken for: downloaded, on their way, or turned down.
///
/// The series' own <see cref="Series.LastEpisodeNumber"/> used to be moved forward the moment an
/// episode was queued, to stop the feed monitor offering it twice. That made it lie: a download that
/// failed or was cancelled looked like an episode you had, everything before an episode picked by hand
/// was skipped, and a batch on its way wasn't known about at all. The number now only moves when a file
/// is filed, and the question "is this one taken care of?" is answered here.
/// </summary>
public sealed class EpisodeLedger
{
    private readonly HashSet<int> _coming = [], _here = [], _declined = [];
    private readonly List<(int From, int To)> _batches = [];
    private readonly HashSet<string> _gone = [];
    private bool _wholeSeasonComing;
    private readonly int _last;

    /// <summary>A failed download isn't tried again by the feeds for this long, so one dead release can't loop.</summary>
    public static readonly TimeSpan FailureRest = TimeSpan.FromHours(6);

    private EpisodeLedger(int last) => _last = last;

    public static async Task<EpisodeLedger> LoadAsync(AppDbContext db, Series series, CancellationToken ct = default)
    {
        var jobs = await db.DownloadJobs.AsNoTracking().Where(j => j.SeriesId == series.Id).ToListAsync(ct);
        var skips = await db.SkippedDownloads.AsNoTracking().Where(s => s.SeriesId == series.Id).ToListAsync(ct);
        return From(series, jobs, skips, DateTime.UtcNow);
    }

    public static EpisodeLedger From(Series series, IEnumerable<DownloadJob> jobs, IEnumerable<SkippedDownload> skips, DateTime now)
    {
        var ledger = new EpisodeLedger(series.LastEpisodeNumber);
        foreach (var job in jobs)
        {
            var open = job.Status is JobStatus.Pending or JobStatus.Downloading;
            if (job.EpisodeNumber > 0)
            {
                if (job.Status == JobStatus.Completed) ledger._here.Add(job.EpisodeNumber);
                // Taken down: that says nothing about the episode, and another release can be had right away.
                else if (job.Status == JobStatus.Failed && job.FailureReason == Services.ReleaseGoneException.Reason)
                {
                    if (now - job.CreatedAt < FailureRest) ledger._gone.Add(job.DownloadLink);
                }
                else if (open || now - job.CreatedAt < FailureRest) ledger._coming.Add(job.EpisodeNumber);
            }
            else if (open)
            {
                // A batch names its episodes when it's only part of the season. Counted past this season's
                // length, the range is a straight-through one and says nothing about our own numbers.
                if (RangeOf(job.RssTitle) is { } range && !(series.TotalEpisodes is > 0 and var total && range.From > total))
                    ledger._batches.Add(range);
                else
                    ledger._wholeSeasonComing = true;
            }
        }
        foreach (var skip in skips) ledger._declined.Add(skip.EpisodeNumber);
        return ledger;
    }

    /// <summary>Downloaded or on its way.</summary>
    public bool Has(int episode) =>
        _here.Contains(episode) || _coming.Contains(episode) || _wholeSeasonComing ||
        _batches.Any(b => episode >= b.From && episode <= b.To);

    /// <summary>This very link turned out to be dead not long ago.</summary>
    public bool IsGone(string link) => _gone.Contains(link);

    /// <summary>Nobody needs to be told about it: we have it, it's coming, or the user said no.</summary>
    public bool Settled(int episode) => Has(episode) || _declined.Contains(episode);

    /// <summary>
    /// The episode to look for next: the one after everything downloaded or downloading. With 1151 in
    /// the library and 1152 on its way, that's 1153.
    /// </summary>
    public int Next
    {
        get
        {
            var next = Math.Max(0, _last) + 1;
            next = Math.Max(next, _coming.Concat(_here).Concat(_batches.Select(b => b.To)).DefaultIfEmpty(0).Max() + 1);
            return next;
        }
    }

    private static readonly Regex Range = new(@"(?<![\d.])(\d{1,4})\s*(?:-|~|–|to)\s*(\d{1,4})(?![\d.p])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SeasonTag = new(@"\bS(?:eason)?\s*\d{1,2}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>"[Group] Show (01-12) [1080p]" → 1–12; null when the title names no range.</summary>
    internal static (int From, int To)? RangeOf(string title)
    {
        foreach (Match m in Range.Matches(SeasonTag.Replace(title ?? string.Empty, " ")))
        {
            int from = int.Parse(m.Groups[1].Value), to = int.Parse(m.Groups[2].Value);
            // "2019-2021" is when it aired, not what's in it.
            if (to > from && !(from is > 1900 and < 2100 && to is > 1900 and < 2100)) return (Math.Max(1, from), to);
        }
        return null;
    }
}
