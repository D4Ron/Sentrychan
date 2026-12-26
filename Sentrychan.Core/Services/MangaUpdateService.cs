using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;

namespace Sentrychan.Core.Services;

public record MangaUpdateReport(int Checked, int WithNewChapters, List<(string Title, string Message)> Updates);

/// <summary>
/// Checks followed manga for new chapters (mirrors AiringStatusRefreshService on the
/// anime side). Re-syncs each manga's chapter list from the source; when new chapters
/// appear on a manga that already had some, it re-caches them and fires a toast.
/// </summary>
public class MangaUpdateService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMangaSourceRegistry _sources;
    private readonly IMangaService _mangaService;
    private readonly ILogger<MangaUpdateService> _logger;

    public MangaUpdateService(
        IDbContextFactory<AppDbContext> dbFactory,
        IMangaSourceRegistry sources,
        IMangaService mangaService,
        ILogger<MangaUpdateService> logger)
    {
        _dbFactory = dbFactory;
        _sources = sources;
        _mangaService = mangaService;
        _logger = logger;
    }

    private const int FailuresToSkip = 3;

    public async Task<MangaUpdateReport> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        List<Models.Manga> library;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            library = await db.Manga.Include(m => m.Chapters).ToListAsync(ct);

        int checkedCount = 0, withNew = 0;
        var updates = new List<(string Title, string Message)>();

        // A source that's down fails for every one of its titles, each after its own long wait. Three in a
        // row and it's left for the next round, so one dead site doesn't hold the others up.
        var failures = new Dictionary<string, int>();

        foreach (var manga in library)
        {
            if (ct.IsCancellationRequested) break;
            if (failures.GetValueOrDefault(manga.Source) >= FailuresToSkip) continue;
            checkedCount++;

            try
            {
                var infos = await _sources.Get(manga.Source).GetChaptersAsync(manga.SourceId, "en", ct);
                failures[manga.Source] = 0;
                if (infos.Count == 0) continue;

                var knownIds = manga.Chapters.Select(c => c.SourceId).ToHashSet();
                var newOnes  = MangaService.NewChapters(manga.Chapters, infos);

                // Only alert when this isn't the first time we've seen the manga's
                // chapters — the initial sync isn't "new chapters".
                bool hadChaptersBefore = manga.Chapters.Count > 0;

                // Ids that changed are worth a sync too, without being news.
                if (infos.Any(i => !knownIds.Contains(i.SourceId)))
                {
                    await _mangaService.SyncChaptersAsync(manga.Id, infos, ct);
                    if (hadChaptersBefore && newOnes.Count > 0)
                    {
                        withNew++;
                        var latest = newOnes.OrderByDescending(c => c.ChapterSort ?? double.MinValue).First();
                        var msg = newOnes.Count == 1
                            ? $"{(latest.ChapterSort != null ? $"Chapter {latest.ChapterNumber}" : latest.Title ?? "A chapter")} is available"
                            : $"{newOnes.Count} new chapters{(latest.ChapterSort != null ? $" (up to {latest.ChapterNumber})" : "")}";
                        updates.Add(($"New chapter — {manga.Title}", msg));
                        _logger.LogInformation("[MangaUpdate] {Title}: {N} new chapters", manga.Title, newOnes.Count);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MangaUpdate] Check failed for {Title}", manga.Title);
                if ((failures[manga.Source] = failures.GetValueOrDefault(manga.Source) + 1) == FailuresToSkip)
                    _logger.LogWarning("[MangaUpdate] {Source} doesn't answer — its other titles wait for the next round", manga.Source);
            }

            await Task.Delay(1500, ct); // pace the source's API
        }

        return new MangaUpdateReport(checkedCount, withNew, updates);
    }
}
