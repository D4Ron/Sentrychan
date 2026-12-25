using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;
using Sentrychan.Core.Vault;

namespace Sentrychan.Tests;

/// <summary>
/// The vault on a drive that misbehaves: one that stops answering must never make the vault look
/// empty, get an empty index saved over the real one, or lose originals the importer removed.
/// </summary>
[Collection(EnvironmentCollection.Name)] // points SENTRYCHAN_DATA_DIR at a temp folder (the vault key lives there)
public sealed class VaultServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-vault-").FullName;
    private readonly string? _dataDirBefore = Environment.GetEnvironmentVariable(AppPaths.DataDirVariable);

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    public VaultServiceTests()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, Path.Combine(_root, "data"));
        Directory.CreateDirectory(Path.Combine(_root, "Library"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, _dataDirBefore);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string VaultRoot => Path.Combine(_root, "Library", ".cache");

    private async Task<VaultService> NewVaultAsync(string? root = null)
    {
        var factory = new Factory(Path.Combine(_root, "t.db"));
        await using var db = factory.CreateDbContext();
        db.Database.Migrate();
        if (!await db.AppConfigs.AnyAsync(c => c.Key == VaultService.RootConfigKey))
        {
            db.AppConfigs.Add(new AppConfig { Key = VaultService.RootConfigKey, Value = root ?? VaultRoot });
            await db.SaveChangesAsync();
        }
        return new VaultService(factory, NullLogger<VaultService>.Instance);
    }

    private static void Zip(string path, params (string Name, byte Content)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
            using (var s = zip.CreateEntry(name).Open()) s.Write([0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0, 0, 0, 0, 0, content]);
    }

    [Fact]
    public async Task A_cut_off_file_is_not_a_copy_of_the_whole_one()
    {
        // Downloads are given their full size at once, so a cut-off one differs only further in.
        var vault = await NewVaultAsync();
        var whole = new byte[3_000_000];
        new Random(1).NextBytes(whole);
        var cutOff = whole.ToArray();
        Array.Clear(cutOff, 2_000_000, 1_000_000);
        async Task Add(string name, byte[] data)
        {
            var path = Path.Combine(_root, name + ".mp4");
            await File.WriteAllBytesAsync(path, data);
            await vault.AddFileAsync(path, name, VaultKind.Video);
        }
        await Add("cut off", cutOff);
        Assert.Null(vault.FindVideo(whole.Length, () => new MemoryStream(whole)));
        await Add("whole", whole);
        Assert.NotNull(vault.FindVideo(whole.Length, () => new MemoryStream(whole)));
        await vault.AddBytesAsync(whole[..500_000], "p", VaultKind.Page, "album-a", 0, ".png");
        await vault.AddBytesAsync(whole[..500_000], "q", VaultKind.Page, "album-a", 1, ".png");
        await vault.AddBytesAsync(whole[..500_000], "p", VaultKind.Page, "album-b", 0, ".png");
        await vault.AddBytesAsync(whole[500_000..1_000_000], "q", VaultKind.Page, "album-b", 1, ".png");
        Assert.Equal(0, (await vault.CheckAsync(readEverything: false)).Duplicates);

        await Add("again", whole);
        var check = await vault.CheckAsync(readEverything: false);
        Assert.Equal("again", vault.Get(Assert.Single(check.DuplicateVideos))!.Title);
        Assert.Empty(check.DuplicateAlbums);
    }

    [Fact]
    public async Task Albums_find_their_title_volume_and_chapter()
    {
        Album("Saga/Vol 1/Ch 1", 5); Album("Saga/Vol 1/Ch 2", 6); Album("Saga/Vol 2/Ch 1", 7); Album("Saga", 1);
        Album("Mixed/[Group] First Story c001", 8); Album("Mixed/Second_Story_ch02", 9);
        var root = Path.Combine(_root, "To import");
        Zip(Path.Combine(root, "Omnibus v03.cbz"), ("Ch 11/1.png", 1), ("Ch 12/1.png", 2), ("__MACOSX/Ch 12/._1.png", 3));
        File.WriteAllText(Path.Combine(root, "old.cbr"), "x");
        File.WriteAllText(Path.Combine(root, "broken.cbz"), "not a zip");

        var vault = await NewVaultAsync();
        await vault.EnsureReadyAsync();
        var plan = new VaultImporter(vault).PlanFolder(root);

        var albums = plan.Albums.Select(a => (a.Group!, a.Title, a.Volume, a.Chapter)).ToHashSet();
        Assert.Equal(new HashSet<(string, string, double?, double?)>
        {
            ("Saga", "Ch 1", 1, 1), ("Saga", "Ch 2", 1, 2), ("Saga", "Ch 1", 2, 1), ("Saga", "Cover", null, -1),
            ("First Story", "[Group] First Story c001", null, 1), ("Second Story", "Second_Story_ch02", null, 2),
            ("Omnibus", "Ch 11", 3, 11), ("Omnibus", "Ch 12", 3, 12),
        }, albums);
        Assert.Equal(["broken.cbz", "old.cbr"], plan.Unreadable.Order());

        var result = await new VaultImporter(vault).ImportAsync(plan, deleteSource: true);
        Assert.Empty(result.Errors);
        Assert.False(File.Exists(Path.Combine(root, "Omnibus v03.cbz")));
        Assert.True(File.Exists(Path.Combine(root, "old.cbr")));
    }

    [Fact]
    public async Task What_is_already_in_the_vault_is_not_added_twice()
    {
        var vault = await NewVaultAsync();
        var film = Path.Combine(_root, "To import", "Film.mkv");
        Album("One", 3);
        File.WriteAllBytes(film, new byte[4000]);
        var importer = new VaultImporter(vault);
        await importer.ImportAsync(importer.PlanFolder(Path.Combine(_root, "To import")), deleteSource: false);

        Album("Two", 4);
        var again = importer.PlanFolder(Path.Combine(_root, "To import"));
        Assert.Equal("Two", Assert.Single(again.Albums).Title);
        Assert.Empty(again.Videos);
        Assert.Equal(["Film.mkv", "One"], again.AlreadyStored.Order());
        // The same size isn't enough.
        File.WriteAllBytes(film, Enumerable.Repeat((byte)1, 4000).ToArray());
        Assert.Single(importer.PlanFolder(Path.Combine(_root, "To import")).Videos);
    }

    [Fact]
    public async Task Saves_made_at_once_all_reach_the_disk()
    {
        var vault = await NewVaultAsync();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => vault.AddBytesAsync([1, 2, 3], $"P{i}", VaultKind.Page, "album-x", i, ".png"))));
        var reopened = await NewVaultAsync();
        await reopened.EnsureReadyAsync();
        Assert.Equal(40, reopened.Entries.Count);
    }

    [Fact]
    public async Task A_key_backup_that_cannot_open_the_vault_is_refused_even_without_an_index()
    {
        var vault = await NewVaultAsync();
        await vault.AddBytesAsync([1, 2, 3], "P", VaultKind.Page, "album-x", 0, ".png");
        Assert.Null(vault.KeyBackedUpAt);
        var good = Path.Combine(_root, "good.bak");
        await vault.ExportKeyAsync(good, "a passphrase");
        Assert.NotNull(vault.KeyBackedUpAt);

        // A backup of some other vault's key.
        File.Move(AppPaths.VaultKey, Path.Combine(_root, "key"));
        await using (var db = new Factory(Path.Combine(_root, "t.db")).CreateDbContext())
        {
            var row = await db.AppConfigs.SingleAsync(c => c.Key == VaultService.RootConfigKey);
            row.Value = Path.Combine(_root, "Library", "other");
            await db.SaveChangesAsync();
            var other = new VaultService(new Factory(Path.Combine(_root, "t.db")), NullLogger<VaultService>.Instance);
            await other.EnsureReadyAsync();
            await other.ExportKeyAsync(Path.Combine(_root, "bad.bak"), "a passphrase");
            row.Value = VaultRoot;
            await db.SaveChangesAsync();
        }
        Assert.False(await vault.ImportKeyAsync(Path.Combine(_root, "bad.bak"), "a passphrase"));
        Assert.False(await vault.ImportKeyAsync(good, "wrong passphrase"));

        // On a new PC: another key was made at the start, and this one takes its place.
        var fresh = await NewVaultAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => fresh.EnsureReadyAsync());
        Assert.True(await fresh.ImportKeyAsync(good, "a passphrase"));
        Assert.Single(fresh.Entries);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(AppPaths.VaultKey)!, "vault.key.before-*"));

        // With the index gone the wrong key used to be accepted, and an empty index saved.
        File.Delete(Path.Combine(VaultRoot, "index"));
        File.Delete(Path.Combine(VaultRoot, "index.bak"));
        Assert.False(await vault.ImportKeyAsync(Path.Combine(_root, "bad.bak"), "a passphrase"));
        Assert.False(File.Exists(Path.Combine(VaultRoot, "index")));
    }

    [Fact]
    public async Task The_check_finds_broken_unlisted_leftover_and_doubled_files_and_can_bring_them_back()
    {
        var vault = await NewVaultAsync();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0, 0, 0, 0, 0, 7];
        var keep = await vault.AddBytesAsync(png, "Page 1", VaultKind.Page, "album-a", 0, ".png");
        await vault.AddBytesAsync(png, "Page 1", VaultKind.Page, "album-b", 0, ".png");
        var damaged = await vault.AddBytesAsync(new byte[500], "V", VaultKind.Video, null, 0, ".mkv");
        var gone = await vault.AddBytesAsync(new byte[600], "W", VaultKind.Video, null, 0, ".mkv");
        string Blob(string id) => Path.Combine(VaultRoot, id[..2], id);
        void Age(string path) => File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));

        File.Delete(Blob(gone.Id));
        var bytes = File.ReadAllBytes(Blob(damaged.Id));
        bytes[200] ^= 1;
        File.WriteAllBytes(Blob(damaged.Id), bytes);
        // An intact file whose entry was lost, and an unfinished write.
        var lost = "ab" + new string('0', 30);
        Directory.CreateDirectory(Path.Combine(VaultRoot, "ab"));
        File.Copy(Blob(keep.Id), Blob(lost)); Age(Blob(lost));
        File.WriteAllText(Blob(lost) + "1.tmp", "x"); Age(Blob(lost) + "1.tmp");
        File.WriteAllText(Path.Combine(VaultRoot, "ab", "notes.txt"), "mine"); Age(Path.Combine(VaultRoot, "ab", "notes.txt"));

        var quick = await vault.CheckAsync(readEverything: false);
        Assert.Equal([gone.Id], quick.Broken.Select(b => b.Id));
        var full = await vault.CheckAsync(readEverything: true);
        Assert.Equal(new[] { damaged.Id, gone.Id }.Order(), full.Broken.Select(b => b.Id).Order());
        Assert.Equal([lost], full.Unlisted);
        Assert.Equal([Blob(lost) + "1.tmp"], full.Leftovers);
        Assert.Equal(["album-b"], full.DuplicateAlbums);

        Assert.Equal(1, await vault.RecoverAsync(full.Unlisted));
        Assert.Equal(1, vault.DeleteLeftovers(full.Leftovers));
        await vault.RemoveManyAsync(full.Broken.Select(b => b.Id).ToList(), full.DuplicateAlbums);
        var after = await vault.CheckAsync(readEverything: true);
        Assert.Empty(after.Broken);
        Assert.Empty(after.Unlisted);
        Assert.Empty(after.Leftovers);
        Assert.Equal(".png", vault.Get(lost)!.Extension);
        Assert.Equal("Recovered", vault.GetCollectionInfo(vault.Get(lost)!.Collection!)!.Group);
        Assert.True(File.Exists(Path.Combine(VaultRoot, "ab", "notes.txt")));
    }

    [Fact]
    public async Task Copies_come_out_whole_and_never_replace_a_file()
    {
        var vault = await NewVaultAsync();
        var video = await vault.AddBytesAsync(Enumerable.Range(0, 3_000_000).Select(i => (byte)i).ToArray(), "A: film?", VaultKind.Video, null, 0, ".mkv");
        await vault.AddBytesAsync([1], "Page 1", VaultKind.Page, "album-a", 0, ".png");
        await vault.AddBytesAsync([2], "Page 2", VaultKind.Page, "album-a", 1, ".jpg");
        await vault.DescribeCollectionAsync("album-a", "Ch 1", "Saga", 1);
        var target = Path.Combine(_root, "Out");

        var first = await vault.ExportVideoAsync(video.Id, target);
        Assert.Equal("A film.mkv", Path.GetFileName(first));
        Assert.Equal(await vault.ReadAllAsync(video.Id), File.ReadAllBytes(first));
        Assert.Equal("A film (2).mkv", Path.GetFileName(await vault.ExportVideoAsync(video.Id, target)));

        var album = await vault.ExportAlbumAsync("album-a", target);
        Assert.Equal(["0001.png", "0002.jpg"], Sentrychan.Core.MangaLibrary.ComicArchive.Parts(album).Single().Pages);
        Assert.Equal(["Ch 1"], new VaultImporter(vault).PlanFiles([album]).AlreadyStored); // and it's recognised coming back
        Assert.Empty(Directory.GetFiles(target, "*.part"));

        await vault.RenameCollectionAsync("album-a", "Vol 2 Ch 9", "Other");
        var info = vault.GetCollectionInfo("album-a")!;
        Assert.Equal(("Other", 9d, 2d), (info.Group, info.Sort, info.Volume));
        await vault.MarkReadAsync(["album-a"], read: true);
        Assert.Equal(1, vault.GetCollectionInfo("album-a")!.LastPage);
    }

    private string Album(string name, int pages)
    {
        var dir = Path.Combine(_root, "To import", name);
        Directory.CreateDirectory(dir);
        for (int i = 1; i <= pages; i++) File.WriteAllBytes(Path.Combine(dir, $"{i:00}.png"), [0x89, 0x50, 0x4E, 0x47, (byte)i]);
        return dir;
    }

    [Fact]
    public async Task An_import_removes_the_originals_and_the_vault_reopens_with_them()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Library"));
        var vault = await NewVaultAsync();
        var source = Album("Album one", 3);
        var importer = new VaultImporter(vault);

        var result = await importer.ImportAsync(importer.PlanFolder(Path.GetDirectoryName(source)!), deleteSource: true);

        Assert.Empty(result.Errors);
        Assert.Equal(3, result.Pages);
        Assert.False(Directory.Exists(source));
        var reopened = await NewVaultAsync();
        await reopened.EnsureReadyAsync();
        Assert.Equal(3, reopened.Entries.Count);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1 }, await reopened.ReadAllAsync(reopened.Collection(reopened.Entries[0].Collection!)[0].Id));
    }

    [Fact]
    public async Task Each_save_keeps_the_previous_index_and_a_damaged_index_opens_from_it()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Library"));
        var vault = await NewVaultAsync();
        await vault.AddBytesAsync([1, 2, 3], "first", VaultKind.File, null, 0, ".bin");
        await vault.AddBytesAsync([4, 5, 6], "second", VaultKind.File, null, 0, ".bin");
        Assert.True(File.Exists(Path.Combine(VaultRoot, "index.bak")));

        File.WriteAllBytes(Path.Combine(VaultRoot, "index"), [1, 2, 3, 4]); // torn write

        var reopened = await NewVaultAsync();
        await reopened.EnsureReadyAsync();
        Assert.Equal(["first"], reopened.Entries.Select(e => e.Title)); // the copy from before the last save
    }

    [Fact]
    public async Task A_missing_index_beside_encrypted_files_is_never_replaced_by_an_empty_one()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Library"));
        var vault = await NewVaultAsync();
        await vault.AddBytesAsync([1, 2, 3], "kept", VaultKind.File, null, 0, ".bin");
        File.Delete(Path.Combine(VaultRoot, "index"));
        File.Delete(Path.Combine(VaultRoot, "index.bak"));

        var reopened = await NewVaultAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.EnsureReadyAsync());
        Assert.False(File.Exists(Path.Combine(VaultRoot, "index")));
        Assert.False(reopened.IsReady);
    }

    [Fact]
    public async Task A_vault_whose_folder_is_gone_says_so_and_creates_nothing()
    {
        // The library's drive came back under another letter, or isn't there: no fresh vault in its place.
        var root = Path.Combine(_root, "Gone drive", "Anime", ".cache");
        var vault = await NewVaultAsync(root);

        var ex = await Assert.ThrowsAsync<VaultUnavailableException>(() => vault.EnsureReadyAsync());
        Assert.Contains("can't be reached", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "Gone drive")));
    }

    [Fact]
    public async Task When_the_drive_drops_after_opening_an_import_stops_and_keeps_every_original()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Library"));
        var vault = await NewVaultAsync();
        await vault.EnsureReadyAsync();
        var source = Album("Album two", 2);
        var importer = new VaultImporter(vault);
        var plan = importer.PlanFolder(Path.GetDirectoryName(source)!);

        Directory.Delete(Path.Combine(_root, "Library"), recursive: true); // the drive went away

        await Assert.ThrowsAsync<VaultUnavailableException>(() => importer.ImportAsync(plan, deleteSource: true));
        Assert.Equal(2, Directory.GetFiles(source).Length);
        Assert.False(Directory.Exists(Path.Combine(_root, "Library")));
    }
}
