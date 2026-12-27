using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;
using Sentrychan.UI.Controls;
using SkiaSharp;
using System.Collections.Concurrent;
using System.Net;

namespace Sentrychan.Tests.UiSmoke;

/// <summary>Pages coming from a source that's slow, busy or missing some, over a real connection.</summary>
[Collection(EnvironmentCollection.Name)]
public sealed class PageLoadingTests : IDisposable
{
    private readonly HttpListener _server = new();
    private readonly string _at;
    private readonly ConcurrentDictionary<string, int> _asked = new();
    private readonly string _run = Guid.NewGuid().ToString("N"); // never an address from an earlier run's cache

    public PageLoadingTests()
    {
        AsyncImage.PrivateMode = true; // nothing onto the disk
        var port = 0;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        _at = $"http://127.0.0.1:{port}/";
        _server.Prefixes.Add(_at);
        _server.Start();
        using var map = new SKBitmap(300, 400);
        map.Erase(SKColors.Coral);
        var page = map.Encode(SKEncodedImageFormat.Png, 90).ToArray();
        _ = Task.Run(async () =>
        {
            while (_server.IsListening)
            {
                HttpListenerContext c;
                try { c = await _server.GetContextAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    var name = Path.GetFileNameWithoutExtension(c.Request.Url!.AbsolutePath);
                    var time = _asked.AddOrUpdate(name, 1, (_, n) => n + 1);
                    try
                    {
                        await Task.Delay(60);
                        c.Response.StatusCode = name == "missing" ? 404 : name == "busy" && time < 3 ? 503 : 200;
                        if (c.Response.StatusCode == 200) await c.Response.OutputStream.WriteAsync(page);
                        c.Response.Close();
                    }
                    catch { /* hung up on */ }
                });
            }
        });
    }

    public void Dispose()
    {
        AsyncImage.PrivateMode = false;
        _server.Close();
    }

    private string Page(object name) => $"{_at}{_run}/{name}.png";

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
        Assert.True(done());
    }

    [AvaloniaFact]
    public async Task Skipping_ahead_only_fetches_the_page_stopped_at()
    {
        var image = new AsyncImage { Retries = 2 };
        var window = new Window { Content = image };
        window.Show();
        for (var i = 0; i <= 25; i++)
        {
            image.Url = Page(i);
            AsyncImage.Prefetch([Page(i + 1), Page(i + 2)], null); // as the reader does
            await Task.Delay(15);
            Dispatcher.UIThread.RunJobs();
        }
        await Until(() => image.Source != null);
        Assert.False(image.IsLoading || image.HasFailed);
        await Until(() => _asked.ContainsKey("26") && _asked.ContainsKey("27")); // and what comes next is on its way
        await Task.Delay(200);
        Assert.InRange(_asked.Count, 3, 6);
        Assert.All(_asked.Values, n => Assert.Equal(1, n)); // none of them twice
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_busy_source_is_asked_again_and_a_missing_page_says_so()
    {
        var image = new AsyncImage { Retries = 2, Url = Page("busy") };
        await Until(() => image.Source != null);
        Assert.Equal(3, _asked["busy"]);

        image.Url = Page("missing");
        await Until(() => image.HasFailed);
        Assert.False(image.IsLoading);
        Assert.Equal(1, _asked["missing"]); // asking again won't bring it

        image.Url = Page("fine");
        Assert.False(image.HasFailed);
        await Until(() => image.Source != null);
    }

    private sealed class Shelf(Func<string, List<string>> pages) : IMangaSourceService
    {
        public string SourceName => "Shelf";
        public string GetChapterWebUrl(string id) => "https://example.test/" + id;
        public Task<List<MangaSearchResult>> SearchAsync(string query, int limit = 20, int page = 1, CancellationToken ct = default) => Task.FromResult(new List<MangaSearchResult>());
        public Task<MangaSearchResult?> GetDetailsAsync(string sourceId, CancellationToken ct = default) => Task.FromResult<MangaSearchResult?>(null);
        public Task<List<MangaChapterInfo>> GetChaptersAsync(string sourceId, string language = "en", CancellationToken ct = default) => Task.FromResult(new List<MangaChapterInfo>());
        public Task<List<string>> GetPageUrlsAsync(string chapterSourceId, bool dataSaver = false, CancellationToken ct = default) => Task.FromResult(pages(chapterSourceId));
    }

    [AvaloniaFact]
    public async Task The_reader_can_be_skipped_through_and_a_missing_page_asked_for_again()
    {
        var before = ReactiveUI.RxApp.MainThreadScheduler;
        ReactiveUI.RxApp.MainThreadScheduler = Avalonia.ReactiveUI.AvaloniaScheduler.Instance; // as in the app
        try
        {
            var broken = true;
            var asked = 0;
            var shelf = new Shelf(_ => { asked++; return Enumerable.Range(0, 30).Select(i => Page(i == 20 && broken ? "missing" : i)).ToList(); });
            var book = new Manga { Id = 1, Title = "Paper Lantern", Source = "Shelf", SourceId = "1" };
            var chapter = new MangaChapter { Id = 1, MangaId = 1, SourceId = "1", ChapterNumber = "1" };
            var saving = new TaskCompletionSource();
            var saved = new List<int>();
            var vm = new MangaReaderViewModel(book, [chapter], 0, SeriesDetailSmokeTests.Stub<IMangaService>.Create(), shelf, () => { },
                savePosition: async (_, page) => { await saving.Task; lock (saved) saved.Add(page); }); // a disk that takes its time
            var view = new MangaReaderView { DataContext = vm };
            var window = new Window { Width = 1000, Height = 760, Content = view };
            window.Show();
            await vm.InitializeAsync();
            var image = view.GetVisualDescendants().OfType<AsyncImage>().Single(i => i.Name == "PagedImage");
            await Until(() => image.Source != null);

            // Twenty pages on, as fast as the key repeats, and none of it waits for the place to be saved.
            for (var i = 0; i < 20; i++) { vm.NextPageCommand.Execute().Subscribe(); await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            Assert.Equal(20, vm.PageIndex);
            await Until(() => image.HasFailed);
            Assert.True(_asked.Count < 14, $"{_asked.Count} pages were fetched on the way");
            var frame = window.CaptureRenderedFrame();
            if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is { Length: > 0 } dir) { Directory.CreateDirectory(dir); frame!.Save(Path.Combine(dir, "reader-missing.png")); }

            // Asked again: the source has a new address for it, and the page stays the same one.
            broken = false;
            vm.RetryPageCommand.Execute().Subscribe();
            await Until(() => image.Source != null && !image.HasFailed);
            Assert.Equal((20, 2), (vm.PageIndex, asked));

            for (var i = 0; i < 12; i++) { vm.PrevPageCommand.Execute().Subscribe(); await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            await Until(() => image.Source != null && !image.IsLoading);
            Assert.Equal(8, vm.PageIndex);
            saving.SetResult();
            await Until(() => { lock (saved) return saved.LastOrDefault() == 8; });
            Assert.True(saved.Count < 10); // the last place, not every one on the way
            window.Close();
        }
        finally { ReactiveUI.RxApp.MainThreadScheduler = before; }
    }
}
