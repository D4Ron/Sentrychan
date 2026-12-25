using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core;
using Sentrychan.Core.Cleanup;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;
using Sentrychan.Core.Vault;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;
using Sentrychan.UI.Views.Dialogs;
using System.Reactive.Linq;

namespace Sentrychan.Tests.UiSmoke;

/// <summary>The vault page and the Clean up dialog, over a real (temporary) vault and library.</summary>
[Collection(EnvironmentCollection.Name)]
public sealed class VaultAndCleanupSmokeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-vaultui-").FullName;
    private readonly string? _dataDirBefore = Environment.GetEnvironmentVariable(AppPaths.DataDirVariable);
    private readonly Factory _factory;

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    public VaultAndCleanupSmokeTests()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, Path.Combine(_root, "data"));
        Directory.CreateDirectory(Path.Combine(_root, "Library"));
        _factory = new Factory(Path.Combine(_root, "t.db"));
        using var db = _factory.CreateDbContext();
        db.Database.Migrate();
        db.AppConfigs.Add(new AppConfig { Key = "LibraryPath", Value = Path.Combine(_root, "Library") });
        db.SaveChanges();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, _dataDirBefore);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static void Capture(TopLevel window, string name)
    {
        for (var i = 0; i < 8; i++) Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            frame!.Save(Path.Combine(dir, name + ".png"));
        }
    }

    [AvaloniaFact]
    public async Task The_vault_page_sorts_groups_marks_and_deletes()
    {
        var vault = new VaultService(_factory, NullLogger<VaultService>.Instance);
        async Task Album(string key, string title, string group, double sort, int pages)
        {
            for (var p = 0; p < pages; p++) await vault.AddBytesAsync([1, 2, 3], $"{p}", VaultKind.Page, key, p, ".png");
            await vault.DescribeCollectionAsync(key, title, group, sort);
        }
        for (var n = 1; n <= 16; n++) if (n is not (4 or 5)) await Album($"album-s{n}", $"[Group] Saga v01 c{n:000}", "Saga", n, 2);
        await Album("album-pics", "Holiday", "Pictures", 0, 3);
        var video = Path.Combine(_root, "Clip A.mp4");
        await File.WriteAllBytesAsync(video, new byte[5000]);
        await vault.AddFileAsync(video, "Clip A", VaultKind.Video);

        string? asked = null;
        var vm = new VaultViewModel((_, _) => { }, vault) { Confirm = (q, _, _) => { asked = q; return Task.FromResult(true); } };
        await vm.LoadAsync();
        Assert.True(vm.NeedsKeyBackup);

        vm.SortBy = VaultViewModel.SortName;
        Assert.Equal(["Pictures", "Saga"], vm.Groups.Select(g => g.Name));
        var saga = vm.Groups[1];
        Assert.Equal(12, saga.Shown.Count);
        Assert.Equal("Show all 14", saga.MoreText);
        Assert.Equal("Missing chapters 4–5", saga.Missing);
        Assert.Equal("Volume 1, Chapter 1", saga.Albums[0].ShownTitle);

        var window = new Window { Width = 1200, Height = 860, Content = new VaultView { DataContext = vm } };
        window.Show();
        foreach (var tab in new[] { 0, 1, 2, 3 })
        {
            vm.SelectedTab = tab;
            if (tab == 2) await vm.CheckAsync(readEverything: false);
            Capture(window, $"vault-{tab}");
        }
        window.Close();

        // Marked as read, a chapter leaves the "haven't finished" view and shows up as finished.
        await vm.MarkAlbumCommand.Execute(saga.Albums[0]);
        Assert.True(vm.HasFinished);
        vm.UnfinishedOnly = true;
        Assert.Equal(13, vm.Groups.Single(g => g.Name == "Saga").Albums.Count);
        vm.UnfinishedOnly = false;

        await vm.DeleteAlbumCommand.Execute(vm.Groups.Single(g => g.Name == "Pictures").Albums[0]);
        Assert.Contains("Holiday", asked);
        Assert.Equal(["Saga"], vm.Groups.Select(g => g.Name));

        await vm.HaveBackupCommand.Execute();
        Assert.False(vm.NeedsKeyBackup);
    }

    /// <summary>Ten seconds of raw video: black to begin with, then orange.</summary>
    private static byte[] Clip()
    {
        const int w = 160, h = 120, fps = 10;
        using var ms = new MemoryStream();
        ms.Write(System.Text.Encoding.ASCII.GetBytes($"YUV4MPEG2 W{w} H{h} F{fps}:1 Ip A1:1 C420jpeg\n"));
        for (var i = 0; i < 10 * fps; i++)
        {
            var (y, u, v) = i < 3 * fps ? ((byte)16, (byte)128, (byte)128) : ((byte)160, (byte)60, (byte)190);
            ms.Write("FRAME\n"u8);
            ms.Write(Enumerable.Repeat(y, w * h).ToArray());
            ms.Write(Enumerable.Repeat(u, w * h / 4).ToArray());
            ms.Write(Enumerable.Repeat(v, w * h / 4).ToArray());
        }
        return ms.ToArray();
    }

    [AvaloniaFact]
    public async Task Videos_get_a_still_that_only_the_vault_can_read()
    {
        Sentrychan.UI.Services.VideoSupport.Initialize();
        if (!Sentrychan.UI.Services.VideoSupport.IsAvailable) return; // Linux without VLC installed

        var vault = new VaultService(_factory, NullLogger<VaultService>.Instance);
        foreach (var name in new[] { "Clip A", "Not a video" })
        {
            var path = Path.Combine(_root, name + ".y4m");
            await File.WriteAllBytesAsync(path, name == "Clip A" ? Clip() : new byte[5000]);
            await vault.AddFileAsync(path, name, VaultKind.Video);
        }
        var clip = vault.Entries.Single(e => e.Title == "Clip A").Id;
        Sentrychan.UI.Controls.AsyncImage.VaultReader = id => vault.ReadImageAsync(id);
        var vm = new VaultViewModel((_, _) => { }, vault) { Confirm = (_, _, _) => Task.FromResult(true) };
        await vm.LoadAsync(); // starts making them
        for (var i = 0; i < 200 && !vault.HasThumbnail(clip); i++) { await Task.Delay(100); Dispatcher.UIThread.RunJobs(); }

        var jpeg = await vault.ReadImageAsync(VaultService.ThumbnailPrefix + clip);
        Assert.NotNull(jpeg);
        using (var still = SkiaSharp.SKBitmap.Decode(jpeg))
        {
            Assert.Equal((480, 360), (still.Width, still.Height)); // the video's shape
            var c = still.GetPixel(240, 180);
            Assert.True(c.Red > 150 && c.Red > c.Blue + 80, $"The still is {c}, not the clip's orange: a black start is skipped.");
        }
        Assert.InRange(vault.Get(clip)!.DurationSeconds, 9, 11);
        // On disk it's encrypted: no picture for Explorer, or anyone, to show.
        var onDisk = await File.ReadAllBytesAsync(Path.Combine(_root, "Library", ".cache", "thumbs", clip));
        Assert.Equal(-1, onDisk.AsSpan().IndexOf(jpeg.AsSpan(0, 16)));
        Assert.True((await vault.CheckAsync(readEverything: true)).IsClean);

        vm.SelectedTab = 0;
        var window = new Window { Width = 1200, Height = 600, Content = new VaultView { DataContext = vm } };
        window.Show();
        for (var i = 0; i < 20; i++) { await Task.Delay(30); Dispatcher.UIThread.RunJobs(); }
        Capture(window, "vault-stills");
        window.Close();

        vm.StopThumbnails();
        await vm.DeleteCommand.Execute(vm.Videos.Single(v => v.Title == "Clip A"));
        Assert.False(vault.HasThumbnail(clip));
    }

    [AvaloniaFact]
    public async Task The_cleanup_dialog_lists_ticks_and_cleans()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.UnmatchedFiles.Add(new UnmatchedFile { FileName = "gone.mkv", FilePath = Path.Combine(_root, "gone.mkv") });
            await db.SaveChangesAsync();
        }
        var image = AppPaths.Combine("cache", "images", "a.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(image)!);
        await File.WriteAllBytesAsync(image, new byte[200_000]);

        var vm = new CleanupViewModel(new CleanupService(_factory, NullLogger<CleanupService>.Instance));
        await vm.LoadAsync();
        Assert.Equal([true, false], vm.Rows.Select(r => r.Selected));

        var dialog = new CleanupDialog { DataContext = vm };
        dialog.Show();
        Capture(dialog.Host(), "cleanup");

        await vm.CleanCommand.Execute();
        Assert.Equal("Saved covers and pages", Assert.Single(vm.Rows).Title);
        Assert.StartsWith("1 removed", vm.Status);
        Capture(dialog.Host(), "cleanup-after");
        dialog.Close();
    }
}
