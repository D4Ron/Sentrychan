using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using ReactiveUI;
using Sentrychan.Core.Interfaces;
using Sentrychan.UI.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

// Looking at pictures one at a time, over the page: from any of them to the next, whatever album it's in.
public sealed partial class VaultViewModel
{
    private const int StripSide = 7;

    private List<VaultPictureVm> _viewed = [];
    private int _viewedAt;

    private VaultPictureVm? _viewing;
    public VaultPictureVm? Viewing { get => _viewing; private set => this.RaiseAndSetIfChanged(ref _viewing, value); }
    public bool IsViewing => _viewing != null;
    public string ViewTitle => _viewing is not { } p ? "" : p.Album.Group.Equals(p.Album.ShownTitle, StringComparison.OrdinalIgnoreCase) ? p.Album.ShownTitle : $"{p.Album.Group}, {p.Album.ShownTitle}";
    public string ViewPlace => _viewing is not { } p ? "" : $"Page {p.Page + 1} of {p.Album.PageCount}" + (_viewed.Count == p.Album.PageCount ? "" : $"  ·  {_viewedAt + 1:N0} of {_viewed.Count:N0} shown");
    public string FavouriteText => _viewing?.IsFavourite == true ? "Favourite" : "Add to favourites";
    public bool CanDeletePicture => _viewing?.Album.IsImported == true;

    private IReadOnlyList<VaultPictureVm> _strip = [];
    public IReadOnlyList<VaultPictureVm> Strip { get => _strip; private set => this.RaiseAndSetIfChanged(ref _strip, value); }

    private bool _isWide;
    /// <summary>As wide as there's room for, and scrolled down; otherwise the whole picture at once.</summary>
    public bool IsWide { get => _isWide; set { this.RaiseAndSetIfChanged(ref _isWide, value); this.RaisePropertyChanged(nameof(WideText)); } }
    public string WideText => _isWide ? "Whole picture" : "Larger";

    /// <summary>Raised when the viewer closes, with the picture it was on: the wall scrolls there.</summary>
    public event Action<VaultPictureVm>? ViewerClosed;

    private ReactiveCommand<VaultPictureVm, Unit>? _look, _jump;
    private ReactiveCommand<VaultAlbumVm, Unit>? _lookAlbum;
    private ReactiveCommand<Unit, Unit>? _next, _previous, _closeViewer, _favouritePicture, _readFromHere, _toggleSlides, _toggleWide, _deletePicture, _startSlides;

    public ReactiveCommand<VaultPictureVm, Unit> LookCommand => _look ??= ReactiveCommand.Create<VaultPictureVm>(p => Look(_wall, _wall.IndexOf(p)));
    public ReactiveCommand<VaultPictureVm, Unit> JumpCommand => _jump ??= ReactiveCommand.Create<VaultPictureVm>(p => { StopSlides(); GoTo(_viewed.IndexOf(p)); });
    public ReactiveCommand<VaultAlbumVm, Unit> LookAlbumCommand => _lookAlbum ??= ReactiveCommand.Create<VaultAlbumVm>(a =>
        Look(a.Pictures, a.IsFinished ? 0 : Math.Clamp(a.LastPage, 0, a.Pictures.Count - 1)));
    public ReactiveCommand<Unit, Unit> NextPictureCommand => _next ??= ReactiveCommand.Create(() => { StopSlides(); Step(+1); });
    public ReactiveCommand<Unit, Unit> PreviousPictureCommand => _previous ??= ReactiveCommand.Create(() => { StopSlides(); Step(-1); });
    public ReactiveCommand<Unit, Unit> CloseViewerCommand => _closeViewer ??= ReactiveCommand.Create(CloseViewer);
    public ReactiveCommand<Unit, Unit> ToggleWideCommand => _toggleWide ??= ReactiveCommand.Create(() => { IsWide = !IsWide; });
    public ReactiveCommand<Unit, Unit> ToggleSlidesCommand => _toggleSlides ??= ReactiveCommand.Create(() => { if (IsPlaying) StopSlides(); else StartSlides(); });
    public ReactiveCommand<Unit, Unit> StartSlidesCommand => _startSlides ??= ReactiveCommand.Create(() => { if (_wall.Count > 0) { Look(_wall, 0); StartSlides(); } });

    public ReactiveCommand<Unit, Unit> FavouritePictureCommand => _favouritePicture ??= ReactiveCommand.CreateFromTask(async () =>
    {
        if (_vault == null || Viewing is not { } p) return;
        var on = !p.IsFavourite;
        try
        {
            await _vault.SetFavouriteAsync(p.Entry.Id, on);
            p.IsFavourite = on;
        }
        catch (Exception ex) { p.IsFavourite = !on; Status = $"That couldn't be saved: {ex.Message}"; }
        this.RaisePropertyChanged(nameof(FavouriteText));
        CountShows();
    });

    public ReactiveCommand<Unit, Unit> ReadFromHereCommand => _readFromHere ??= ReactiveCommand.CreateFromTask(async () =>
    {
        if (_vault == null || Viewing is not { } p) return;
        var (album, page) = (p.Album, p.Page);
        CloseViewer();
        if (album.ChapterId is { } chapter && App.Services?.GetService<IMangaService>() is { } manga) await manga.SaveReadingPositionAsync(chapter, page, markRead: false);
        else await _vault.SaveCollectionPageAsync(album.Key, page);
        album.LastPage = page;
        await ReadAlbumAsync(album);
    });

    public ReactiveCommand<Unit, Unit> DeletePictureCommand => _deletePicture ??= ReactiveCommand.CreateFromTask(async () =>
    {
        if (_vault == null || Viewing is not { } p || !CanDeletePicture) return;
        StopSlides();
        if (!await Confirm("Delete this picture?", $"Page {p.Page + 1} of {ViewTitle}. It's removed from the vault for good.", "Delete for good")) return;
        var at = _viewedAt;
        var left = _viewed.Where(v => v != p).ToList();
        if (!await ChangeAsync(() => _vault.RemoveAsync(p.Entry.Id))) return;
        p.Album.Pages.Remove(p.Entry); // the list has new albums by now, the viewer still these
        if (left.Count == 0) { CloseViewer(); return; }
        _viewed = left;
        GoTo(Math.Min(at, left.Count - 1));
    });

    private void Look(List<VaultPictureVm> pictures, int at)
    {
        if (at < 0 || at >= pictures.Count) return;
        _viewed = pictures;
        GoTo(at);
    }

    /// <summary>One further or back; past either end nothing happens.</summary>
    public void Step(int by) => GoTo(_viewedAt + by);

    public void GoTo(int at)
    {
        if (at < 0 || at >= _viewed.Count) return;
        if (_viewing != null) _viewing.IsCurrent = false;
        _viewedAt = at;
        var picture = _viewed[at];
        picture.IsCurrent = true;
        // The strip keeps its length near either end, so it doesn't jump about under the mouse.
        var from = Math.Clamp(at - StripSide, 0, Math.Max(0, _viewed.Count - (2 * StripSide + 1)));
        Strip = _viewed.Skip(from).Take(2 * StripSide + 1).ToList();
        Viewing = picture;
        foreach (var n in new[] { nameof(IsViewing), nameof(ViewTitle), nameof(ViewPlace), nameof(FavouriteText), nameof(CanDeletePicture) }) this.RaisePropertyChanged(n);
        AsyncImage.Prefetch(new[] { at + 1, at + 2, at - 1 }.Where(n => n >= 0 && n < _viewed.Count).Select(n => _viewed[n].Url).ToList(), null);
    }

    public void GoToEnd() => GoTo(_viewed.Count - 1);

    public void CloseViewer()
    {
        StopSlides();
        if (Viewing is not { } last) return;
        last.IsCurrent = false;
        Viewing = null;
        Strip = [];
        _viewed = [];
        this.RaisePropertyChanged(nameof(IsViewing));
        if (Show == ShowFavourites) ShowPictures(); // hearts may have been taken off
        ViewerClosed?.Invoke(last);
    }

    // ── Slideshow ─────────────────────────────────────────────────────

    public IReadOnlyList<string> SlidePaces { get; } = ["3 seconds", "5 seconds", "10 seconds"];
    private string _slidePace = "5 seconds";
    public string SlidePace
    {
        get => _slidePace;
        set
        {
            this.RaiseAndSetIfChanged(ref _slidePace, value ?? "5 seconds");
            if (_slides != null) _slides.Interval = Pace;
        }
    }
    private TimeSpan Pace => TimeSpan.FromSeconds(int.Parse(_slidePace.Split(' ')[0]));

    private DispatcherTimer? _slides;
    public bool IsPlaying => _slides != null;
    public string SlidesText => IsPlaying ? "Stop" : "Slideshow";

    private void StartSlides()
    {
        if (_slides != null || Viewing == null) return;
        _slides = new DispatcherTimer { Interval = Pace };
        _slides.Tick += (_, _) => { if (_viewedAt + 1 < _viewed.Count) Step(+1); else GoTo(0); };
        _slides.Start();
        SlidesChanged();
    }

    private void StopSlides()
    {
        if (_slides == null) return;
        _slides.Stop();
        _slides = null;
        SlidesChanged();
    }

    private void SlidesChanged() { this.RaisePropertyChanged(nameof(IsPlaying)); this.RaisePropertyChanged(nameof(SlidesText)); }
}
