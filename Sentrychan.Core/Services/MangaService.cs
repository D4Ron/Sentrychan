using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Services;

/// <summary>DB-backed manga library + reading progress. Mirrors SeriesService.</summary>
public class MangaService : IMangaService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<MangaService> _logger;

    public MangaService(IDbContextFactory<AppDbContext> dbFactory, ILogger<MangaService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<List<Manga>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Manga.AsNoTracking().OrderByDescending(m => m.AddedAt).ToListAsync(ct);
    }

    public async Task<Manga?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Manga.AsNoTracking()
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == id, ct);
    }

    public async Task<Manga?> GetBySourceIdAsync(string source, string sourceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Manga.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Source == source && m.SourceId == sourceId, ct);
    }

    public async Task<Manga> AddAsync(Manga manga, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var existing = await db.Manga
            .FirstOrDefaultAsync(m => m.Source == manga.Source && m.SourceId == manga.SourceId, ct);
        if (existing != null)
        {
            _logger.LogInformation("[Manga] {Title} already in library", manga.Title);
            return existing;
        }

        db.Manga.Add(manga);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("[Manga] Added {Title} ({Source})", manga.Title, manga.Source);
        return manga;
    }

    public async Task<bool> RemoveAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var manga = await db.Manga.FindAsync([id], ct);
        if (manga == null) return false;
        db.Manga.Remove(manga); // chapters cascade
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task UpdateProgressAsync(int mangaId, double lastReadChapter, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var manga = await db.Manga.FindAsync([mangaId], ct);
        if (manga == null) return;

        // Progress only ever rises — re-reading an earlier chapter shouldn't erase it.
        if (lastReadChapter > manga.LastReadChapter)
        {
            manga.LastReadChapter = lastReadChapter;
            manga.LastCheckedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task FillInfoAsync(int mangaId, string? description, string? coverUrl, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var manga = await db.Manga.FindAsync([mangaId], ct);
        if (manga == null) return;
        if (string.IsNullOrWhiteSpace(manga.Description)) manga.Description = description;
        if (string.IsNullOrWhiteSpace(manga.CoverPath) && !string.IsNullOrEmpty(coverUrl)) manga.CoverPath = coverUrl;
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkAllReadAsync(int mangaId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var manga = await db.Manga.Include(m => m.Chapters).FirstOrDefaultAsync(m => m.Id == mangaId, ct);
        if (manga == null) return;

        foreach (var c in manga.Chapters) c.IsRead = true;

        var top = manga.Chapters.Select(c => c.ChapterSort).Where(n => n.HasValue).DefaultIfEmpty(null).Max();
        var target = top ?? manga.TotalChapters ?? manga.LastReadChapter;
        if (target > manga.LastReadChapter) manga.LastReadChapter = target;
        if (manga.TotalChapters is null or 0 && top.HasValue) manga.TotalChapters = top;

        manga.LastCheckedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveReadingPositionAsync(int chapterId, int lastPage, bool markRead, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var chapter = await db.MangaChapters.FindAsync([chapterId], ct);
        if (chapter == null) return;

        // A novel opens where it was put down, also after going back a little; pages only go forward.
        var isNovel = await db.Manga.Where(m => m.Id == chapter.MangaId).Select(m => m.IsNovel).FirstOrDefaultAsync(ct);
        if (isNovel || lastPage > chapter.LastReadPage) chapter.LastReadPage = lastPage;
        if (markRead && !chapter.IsRead) chapter.IsRead = true;

        // Reading history: one row per chapter, moved to "now" each time it's read.
        var history = await db.MangaReadingHistory.FirstOrDefaultAsync(h => h.ChapterId == chapterId, ct);
        if (history == null)
            db.MangaReadingHistory.Add(new MangaReadingHistory { MangaId = chapter.MangaId, ChapterId = chapterId, LastPage = lastPage });
        else
        {
            history.ReadAt = DateTime.UtcNow;
            history.LastPage = lastPage;
        }

        await db.SaveChangesAsync(ct);

        // Finishing a chapter advances the manga's overall progress.
        if (markRead && chapter.ChapterSort.HasValue)
            await UpdateProgressAsync(chapter.MangaId, chapter.ChapterSort.Value, ct);
    }

    public async Task<List<MangaChapter>> SyncChaptersAsync(
        int mangaId, IEnumerable<MangaChapterInfo> chapters, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var manga = await db.Manga.Include(m => m.Chapters).FirstOrDefaultAsync(m => m.Id == mangaId, ct);
        if (manga == null) return [];

        // Update rows in place, matched on the source's chapter id. This used to clear the
        // list and insert fresh rows, so every refresh (and opening a title refreshes) gave
        // every chapter a new database id — dropping each chapter's saved page, and orphaning
        // anything keyed on the id, like a vault download's resume.
        var prior = manga.Chapters.GroupBy(c => c.SourceId).ToDictionary(g => g.Key, g => g.First());
        var infos = chapters.Select(WithNumber).ToList();
        // Nothing listed is a source that failed quietly, never a title whose chapters all went.
        if (infos.Count == 0) return Ordered(manga);
        var news = NewChapters(manga.Chapters, infos).Select(i => i.SourceId).ToHashSet();
        FollowChangedIds(prior, infos);
        var listed = new HashSet<string>();
        // Chapters that turn up on a title already synced are news (the Updates page);
        // the first sync of a newly added title is not.
        var isFirstSync = prior.Count == 0;
        var now = DateTime.UtcNow;
        var order = 0;

        foreach (var info in infos)
        {
            if (!listed.Add(info.SourceId)) continue; // a source listing the same chapter twice
            if (!prior.TryGetValue(info.SourceId, out var row))
            {
                row = new MangaChapter { SourceId = info.SourceId, FetchedAt = isFirstSync || !news.Contains(info.SourceId) ? null : now };
                manga.Chapters.Add(row);
            }
            row.SourceOrder     = order++;
            row.ChapterNumber   = info.ChapterNumber;
            row.ChapterSort     = info.ChapterSort;
            row.Volume          = info.Volume;
            row.Title           = info.Title;
            row.Language        = info.Language;
            row.ScanlationGroup = info.ScanlationGroup;
            row.Pages           = info.Pages;
            row.PublishedAt     = info.PublishedAt;
        }

        // Chapters the source no longer lists go — unless downloaded, which stay readable. When most
        // of a title vanishes at once the source answered badly (a page of its list, an error), and
        // removing them would take what was read and bookmarked with them.
        var cutShort = prior.Count >= 6 && listed.Count * 2 < prior.Count;
        if (!cutShort) foreach (var gone in manga.Chapters.Where(c => !listed.Contains(c.SourceId) && string.IsNullOrEmpty(c.DownloadedPath)).ToList())
            manga.Chapters.Remove(gone);

        // Track the highest chapter the source lists, for the library "X / Y" readout.
        var maxCh = infos.Select(c => c.ChapterSort).Where(n => n.HasValue).DefaultIfEmpty(null).Max();
        if (maxCh.HasValue && !(cutShort && maxCh < manga.TotalChapters)) manga.TotalChapters = maxCh;
        manga.LastCheckedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ordered(manga);
    }

    private static List<MangaChapter> Ordered(Manga manga) =>
        manga.Chapters.OrderBy(c => c.ChapterSort ?? double.MaxValue).ToList();

    /// <summary>
    /// The listed chapters that are news: a number this title didn't have. The same chapter from
    /// another group, or uploaded again, isn't.
    /// </summary>
    public static List<MangaChapterInfo> NewChapters(IReadOnlyCollection<MangaChapter> known, IEnumerable<MangaChapterInfo> listed)
    {
        var ids = known.Select(c => c.SourceId).ToHashSet();
        var numbers = known.Where(c => c.ChapterSort != null).Select(c => (c.ChapterSort, c.Volume ?? "")).ToHashSet();
        var anyVolume = known.Select(c => c.ChapterSort).ToHashSet();
        var result = new List<MangaChapterInfo>();
        foreach (var info in listed.Select(WithNumber))
        {
            if (!ids.Add(info.SourceId)) continue;
            if (info.ChapterSort != null)
            {
                // A volume only tells two chapters apart when both sides have one.
                if (string.IsNullOrEmpty(info.Volume) || numbers.Contains((info.ChapterSort, "")) ? anyVolume.Contains(info.ChapterSort)
                        : numbers.Contains((info.ChapterSort, info.Volume))) continue;
                numbers.Add((info.ChapterSort, info.Volume ?? ""));
                anyVolume.Add(info.ChapterSort);
            }
            result.Add(info);
        }
        return result;
    }

    /// <summary>Reads the chapter number out of the name, for a source that sent only the name.</summary>
    private static MangaChapterInfo WithNumber(MangaChapterInfo info)
    {
        if (info.ChapterSort != null) return info;
        foreach (var name in new[] { info.ChapterNumber, info.Title })
            if (MangaLibrary.ChapterName.Parse(name) is { Chapter: not null } read
                && (read.IsMarked || double.TryParse(name, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)))
                return info with
                {
                    ChapterNumber = read.Number, ChapterSort = read.Chapter,
                    Volume = info.Volume ?? (read.Volume is { } v ? MangaLibrary.ChapterName.Format(v) : null),
                };
        return info;
    }

    /// <summary>
    /// A source that rebuilt its site, or replaced an upload, lists a chapter under another id. Its
    /// row takes the new id, so what was read, bookmarked and downloaded stays with the chapter
    /// instead of being removed with the old one.
    /// </summary>
    private static void FollowChangedIds(Dictionary<string, MangaChapter> prior, List<MangaChapterInfo> infos)
    {
        var listed = infos.Select(i => i.SourceId).ToHashSet();
        var gone = prior.Values.Where(c => !listed.Contains(c.SourceId)).ToList();
        if (gone.Count == 0) return;
        foreach (var info in infos.Where(i => !prior.ContainsKey(i.SourceId)).ToList())
        {
            if (prior.ContainsKey(info.SourceId)) continue; // listed twice, taken already
            var same = gone.Where(c => string.Equals(c.Language, info.Language, StringComparison.OrdinalIgnoreCase)
                && (info.ChapterSort != null
                    ? c.ChapterSort == info.ChapterSort && (string.IsNullOrEmpty(c.Volume) || string.IsNullOrEmpty(info.Volume) || c.Volume == info.Volume)
                    : c.ChapterSort == null && !string.IsNullOrEmpty(info.Title) && c.Title == info.Title)).ToList();
            var row = same.FirstOrDefault(c => c.ScanlationGroup == info.ScanlationGroup) ?? same.FirstOrDefault();
            if (row == null) continue;
            gone.Remove(row);
            prior.Remove(row.SourceId);
            row.SourceId = info.SourceId;
            prior[info.SourceId] = row;
        }
    }
}
