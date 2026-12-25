using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReactiveUI;
using Sentrychan.Core;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Models.Api;
using Sentrychan.UI.Services;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;

namespace Sentrychan.Tests.UiSmoke;

[Collection(EnvironmentCollection.Name)]
public sealed class SearchAndDownloadsSmokeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-search-").FullName;
    private readonly string? _dataDirBefore = Environment.GetEnvironmentVariable(AppPaths.DataDirVariable);
    private readonly Factory _db;

    public SearchAndDownloadsSmokeTests()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, Path.Combine(_root, "data"));
        _db = new Factory(Path.Combine(_root, "t.db"));
        using var db = _db.CreateDbContext();
        db.Database.Migrate();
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

    /// <summary>Everything answers with nothing, except what <see cref="Answer"/> knows.</summary>
    public class Fake<T> : SeriesDetailSmokeTests.Stub<T> where T : class
    {
        public Func<string, object?[], object?> Answer = (_, _) => null;
        public static T Of(Func<string, object?[], object?> answer)
        {
            var fake = System.Reflection.DispatchProxy.Create<T, Fake<T>>();
            ((Fake<T>)(object)fake).Answer = answer;
            return fake;
        }
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => Answer(method!.Name, args ?? []) ?? base.Invoke(method, args);
    }

    [AvaloniaFact]
    public async Task Search_results_get_the_picture_of_their_show()
    {
        var poster = Path.Combine(_root, "mine.png");
        await File.WriteAllBytesAsync(poster, [1]);
        await using (var db = _db.CreateDbContext())
        {
            db.Series.AddRange(new Series { Title = "Lantern Harbor", MalId = 1, PosterPath = poster }, new Series { Title = "Quiet Hours", MalId = 3, PosterPath = poster, IsCensored = true });
            await db.SaveChangesAsync();
        }
        var titles = Fake<ITitleResolverService>.Of((method, args) =>
        {
            var name = args.FirstOrDefault() as string ?? "";
            var title = name.Contains("Lantern") ? "Lantern Harbor" : name.Contains("Orchard") ? "Clockwork Orchard" : name.Contains("Quiet") ? "Quiet Hours" : name.Contains("Ferry") ? "Midnight Ferry Club" : "Zzz Nobody";
            return method switch
            {
                "ParseRelease" => new ParsedRelease(title, 1, 1, null, null, false),
                "ResolveRelease" when title == "Lantern Harbor" => new ResolvedAnime(1, title, 12, "https://img.example.test/db.jpg", null, 2026, null),
                "ResolveRelease" when title == "Clockwork Orchard" => new ResolvedAnime(2, title, 12, "https://img.example.test/orchard.jpg", null, 2026, null),
                _ => null,
            };
        });
        var asked = new List<string>();
        var shows = Fake<IAnimeApiService>.Of((method, args) =>
        {
            if (method != nameof(IAnimeApiService.SearchAnimeAsync)) return null;
            asked.Add((string)args[0]!);
            return Task.FromResult(new List<AnimeResult> { new() { Title = "Midnight Ferry Club", Titles = [], Images = new() { Jpg = new() { LargeImageUrl = "https://img.example.test/ferry.jpg" } } } });
        });
        var download = ReactiveCommand.Create<ReleaseResultRowVm>(_ => { });
        var rows = new[] { "[Grp] Lantern Harbor - 05 (1080p).mkv", "[Grp] Clockwork Orchard - 02 (720p).mkv", "[Grp] Midnight Ferry Club - 01.mkv", "[Other] Midnight Ferry Club - 02 (1080p).mkv", "[Grp] Quiet Hours - 01.mkv", "Something nobody knows" }
            .Select((t, i) => new ReleaseResultRowVm(new ReleaseResult { Title = t, SizeDisplay = "1.4 GiB", Seeders = 200 - i * 20, Leechers = i, PublishedAt = new DateTime(2026, 12, 20), IsTrusted = i < 2 }, download)).ToList();

        var covers = new ReleaseCovers(_db, titles, shows, null);
        await covers.FindAsync(rows, secretMode: false, CancellationToken.None);

        Assert.Equal([poster, "https://img.example.test/orchard.jpg", "https://img.example.test/ferry.jpg", "https://img.example.test/ferry.jpg", null, null], rows.Select(r => r.CoverUrl));
        Assert.Equal(3, asked.Count); // once per show, and not for those known here
        await covers.FindAsync(rows, secretMode: false, CancellationToken.None);
        Assert.Equal(3, asked.Count);
        Assert.Null(rows[2].ParsedQuality);

        var vm = new DownloadHubViewModel(Fake<IReleaseProviders>.Of((m, _) => m == "get_HasSearch" ? true : null), Fake<IDownloadPickerService>.Of((_, _) => null), _db);
        var window = new Window { Width = 1150, Height = 760, Content = new DownloadHubView { DataContext = vm } };
        window.Show();
        for (var i = 0; i < 20; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        foreach (var row in rows) vm.TrendingResults.Add(row);
        Capture(window, "search");
        window.Close();
    }

    [AvaloniaFact]
    public async Task The_downloads_page_draws()
    {
        await using (var db = _db.CreateDbContext())
        {
            var show = new Series { Title = "Lantern Harbor", MalId = 1 };
            db.Series.Add(show);
            await db.SaveChangesAsync();
            db.DownloadJobs.AddRange(
                new DownloadJob { SeriesId = show.Id, EpisodeNumber = 5, RssTitle = "[Grp] Lantern Harbor - 05 (1080p).mkv", Status = JobStatus.Downloading, Backend = DownloadBackend.MonoTorrent },
                new DownloadJob { SeriesId = show.Id, EpisodeNumber = 4, RssTitle = "[Grp] Lantern Harbor - 04 (1080p).mkv", Status = JobStatus.Completed, CompletedAt = DateTime.UtcNow.AddDays(-40), CreatedAt = DateTime.UtcNow.AddDays(-40) },
                new DownloadJob { SeriesId = show.Id, EpisodeNumber = 3, RssTitle = "[Grp] Lantern Harbor - 03 (1080p).mkv", Status = JobStatus.Failed, CreatedAt = DateTime.UtcNow.AddDays(-60) });
            await db.SaveChangesAsync();
        }
        var vm = new DownloadsViewModel(_db, null);
        var window = new Window { Width = 1150, Height = 760, Content = new DownloadsView { DataContext = vm } };
        window.Show();
        vm.LoadJobsCommand.Execute().Subscribe();
        for (var i = 0; i < 60; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        Capture(window, "downloads");
        window.Close();
    }

    private static void Capture(TopLevel window, string name)
    {
        for (var i = 0; i < 8; i++) Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, name + ".png"));
    }
}
