using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Sentrychan.Core.Data;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Xunit;

namespace Sentrychan.Tests;

/// <summary>Which season and episode someone is at: from what they watched, not from what was downloaded.</summary>
public sealed class WatchProgressTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-watch-").FullName;

    private AppDbContext Open() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlite($"Data Source={Path.Combine(_root, "t.db")};Pooling=False").Options);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static Series Show(int malId, string title, int? total) => new() { MalId = malId, Title = title, TotalEpisodes = total };

    [Fact]
    public async Task Watching_moves_on_through_a_season_and_into_the_next()
    {
        await using var db = Open();
        db.Database.Migrate();
        var (s1, s2) = (Show(1, "Night Patrol", 3), Show(2, "Night Patrol 2nd Season", 12));
        db.Series.AddRange(s1, s2);
        await db.SaveChangesAsync();
        Series[] show = [s1, s2];
        var at = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);
        async Task<WatchPlace?> Now() => WatchProgress.PlaceIn(show, await WatchProgress.LoadAsync(db));

        // Downloading everything isn't watching anything.
        s1.LastEpisodeNumber = 3;
        await db.SaveChangesAsync();
        Assert.Null(await Now());

        await WatchProgress.RecordAsync(db, s1.Id, 1, seen: false, at);
        Assert.Equal(new WatchPlace(s1, 1, true), await Now());
        await WatchProgress.RecordAsync(db, s1.Id, 1, seen: true, at.AddMinutes(24));
        Assert.Equal(new WatchPlace(s1, 2, false), await Now());
        await WatchProgress.RecordAsync(db, s1.Id, 2, seen: true, at.AddMinutes(48));
        await WatchProgress.RecordAsync(db, s1.Id, 3, seen: true, at.AddMinutes(72));
        Assert.Equal(new WatchPlace(s2, 1, false), await Now());

        // Left in the middle, then another one opened: only the latest is open.
        await WatchProgress.RecordAsync(db, s2.Id, 1, seen: false, at.AddMinutes(80));
        await WatchProgress.RecordAsync(db, s2.Id, 5, seen: false, at.AddMinutes(90));
        Assert.Equal(new WatchPlace(s2, 5, true), await Now());
        Assert.Single(db.WatchHistory, w => w.Source == WatchSource.Started);

        await WatchProgress.SeenUpToAsync(db, s2.Id, 12);
        Assert.Null(await Now()); // all of it watched
        var states = await WatchProgress.LoadAsync(db);
        Assert.Equal((12, 0), (states[s2.Id].Seen.Count, states[s2.Id].Left(12)));

        await WatchProgress.NotSeenAsync(db, s2.Id, 12);
        Assert.Equal(new WatchPlace(s2, 12, false), await Now());
    }

    [Fact]
    public async Task An_airing_show_of_unknown_length_just_goes_on()
    {
        await using var db = Open();
        db.Database.Migrate();
        var show = Show(1, "Endless Courier", null);
        db.Series.Add(show);
        await db.SaveChangesAsync();
        await WatchProgress.SeenUpToAsync(db, show.Id, 1151);
        Assert.Equal(1152, WatchProgress.PlaceIn([show], await WatchProgress.LoadAsync(db))?.Episode);
    }

    [Fact]
    public async Task Ticks_given_by_hand_survive_the_update_and_ticks_given_by_downloads_dont()
    {
        await using (var db = Open())
        {
            var migrator = db.GetService<IMigrator>();
            var before = db.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_TrackWatching")).Last();
            await migrator.MigrateAsync(before);
            // Followed from episode 4 on, then 5 and 6 came by download; and a show that came as a batch.
            await AsItWasAsync(db, "Series", new Series { Id = 1, MalId = 1, Title = "By hand", LastEpisodeNumber = 6 }, new Series { Id = 2, MalId = 2, Title = "Batch", LastEpisodeNumber = 12 });
            await AsItWasAsync(db, "DownloadJobs",
                new DownloadJob { Id = 1, SeriesId = 1, EpisodeNumber = 5, Status = JobStatus.Completed, DownloadLink = "a" },
                new DownloadJob { Id = 2, SeriesId = 1, EpisodeNumber = 6, Status = JobStatus.Completed, DownloadLink = "b" },
                new DownloadJob { Id = 3, SeriesId = 2, EpisodeNumber = 0, Status = JobStatus.Completed, DownloadLink = "c" });
            await migrator.MigrateAsync();
        }
        await using var after = Open();
        var states = await WatchProgress.LoadAsync(after);
        Assert.Equal([1, 2, 3, 4], states[1].Seen.Order());
        Assert.False(states.ContainsKey(2));
    }

    /// <summary>Writes rows into an older database: only the columns it had, which today's model can't do by itself.</summary>
    private static async Task AsItWasAsync(AppDbContext db, string table, params object[] rows)
    {
        var had = await db.Database.SqlQueryRaw<string>($"SELECT name AS Value FROM pragma_table_info('{table}')").ToListAsync();
        foreach (var row in rows)
        {
            var type = db.Model.FindEntityType(row.GetType())!;
            var columns = type.GetProperties().Where(p => had.Contains(p.GetColumnName())).ToList();
            var values = columns.Select(p => p.GetTypeMapping().Converter is { } c ? c.ConvertToProvider(p.PropertyInfo!.GetValue(row)) : p.PropertyInfo!.GetValue(row)).Select(v => v is Enum e ? Convert.ToInt32(e) : v);
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"INSERT INTO \"{table}\" ({string.Join(", ", columns.Select(c => $"\"{c.GetColumnName()}\""))}) VALUES ({string.Join(", ", columns.Select((_, i) => "$" + i))})";
            foreach (var (v, i) in values.Select((v, i) => (v, i)))
            {
                var p = command.CreateParameter();
                (p.ParameterName, p.Value) = ("$" + i, v ?? DBNull.Value);
                command.Parameters.Add(p);
            }
            await db.Database.OpenConnectionAsync();
            await command.ExecuteNonQueryAsync();
        }
    }
}
