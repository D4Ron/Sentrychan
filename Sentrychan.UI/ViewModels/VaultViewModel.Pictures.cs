using Microsoft.Extensions.DependencyInjection;
using ReactiveUI;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Vault;
using Sentrychan.UI.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>One picture on the wall.</summary>
public sealed class VaultPictureVm(VaultEntry entry, VaultAlbumVm album) : ViewModelBase
{
    public VaultEntry Entry { get; } = entry;
    public VaultAlbumVm Album { get; } = album;
    public string ThumbUrl => AsyncImage.VaultScheme + VaultService.ThumbnailPrefix + Entry.Id + ".jpg";
    public string Url => AsyncImage.VaultScheme + Entry.Id + Entry.Extension;
    public int Page => Album.Pages.IndexOf(Entry);
    public bool IsAnimated => VaultViewModel.IsAnimated(Entry);

    public bool IsFavourite
    {
        get => Entry.Favourite;
        set { Entry.Favourite = value; this.RaisePropertyChanged(); }
    }

    private bool _isCurrent;
    /// <summary>The one being looked at, in the strip under the viewer.</summary>
    public bool IsCurrent { get => _isCurrent; set => this.RaiseAndSetIfChanged(ref _isCurrent, value); }
}

/// <summary>A button that narrows down what's shown, with how many it would leave.</summary>
public sealed class VaultShowVm(string name) : ViewModelBase
{
    public string Name { get; } = name;

    private int _count;
    public int Count
    {
        get => _count;
        set { this.RaiseAndSetIfChanged(ref _count, value); this.RaisePropertyChanged(nameof(Text)); this.RaisePropertyChanged(nameof(IsOffered)); }
    }

    private bool _isOn;
    public bool IsOn { get => _isOn; set { this.RaiseAndSetIfChanged(ref _isOn, value); this.RaisePropertyChanged(nameof(IsOffered)); } }

    public string Text => $"{Name}  {_count:N0}";
    public bool IsOffered => _count > 0 || _isOn || Name == VaultViewModel.ShowAll;
}

public sealed record VaultShelfRow(VaultGroupVm Group) : IRow { public double Height => 66; }

/// <param name="Named">The shelf holds several titles, so each card says its own.</param>
public sealed record VaultCardsRow(IReadOnlyList<VaultAlbumVm> Cards, double CardWidth, bool Named) : IRow
{
    public const double Gap = 14;
    public double CoverHeight => Math.Round(CardWidth * 1.36);
    public double CardHeight => CoverHeight + 66;
    public double Height => CardHeight + 16;
}

public sealed record VaultWallHead(VaultAlbumVm Album, string Name, string Details) : IRow { public double Height => 46; }

public sealed record VaultWallRow(IReadOnlyList<VaultPictureVm> Pictures, double CellWidth) : IRow
{
    public const double Gap = 6;
    public double CellHeight => Math.Round(CellWidth * 1.36);
    public double Height => CellHeight + Gap;
}

// The Manga & images tab. Shelves: a title at a time, to read. Wall: every picture at once, to look at.
public sealed partial class VaultViewModel
{
    public const string ShowAll = "Everything", ShowUnfinished = "Not finished", ShowStarted = "Started", ShowFinished = "Finished",
        ShowFavourites = "Favourites", ShowIncomplete = "Incomplete", ShowAnimated = "Animated";
    public const string FromAnywhere = "Downloaded and imported", FromDownloads = "Downloaded", FromImports = "Imported";
    public const string AddedAnyTime = "Added any time", AddedThisWeek = "Added in the last 7 days", AddedThisMonth = "Added in the last 30 days";
    private const string WallKey = "VaultPicturesWall", WallSizeKey = "VaultPicturesSize";

    public static bool IsAnimated(VaultEntry e) => e.Extension.Equals(".gif", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<VaultShowVm> Shows { get; } =
        new[] { ShowAll, ShowUnfinished, ShowStarted, ShowFinished, ShowFavourites, ShowAnimated, ShowIncomplete }
            .Select(n => new VaultShowVm(n) { IsOn = n == ShowAll }).ToList();
    public IReadOnlyList<string> FromChoices { get; } = [FromAnywhere, FromDownloads, FromImports];
    public IReadOnlyList<string> AddedChoices { get; } = [AddedAnyTime, AddedThisWeek, AddedThisMonth];

    private string _show = ShowAll;
    public string Show { get => _show; set => this.RaiseAndSetIfChanged(ref _show, value ?? ShowAll); }

    private string _from = FromAnywhere;
    public string From { get => _from; set => this.RaiseAndSetIfChanged(ref _from, value ?? FromAnywhere); }

    private string _added = AddedAnyTime;
    public string Added { get => _added; set => this.RaiseAndSetIfChanged(ref _added, value ?? AddedAnyTime); }

    private bool _hasBothKinds;
    public bool HasBothKinds { get => _hasBothKinds; private set => this.RaiseAndSetIfChanged(ref _hasBothKinds, value); }

    private bool _isWall;
    public bool IsWall
    {
        get => _isWall;
        set { this.RaiseAndSetIfChanged(ref _isWall, value); this.RaisePropertyChanged(nameof(IsShelves)); }
    }
    public bool IsShelves => !_isWall;

    private double _pictureSize = 150;
    /// <summary>About how wide a picture on the wall is; a row is filled from edge to edge.</summary>
    public double PictureSize { get => _pictureSize; set => this.RaiseAndSetIfChanged(ref _pictureSize, Math.Clamp(value, 80, 320)); }

    private int? _shuffle;
    public bool IsShuffled => _shuffle != null;

    private double _rowWidth;
    public double RowWidth { get => _rowWidth; set => this.RaiseAndSetIfChanged(ref _rowWidth, value); }

    private IReadOnlyList<IRow> _rows = [];
    public IReadOnlyList<IRow> Rows { get => _rows; private set => this.RaiseAndSetIfChanged(ref _rows, value); }

    private string _shownText = string.Empty;
    public string ShownText { get => _shownText; private set => this.RaiseAndSetIfChanged(ref _shownText, value); }

    private bool _isNarrowed;
    public bool IsNarrowed { get => _isNarrowed; private set => this.RaiseAndSetIfChanged(ref _isNarrowed, value); }

    private ReactiveCommand<string, Unit>? _showCommand, _modeCommand;
    private ReactiveCommand<Unit, Unit>? _clearFilters, _toggleShuffle;
    private ReactiveCommand<VaultAlbumVm, Unit>? _favouriteAlbum;
    private ReactiveCommand<VaultGroupVm, Unit>? _groupOnWall;

    public ReactiveCommand<string, Unit> ShowCommand => _showCommand ??= ReactiveCommand.Create<string>(s => { Show = s; });
    public ReactiveCommand<string, Unit> ModeCommand => _modeCommand ??= ReactiveCommand.Create<string>(m => { IsWall = m == "wall"; });
    public ReactiveCommand<Unit, Unit> ClearFiltersCommand => _clearFilters ??= ReactiveCommand.Create(() =>
    {
        (Show, From, Added) = (ShowAll, FromAnywhere, AddedAnyTime);
        Filter = string.Empty;
    });
    public ReactiveCommand<Unit, Unit> ToggleShuffleCommand => _toggleShuffle ??= ReactiveCommand.Create(() =>
    {
        _shuffle = _shuffle == null ? Random.Shared.Next() : null;
        this.RaisePropertyChanged(nameof(IsShuffled));
        ShowPictures();
    });
    public ReactiveCommand<VaultAlbumVm, Unit> FavouriteAlbumCommand => _favouriteAlbum ??= ReactiveCommand.CreateFromTask<VaultAlbumVm>(async a =>
    {
        a.IsFavourite = !a.IsFavourite;
        CountShows();
        try { await _vault!.SetCollectionFavouriteAsync(a.Key, a.IsFavourite); }
        catch (Exception ex) { a.IsFavourite = !a.IsFavourite; Status = $"That couldn't be saved: {ex.Message}"; }
    });

    /// <summary>All pictures of one title, side by side.</summary>
    public ReactiveCommand<VaultGroupVm, Unit> GroupOnWallCommand => _groupOnWall ??= ReactiveCommand.Create<VaultGroupVm>(g =>
    {
        Filter = g.Name;
        IsWall = true;
    });

    // ── What's shown ──────────────────────────────────────────────────

    private readonly HashSet<string> _openGroups = new(StringComparer.OrdinalIgnoreCase);
    internal bool IsOpen(string group) => _openGroups.Contains(group);

    // What the search and the lists leave, before the buttons that count it.
    private List<VaultGroupVm> _found = [];
    private List<VaultPictureVm> _wall = [];

    private void InitPictures()
    {
        this.WhenAnyValue(x => x.Show, x => x.From, x => x.Added).Skip(1).Throttle(TimeSpan.Zero, RxApp.MainThreadScheduler).Subscribe(_ => ShowPictures());
        this.WhenAnyValue(x => x.IsWall).Skip(1).Subscribe(w => { ShowPictures(); Keep(WallKey, w); });
        this.WhenAnyValue(x => x.RowWidth).Skip(1).Subscribe(_ => LayRows());
        this.WhenAnyValue(x => x.PictureSize).Skip(1).Subscribe(_ => { if (IsWall) LayRows(); });
        this.WhenAnyValue(x => x.PictureSize).Skip(1).Throttle(TimeSpan.FromSeconds(1)).Subscribe(s => Keep(WallSizeKey, s));
    }

    private bool _lookRead;
    private async Task ReadLookAsync()
    {
        if (_lookRead) return;
        _lookRead = true;
        if (App.Services?.GetService<IConfigService>() is not { } config) return;
        try
        {
            PictureSize = await config.GetValueAsync(WallSizeKey, _pictureSize);
            IsWall = await config.GetValueAsync(WallKey, false);
        }
        catch { /* the usual look, then */ }
    }

    private static void Keep<T>(string key, T value)
    {
        if (App.Services?.GetService<IConfigService>() is { } config) _ = Task.Run(async () => { try { await config.SetValueAsync(key, value); } catch { } });
    }

    private static bool Passes(VaultAlbumVm a, string show) => show switch
    {
        ShowUnfinished => !a.IsFinished,
        ShowStarted => a.IsStarted,
        ShowFinished => a.IsFinished,
        ShowIncomplete => a.IsIncomplete,
        ShowFavourites => a.IsFavourite || a.Pages.Any(p => p.Favourite),
        ShowAnimated => a.Pages.Any(IsAnimated),
        _ => true,
    };

    // On the wall a favourite is a picture: one that has a heart, or any of an album that has one.
    private static bool Passes(VaultAlbumVm a, VaultEntry p, string show) => show switch
    {
        ShowFavourites => a.IsFavourite || p.Favourite,
        ShowAnimated => IsAnimated(p),
        _ => true,
    };

    private void ShowPictures()
    {
        var words = (Filter ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Match(string s) => words.All(w => s.Contains(w, StringComparison.OrdinalIgnoreCase));
        var since = Added == AddedThisWeek ? DateTime.UtcNow.AddDays(-7) : Added == AddedThisMonth ? DateTime.UtcNow.AddDays(-30) : DateTime.MinValue;

        // The title's name counts for each of its chapters: "saga 12" finds chapter 12 of Saga.
        bool Found(VaultGroupVm g, VaultAlbumVm a) =>
            (words.Length == 0 || Match(g.Name) || Match($"{g.Name} {a.Title} {a.ShownTitle}"))
            && a.AddedAt >= since
            && (From == FromAnywhere || a.IsImported == (From == FromImports));

        _found = Narrow(Sorted(_allGroups, g => g.Name, g => g.Albums.Max(a => a.AddedAt), g => g.Albums.Max(a => a.OpenedAt), g => g.Albums.Sum(a => a.Size)), Found);
        HasBothKinds = _allGroups.Any(g => g.Albums.Any(a => a.IsImported)) && _allGroups.Any(g => g.Albums.Any(a => !a.IsImported));
        CountShows();

        Groups.Clear();
        foreach (var g in Narrow(_found, (_, a) => Passes(a, Show))) Groups.Add(g);

        _wall = [];
        if (IsWall)
        {
            _wall = Groups.SelectMany(g => g.Albums).SelectMany(a => a.Pictures.Where(p => Passes(a, p.Entry, Show))).ToList();
            if (_shuffle is { } seed) new Random(seed).Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_wall));
        }

        var albums = Groups.Sum(g => g.Albums.Count);
        ShownText = IsWall ? $"{Count(_wall.Count, "picture")} in {Count(albums, "album")}" : $"{Count(albums, "album")} in {Count(Groups.Count, "title")}";
        IsNarrowed = words.Length > 0 || Show != ShowAll || From != FromAnywhere || Added != AddedAnyTime;
        this.RaisePropertyChanged(nameof(NoFilterMatch));
        LayRows();
    }

    private List<VaultGroupVm> Narrow(IEnumerable<VaultGroupVm> groups, Func<VaultGroupVm, VaultAlbumVm, bool> keep)
    {
        var left = new List<VaultGroupVm>();
        foreach (var g in groups)
        {
            var hits = g.Albums.Where(a => keep(g, a)).ToList();
            if (hits.Count == g.Albums.Count) left.Add(g);
            else if (hits.Count > 0) left.Add(new VaultGroupVm { Owner = this, Name = g.Name, Albums = hits });
        }
        return left;
    }

    private void CountShows()
    {
        foreach (var s in Shows)
        {
            s.IsOn = s.Name == Show;
            var albums = _found.SelectMany(g => g.Albums).Where(a => Passes(a, s.Name));
            s.Count = IsWall ? albums.Sum(a => a.Pages.Count(p => Passes(a, p, s.Name))) : albums.Count();
        }
    }

    // ── Rows ──────────────────────────────────────────────────────────

    private void LayRows()
    {
        if (RowWidth <= 0) return;
        var rows = new List<IRow>();
        if (IsWall)
        {
            var (columns, width) = Divide(PictureSize, VaultWallRow.Gap);
            if (IsShuffled) AddPictures(_wall);
            else
                foreach (var album in Neighbours(_wall))
                {
                    var a = album[0].Album;
                    var name = a.Group.Equals(a.ShownTitle, StringComparison.OrdinalIgnoreCase) ? a.ShownTitle : $"{a.Group}, {a.ShownTitle}";
                    rows.Add(new VaultWallHead(a, name, album.Count == a.PageCount ? Count(a.PageCount, "picture") : $"{album.Count} of {a.PageCount} pictures"));
                    AddPictures(album);
                }

            void AddPictures(List<VaultPictureVm> pictures)
            {
                foreach (var row in pictures.Chunk(columns)) rows.Add(new VaultWallRow(row, width));
            }
        }
        else
        {
            var (columns, width) = Divide(166, VaultCardsRow.Gap);
            var shelves = Groups.ToList();
            if (!IsNarrowed)
            {
                var going = shelves.SelectMany(g => g.Albums).Where(a => a.IsStarted).OrderByDescending(a => a.OpenedAt ?? DateTime.MinValue).ToList();
                // Albums on their own each took a heading and a row for one card.
                var alone = shelves.Where(g => g.Albums.Count == 1).ToList();
                if (alone.Count > 2)
                {
                    var at = shelves.IndexOf(alone[0]);
                    shelves.RemoveAll(alone.Contains);
                    shelves.Insert(at, new VaultGroupVm { Owner = this, Name = "Single albums", IsMixed = true, Albums = alone.Select(g => g.Albums[0]).ToList() });
                }
                if (going.Count > 0) shelves.Insert(0, new VaultGroupVm { Owner = this, Name = "Go on reading", IsMixed = true, Albums = going });
            }
            foreach (var g in shelves)
            {
                g.Columns = columns;
                rows.Add(new VaultShelfRow(g));
                foreach (var row in g.Shown.Chunk(columns)) rows.Add(new VaultCardsRow(row, width, g.IsMixed));
            }
        }
        Rows = rows;
    }

    /// <summary>How many of about this width go in a row, and the width that fills it.</summary>
    private (int Columns, double Width) Divide(double about, double gap)
    {
        var columns = Math.Max(1, (int)((RowWidth + gap) / (about + gap)));
        return (columns, Math.Floor((RowWidth - gap * (columns - 1)) / columns));
    }

    private static List<List<VaultPictureVm>> Neighbours(List<VaultPictureVm> pictures)
    {
        var runs = new List<List<VaultPictureVm>>();
        foreach (var p in pictures)
            if (runs.Count > 0 && ReferenceEquals(runs[^1][0].Album, p.Album)) runs[^1].Add(p);
            else runs.Add([p]);
        return runs;
    }

    /// <summary>The row a picture (or an album's card) is in, for scrolling to it.</summary>
    public int RowOf(VaultPictureVm picture)
    {
        for (var i = 0; i < Rows.Count; i++)
            if (Rows[i] is VaultWallRow w && w.Pictures.Any(p => p.Entry.Id == picture.Entry.Id)) return i;
        return -1;
    }

    // ── Covers ahead of time ──────────────────────────────────────────

    private CancellationTokenSource? _coversCts;

    // A cover's small copy is made when it's first shown, which can be waited for. While the page is
    // open the rest are made too, one after the other, so that scrolling finds them there.
    private void StartCovers()
    {
        if (_vault == null || _coversCts != null) return;
        var cts = _coversCts = new CancellationTokenSource();
        var covers = _allGroups.SelectMany(g => g.Albums).Select(a => a.Pages[0].Id).ToList();
        _ = Task.Run(async () =>
        {
            try { foreach (var id in covers) { if (cts.IsCancellationRequested) break; await _vault.PrepareSmallPictureAsync(id); } }
            catch (Exception) { /* the drive went away; the page says so when it's opened */ }
            finally { Interlocked.CompareExchange(ref _coversCts, null, cts); }
        });
    }

    private void StopCovers() { Interlocked.Exchange(ref _coversCts, null)?.Cancel(); }
}
