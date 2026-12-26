using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReactiveUI;
using Sentrychan.Core;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.MangaLibrary;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;

namespace Sentrychan.Tests.UiSmoke;

/// <summary>The novel shelf, the chapter list of a long book, and the reader keeping its place.</summary>
[Collection(EnvironmentCollection.Name)]
public sealed class NovelSmokeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-novels-").FullName;
    private readonly string? _dataDirBefore = Environment.GetEnvironmentVariable(AppPaths.DataDirVariable);
    private readonly Factory _db;
    private readonly MangaService _books;

    public NovelSmokeTests()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, Path.Combine(_root, "data"));
        _db = new Factory(Path.Combine(_root, "t.db"));
        using var db = _db.CreateDbContext();
        db.Database.Migrate();
        _books = new MangaService(_db, NullLogger<MangaService>.Instance);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, _dataDirBefore);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    private sealed class Shop : IMangaSourceService
    {
        public Func<string, string?> Text = _ => null;
        public List<string> Asked = [];
        public bool Novel = true;
        public string SourceName => Novel ? "Paper Mill" : "Comics";
        public bool IsNovel => Novel;
        public bool SupportsBrowse => true;
        public Task<List<MangaSearchResult>> SearchAsync(string query, int limit = 20, int page = 1, CancellationToken ct = default) { Asked.Add(query); return Task.FromResult(new List<MangaSearchResult>()); }
        public Task<MangaSearchResult?> GetDetailsAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<MangaSearchResult?>(new(id, id, null, "A lighthouse keeper finds a door in the sea, and on the far side of it a town that has been waiting for him by name since before he was born.", "", null, null, null, [], false));
        public Task<List<MangaChapterInfo>> GetChaptersAsync(string id, string language = "en", CancellationToken ct = default) => Task.FromResult(new List<MangaChapterInfo>());
        public Task<List<string>> GetPageUrlsAsync(string id, bool dataSaver = false, CancellationToken ct = default) => Task.FromResult(new List<string>());
        public Task<string?> GetChapterTextAsync(string id, CancellationToken ct = default) { lock (Asked) Asked.Add(id); return Task.FromResult(Text(id)); }
        public string GetChapterWebUrl(string id) => "https://example.test/" + id;
    }

    private sealed class Shelf(params IMangaSourceService[] sources) : IMangaSourceRegistry
    {
        public IReadOnlyList<IMangaSourceService> Sources => sources;
        public IMangaSourceService Default => sources[0];
        public IMangaSourceService Get(string? name) => sources.FirstOrDefault(s => s.SourceName == name) ?? sources[0];
        public void Add(IMangaSourceService source) { }
    }

    private static string Prose(int paragraphs) => "1. The Door in the Sea\r\n\r\n" + string.Join("\n\n", Enumerable.Range(1, paragraphs).Select(i =>
        $"The lamp turned, as it had turned every night of the {i} winters he had kept it, and the water below gave back the light in pieces. He counted them out of habit. Tonight there was one too many, and it did not move with the others."));

    private async Task<Manga> BookAsync(string title, int chapters, double read = 0, int daysAgo = 30)
    {
        var m = await _books.AddAsync(new Manga { Source = "Paper Mill", SourceId = title, Title = title, IsNovel = true, AddedAt = DateTime.UtcNow.AddDays(-daysAgo) });
        await _books.SyncChaptersAsync(m.Id, Enumerable.Range(1, chapters).Select(i => new MangaChapterInfo($"{title}-{i}", $"{i}", i, null, i == 1 ? "1. The Door in the Sea" : $"{i}. What the Tide Left, Part {i}", "en", "Paper Mill", 0, new DateTime(2026, 1, 1).AddHours(i))));
        if (read > 0) await _books.UpdateProgressAsync(m.Id, read);
        return (await _books.GetByIdAsync(m.Id))!;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }

    private static Window Show(Control view, string name)
    {
        var window = new Window { Width = 1150, Height = 760, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Capture(window, name);
        return window;
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is not { Length: > 0 } folder) return;
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
        window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png"));
    }

    [AvaloniaFact]
    public async Task A_title_stands_on_one_shelf_with_its_story_and_continues_from_there()
    {
        await BookAsync("The Lighthouse Above", 3241, read: 5, daysAgo: 2);
        await BookAsync("Sparrow Accountant", 40, read: 40);
        await BookAsync("A Long Way to the Kettle", 12);
        var vm = new MangaLibraryViewModel(_books, new Shelf(new Shop { Novel = false }, new Shop()), null, _ => { }, novelMode: true);
        Manga? opened = null;
        vm.ReadHandler = m => { opened = m; return Task.CompletedTask; };
        await vm.LoadAsync();
        await Until(() => vm.ContinueList.Count == 1 && vm.ContinueList[0].Blurb.StartsWith("A lighthouse"));

        Assert.False(vm.ShowRecent);
        Assert.Equal("Chapter 5 of 3,241 read", vm.ContinueList[0].ChapterProgress.Replace('\u00A0', ',').Replace('\u202F', ',').Replace('.', ','));
        Assert.Single(vm.CompletedList);
        Assert.Single(vm.PlanList);
        vm.ContinueList[0].ReadCommand.Execute().Subscribe();
        await Until(() => opened?.Title == "The Lighthouse Above");
        Assert.StartsWith("A lighthouse", (await _books.GetByIdAsync(opened!.Id))!.Description);

        var window = Show(new MangaLibraryView { DataContext = vm }, "novels-shelf");
        vm.LibraryCategory = "Reading";
        Assert.Equal("The Lighthouse Above", Assert.Single(vm.ReadingList).Title);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Saved_chapters_read_without_the_source()
    {
        MangaDownloadService.TextPause = TimeSpan.Zero;
        await using (var db = _db.CreateDbContext()) { db.AppConfigs.Add(new AppConfig { Key = "LibraryPath", Value = _root }); await db.SaveChangesAsync(); }
        var book = await BookAsync("The Lighthouse: Above?", 30, read: 5);
        // A second volume that starts from one again, with the same names.
        await using (var db = _db.CreateDbContext())
        {
            db.MangaChapters.Add(new MangaChapter { MangaId = book.Id, SourceId = "v2-6", ChapterNumber = "6", ChapterSort = 6.0001, Title = "6. What the Tide Left, Part 6" });
            await db.SaveChangesAsync();
        }
        book = (await _books.GetByIdAsync(book.Id))!;
        var shop = new Shop { Text = id => $"{id}\n\n{Prose(30)}" };
        var downloads = new MangaDownloadService(new Shelf(shop), _books, _db, NullLogger<MangaDownloadService>.Instance);
        var vm = new MangaDetailViewModel(book, _books, shop, downloads, () => { }, _ => { });
        var window = new Window { Width = 1150, Height = 760, Content = new MangaDetailView { DataContext = vm } };
        window.Show();
        await vm.InitializeAsync();
        await Until(() => vm.VisibleChapters.Count == 31);
        vm.DownloadNextCommand.Execute("10").Subscribe();
        await Until(() => vm.Chapters.Count(c => c.IsDownloaded) == 10);
        Assert.Equal("10 of 31 chapters downloaded", vm.DownloadSummary);
        Capture(window, "novels-offline");

        await using (var db = _db.CreateDbContext())
        {
            var saved = await db.MangaChapters.Where(c => c.DownloadedPath != null).ToListAsync();
            Assert.Equal(10, saved.Select(c => c.DownloadedPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(saved, c => Assert.StartsWith(Path.Combine(_root, "Novels", "The Lighthouse_ Above_"), c.DownloadedPath));
            Assert.StartsWith("v2-6", await MangaDownloadService.SavedTextAsync(saved.Single(c => c.SourceId == "v2-6")));
        }

        // The source is gone: what was saved still opens, the rest says why not.
        shop.Asked.Clear();
        shop.Text = _ => throw new HttpRequestException("no such host");
        book = (await _books.GetByIdAsync(book.Id))!;
        var chapters = book.Chapters.OrderBy(c => c.ChapterSort).ToList();
        var reader = new MangaReaderViewModel(book, chapters, chapters.FindIndex(c => c.SourceId.EndsWith("Above?-7")), _books, shop, () => { });
        await reader.InitializeAsync();
        Assert.True(reader.HasText);
        Assert.Contains("The lamp turned", reader.ChapterText);
        Assert.Empty(shop.Asked);

        // Taking it away again removes the file.
        var row = vm.Chapters.First(c => c.IsDownloaded);
        var folder = row.Chapter.DownloadedPath!;
        row.RemoveDownloadCommand.Execute().Subscribe();
        row.RemoveDownloadCommand.Execute().Subscribe();
        await Until(() => !row.IsDownloaded);
        Assert.False(Directory.Exists(folder));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Without_a_novel_source_nothing_else_is_searched()
    {
        var comics = new Shop { Novel = false };
        var vm = new MangaLibraryViewModel(_books, new Shelf(comics), null, _ => { }, novelMode: true) { SearchQuery = "lighthouse" };
        await vm.LoadAsync();
        vm.SearchCommand.Execute().Subscribe();
        vm.BrowseCommand.Execute("Popular").Subscribe();
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.NeedsSource);
        Assert.Empty(comics.Asked);
        Show(new MangaLibraryView { DataContext = vm }, "novels-no-source").Close();
    }

    [AvaloniaFact]
    public async Task A_long_book_lists_only_what_is_on_screen_and_opens_at_the_next_chapter()
    {
        var book = await BookAsync("The Lighthouse Below", 3241, read: 1200);
        var vm = new MangaDetailViewModel(book, _books, new Shop(), SeriesDetailSmokeTests.Stub<IMangaDownloadService>.Create(), () => { }, _ => { });
        var view = new MangaDetailView { DataContext = vm };
        var window = new Window { Width = 1150, Height = 760, Content = view };
        window.Show();
        await vm.InitializeAsync();
        await Until(() => vm.VisibleChapters.Count == 3241);
        await Until(() => Rows(view).Any(r => r.Chapter.ChapterNumber == "1201"));
        Assert.InRange(Rows(view).Count, 1, 60);
        Capture(window, "novels-chapters");

        vm.ChapterFind = "32";
        Assert.All(vm.VisibleChapters, c => Assert.StartsWith("32", c.Chapter.ChapterNumber));
        vm.ChapterFind = "door in";
        Assert.Single(vm.VisibleChapters);
        window.Close();

        static List<MangaChapterVm> Rows(Control view) =>
            view.GetVisualDescendants().OfType<Button>().Where(b => b.Content as string == "Read").Select(b => b.DataContext).OfType<MangaChapterVm>().ToList();
    }

    [AvaloniaFact]
    public async Task The_reader_opens_where_it_was_left_and_goes_on_only_at_the_end()
    {
        var book = await BookAsync("The Lighthouse Below", 3);
        var shop = new Shop { Text = id => id.EndsWith("-3") ? "Short, and the last." : Prose(40) };
        var chapters = book.Chapters.OrderBy(c => c.ChapterSort).ToList();
        var (vm, view, window, scroll) = await OpenAsync(book, chapters, 0, shop);

        Assert.DoesNotContain("The Door in the Sea", vm.ChapterText); // it's the heading already
        Assert.Contains("min left", vm.PlaceText);
        Capture(window, "novel-reader");

        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await Until(() => vm.Place > 0);
        Assert.InRange(scroll.Offset.Y, 300, scroll.Viewport.Height);
        Assert.False(chapters[0].IsRead);

        // Bigger letters: the same place, further down.
        var before = vm.Place;
        var offset = scroll.Offset.Y;
        for (var i = 0; i < 5; i++) vm.IncreaseFontCommand.Execute().Subscribe();
        await Until(() => scroll.Offset.Y > offset + 20);
        Assert.Equal(before, vm.Place, 2);

        // Closed and opened again.
        vm.CloseCommand.Execute().Subscribe();
        await Until(() => Saved(chapters[0].Id).LastReadPage > 0);
        window.Close();
        Assert.False(Saved(chapters[0].Id).IsRead);
        (vm, view, window, scroll) = await OpenAsync(book, (await _books.GetByIdAsync(book.Id))!.Chapters.OrderBy(c => c.ChapterSort).ToList(), 0, shop);
        await Until(() => scroll.Offset.Y > 100);
        Assert.Equal(before, vm.Place, 2);

        // To the end: read, the next one fetched already, and the same key goes on.
        window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None);
        await Until(() => Saved(chapters[0].Id).IsRead);
        Assert.Equal("Finished", vm.PlaceText);
        await Until(() => { lock (shop.Asked) return shop.Asked.Contains(chapters[1].SourceId); });
        Capture(window, "novel-reader-end");
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await Until(() => vm.ChapterHeading.StartsWith("2.") && vm.HasText && scroll.Offset.Y == 0);
        Assert.False(Saved(chapters[1].Id).IsRead);
        Assert.Equal(1, shop.Asked.Count(a => a == chapters[1].SourceId));

        // Skipped past: not read. The last one fits the window: read as soon as it's seen.
        vm.NextChapterCommand.Execute().Subscribe();
        await Until(() => Saved(chapters[2].Id).IsRead);
        Assert.False(Saved(chapters[1].Id).IsRead);
        Assert.False(vm.HasNextChapter);
        foreach (var page in new[] { "Paper", "White", "Black" }) { vm.SetPageCommand.Execute(page).Subscribe(); }
        vm.SetPageCommand.Execute("Paper").Subscribe();
        Capture(window, "novel-reader-paper");
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_chapter_that_fails_says_so_and_can_be_asked_again()
    {
        var book = await BookAsync("The Lighthouse Below", 2);
        var broken = true;
        var shop = new Shop { Text = _ => broken ? throw new HttpRequestException("No route.") : Prose(3) };
        var (vm, _, window, _) = await OpenAsync(book, book.Chapters.OrderBy(c => c.ChapterSort).ToList(), 0, shop, text: false);
        Assert.Contains("No route.", vm.LoadError);
        Assert.False(vm.IsLoading);
        Capture(window, "novel-reader-failed");
        broken = false;
        vm.RetryCommand.Execute().Subscribe();
        await Until(() => vm.HasText && vm.LoadError == null);
        window.Close();
    }

    private async Task<(MangaReaderViewModel, MangaReaderView, Window, ScrollViewer)> OpenAsync(Manga book, List<MangaChapter> chapters, int start, Shop shop, bool text = true)
    {
        var vm = new MangaReaderViewModel(book, chapters, start, _books, shop, () => { });
        var view = new MangaReaderView { DataContext = vm };
        var window = new Window { Width = 1150, Height = 760, Content = view };
        window.Show();
        await vm.InitializeAsync();
        if (text) await Until(() => vm.HasText);
        for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        view.Focus();
        return (vm, view, window, view.GetVisualDescendants().OfType<NovelReaderView>().Single().GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "Scroll"));
    }

    private MangaChapter Saved(int id)
    {
        using var db = _db.CreateDbContext();
        return db.MangaChapters.AsNoTracking().First(c => c.Id == id);
    }

    [Fact]
    public void Text_is_laid_out_counted_and_measured()
    {
        Assert.Equal("One line.\n\nTwo\nlines.", NovelText.Tidy("Chapter 5: Rain\n \n\n One line. \r\n\r\n\r\nTwo\nlines.\n", "Chapter 5 - Rain"));
        Assert.Equal("Rain", NovelText.Tidy("Rain", "Rain")); // all there is
        Assert.Equal(4, NovelText.Words("It's half-past nine… now"));
        Assert.Equal(5, NovelText.Words("灯台守は海の扉へ行く"));
        Assert.Equal(5, NovelText.MinutesLeft(2300, 0.5));
        Assert.Equal(0, NovelText.MinutesLeft(2300, 1));
        Assert.Equal(0.342, NovelText.FromMark(NovelText.ToMark(0.342)), 3);
    }
}
