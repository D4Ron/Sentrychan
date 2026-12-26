using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;

namespace Sentrychan.Tests;

/// <summary>Old versions handed downloads to another program unasked; that's undone once, and only that.</summary>
public sealed class BuiltInDownloaderOnceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    public BuiltInDownloaderOnceTests() { _connection.Open(); using var db = Open(); db.Database.Migrate(); }
    public void Dispose() => _connection.Dispose();
    private AppDbContext Open() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);

    private async Task SetAsync(string key, string value)
    {
        await using var db = Open();
        if (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == key) is { } row) row.Value = value;
        else db.AppConfigs.Add(new AppConfig { Key = key, Value = value });
        await db.SaveChangesAsync();
    }
    private async Task<string?> GetAsync(string key) { await using var db = Open(); return (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == key))?.Value; }
    private async Task<bool> StartAsync() { await using var db = Open(); return await DownloadBackendRouter.ReturnToBuiltInOnceAsync(db); }

    [Fact]
    public async Task Handed_over_downloads_come_back_once_and_a_later_choice_stays()
    {
        await SetAsync("SelectedDownloadBackend", "SystemDefault");
        await SetAsync("RememberedBackend_Hub", "SystemDefault");
        await SetAsync("RememberedBackend_RSS", "QBittorrent");
        Assert.True(await StartAsync());
        Assert.Equal("MonoTorrent", await GetAsync("SelectedDownloadBackend"));
        Assert.Equal("MonoTorrent", await GetAsync("RememberedBackend_Hub"));
        Assert.Equal("QBittorrent", await GetAsync("RememberedBackend_RSS"));

        await SetAsync("SelectedDownloadBackend", "SystemDefault"); // this time on purpose
        Assert.False(await StartAsync());
        Assert.Equal("SystemDefault", await GetAsync("SelectedDownloadBackend"));
    }

    [Fact]
    public async Task QBittorrent_was_always_a_choice_and_is_left_alone()
    {
        await SetAsync("SelectedDownloadBackend", "QBittorrent");
        Assert.False(await StartAsync());
        Assert.Equal("QBittorrent", await GetAsync("SelectedDownloadBackend"));
    }

    [Fact]
    public async Task A_new_install_only_remembers_that_theres_nothing_to_undo()
    {
        Assert.False(await StartAsync());
        Assert.Null(await GetAsync("SelectedDownloadBackend"));
        await SetAsync("SelectedDownloadBackend", "SystemDefault");
        Assert.False(await StartAsync());
        Assert.Equal("SystemDefault", await GetAsync("SelectedDownloadBackend"));
    }
}
