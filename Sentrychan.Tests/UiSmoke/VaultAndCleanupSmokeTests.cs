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
        Assert.Equal(6, saga.Shown.Count); // a row of it, until it's opened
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
        await vm.ShowCommand.Execute(VaultViewModel.ShowUnfinished);
        for (var i = 0; i < 20 && vm.Groups.Single(g => g.Name == "Saga").Albums.Count != 13; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
        Assert.Equal(13, vm.Groups.Single(g => g.Name == "Saga").Albums.Count);
        await vm.ClearFiltersCommand.Execute();

        await vm.DeleteAlbumCommand.Execute(vm.Groups.Single(g => g.Name == "Pictures").Albums[0]);
        Assert.Contains("Holiday", asked);
        Assert.Equal(["Saga"], vm.Groups.Select(g => g.Name));

        await vm.HaveBackupCommand.Execute();
        Assert.False(vm.NeedsKeyBackup);
    }

    /// <summary>A real picture, so the page is drawn as it will be seen.</summary>
    private static byte[] Picture(int n)
    {
        using var map = new SkiaSharp.SKBitmap(480, 270);
        using (var canvas = new SkiaSharp.SKCanvas(map))
        {
            canvas.Clear(SkiaSharp.SKColor.FromHsv(n * 47 % 360, 55, 75));
            using var paint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.FromHsv(n * 47 % 360, 60, 45) };
            canvas.DrawCircle(120 + n * 31 % 240, 190, 110, paint);
        }
        return map.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 80).ToArray();
    }

    [AvaloniaFact]
    public async Task Videos_are_grouped_by_show_and_unopened_clips_are_never_finished()
    {
        var vault = new VaultService(_factory, NullLogger<VaultService>.Instance);
        var n = 0;
        async Task<string> Add(string name, double length, double at)
        {
            var path = Path.Combine(_root, name + ".mkv");
            await File.WriteAllBytesAsync(path, new byte[4000 + n]);
            var id = (await vault.AddFileAsync(path, name, VaultKind.Video)).Id;
            await vault.SaveThumbnailAsync(id, Picture(n++), length);
            if (at > 0) await vault.SavePositionAsync(id, at, length);
            return id;
        }
        await Add("[Group] Night Shift - 10 (1080p) [ABCD1234]", 1420, 0);
        await Add("[Group] Night Shift - 02 (1080p) [ABCD1234]", 1420, 600);
        await Add("[Group] Night Shift - 01 (1080p) [ABCD1234]", 1420, 1415);
        await Add("[Group] Lone Episode - 05 (1080p)", 1420, 0);
        var clip = await Add("Tiny clip", 12, 0); // its length is known from making its still
        await Add("Seen clip", 12, 11.5);
        await Add("A holiday film with quite a long name that will not fit on a single line of its card", 5400, 0);

        Sentrychan.UI.Controls.AsyncImage.VaultReader = id => vault.ReadImageAsync(id);
        var asked = "";
        var vm = new VaultViewModel((_, _) => { }, vault) { Confirm = (q, t, _) => { asked = q + t; return Task.FromResult(true); } };
        await vm.LoadAsync();
        vm.SortBy = VaultViewModel.SortName;

        Assert.Equal(["Night Shift", "Other videos"], vm.VideoGroups.Select(g => g.Name));
        var show = vm.VideoGroups[0];
        Assert.Equal(["Episode 1", "Episode 2", "Episode 10"], show.Videos.Select(v => v.ShownTitle));
        Assert.Equal("Go on with 2", show.NextText);
        Assert.Equal("Go on with Night Shift, episode 2", vm.ContinueText);
        Assert.Contains(vm.VideoGroups[1].Videos, v => v.ShownTitle == "Lone Episode, episode 5");

        foreach (var width in new[] { 1200, 760 })
        {
            var window = new Window { Width = width, Height = 900, Content = new VaultView { DataContext = vm } };
            window.Show();
            for (var i = 0; i < 25; i++) { await Task.Delay(30); Dispatcher.UIThread.RunJobs(); }
            Capture(window, $"vault-videos-{width}");
            window.Close();
        }

        await vm.DeleteFinishedCommand.Execute();
        Assert.Contains("2 videos", asked); // episode 1 and the clip seen to its end
        Assert.NotNull(vault.Get(clip));
        Assert.Equal(5, vm.Videos.Count);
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
