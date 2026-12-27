using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;
using Sentrychan.Core.Vault;
using Sentrychan.UI.Controls;
using Sentrychan.UI.Services;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;
using SkiaSharp;
using System.Reactive.Linq;

namespace Sentrychan.Tests.UiSmoke;

/// <summary>The vault's pictures, on shelves, on the wall and one at a time.</summary>
[Collection(EnvironmentCollection.Name)]
public sealed class VaultPicturesSmokeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-vaultpics-").FullName;
    private readonly string? _dataDirBefore = Environment.GetEnvironmentVariable(AppPaths.DataDirVariable);
    private readonly Factory _factory;
    private readonly System.Reactive.Concurrency.IScheduler _schedulerBefore = ReactiveUI.RxApp.MainThreadScheduler;

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    public VaultPicturesSmokeTests()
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
        ReactiveUI.RxApp.MainThreadScheduler = _schedulerBefore;
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, _dataDirBefore);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static byte[] Picture(int n, int width = 800, int height = 1150)
    {
        using var map = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(map))
        {
            canvas.Clear(SKColor.FromHsv(n * 47 % 360, 45, 80));
            using var paint = new SKPaint { IsAntialias = true };
            for (var i = 0; i < 9; i++)
            {
                paint.Color = SKColor.FromHsv((n * 47 + i * 23) % 360, 55, 30 + i * 6);
                canvas.DrawRoundRect(40 + i * 31 % 300, 40 + i * height / 9, width / 2 + n * 37 % 200, height / 11, 18, 18, paint);
            }
        }
        return map.Encode(SKEncodedImageFormat.Jpeg, 85).ToArray();
    }

    private static async Task Settle(Func<bool>? until = null)
    {
        for (var i = 0; i < 150; i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            if (i > 5 && until?.Invoke() != false) return;
        }
        Assert.Fail("It never came.");
    }

    private static void Capture(TopLevel window, string name)
    {
        for (var i = 0; i < 4; i++) Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, name + ".png"));
    }

    private static bool AllShown(TopLevel w) =>
        w.GetVisualDescendants().OfType<AsyncImage>().Where(i => i.IsEffectivelyVisible && !string.IsNullOrEmpty(i.Url)).All(i => i.Source != null);

    [AvaloniaFact]
    public async Task Pictures_can_be_read_by_title_or_looked_through_all_at_once()
    {
        // As in the app: a command that worked in the background reports back on the UI thread.
        ReactiveUI.RxApp.MainThreadScheduler = Avalonia.ReactiveUI.AvaloniaScheduler.Instance;
        var vault = new VaultService(_factory, NullLogger<VaultService>.Instance) { Shrink = PictureShrinker.Shrink };
        var n = 0;
        async Task Album(string key, string title, string group, double sort, int pages, int place = 0, string extension = ".jpg")
        {
            for (var p = 0; p < pages; p++) await vault.AddBytesAsync(Picture(n++), $"{p}", VaultKind.Page, key, p, extension, save: false);
            await vault.DescribeCollectionAsync(key, title, group, sort);
            if (place > 0) await vault.SaveCollectionPageAsync(key, place);
        }
        for (var c = 1; c <= 9; c++) await Album($"album-s{c}", $"[Group] Paper Lantern c{c:000}", "Paper Lantern", c, 4, c == 1 ? 3 : c == 2 ? 1 : 0);
        for (var c = 1; c <= 3; c++) await Album($"album-g{c}", $"[Group] Glass Garden c{c:000}", "Glass Garden", c, 5);
        await Album("album-a", "Sketches", "Sketches", 0, 6);
        await Album("album-b", "Posters", "Posters", 0, 3);
        await Album("album-c", "Loops", "Loops", 0, 2, extension: ".gif");

        AsyncImage.VaultReader = id => vault.ReadImageAsync(id);
        IReadOnlyList<VaultAlbumVm>? opened = null;
        var asked = 0;
        var vm = new VaultViewModel((_, _) => { }, vault)
        {
            Confirm = (_, _, _) => { asked++; return Task.FromResult(true); },
            OpenAlbums = (albums, start) => { opened = [albums[start]]; return Task.CompletedTask; },
            SelectedTab = 1, SortBy = VaultViewModel.SortName,
        };
        await vm.LoadAsync();
        await vm.HaveBackupCommand.Execute();

        var window = new Window { Width = 1180, Height = 900, Content = new VaultView { DataContext = vm } };
        window.Show();
        await Settle(() => vm.Rows.Count > 0 && AllShown(window));
        Capture(window, "vault-shelves");

        // What's begun is first, and albums on their own share a shelf.
        Assert.Equal(["Go on reading", "Glass Garden", "Single albums", "Paper Lantern"], vm.Rows.OfType<VaultShelfRow>().Select(r => r.Group.Name));
        var lantern = vm.Rows.OfType<VaultShelfRow>().Last().Group;
        Assert.Equal("Go on with Chapter 2", lantern.NextText);
        Assert.Equal("[Group] Paper Lantern c002", lantern.Shown[0].Title); // from the one being read

        // Covers are small copies, and readable by the vault alone.
        var cover = vault.Collection("album-a")[0].Id;
        Assert.True(vault.HasThumbnail(cover));
        using (var small = SKBitmap.Decode(await vault.ReadImageAsync(VaultService.ThumbnailPrefix + cover)))
            Assert.Equal((360, 518), (small.Width, small.Height));
        Assert.True((await vault.CheckAsync(readEverything: false)).IsClean);

        // ── The wall: everything, and only what fits on the screen is built ──
        await vm.ModeCommand.Execute("wall");
        await Settle(() => AllShown(window));
        Capture(window, "vault-wall");
        Assert.Equal("62 pictures in 15 albums", vm.ShownText);
        Assert.Equal(62, vm.Rows.OfType<VaultWallRow>().Sum(r => r.Pictures.Count));
        vm.PictureSize = 90;
        await Settle(() => AllShown(window));
        Capture(window, "vault-wall-small");

        await vm.ShowCommand.Execute(VaultViewModel.ShowAnimated);
        await Settle(() => vm.ShownText == "2 pictures in 1 album");
        await vm.ClearFiltersCommand.Execute();
        await Settle(() => vm.ShownText.StartsWith("62"));

        // ── One at a time, from album to album ──
        var pictures = vm.Rows.OfType<VaultWallRow>().SelectMany(r => r.Pictures).ToList();
        await vm.LookCommand.Execute(pictures[4]);
        await Settle(() => AllShown(window));
        Assert.True(vm.IsViewing);
        Assert.Equal("Glass Garden, Chapter 1", vm.ViewTitle);
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Assert.Equal("Glass Garden, Chapter 2", vm.ViewTitle);
        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.None);
        await Settle(() => vm.Viewing!.IsFavourite && AllShown(window));
        Capture(window, "vault-viewer");
        window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.None);
        await Settle();
        Capture(window, "vault-viewer-large");
        await vm.ToggleSlidesCommand.Execute();
        Assert.True(vm.IsPlaying);
        window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.False(vm.IsViewing || vm.IsPlaying);
        await Settle(() => AllShown(window));
        Assert.True(window.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "Page").Offset.Y > 0); // where it was left

        await vm.ShowCommand.Execute(VaultViewModel.ShowFavourites);
        await Settle(() => vm.ShownText == "1 picture in 1 album");
        await vm.LookCommand.Execute(vm.Rows.OfType<VaultWallRow>().Single().Pictures[0]);
        await vm.ReadFromHereCommand.Execute();
        Assert.Equal(("album-g2", 0), (opened![0].Key, opened[0].LastPage));
        await vm.ClearFiltersCommand.Execute();
        await Settle(() => !vm.IsNarrowed);

        // Room for less, and a light theme.
        window.Width = 760;
        await Settle(() => AllShown(window));
        Capture(window, "vault-wall-760");
        await vm.ModeCommand.Execute("shelves");
        Avalonia.Application.Current!.Resources.MergedDictionaries[0] = Palette.Build("Shiro", secret: false);
        await Settle(() => AllShown(window));
        Capture(window, "vault-shelves-760-light");
        await vm.ModeCommand.Execute("wall");

        // ── Deleting one: the next is shown, and the small copy goes too ──
        await vm.LookAlbumCommand.Execute(vm.Groups.Single(g => g.Name == "Posters").Albums[0]);
        var gone = vm.Viewing!.Entry.Id;
        await vm.DeletePictureCommand.Execute();
        Assert.Equal(1, asked);
        Assert.Null(vault.Get(gone));
        Assert.False(vault.HasThumbnail(gone));
        Assert.Equal("Page 1 of 2", vm.ViewPlace);
        vm.CloseViewer();
        window.Close();

        // Hearts are kept.
        var again = new VaultService(_factory, NullLogger<VaultService>.Instance);
        await again.EnsureReadyAsync();
        Assert.Single(again.Entries, e => e.Favourite);
    }

    [Fact]
    public void A_tall_page_is_cut_to_its_top_and_a_broken_one_is_left_alone()
    {
        using var small = SKBitmap.Decode(PictureShrinker.Shrink(Picture(3, 720, 9000)));
        Assert.Equal((360, 720), (small.Width, small.Height));
        Assert.Null(PictureShrinker.Shrink([1, 2, 3]));
        Assert.Null(PictureShrinker.Shrink(Picture(1, 200, 300))); // small enough as it is
    }
}
