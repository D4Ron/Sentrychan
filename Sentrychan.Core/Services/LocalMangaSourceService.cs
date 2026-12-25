using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.MangaLibrary;
using Sentrychan.Core.Vault;

namespace Sentrychan.Core.Services;

/// <summary>
/// Reads manga from a local folder — the "import what you already have" source, and it
/// happens to read the exact layout MangaDownloadService writes
/// ({root}/{Title}/{Chapter n}/001.jpg…). Chapters can also be .cbz/.zip archives, sit in volume
/// folders, or be a title's own images when it's a single story. Zero network. Configured via the
/// "LocalMangaPath" AppConfig; SourceIds are paths relative to that root.
/// </summary>
public class LocalMangaSourceService : IMangaSourceService
{
    public string SourceName => "Local";

    // The id is the name: tracked manga already store "Local" as their Source.
    public MangaSourceInfo Info => new("Local", "Local", "all", IsNsfw: false, SupportsLatest: true);

    private const int PageSize = IMangaSourceService.DefaultPageSize;
    private static readonly string[] SortValues = ["Title", "Date modified"];

    // Separates an archive from the chapter's folder inside it. Not allowed in Windows file names.
    private const char InArchive = '|';

    private static string UnpackDir => AppPaths.Combine("cache", "comics");

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<LocalMangaSourceService> _logger;

    public LocalMangaSourceService(IDbContextFactory<AppDbContext> dbFactory, ILogger<LocalMangaSourceService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public const string RootConfigKey = "LocalMangaPath";

    private async Task<string?> RootAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var path = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == RootConfigKey, ct))?.Value;
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? path : null;
        }
        catch { return null; }
    }

    public async Task<List<MangaSearchResult>> SearchAsync(string query, int limit = 20, int page = 1, CancellationToken ct = default)
    {
        var root = await RootAsync(ct);
        if (root == null || page > 1) return []; // local returns everything on page 1

        return Titles(root).Where(t => Matches(t, query))
            .OrderBy(t => TitleOf(t), NaturalComparer.Instance).Take(limit).Select(ToResult).ToList();
    }

    // ── Contract v2 ─────────────────────────────────────────────────

    public FilterList GetFilterList() => new(new SortFilter("Sort by", SortValues, new SortSelection(0, true)));

    public Task<MangaPage> GetPopularAsync(int page, CancellationToken ct = default) =>
        ListAsync(string.Empty, new SortSelection(0, true), page, ct);

    // "Latest" for a folder on disk: whatever changed most recently — a chapter added or re-downloaded.
    public Task<MangaPage> GetLatestAsync(int page, CancellationToken ct = default) =>
        ListAsync(string.Empty, new SortSelection(1, false), page, ct);

    public Task<MangaPage> SearchAsync(string query, int page, FilterList filters, CancellationToken ct = default) =>
        ListAsync(query, filters.Find<SortFilter>("Sort by")?.State ?? new SortSelection(0, true), page, ct);

    private async Task<MangaPage> ListAsync(string query, SortSelection sort, int page, CancellationToken ct)
    {
        var root = await RootAsync(ct);
        if (root == null || page < 1) return MangaPage.Empty;

        var titles = Titles(root).Where(t => Matches(t, query));
        titles = sort.Index == 1
            ? (sort.Ascending ? titles.OrderBy(LastChange) : titles.OrderByDescending(LastChange))
            : (sort.Ascending ? titles.OrderBy(TitleOf, NaturalComparer.Instance)
                              : titles.OrderByDescending(TitleOf, NaturalComparer.Instance));

        var slice = titles.Skip((page - 1) * PageSize).Take(PageSize + 1).ToList();
        return new MangaPage(slice.Take(PageSize).Select(ToResult).ToList(), slice.Count > PageSize);
    }

    /// <summary>A title is a folder in the root, or an archive lying there by itself.</summary>
    private static IEnumerable<FileSystemInfo> Titles(string root) =>
        new DirectoryInfo(root).EnumerateDirectories().Where(IsShown).Cast<FileSystemInfo>()
            .Concat(new DirectoryInfo(root).EnumerateFiles().Where(f => ComicArchive.IsArchive(f.Name)));

    // .cache, .mt_cache and system folders sit in the library too, when that's the folder chosen.
    private static bool IsShown(DirectoryInfo dir) => !dir.Name.StartsWith('.') && !dir.Attributes.HasFlag(FileAttributes.System);

    private static string TitleOf(FileSystemInfo title) => title is FileInfo ? Path.GetFileNameWithoutExtension(title.Name) : title.Name;

    private static bool Matches(FileSystemInfo title, string? query) =>
        string.IsNullOrWhiteSpace(query) || TitleOf(title).Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

    private static MangaSearchResult ToResult(FileSystemInfo title) => new(
        SourceId: title.Name, Title: TitleOf(title), OriginalTitle: null, Description: null,
        CoverUrl: CoverOf(title) ?? string.Empty,
        Status: null, Year: null, LastChapter: null, AltTitles: [], IsAdult: false);

    // A manga folder's own timestamp only moves when a chapter folder is added or removed;
    // pages written into an existing chapter show on the chapter folder.
    private static DateTime LastChange(FileSystemInfo title)
    {
        if (title is not DirectoryInfo dir) return title.LastWriteTimeUtc;
        try
        {
            return dir.EnumerateDirectories().Select(c => c.LastWriteTimeUtc)
                      .Append(dir.LastWriteTimeUtc).Max();
        }
        catch { return dir.LastWriteTimeUtc; }
    }

    public async Task<MangaSearchResult?> GetDetailsAsync(string sourceId, CancellationToken ct = default)
    {
        var root = await RootAsync(ct);
        if (root == null) return null;
        var path = Path.Combine(root, sourceId);
        return Directory.Exists(path) ? ToResult(new DirectoryInfo(path))
            : File.Exists(path) ? ToResult(new FileInfo(path)) : null;
    }

    public async Task<List<MangaChapterInfo>> GetChaptersAsync(string sourceId, string language = "en", CancellationToken ct = default)
    {
        var root = await RootAsync(ct);
        if (root == null) return [];
        var path = Path.Combine(root, sourceId);

        var found = new List<(string Id, string Name, ChapterName Read, int Pages, DateTime Changed)>();
        try
        {
            if (File.Exists(path)) AddArchive(new FileInfo(path), sourceId, null);
            else if (Directory.Exists(path)) AddFolder(new DirectoryInfo(path), sourceId, null, depth: 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Half a list would look as if the rest had been removed.
            _logger.LogWarning(ex, "[LocalManga] Couldn't list the chapters of a title");
            return [];
        }

        return ChapterOrder.Sort(found, c => c.Read.Volume, c => c.Read.Chapter, c => c.Name)
            .Select(c => new MangaChapterInfo(
                c.Id, c.Read.Number, c.Read.Chapter, c.Read.Volume is { } v ? ChapterName.Format(v) : null,
                // The number is shown anyway; what's worth adding is the chapter's own title, or the whole name when there's no number.
                c.Read.Chapter == null ? c.Name : c.Read.ChapterEnd != null ? c.Read.Label : c.Read.Title,
                "local", "Local", c.Pages, c.Changed))
            .ToList();

        void Add(string id, string name, double? volume, int pages, DateTime changed)
        {
            var read = ChapterName.Parse(name);
            found.Add((id, name, read.Volume == null && volume != null ? read with { Volume = volume } : read, pages, changed));
        }

        void AddFolder(DirectoryInfo dir, string id, double? volume, int depth)
        {
            var before = found.Count;
            if (depth < 3)
            {
                foreach (var sub in dir.EnumerateDirectories().Where(IsShown))
                    AddFolder(sub, $"{id}/{sub.Name}", depth == 0 ? null : volume ?? ChapterName.Parse(dir.Name).Volume, depth + 1);
                foreach (var file in dir.EnumerateFiles().Where(f => ComicArchive.IsArchive(f.Name)))
                    AddArchive(file, $"{id}/{file.Name}", depth == 0 ? null : volume ?? ChapterName.Parse(dir.Name).Volume);
            }
            var pages = CountImages(dir.FullName);
            // A few images beside the chapters are the cover, not a chapter.
            if (pages > 0 && (found.Count == before || pages > 3)) Add(id, dir.Name, volume, pages, dir.LastWriteTimeUtc);
        }

        void AddArchive(FileInfo file, string id, double? volume)
        {
            IReadOnlyList<ComicArchive.Part> parts;
            try { parts = ComicArchive.Parts(file.FullName); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("[LocalManga] {File} can't be opened: {Error}", file.Name, ex.Message);
                return;
            }
            var name = Path.GetFileNameWithoutExtension(file.Name);
            foreach (var part in parts)
                Add(part.Folder.Length == 0 ? id : $"{id}{InArchive}{part.Folder}",
                    part.Folder.Length == 0 ? name : part.Name,
                    parts.Count > 1 ? volume ?? ChapterName.Parse(name).Volume : volume, part.Pages.Count, file.LastWriteTimeUtc);
        }
    }

    public async Task<List<string>> GetPageUrlsAsync(string chapterSourceId, bool dataSaver = false, CancellationToken ct = default)
    {
        var root = await RootAsync(ct);
        if (root == null) return [];
        var cut = chapterSourceId.IndexOf(InArchive);
        var path = Path.Combine(root, cut < 0 ? chapterSourceId : chapterSourceId[..cut]);
        if (File.Exists(path))
            return await Task.Run(() => ComicArchive.Unpack(path, cut < 0 ? "" : chapterSourceId[(cut + 1)..], UnpackDir), ct);
        if (!Directory.Exists(path)) return [];

        // Pages 1, 2, 10 — by name alone, 10 came before 2.
        return Directory.EnumerateFiles(path).Where(ComicArchive.IsPage)
            .OrderBy(Path.GetFileName, NaturalComparer.Instance)
            .ToList(); // local file paths — AsyncImage loads these directly
    }

    public string GetChapterWebUrl(string chapterSourceId) => chapterSourceId;

    // ── Helpers ─────────────────────────────────────────────────────

    private static int CountImages(string dir)
    {
        try { return Directory.EnumerateFiles(dir).Count(ComicArchive.IsPage); }
        catch { return 0; }
    }

    private static string? CoverOf(FileSystemInfo title)
    {
        if (title is FileInfo) return ComicArchive.Cover(title.FullName, UnpackDir);
        try
        {
            // The title's own image is its cover; otherwise the first page of the first chapter.
            return Directory.EnumerateFiles(title.FullName).Where(ComicArchive.IsPage).OrderBy(Path.GetFileName, NaturalComparer.Instance).FirstOrDefault()
                ?? Directory.EnumerateFiles(title.FullName, "*", SearchOption.AllDirectories).Where(ComicArchive.IsPage)
                    .OrderBy(f => f, NaturalComparer.Instance).FirstOrDefault()
                ?? Directory.EnumerateFiles(title.FullName, "*", SearchOption.AllDirectories).Where(ComicArchive.IsArchive)
                    .OrderBy(f => f, NaturalComparer.Instance).Select(f => ComicArchive.Cover(f, UnpackDir)).FirstOrDefault();
        }
        catch { return null; }
    }
}
