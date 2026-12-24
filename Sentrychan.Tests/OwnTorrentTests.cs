using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sentrychan.Core.Data;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.UI.ViewModels;
using Xunit;

namespace Sentrychan.Tests;

/// <summary>Torrents the user brings: what's read from them, where they go, and entries of their own.</summary>
public sealed class OwnTorrentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-own-").FullName;

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    private Factory Db()
    {
        var f = new Factory(Path.Combine(_root, "t.db"));
        using var db = f.CreateDbContext();
        db.Database.Migrate();
        return f;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>A torrent file, written by hand: every file is 16 KB of nothing.</summary>
    private async Task<string> Torrent(string name, params string[] files)
    {
        const int size = 16384;
        var pieces = new byte[20 * Math.Max(1, files.Length)];
        static string S(string text) => $"{System.Text.Encoding.UTF8.GetByteCount(text)}:{text}";
        var list = files.Length == 0 ? $"6:lengthi{size}e"
            : "5:filesl" + string.Concat(files.Select(f => $"d6:lengthi{size}e4:pathl{S(f)}ee")) + "e";
        var bytes = System.Text.Encoding.UTF8.GetBytes($"d4:infod{list}4:name{S(name)}12:piece lengthi{size}e6:pieces{pieces.Length}:")
            .Concat(pieces).Concat("ee"u8.ToArray()).ToArray();
        var file = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".torrent");
        await File.WriteAllBytesAsync(file, bytes);
        return file;
    }

    [Fact]
    public void Links_are_found_in_whatever_was_pasted()
    {
        const string hash = "0123456789abcdef0123456789abcdef01234567";
        var links = OwnTorrents.FindLinks($"look:\nmagnet:?xt=urn:btih:{hash}&dn=Show+-+01 and https://example.test/a.torrent\n{hash}\n\"magnet:?xt=urn:btih:{hash}&dn=Show+-+01\"");
        Assert.Equal([$"magnet:?xt=urn:btih:{hash}&dn=Show+-+01", "https://example.test/a.torrent", $"magnet:?xt=urn:btih:{hash}"], links);
        Assert.Empty(OwnTorrents.FindLinks("magnet: no"));
    }

    [Fact]
    public void A_magnet_says_what_its_name_says()
    {
        var one = OwnTorrents.FromMagnet("magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=%5BGroup%5D%20Night%20Patrol%20-%2007%20%281080p%29.mkv")!;
        Assert.Equal(("Night Patrol", 7, false), (one.Title, one.Episode, one.IsPack));
        var batch = OwnTorrents.FromMagnet("magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=%5BGroup%5D%20Night%20Patrol%20%2801-12%29%20%5B1080p%5D")!;
        Assert.Equal(("Night Patrol", null, true), (batch.Title, batch.Episode, batch.IsPack));
        Assert.Equal("", OwnTorrents.FromMagnet("magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567")!.Name);
    }

    [Fact]
    public async Task A_file_is_read_and_a_copy_kept()
    {
        var keep = Path.Combine(_root, "keep");
        var pack = await OwnTorrents.FromFileAsync(await Torrent("[Group] Paper Kingdom [BD 1080p]", "Paper Kingdom - 01.mkv", "Paper Kingdom - 02.mkv", "info.txt"), keep);
        Assert.Equal(("Paper Kingdom", 2, true), (pack.Title, pack.Videos, pack.IsPack));
        Assert.True(File.Exists(pack.Link));
        Assert.StartsWith(keep, pack.Link);

        var film = await OwnTorrents.FromFileAsync(await Torrent("My Holiday 2024 [1080p].mkv"), keep);
        Assert.True(film.LooksLikeAFilm);
        Assert.StartsWith("My Holiday", film.Title);

        var junk = Path.Combine(_root, "junk.torrent");
        await File.WriteAllTextAsync(junk, "hello");
        Assert.Equal("That isn't a torrent.", (await Assert.ThrowsAsync<InvalidDataException>(() => OwnTorrents.FromFileAsync(junk, keep))).Message);
    }

    [Fact]
    public async Task Entries_of_ones_own_get_numbers_nobody_else_has()
    {
        await using var db = Db().CreateDbContext();
        db.Series.Add(new Series { MalId = 5, Title = "Known" });
        await db.SaveChangesAsync();
        var a = await OwnTorrents.CreateEntryAsync(db, "Concert recordings", isFilm: false, isPrivate: false);
        var b = await OwnTorrents.CreateEntryAsync(db, "My Holiday", isFilm: true, isPrivate: false);
        var again = await OwnTorrents.CreateEntryAsync(db, " concert recordings ", isFilm: false, isPrivate: false);
        Assert.Equal((-1, -2, a.Id), (a.MalId, b.MalId, again.Id));
        Assert.True(b.IsMovie);
        Assert.Equal(MonitoringState.Paused, a.MonitoringState);
    }

    [Fact]
    public async Task Each_one_is_offered_the_entry_it_belongs_to()
    {
        var factory = Db();
        await using (var db = factory.CreateDbContext())
        {
            db.Series.AddRange(new Series { MalId = 5, Title = "Night Patrol" }, new Series { MalId = 6, Title = "Hidden Thing", IsCensored = true });
            await db.SaveChangesAsync();
        }
        var vm = new AddTorrentsViewModel(factory, null, null, null, null, isPrivate: false);
        Assert.True(vm.IsEmpty);
        vm.Paste = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=%5BGroup%5D%20Night%20Patrol%20-%2007%20%281080p%29.mkv " +
                   "magnet:?xt=urn:btih:1123456789abcdef0123456789abcdef01234567&dn=Nothing%20You%20Know%20-%2002.mkv";
        for (var i = 0; i < 100 && vm.Rows.Count < 2; i++) await Task.Delay(20);

        Assert.Equal("Night Patrol", vm.Rows[0].Home.Label);
        Assert.True(vm.Rows[0].AsksEpisode);
        Assert.True(vm.Rows[1].IsNew);
        Assert.Equal("Nothing You Know", vm.Rows[1].NewTitle);
        Assert.DoesNotContain(vm.Rows[0].Homes, h => h.Label == "Hidden Thing");
        Assert.Equal("Download all 2", vm.StartText);
    }
}
