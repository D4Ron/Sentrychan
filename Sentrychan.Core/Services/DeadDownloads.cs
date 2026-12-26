using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Services;

/// <summary>
/// Finds another release for an episode whose download is dead: nobody has shared it for a day. Such a
/// download used to stay at its percentage for ever, and because the episode counted as "coming", nothing
/// else ever fetched it either.
/// </summary>
public class DeadDownloads(DownloadQueueManager queue, EpisodeFinder finder, IDbContextFactory<AppDbContext> dbFactory, ILogger<DeadDownloads> logger)
{
    private static readonly TimeSpan LookAgain = TimeSpan.FromHours(6);
    private readonly ConcurrentDictionary<int, DateTime> _looked = new();

    /// <returns>What it was replaced with, or null when it was left alone.</returns>
    public async Task<(DownloadJob Old, ReleaseResult New)?> OnStalledAsync(string handle, double percent, CancellationToken ct = default)
    {
        try
        {
            if (await queue.FindDeadAsync(handle, percent, ct) is not { Series: { } series } job) return null;
            if (_looked.TryGetValue(job.Id, out var at) && DateTime.UtcNow - at < LookAgain) return null;
            _looked[job.Id] = DateTime.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            async Task<string> Config(string key, string fallback) =>
                (await db.AppConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct))?.Value is { Length: > 0 } v ? v : fallback;
            var (groups, mode) = ReleaseGroupPolicy.For(series, ReleaseGroupPolicy.SplitGroups(await Config(ReleaseGroupPolicy.GroupsKey, "")),
                ReleaseGroupPolicy.ParseMode(await Config(ReleaseGroupPolicy.ModeKey, "")));

            var other = (await finder.FindAsync(series, job.EpisodeNumber, await Config("QualityPreference", "1080p"), groups, ct))
                .FirstOrDefault(r => r.Seeders > 0 && r.DownloadLink != job.DownloadLink && r.Title != job.RssTitle
                    && !r.InfoHash.Equals(job.TorrentHash, StringComparison.OrdinalIgnoreCase)
                    && (mode != GroupMode.Only || groups.Count == 0 || ReleaseGroupPolicy.IsPreferred(EpisodeFinder.GroupOf(r.Title), groups)));
            if (other == null) return null;
            await queue.SwapAsync(job.Id, other.DownloadLink, other.Title, ct);
            return (job, other);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Looking for another release of a dead download failed");
            return null;
        }
    }
}
