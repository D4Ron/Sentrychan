using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;
using Sentrychan.Tests.UiSmoke;

namespace Sentrychan.Tests;

/// <summary>
/// Files another program puts in the downloads folder, for a show tracked only as its first season:
/// a later season matches the show's title, but is not the tracked season's episodes.
/// </summary>
public sealed class WatchedSeasonTests : IDisposable
{
    private const string Show = "ReZero kara Hajimeru Isekai Seikatsu (2016)";

    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-watch-").FullName;
    private string Downloads => Path.Combine(_root, "Downloads");
    private string Library => Path.Combine(_root, "Library");

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task<(FileMovementPipeline Pipeline, Factory Db)> SetUpAsync(params Series[] extra)
    {
        Directory.CreateDirectory(Downloads);
        Directory.CreateDirectory(Library);
        var factory = new Factory(Path.Combine(_root, "t.db"));
        await using (var db = factory.CreateDbContext())
        {
            db.Database.Migrate();
            db.AppConfigs.Add(new AppConfig { Key = "LibraryPath", Value = Library });
            db.AppConfigs.Add(new AppConfig { Key = "DownloadPath", Value = Downloads + Path.DirectorySeparatorChar });
            db.Series.Add(new Series
            {
                MalId = 31240, Title = "Re:Zero kara Hajimeru Isekai Seikatsu", SeasonNumber = 1,
                TotalEpisodes = 25, Year = 2016, LastEpisodeNumber = 25,
            });
            db.Series.AddRange(extra);
            await db.SaveChangesAsync();
        }
        // The resolver isn't ready: only the fuzzy title match is left, which is what matched the real files.
        var pipeline = new FileMovementPipeline(factory, new EpisodeNormalizer(),
            SeriesDetailSmokeTests.Stub<ITitleResolverService>.Create(), SeriesDetailSmokeTests.Stub<IMediator>.Create(),
            NullLogger<FileMovementPipeline>.Instance);
        pipeline.FolderQuietTime = TimeSpan.Zero;
        return (pipeline, factory);
    }

    private string Download(string relative)
    {
        var path = Path.Combine(Downloads, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, 4096).ToArray());
        return path;
    }

    private string InShow(params string[] parts) => Path.Combine([Library, Show, .. parts]);

    [Fact]
    public async Task A_later_season_goes_to_its_own_folder_and_leaves_the_tracked_season_alone()
    {
        var (pipeline, factory) = await SetUpAsync();
        const string name = "[Grp] ReZero kara Hajimeru Isekai Seikatsu S4 - 01 [BD 1920x1080 x264 FLAC].mkv";
        var file = Download(Path.Combine("ReZero kara Hajimeru Isekai Seikatsu S4", name));

        await pipeline.OnFileSystemEventAsync(file);

        Assert.True(File.Exists(InShow("Season 04", name)));
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(InShow("Season 01")));
        await using var db = factory.CreateDbContext();
        Assert.Empty(db.DownloadJobs); // no record that says "episode 1 of season 1 is here"
        Assert.Equal(25, db.Series.Single().LastEpisodeNumber);
    }

    [Fact]
    public async Task Its_bonus_shorts_go_to_extras_however_they_are_numbered()
    {
        var (pipeline, factory) = await SetUpAsync();
        const string name = "[Grp] ReZero kara Hajimeru Isekai Seikatsu S4 - Break Time 03 [BD 1920x1080 x264 FLAC].mkv";
        var file = Download(Path.Combine("ReZero kara Hajimeru Isekai Seikatsu S4", "Extras", "Break Time", name));

        await pipeline.OnFileSystemEventAsync(file);

        Assert.True(File.Exists(InShow("Extras", name)));
        Assert.False(Directory.Exists(InShow("Season 01")));
        await using var db = factory.CreateDbContext();
        Assert.Empty(db.DownloadJobs);
    }

    [Fact]
    public async Task A_folder_can_name_the_season_when_the_files_do_not()
    {
        var (pipeline, _) = await SetUpAsync();
        const string name = "[Grp] ReZero kara Hajimeru Isekai Seikatsu - 02 (1080p).mkv";
        var file = Download(Path.Combine("ReZero kara Hajimeru Isekai Seikatsu Season 3", name));

        await pipeline.OnFileSystemEventAsync(file);

        Assert.True(File.Exists(InShow("Season 03", name))); // season 2's length unknown: its number stays unsure, so the name stays
        Assert.False(Directory.Exists(InShow("Season 01")));
    }

    [Fact]
    public async Task The_tracked_seasons_own_episode_is_still_filed_and_counted()
    {
        var (pipeline, factory) = await SetUpAsync();
        var file = Download("[Grp] ReZero kara Hajimeru Isekai Seikatsu - 05 (1080p).mkv");

        await pipeline.OnFileSystemEventAsync(file);

        Assert.True(File.Exists(InShow("Season 01", "ReZero kara Hajimeru Isekai Seikatsu S01E05.mkv")));
        await using var db = factory.CreateDbContext();
        Assert.Equal(5, db.DownloadJobs.Single().EpisodeNumber);
    }

    [Fact]
    public async Task A_later_season_tracked_on_its_own_is_filed_as_that_series()
    {
        var (pipeline, factory) = await SetUpAsync(new Series
        {
            MalId = 99, Title = "Re:Zero kara Hajimeru Isekai Seikatsu 4th Season", SeasonNumber = 4, TotalEpisodes = 12, Year = 2026,
        });
        var file = Download("[Grp] ReZero kara Hajimeru Isekai Seikatsu S4 - 03 (1080p).mkv");

        await pipeline.OnFileSystemEventAsync(file);

        await using var db = factory.CreateDbContext();
        var job = db.DownloadJobs.Include(j => j.Series).Single();
        Assert.Equal((4, 3), (job.Series!.SeasonNumber, job.EpisodeNumber));
        Assert.Contains("Season 04", job.FinalFilePath);
    }

    /// <summary>A resolver that knows the show's seasons and nothing else.</summary>
    private sealed class Seasons(params ResolvedAnime[] chain) : ITitleResolverService
    {
        public bool IsReady => true;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ParsedRelease ParseRelease(string releaseName) => new(releaseName, null, 1, null, null, false);
        public ResolvedAnime? ResolveRelease(string releaseName) => null;
        public ResolvedAnime? ResolveTitle(string title, int season = 1) => null;
        public List<ResolvedAnime> Search(string query, int limit = 20) => [];
        public ResolvedAnime? GetByMalId(int malId) => chain.FirstOrDefault(a => a.MalId == malId);
        public IReadOnlyList<ResolvedAnime> GetSeasonChain(int malId) => chain.Any(a => a.MalId == malId) ? chain : [];
    }

    [Fact]
    public async Task A_later_season_the_database_knows_joins_the_show_without_being_followed()
    {
        var (_, factory) = await SetUpAsync();
        var seasons = new Seasons(
            SeasonLayoutTests.A(31240, "Re:Zero kara Hajimeru Isekai Seikatsu", 25, 2016),
            SeasonLayoutTests.A(61316, "Re:Zero kara Hajimeru Isekai Seikatsu 4th Season", 19, 2026));
        var pipeline = new FileMovementPipeline(factory, new EpisodeNormalizer(), seasons,
            SeriesDetailSmokeTests.Stub<IMediator>.Create(), NullLogger<FileMovementPipeline>.Instance) { FolderQuietTime = TimeSpan.Zero };
        var before = Sentrychan.Core.Library.SeasonLayout.Resolver;
        Sentrychan.Core.Library.SeasonLayout.Resolver = seasons;
        try
        {
            var file = Download(Path.Combine("ReZero kara Hajimeru Isekai Seikatsu S4",
                "[Grp] ReZero kara Hajimeru Isekai Seikatsu S4 - 02 [BD 1920x1080 x264 FLAC].mkv"));
            await pipeline.OnFileSystemEventAsync(file);

            Assert.True(File.Exists(InShow("Season 04", "ReZero kara Hajimeru Isekai Seikatsu S04E02.mkv")));
            await using var db = factory.CreateDbContext();
            var added = db.Series.Single(s => s.MalId == 61316);
            Assert.Equal(MonitoringState.Paused, added.MonitoringState);
            Assert.False(added.AutoDownload);
            Assert.Equal(2, added.LastEpisodeNumber);
            Assert.Equal(25, db.Series.Single(s => s.MalId == 31240).LastEpisodeNumber);
            Assert.Equal(added.Id, db.DownloadJobs.Single().SeriesId);
        }
        finally { Sentrychan.Core.Library.SeasonLayout.Resolver = before; }
    }

    [Fact]
    public async Task A_folder_names_the_show_when_the_files_are_abbreviated()
    {
        var (pipeline, _) = await SetUpAsync();
        const string name = "[Grp] Re Zero Season 03 - 05.mkv";
        var file = Download(Path.Combine("[Grp] Re Zero kara Hajimeru Isekai Seikatsu (Season 03) [BD][1080p]", name));

        await pipeline.OnFileSystemEventAsync(file);

        Assert.True(File.Exists(InShow("Season 03", name)));
    }

    [Fact]
    public async Task Bonus_files_with_no_number_go_with_the_show_and_every_seasons_opening_keeps_its_own()
    {
        var (pipeline, _) = await SetUpAsync();
        var first = Download(Path.Combine("ReZero kara Hajimeru Isekai Seikatsu S3", "Extras", "NCOP.mkv"));
        await pipeline.OnFileSystemEventAsync(first);
        var second = Download(Path.Combine("ReZero kara Hajimeru Isekai Seikatsu S4", "Extras", "NCOP.mkv"));
        File.AppendAllText(second, "a different file");
        await pipeline.OnFileSystemEventAsync(second);

        Assert.True(File.Exists(InShow("Extras", "NCOP.mkv")));
        Assert.True(File.Exists(InShow("Extras", "ReZero kara Hajimeru Isekai Seikatsu S4", "NCOP.mkv")));
    }

    [Fact]
    public async Task Another_programs_folder_is_left_alone_until_it_has_been_quiet()
    {
        var (pipeline, _) = await SetUpAsync();
        pipeline.FolderQuietTime = TimeSpan.FromHours(1);
        const string name = "[Grp] ReZero kara Hajimeru Isekai Seikatsu S4 - 01 (1080p).mkv";
        var file = Download(Path.Combine("ReZero kara Hajimeru Isekai Seikatsu S4", name));

        await pipeline.OnFileSystemEventAsync(file);
        Assert.True(File.Exists(file));   // the folder was just written to: still downloading, as far as anyone can tell

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-2));
        await pipeline.OnFileSystemEventAsync(file);
        Assert.True(File.Exists(InShow("Season 04", name)));
    }

    [Fact]
    public async Task A_placeholder_beside_it_means_the_download_is_not_done()
    {
        var (pipeline, _) = await SetUpAsync();
        const string folder = "ReZero kara Hajimeru Isekai Seikatsu S4";
        var file = Download(Path.Combine(folder, "[Grp] ReZero kara Hajimeru Isekai Seikatsu S4 - 01 (1080p).mkv"));
        var placeholder = Path.Combine(Downloads, folder, "[Grp] ReZero kara Hajimeru Isekai Seikatsu S4 - 02 (1080p).mkv");
        File.WriteAllBytes(placeholder, new byte[4 << 20]);

        await pipeline.OnFileSystemEventAsync(file);

        Assert.True(File.Exists(file));
    }
}
