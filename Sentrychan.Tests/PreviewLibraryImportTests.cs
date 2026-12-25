using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sentrychan.Core;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;
using Sentrychan.Core.Secrets;
using Sentrychan.Core.Services;
using Sentrychan.Core.Vault;

namespace Sentrychan.Tests;

[Collection(EnvironmentCollection.Name)] // one test pauses the whole process
public sealed class PreviewLibraryImportTests : IDisposable
{
    private readonly string _root   = Directory.CreateTempSubdirectory("sentrychan-copy-").FullName;
    private string Preview => Path.Combine(_root, "Sentrychan Preview");
    private string Own     => Path.Combine(_root, "Sentrychan");

    public PreviewLibraryImportTests()
    {
        Directory.CreateDirectory(Preview);
        Directory.CreateDirectory(Own);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static AppDbContext Open(string dir) => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dir, "sentrychan.db"),
            Pooling = false, // let files be moved and deleted as soon as a context is disposed
        }.ToString())
        .Options);

    /// <summary>A preview data folder as a real install leaves it: migrated database plus side files.</summary>
    private void SeedPreview()
    {
        using (var db = Open(Preview))
        {
            db.Database.Migrate();
            db.Series.Add(new Series { MalId = 1, Title = "Copied Show", PosterPath = Path.Combine(Preview, "ImageCache", "1.jpg") });
            db.Series.Add(new Series { MalId = 2, Title = "Own Poster", PosterPath = Path.Combine(_root, "elsewhere", "2.jpg") });
            db.Manga.Add(new Manga { Source = "Local", SourceId = "m1", Title = "Copied Manga", CoverPath = Path.Combine(Preview, "Covers", "m1.png") });
            db.DownloadJobs.AddRange(
                new DownloadJob { DownloadLink = "magnet:?xt=urn:btih:done", Status = JobStatus.Completed },
                new DownloadJob { DownloadLink = "magnet:?xt=urn:btih:running", Status = JobStatus.Downloading },
                new DownloadJob { DownloadLink = "magnet:?xt=urn:btih:waiting", Status = JobStatus.Pending });
            db.AppConfigs.AddRange(
                new AppConfig { Key = "VaultRoot", Value = Path.Combine(_root, "Library", ".cache-preview") },
                new AppConfig { Key = "LibraryPath", Value = Path.Combine(_root, "Library") });
            db.SaveChanges();
        }

        Write(Preview, "ImageCache/1.jpg", "poster");
        Write(Preview, "Covers/m1.png", "cover");
        Write(Preview, "sources/Example.Sources.dll", "pack");
        Write(Preview, "sources/nested/readme.txt", "nested");
        Write(Preview, "playback.json", "{}");
        Write(Preview, "vault.key", "secret key");
        Write(Preview, "Auth/session.dat", "session");
        Write(Preview, "logs/sentrychan-20260929.log", "log");
    }

    private static void Write(string dir, string relative, string content)
    {
        var path = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(
            f => Path.GetRelativePath(dir, f),
            f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    private void StageAndApply()
    {
        PreviewLibraryImport.Stage(Preview, Own);
        Assert.True(PreviewLibraryImport.IsStaged(Own));
        Assert.True(PreviewLibraryImport.ApplyStaged(Own));
        Assert.False(PreviewLibraryImport.IsStaged(Own));
    }

    [Fact]
    public void The_preview_is_never_written_to()
    {
        SeedPreview();
        var before = Snapshot(Preview);

        StageAndApply();

        Assert.Equal(before, Snapshot(Preview));
    }

    [Fact]
    public void Library_and_settings_arrive_and_the_database_still_migrates()
    {
        SeedPreview();
        StageAndApply();

        using var db = Open(Own);
        db.Database.Migrate();
        Assert.Equal(["Copied Show", "Own Poster"], db.Series.OrderBy(s => s.Title).Select(s => s.Title).ToArray());
        Assert.Equal("Copied Manga", db.Manga.Single().Title);
        Assert.Equal(Path.Combine(_root, "Library"), db.AppConfigs.Single(c => c.Key == "LibraryPath").Value);

        Assert.Equal("pack", File.ReadAllText(Path.Combine(Own, "sources", "Example.Sources.dll")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(Own, "sources", "nested", "readme.txt")));
        Assert.True(File.Exists(Path.Combine(Own, "playback.json")));
    }

    [Fact]
    public void Poster_and_cover_paths_follow_the_copied_files()
    {
        SeedPreview();
        StageAndApply();

        using var db = Open(Own);
        var poster = db.Series.Single(s => s.Title == "Copied Show").PosterPath;
        Assert.Equal(Path.Combine(Own, "ImageCache", "1.jpg"), poster);
        Assert.Equal("poster", File.ReadAllText(poster));

        var cover = db.Manga.Single().CoverPath;
        Assert.Equal(Path.Combine(Own, "Covers", "m1.png"), cover);
        Assert.True(File.Exists(cover));

        // Only paths inside the preview's data folder move.
        Assert.Equal(Path.Combine(_root, "elsewhere", "2.jpg"),
            db.Series.Single(s => s.Title == "Own Poster").PosterPath);
    }

    [Fact]
    public void The_copy_is_marked_so_the_offer_is_not_repeated()
    {
        SeedPreview();
        StageAndApply();

        using var db = Open(Own);
        Assert.Equal("true", db.AppConfigs.Single(c => c.Key == PreviewLibraryImport.AnsweredKey).Value);
    }

    [Fact]
    public void What_the_copy_replaces_is_kept_in_a_backup()
    {
        SeedPreview();
        using (var fresh = Open(Own))
        {
            fresh.Database.Migrate();
            fresh.AppConfigs.Add(new AppConfig { Key = "Marker", Value = "this app's own" });
            fresh.SaveChanges();
        }
        Write(Own, "sources/Seeded.Sources.dll", "seeded");

        StageAndApply();

        var backup = Assert.Single(Directory.GetDirectories(Own, PreviewLibraryImport.BackupPrefix + "*"));
        Assert.True(File.Exists(Path.Combine(backup, "sentrychan.db")));
        Assert.True(File.Exists(Path.Combine(backup, "sources", "Seeded.Sources.dll")));
        Assert.False(File.Exists(Path.Combine(Own, "sources", "Seeded.Sources.dll")));

        using var db = Open(Own);
        Assert.False(db.AppConfigs.Any(c => c.Key == "Marker"));
    }

    [Fact]
    public void Committed_data_still_in_the_write_ahead_log_comes_along()
    {
        SeedPreview();
        // Hold a connection open so the last write stays in sentrychan.db-wal, as after a crash.
        using var holder = new SqliteConnection($"Data Source={Path.Combine(Preview, "sentrychan.db")};Pooling=False");
        holder.Open();
        using (var cmd = holder.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_autocheckpoint = 0; INSERT INTO AppConfigs (Key, Value) VALUES ('OnlyInWal', 'yes');";
            cmd.ExecuteNonQuery();
        }
        Assert.True(File.Exists(Path.Combine(Preview, "sentrychan.db-wal")));

        StageAndApply();

        Assert.False(File.Exists(Path.Combine(Own, "sentrychan.db-wal")));
        using var db = Open(Own);
        Assert.Equal("yes", db.AppConfigs.Single(c => c.Key == "OnlyInWal").Value);
    }

    [Fact]
    public void An_interrupted_earlier_copy_is_discarded_not_applied()
    {
        SeedPreview();
        Write(Own, "import-from-preview.tmp/sentrychan.db", "half a copy");
        Assert.False(PreviewLibraryImport.IsStaged(Own));
        Assert.False(PreviewLibraryImport.ApplyStaged(Own));

        StageAndApply();
        Assert.False(Directory.Exists(Path.Combine(Own, "import-from-preview.tmp")));
    }

    [Fact]
    public void Everything_comes_along_but_the_logs()
    {
        SeedPreview();
        Write(Own, "vault.key", "this app's own key");
        Write(Preview, "mihon-bridge/data/database.mv.db", "manga ids live here");
        Write(Preview, "before-import-from-stable-20260929-120000/sentrychan.db", "an old backup");
        StageAndApply();

        Assert.Equal("secret key", File.ReadAllText(Path.Combine(Own, "vault.key")));
        Assert.True(File.Exists(Path.Combine(Own, "Auth", "session.dat")));
        Assert.True(File.Exists(Path.Combine(Own, "mihon-bridge", "data", "database.mv.db")));
        Assert.False(Directory.Exists(Path.Combine(Own, "logs")));
        Assert.Empty(Directory.GetDirectories(Own, "before-import-from-*"));

        using (var db = Open(Own))
        {
            // The vault stays where the preview kept it, and unfinished downloads carry on here.
            Assert.Equal(Path.Combine(_root, "Library", ".cache-preview"), db.AppConfigs.Single(c => c.Key == "VaultRoot").Value);
            Assert.Equal(3, db.DownloadJobs.Count());
        }
        var backup = Assert.Single(Directory.GetDirectories(Own, PreviewLibraryImport.BackupPrefix + "*"));
        Assert.Equal("this app's own key", File.ReadAllText(Path.Combine(backup, "vault.key")));
    }

    [Fact]
    public void A_vault_whose_place_was_never_written_down_is_still_found()
    {
        SeedPreview();
        Directory.CreateDirectory(Path.Combine(_root, "Library", ".cache-preview"));
        using (var db = Open(Preview))
        {
            db.AppConfigs.Remove(db.AppConfigs.Single(c => c.Key == "VaultRoot"));
            db.SaveChanges();
        }
        StageAndApply();

        using var own = Open(Own);
        Assert.Equal(Path.Combine(_root, "Library", ".cache-preview"), own.AppConfigs.Single(c => c.Key == "VaultRoot").Value);
    }

    [Fact]
    public void Secrets_sealed_under_the_previews_own_key_are_sealed_again()
    {
        SeedPreview();
        var previews = new KeyWrappingSecretStore(new Vault());
        var ours = new KeyWrappingSecretStore(new Vault());
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(Path.Combine(Preview, "vault.key"), previews.Protect(key, VaultService.KeyEntropy));
        using (var db = Open(Preview))
        {
            db.AppConfigs.Add(new AppConfig { Key = "QBitPassword", Value = SecretProtector.Protect("hunter2", previews) });
            db.SaveChanges();
        }

        PreviewLibraryImport.Stage(Preview, Own, previews, ours);
        Assert.True(PreviewLibraryImport.ApplyStaged(Own));

        Assert.Equal(key, ours.Unprotect(File.ReadAllBytes(Path.Combine(Own, "vault.key")), VaultService.KeyEntropy));
        Assert.False(Directory.Exists(Path.Combine(Own, "Auth"))); // sealed the same way: sign in again
        using var own = Open(Own);
        Assert.Equal("hunter2", SecretProtector.Unprotect(own.AppConfigs.Single(c => c.Key == "QBitPassword").Value, ours));
    }

    private sealed class Vault : IMasterKeyVault
    {
        private byte[]? _key;
        public string Name => "test";
        public byte[]? Read() => _key;
        public void Write(byte[] key) => _key = key;
    }

    [Fact]
    public void Looking_into_a_library_leaves_no_trace()
    {
        SeedPreview();
        var before = Snapshot(Preview);

        var found = PreviewLibraryImport.Peek(Preview)!;

        Assert.Equal((2, 1), (found.Shows, found.Manga));
        Assert.Equal(before, Snapshot(Preview));
    }

    [Fact]
    public void Nothing_to_offer_without_a_preview_library()
    {
        Assert.Null(PreviewLibraryImport.Peek(Preview));
        Write(Preview, "sentrychan.db", "not a database at all, just words");
        Assert.Null(PreviewLibraryImport.Peek(Preview));
        File.Delete(Path.Combine(Preview, "sentrychan.db"));
        Assert.Throws<FileNotFoundException>(() => PreviewLibraryImport.Stage(Preview, Own));
        Assert.False(PreviewLibraryImport.IsStaged(Own));
    }

    [Fact]
    public void Which_library_to_use_is_only_open_until_it_was_answered()
    {
        Assert.False(PreviewLibraryImport.IsUnanswered(Preview, Own));   // no Preview library at all
        SeedPreview();
        Assert.True(PreviewLibraryImport.IsUnanswered(Preview, Own));    // nothing here yet
        using (var db = Open(Own)) db.Database.Migrate();
        Assert.True(PreviewLibraryImport.IsUnanswered(Preview, Own));

        // The answer still sitting in the write-ahead log, as an app that was killed leaves it, counts.
        using (var db = Open(Own))
        {
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
            db.AppConfigs.Add(new AppConfig { Key = PreviewLibraryImport.AnsweredKey, Value = "true" });
            db.SaveChanges();
            Assert.False(PreviewLibraryImport.IsUnanswered(Preview, Own));
        }
    }

    [Fact]
    public void A_library_brought_over_is_never_up_for_replacement_again()
    {
        SeedPreview();
        using (var db = Open(Own)) db.Database.Migrate();
        PreviewLibraryImport.Stage(Preview, Own);
        PreviewLibraryImport.ApplyStaged(Own);
        using (var db = Open(Own))
        {
            db.Database.Migrate();
            db.AppConfigs.RemoveRange(db.AppConfigs.Where(c => c.Key == PreviewLibraryImport.AnsweredKey));   // settings were reset
            db.SaveChanges();
        }
        Assert.False(PreviewLibraryImport.IsUnanswered(Preview, Own));
    }

    [Fact]
    public void Nothing_runs_while_the_library_is_undecided()
    {
        try
        {
            InstanceGuard.WaitForLibraryChoice(true);
            Assert.True(InstanceGuard.Paused);
            Assert.Contains("which library", InstanceGuard.PausedMessage);
        }
        finally { InstanceGuard.WaitForLibraryChoice(false); }
    }
}
