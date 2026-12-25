using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core;
using Sentrychan.Core.Cleanup;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;

namespace Sentrychan.Tests;

[Collection(EnvironmentCollection.Name)] // points SENTRYCHAN_DATA_DIR at a temp folder
public sealed class CleanupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-clean-").FullName;
    private readonly string? _dataDirBefore = Environment.GetEnvironmentVariable(AppPaths.DataDirVariable);
    private readonly Factory _factory;
    private readonly List<string> _recycled = [];

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    public CleanupTests()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, Path.Combine(_root, "data"));
        Directory.CreateDirectory(Library);
        _factory = new Factory(Path.Combine(_root, "t.db"));
        using var db = _factory.CreateDbContext();
        db.Database.Migrate();
        db.AppConfigs.Add(new AppConfig { Key = "LibraryPath", Value = Library });
        db.SaveChanges();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, _dataDirBefore);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Library => Path.Combine(_root, "Library");

    private CleanupService Service() => new(_factory, NullLogger<CleanupService>.Instance)
    {
        Recycle = path => { _recycled.Add(path); Directory.Delete(path, recursive: true); return true; },
    };

    private static string Write(string path, int daysOld = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "12345");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        return path;
    }

    private static void Folder(string path)
    {
        Directory.CreateDirectory(path);
        Directory.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-1));
    }

    [Fact]
    public async Task An_app_with_nothing_to_clean_says_so() => Assert.Empty(await Service().ScanAsync());

    [Fact]
    public async Task Leftovers_go_and_everything_in_use_stays()
    {
        var there = Write(Path.Combine(Library, "_Unmatched", "here.mkv"));
        var otherDrive = OperatingSystem.IsWindows() ? @"Q:\gone\far.mkv" : "far.mkv";
        await using (var db = _factory.CreateDbContext())
        {
            foreach (var path in new[] { there, Path.Combine(Library, "gone.mkv"), otherDrive })
                db.UnmatchedFiles.Add(new UnmatchedFile { FileName = Path.GetFileName(path), FilePath = path });
            db.Series.Add(new Series { MalId = 1, Title = "Show", PosterPath = AppPaths.Combine("ImageCache", "used.jpg") });
            await db.SaveChangesAsync();
        }
        var used = Write(AppPaths.Combine("ImageCache", "used.jpg"));
        var unused = Write(AppPaths.Combine("ImageCache", "unused.jpg"));
        var oldLog = Write(Path.Combine(AppPaths.Logs, "old.log"), daysOld: 20);
        var newLog = Write(Path.Combine(AppPaths.Logs, "new.log"));
        var oldPart = Write(Path.Combine(Library, "Manga", "T", "Chapter 1", "003.jpg.part"), daysOld: 3);
        var cover = Write(AppPaths.Combine("cache", "images", "a.jpg"));
        Folder(Path.Combine(Library, "Empty", "Season 1"));
        Folder(Path.Combine(Library, "Empty"));
        Folder(Path.Combine(Library, ".cache", "ab"));
        Folder(Path.Combine(Library, "_Standalone"));
        Write(Path.Combine(Library, "Show", "e1.mkv"));
        Folder(Path.Combine(Library, "Show", "Extras"));

        var service = Service();
        var items = (await service.ScanAsync()).ToDictionary(i => i.Key);
        Assert.Equal(["folders", "images", "logs", "pages", "posters", "sort"], items.Keys.Order());
        Assert.Equal(1, items["sort"].Count);
        Assert.Equal(3, items["folders"].Count);
        Assert.False(items["images"].Suggested);

        var result = await service.CleanAsync(items.Values.Where(i => i.Suggested).Select(i => i.Key).ToList());
        Assert.Equal((7, 0), (result.Removed, result.Failed));
        Assert.All(new[] { unused, oldLog, oldPart }, f => Assert.False(File.Exists(f)));
        Assert.All(new[] { used, newLog, cover, there }, f => Assert.True(File.Exists(f)));
        Assert.False(Directory.Exists(Path.Combine(Library, "Empty")));
        Assert.True(Directory.Exists(Path.Combine(Library, "Show")));
        Assert.True(Directory.Exists(Path.Combine(Library, ".cache", "ab")));
        await using var after = _factory.CreateDbContext();
        Assert.Equal(2, await after.UnmatchedFiles.CountAsync()); // the one that's there, and the one on the unplugged drive
        Assert.Equal(["images"], (await service.ScanAsync()).Select(i => i.Key));
    }

    [Fact]
    public async Task Read_chapters_and_old_libraries_go_to_the_recycle_bin_only_when_picked()
    {
        string Chapter(string title, int n) { Write(Path.Combine(Library, "Manga", title, $"Chapter {n}", "001.jpg")); return Path.Combine(Library, "Manga", title, $"Chapter {n}"); }
        await using (var db = _factory.CreateDbContext())
        {
            db.Manga.Add(new Manga
            {
                Source = "S", SourceId = "a", Title = "Plain", LastReadChapter = 2,
                Chapters = Enumerable.Range(1, 4).Select(n => new MangaChapter
                    { SourceId = $"{n}", ChapterNumber = $"{n}", ChapterSort = n, DownloadedPath = n == 4 ? Path.Combine(Library, "Manga", "Plain", "Chapter 4") : Chapter("Plain", n) }).ToList(),
            });
            db.Manga.Add(new Manga
            {
                Source = "S", SourceId = "b", Title = "Private", IsCensored = true, LastReadChapter = 9,
                Chapters = [new MangaChapter { SourceId = "p", ChapterNumber = "1", ChapterSort = 1, DownloadedPath = Chapter("Private", 1) }],
            });
            await db.SaveChangesAsync();
            db.MangaChapterBookmarks.Add(new MangaChapterBookmark { ChapterId = (await db.MangaChapters.SingleAsync(c => c.SourceId == "2")).Id });
            await db.SaveChangesAsync();
        }
        Write(AppPaths.Combine("before-preview-import-1", "sentrychan.db"));

        var service = Service();
        var items = (await service.ScanAsync()).ToDictionary(i => i.Key);
        Assert.Equal(["chapters", "libraries", "read"], items.Keys.Order());
        Assert.Equal(["Plain, Chapter 1"], items["read"].Examples); // 2 is bookmarked, 3 unread
        Assert.Equal(["Plain, Chapter 4"], items["chapters"].Examples);
        Assert.False(items["read"].Suggested || items["libraries"].Suggested);
        Assert.DoesNotContain(items.Values.SelectMany(i => i.Examples), e => e.Contains("Private"));

        await service.CleanAsync(["read", "chapters"]);
        Assert.Equal([Path.Combine(Library, "Manga", "Plain", "Chapter 1")], _recycled);
        await using var after = _factory.CreateDbContext();
        Assert.Equal(["2", "3", "p"], (await after.MangaChapters.Where(c => c.DownloadedPath != null).Select(c => c.SourceId).ToListAsync()).Order());
        await service.CleanAsync(["libraries"]);
        Assert.Equal(2, _recycled.Count);
    }
}
