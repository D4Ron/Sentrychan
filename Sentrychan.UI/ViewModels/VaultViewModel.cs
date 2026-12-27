using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReactiveUI;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.MangaLibrary;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;
using Sentrychan.Core.Vault;
using Sentrychan.UI.Services;
using Sentrychan.UI.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

public sealed class VaultItemVm : ViewModelBase
{
    public VaultItemVm(VaultEntry entry, VaultViewModel owner) => (Entry, Owner) = (entry, owner);

    public VaultEntry Entry { get; }
    /// <summary>The page, for the commands in this row's menu: a menu opens outside the page's tree.</summary>
    public VaultViewModel Owner { get; }

    private string? _thumbUrl;
    /// <summary>The still kept in the vault, or null until there is one.</summary>
    public string? ThumbUrl { get => _thumbUrl; private set => this.RaiseAndSetIfChanged(ref _thumbUrl, value); }
    public void StillMade()
    {
        ThumbUrl = Controls.AsyncImage.VaultScheme + VaultService.ThumbnailPrefix + Entry.Id + ".jpg";
        this.RaisePropertyChanged(nameof(Length)); // known now too
        this.RaisePropertyChanged(nameof(HasLength));
    }

    private ReleaseName? _name;
    private ReleaseName Name => _name ??= ReleaseNameParser.Parse(Entry.Title);

    /// <summary>The show it's an episode of, going by its name; null for a video of its own.</summary>
    public string? Show => Name is { Episode: not null, IsExtra: false, Title: { } title } && title.Trim() is { Length: > 0 } show ? show : null;
    public int Season => Name.Season ?? 1;
    public int Episode => Name.Episode ?? 0;

    /// <summary>Set when it's listed under its show, where saying the show's name again is noise.</summary>
    public bool IsUnderShow { get; set; }
    public string ShownTitle => IsUnderShow ? (Name.Season is { } s ? $"Season {s}, episode {Episode}" : $"Episode {Episode}")
        : Show is { } show ? $"{show}, episode {Episode}" : Entry.Title;

    // One second is what "mark as watched" notes for a video whose length nobody has read yet.
    public bool HasLength => Entry.DurationSeconds > 1;
    public string Length
    {
        get
        {
            var t = TimeSpan.FromSeconds(Entry.DurationSeconds);
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";
        }
    }

    // A clip can be shorter than the half minute of credits a film may be left at: a tenth, then.
    // One that was never opened is never finished, whatever its length ("delete what I've finished").
    public bool IsFinished => Entry.PositionSeconds > 0 && Entry.DurationSeconds > 0
                              && Entry.PositionSeconds >= Math.Max(Entry.DurationSeconds * 0.9, Entry.DurationSeconds - 30);
    public bool IsStarted => Entry.PositionSeconds > 0 && !IsFinished;
    public double Percent => Entry.DurationSeconds > 0 ? Math.Clamp(Entry.PositionSeconds / Entry.DurationSeconds * 100, 0, 100) : 0;
    public string MarkText => IsFinished ? "Mark as not watched" : "Mark as watched";
    public string PlayText => IsStarted ? "Go on" : "Play";
    public string Title => Entry.Title;
    public string Details
    {
        get
        {
            var left = TimeSpan.FromSeconds(Entry.DurationSeconds - Entry.PositionSeconds);
            return VaultService.FormatSize(Entry.Size) + (IsStarted ? $"  ·  {Math.Max(1, (int)Math.Round(left.TotalMinutes))} min left" : "");
        }
    }
}

/// <summary>One chapter or imported album: a collection of encrypted pages.</summary>
public sealed class VaultAlbumVm : ViewModelBase
{
    public required VaultViewModel Owner { get; init; }
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Group { get; init; }

    /// <summary>What the name says it is: "[Group] Title v02 c015" reads as "Volume 2, Chapter 15".</summary>
    public ChapterName Read { get; init; } = new();
    public string ShownTitle => Read is { IsMarked: true, Label: { } label } ? Read.Title is { } own ? $"{label}: {own}" : label : Title;
    public double? Sort { get; init; }
    public double? Volume { get; init; }
    public DateTime? OpenedAt { get; init; }

    /// <summary>Imported by the user, so theirs to name. A downloaded chapter goes by its title in the library.</summary>
    public bool IsImported => ChapterId == null && Key.StartsWith("album-", StringComparison.Ordinal);
    public bool IsRead { get; init; }
    public bool IsFinished => IsRead || (LastPage > 0 && LastPage + 1 >= PageCount) || (PageCount == 1 && OpenedAt != null);
    public bool CanMark => IsImported && PageCount > 1;
    public bool IsStarted => LastPage > 0 && !IsFinished;
    public double Percent => PageCount > 1 ? LastPage * 100.0 / (PageCount - 1) : 0;
    public string MarkText => IsFinished ? "Mark as not read" : "Mark as read";
    public string ReadText => IsStarted ? "Go on" : "Read";
    public int PageCount => Pages.Count;
    public long Size { get; init; }
    public int LastPage { get; set; }
    public DateTime AddedAt { get; init; }

    /// <summary>What's in it, in order.</summary>
    public required List<VaultEntry> Pages { get; init; }

    private List<VaultPictureVm>? _pictures;
    public List<VaultPictureVm> Pictures => _pictures ??= Pages.Select(p => new VaultPictureVm(p, this)).ToList();

    /// <summary>First page, made small, as the card's cover.</summary>
    public string ThumbUrl => Controls.AsyncImage.VaultScheme + VaultService.ThumbnailPrefix + Pages[0].Id + ".jpg";

    private bool _isFavourite;
    public bool IsFavourite
    {
        get => _isFavourite;
        set { this.RaiseAndSetIfChanged(ref _isFavourite, value); this.RaisePropertyChanged(nameof(FavouriteText)); }
    }
    public string FavouriteText => _isFavourite ? "Take out of favourites" : "Add to favourites";

    /// <summary>Alone in its title, or listed among others': a card then has to say whose it is.</summary>
    public string FullTitle => Group.Equals(ShownTitle, StringComparison.OrdinalIgnoreCase) ? ShownTitle : $"{Group}, {ShownTitle}";
    public string Place => IsFinished ? "Finished" : IsStarted ? $"Page {LastPage + 1} of {PageCount}" : $"{PageCount} page{(PageCount == 1 ? "" : "s")}";

    public string NamedPlace => Group.Equals(ShownTitle, StringComparison.OrdinalIgnoreCase) ? Place : $"{ShownTitle}  ·  {Place}";

    /// <summary>Set for chapters of a library title: those open in the normal reader, with the rest of the series.</summary>
    public int? ChapterId { get; init; }
    public int? MangaId { get; init; }

    public int? ExpectedPages { get; init; }

    /// <summary>A chapter whose download stopped part-way: some pages never arrived.</summary>
    public bool IsIncomplete => ExpectedPages > PageCount || DownloadUnfinished;

    /// <summary>The library never marked this chapter downloaded — its download stopped part-way.</summary>
    public bool DownloadUnfinished { get; init; }

    public string IncompleteText => ExpectedPages > PageCount
        ? $"Incomplete: {PageCount} of {ExpectedPages} pages. Download it again from the title's page to fetch the rest."
        : "Incomplete: the download didn't finish. Download it again from the title's page to fetch the rest.";

    public string Details
    {
        get
        {
            var read = IsFinished ? "  ·  finished"
                : LastPage <= 0 ? ""
                : $"  ·  page {LastPage + 1} of {PageCount}";
            var pages = ExpectedPages > PageCount ? $"{PageCount} of {ExpectedPages} pages" : $"{PageCount} page{(PageCount == 1 ? "" : "s")}";
            return $"{pages}  ·  {VaultService.FormatSize(Size)}{read}";
        }
    }
}

/// <summary>The albums of one title (or one imported folder).</summary>
public sealed class VaultGroupVm : ViewModelBase
{
    public required VaultViewModel Owner { get; init; }
    public required string Name { get; init; }
    public List<VaultAlbumVm> Albums { get; init; } = [];

    /// <summary>Put together by the page from several titles, so nothing can be done to it as one.</summary>
    public bool IsMixed { get; init; }
    public bool IsTitle => !IsMixed;

    /// <summary>How many fit in a row. A title takes one until it's opened.</summary>
    public int Columns { get; set; } = 6;
    public string Details
    {
        get
        {
            var finished = Albums.Count(a => a.IsFinished);
            return $"{Albums.Count} {(Albums.Count == 1 ? "item" : "items")}  ·  {VaultService.FormatSize(Albums.Sum(a => a.Size))}"
                   + (finished > 0 ? $"  ·  {finished} finished" : "");
        }
    }

    /// <summary>Chapters missing between the first and the last.</summary>
    public string? Missing => IsMixed ? null : ChapterOrder.Missing(Albums.Where(a => !a.IsImported || a.Read.IsMarked)
        .Select(a => (a.Volume, a.Sort < 0 ? null : a.Sort, a.Read.ChapterEnd))) is { } gaps ? $"Missing chapters {gaps}" : null;

    public bool CanRename => Albums.Any(a => a.IsImported);
    public bool HasFinished => Albums.Any(a => a.IsFinished);

    /// <summary>The one to read now: what was begun last, else the first not read.</summary>
    public VaultAlbumVm? Next => IsMixed ? null
        : Albums.Where(a => a.IsStarted).MaxBy(a => a.OpenedAt ?? DateTime.MinValue) ?? Albums.FirstOrDefault(a => !a.IsFinished);
    public bool HasNext => Next != null && Albums.Count > 1;
    public string NextText => Next is not { } next ? "" : $"{(next.IsStarted ? "Go on with" : "Read")} {(next.ShownTitle.Length > 28 ? "the next one" : next.ShownTitle)}";

    public bool ShowsAll => Owner.IsOpen(Name);
    public IReadOnlyList<VaultAlbumVm> Shown => ShowsAll || !HasMore ? Albums : FromPlace();
    public bool HasMore => Albums.Count > Columns;
    public string MoreText => ShowsAll ? "Show fewer" : $"Show all {Albums.Count}";

    // The few that are shown are the ones to read next, not always the first.
    private List<VaultAlbumVm> FromPlace()
    {
        var at = IsMixed ? 0 : Albums.FindLastIndex(a => a.IsStarted || a.IsFinished);
        return Albums.Skip(Math.Clamp(at, 0, Albums.Count - Columns)).Take(Columns).ToList();
    }
}

/// <summary>
/// The vault page, reachable only in secret mode: private videos, downloaded and imported
/// manga, the import of media already on disk, and the controls that keep secret mode
/// private — the unlock code, the key backup, and the image-cache purge.
/// </summary>
public sealed partial class VaultViewModel : ViewModelBase
{
    private readonly Action<string, string> _toast;
    private readonly VaultService? _vault;

    /// <summary>Opens albums in the reader: the ordered albums of a group, and which to start on.</summary>
    public Func<IReadOnlyList<VaultAlbumVm>, int, Task>? OpenAlbums { get; set; }

    /// <summary>Opens a library chapter (manga id, chapter id) in the normal reader.</summary>
    public Func<int, int, Task<bool>>? OpenLibraryChapter { get; set; }

    public VaultViewModel(Action<string, string> toast, VaultService? vault = null)
    {
        _toast = toast;
        _vault = vault ?? App.Services?.GetService<VaultService>();

        PlayCommand          = ReactiveCommand.CreateFromTask<VaultItemVm>(PlayAsync);
        DeleteCommand        = ReactiveCommand.CreateFromTask<VaultItemVm>(DeleteAsync);
        ReadAlbumCommand     = ReactiveCommand.CreateFromTask<VaultAlbumVm>(ReadAlbumAsync);
        DeleteAlbumCommand   = ReactiveCommand.CreateFromTask<VaultAlbumVm>(DeleteAlbumAsync);
        DeleteGroupCommand   = ReactiveCommand.CreateFromTask<VaultGroupVm>(DeleteGroupAsync);
        AddFolderCommand     = ReactiveCommand.CreateFromTask(AddFolderAsync);
        AddFilesCommand      = ReactiveCommand.CreateFromTask(AddFilesAsync);
        ConfirmImportCommand = ReactiveCommand.CreateFromTask(ImportAsync);
        DiscardPlanCommand   = ReactiveCommand.Create(() => { PendingPlan = null; });
        CancelImportCommand  = ReactiveCommand.Create(() => _importCts?.Cancel());
        MoveMangaCommand     = ReactiveCommand.CreateFromTask(MoveMangaAsync);
        SetPinCommand        = ReactiveCommand.Create(SetPin);
        ExportKeyCommand     = ReactiveCommand.CreateFromTask(ExportKeyAsync);
        ImportKeyCommand     = ReactiveCommand.CreateFromTask(ImportKeyAsync);
        ClearImageCacheCommand = ReactiveCommand.Create(ClearImageCache);
        RetryCommand         = ReactiveCommand.CreateFromTask(LoadAsync);

        this.WhenAnyValue(x => x.Filter).Skip(1).Throttle(TimeSpan.FromMilliseconds(200))
            .ObserveOn(RxApp.MainThreadScheduler).Subscribe(_ => ApplyFilter());
        this.WhenAnyValue(x => x.SortBy, x => x.UnfinishedOnly).Skip(1).Subscribe(_ => ApplyFilter());
        InitPictures();
    }

    public ObservableCollection<VaultItemVm> Videos { get; } = new();
    public ObservableCollection<VaultGroupVm> Groups { get; } = new();

    private List<VaultItemVm> _allVideos = [];
    private List<VaultGroupVm> _allGroups = [];

    private int _selectedTab;
    /// <summary>0 Videos · 1 Manga &amp; images · 2 Upkeep · 3 Privacy.</summary>
    public int SelectedTab { get => _selectedTab; set => this.RaiseAndSetIfChanged(ref _selectedTab, value); }

    private string _filter = string.Empty;
    public string Filter { get => _filter; set => this.RaiseAndSetIfChanged(ref _filter, value); }

    private string _summary = string.Empty;
    public string Summary { get => _summary; set => this.RaiseAndSetIfChanged(ref _summary, value); }

    private string _videosHeader = "Videos";
    public string VideosHeader { get => _videosHeader; set => this.RaiseAndSetIfChanged(ref _videosHeader, value); }

    private string _mangaHeader = "Manga & images";
    public string MangaHeader { get => _mangaHeader; set => this.RaiseAndSetIfChanged(ref _mangaHeader, value); }

    private string _status = string.Empty;
    public string Status { get => _status; set => this.RaiseAndSetIfChanged(ref _status, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set => this.RaiseAndSetIfChanged(ref _isBusy, value); }

    private string? _unavailable;
    /// <summary>Why the vault can't be shown (its drive is gone, its index unreadable); null when it can.</summary>
    public string? Unavailable
    {
        get => _unavailable;
        set
        {
            this.RaiseAndSetIfChanged(ref _unavailable, value);
            this.RaisePropertyChanged(nameof(IsUnavailable));
            this.RaisePropertyChanged(nameof(IsListed));
        }
    }
    public bool IsUnavailable => _unavailable != null;

    public bool NoVideos => !IsUnavailable && _allVideos.Count == 0;
    public bool NoAlbums => !IsUnavailable && _allGroups.Count == 0;
    public bool HasVideos => _allVideos.Count > 0;
    public bool HasAlbums => _allGroups.Count > 0;
    public bool NoVideoMatch => _allVideos.Count > 0 && Videos.Count == 0;
    public bool NoFilterMatch => _allGroups.Count > 0 && Groups.Count == 0;

    public bool UsingBuiltInCode => !SecretPin.IsSet;

    private string? _newPin;
    public string? NewPin { get => _newPin; set => this.RaiseAndSetIfChanged(ref _newPin, value); }

    private string? _confirmPin;
    public string? ConfirmPin { get => _confirmPin; set => this.RaiseAndSetIfChanged(ref _confirmPin, value); }

    private string? _passphrase;
    public string? Passphrase { get => _passphrase; set => this.RaiseAndSetIfChanged(ref _passphrase, value); }

    public ReactiveCommand<VaultItemVm, Unit> PlayCommand { get; }
    public ReactiveCommand<VaultItemVm, Unit> DeleteCommand { get; }
    public ReactiveCommand<VaultAlbumVm, Unit> ReadAlbumCommand { get; }
    public ReactiveCommand<VaultAlbumVm, Unit> DeleteAlbumCommand { get; }
    public ReactiveCommand<VaultGroupVm, Unit> DeleteGroupCommand { get; }
    public ReactiveCommand<Unit, Unit> AddFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> AddFilesCommand { get; }
    public ReactiveCommand<Unit, Unit> ConfirmImportCommand { get; }
    public ReactiveCommand<Unit, Unit> DiscardPlanCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelImportCommand { get; }
    public ReactiveCommand<Unit, Unit> MoveMangaCommand { get; }
    public ReactiveCommand<Unit, Unit> SetPinCommand { get; }
    public ReactiveCommand<Unit, Unit> ExportKeyCommand { get; }
    public ReactiveCommand<Unit, Unit> ImportKeyCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearImageCacheCommand { get; }
    public ReactiveCommand<Unit, Unit> RetryCommand { get; }

    // ── Loading ───────────────────────────────────────────────────────

    private int _loads;

    private bool _isOpening;
    /// <summary>The first time only: after that what was there stays until the new list is.</summary>
    public bool IsOpening
    {
        get => _isOpening;
        private set { this.RaiseAndSetIfChanged(ref _isOpening, value); this.RaisePropertyChanged(nameof(IsListed)); }
    }
    public bool IsListed => !IsUnavailable && !IsOpening;

    private sealed record Contents(List<VaultItemVm> Videos, List<VaultGroupVm> Groups, int Albums, int Entries, string Summary);

    // Thousands of entries to group, name and look up: none of it on the UI's thread.
    private async Task<Contents> ReadContentsAsync()
    {
        await _vault!.EnsureReadyAsync();
        _vault.CheckReachable();
        var all = _vault.Entries;

        var videos = all.Where(e => e.Kind == VaultKind.Video && !AiContent.Hides(e.Title)).Select(e => new VaultItemVm(e, this)).ToList();
        foreach (var v in videos)
        {
            _ = v.Show; // reads its name, which takes a moment the first time
            if (_vault.HasThumbnail(v.Entry.Id)) v.StillMade();
        }

        var albums = await BuildAlbumsAsync(all);
        var groups = albums
            .Where(a => !AiContent.Hides(a.Title) && !AiContent.Hides(a.Group))
            .GroupBy(a => a.Group, StringComparer.OrdinalIgnoreCase)
            .Select(g => new VaultGroupVm
            {
                Owner = this,
                Name = g.Key,
                Albums = ChapterOrder.Sort(g, a => a.Volume, a => a.Sort, a => a.Title),
            })
            .ToList();
        return new Contents(videos, groups, albums.Count, all.Count,
            $"{VaultService.FormatSize(all.Sum(e => e.Size))} encrypted"
            + (_vault.FreeBytes() is { } free ? $"  ·  {VaultService.FormatSize(free)} free on its drive" : "")
            + "  ·  opens only on this PC, for this account");
    }

    public async Task LoadAsync()
    {
        if (_vault == null) { Summary = "The vault isn't available."; return; }
        var load = ++_loads;
        IsOpening = !_tabChosen;
        await ReadLookAsync();
        Contents contents;
        try
        {
            contents = await Task.Run(ReadContentsAsync);
            if (load != _loads) return; // asked again meanwhile: that one shows it
            Unavailable = null;
        }
        catch (Exception ex)
        {
            if (load != _loads) return;
            IsOpening = false;
            // Empty lists here would read as "everything is gone" — say why nothing can be shown.
            Unavailable = ex is VaultUnavailableException ? ex.Message : $"The vault couldn't be opened: {ex.Message}";
            Summary = string.Empty;
            _allVideos = [];
            _allGroups = [];
            ApplyFilter();
            this.RaisePropertyChanged(nameof(NoVideos));
            this.RaisePropertyChanged(nameof(NoAlbums));
            this.RaisePropertyChanged(nameof(HasVideos));
            this.RaisePropertyChanged(nameof(HasAlbums));
            VideosHeader = "Videos";
            MangaHeader = "Manga & images";
            return;
        }

        _allVideos = contents.Videos;
        _allGroups = contents.Groups;

        IsOpening = false;
        ApplyFilter();
        this.RaisePropertyChanged(nameof(NoVideos));
        this.RaisePropertyChanged(nameof(NoAlbums));
        this.RaisePropertyChanged(nameof(HasVideos));
        this.RaisePropertyChanged(nameof(HasAlbums));
        this.RaisePropertyChanged(nameof(UsingBuiltInCode));

        VideosHeader = _allVideos.Count > 0 ? $"Videos · {_allVideos.Count}" : "Videos";
        MangaHeader = contents.Albums > 0 ? $"Manga & images · {contents.Albums}" : "Manga & images";
        Summary = contents.Summary;
        NeedsKeyBackup = contents.Entries > 0 && _vault.KeyBackedUpAt == null;
        UpdatePlaces();
        StartThumbnails();
        StartCovers();

        // Land on whatever has content, the first time.
        if (!_tabChosen && _allVideos.Count == 0 && contents.Albums > 0) SelectedTab = 1;
        _tabChosen = true;
    }

    private bool _tabChosen;

    private async Task<List<VaultAlbumVm>> BuildAlbumsAsync(IReadOnlyList<VaultEntry> all)
    {
        var byKey = all.Where(e => e.Kind == VaultKind.Page && e.Collection != null)
            .GroupBy(e => e.Collection!).ToList();

        // Chapters the downloader put here: find their library title. Older downloads have no
        // name in the vault yet — give them one now, from the database.
        // A finished chapter is found by the path it was downloaded to; one still in progress
        // only by the id in its key. (Ids used to change on every chapter-list refresh, so
        // older keys can name an id that no longer exists — see the re-link below.)
        var chapterKeys = byKey.Where(g => MangaDownloadService.ChapterIdFromCollection(g.Key) != null).Select(g => g.Key).ToList();
        var byPath = new Dictionary<string, (int MangaId, string Manga, MangaChapter Chapter)>();
        var byId = new Dictionary<int, (int MangaId, string Manga, MangaChapter Chapter)>();
        var censored = new List<(int MangaId, string Manga, MangaChapter Chapter)>();
        if (chapterKeys.Count > 0 && App.Services?.GetService<IDbContextFactory<AppDbContext>>() is { } dbf)
        {
            try
            {
                await using var db = await dbf.CreateDbContextAsync();
                var ids = chapterKeys.Select(k => MangaDownloadService.ChapterIdFromCollection(k)!.Value).ToList();
                var paths = chapterKeys.Select(k => MangaDownloadService.VaultPathPrefix + k).ToList();
                var rows = await db.MangaChapters
                    .Where(c => ids.Contains(c.Id) || (c.DownloadedPath != null && paths.Contains(c.DownloadedPath)))
                    .Join(db.Manga, c => c.MangaId, m => m.Id, (c, m) => new { c, m.Title })
                    .ToListAsync();
                foreach (var r in rows)
                {
                    byId[r.c.Id] = (r.c.MangaId, r.Title, r.c);
                    if (r.c.DownloadedPath != null) byPath[r.c.DownloadedPath] = (r.c.MangaId, r.Title, r.c);
                }
                // Candidates for re-linking an orphaned partial download: unfinished chapters of adult titles.
                censored = (await db.MangaChapters.Where(c => c.DownloadedPath == null)
                        .Join(db.Manga.Where(m => m.IsCensored), c => c.MangaId, m => m.Id, (c, m) => new { c, m.Title })
                        .ToListAsync())
                    .Select(r => (r.c.MangaId, r.Title, r.c)).ToList();
            }
            catch { /* the vault still lists them, just without a title */ }
        }

        var named = false;
        var list = new List<VaultAlbumVm>();
        foreach (var g in byKey.ToList())
        {
            var pages = g.OrderBy(e => e.Order).ToList();
            var key = g.Key;
            var info = _vault!.GetCollectionInfo(key);
            var keyId = MangaDownloadService.ChapterIdFromCollection(key);
            (int MangaId, string Manga, MangaChapter Chapter)? lib =
                byPath.TryGetValue(MangaDownloadService.VaultPathPrefix + key, out var p) ? p
                : keyId is { } kid && byId.TryGetValue(kid, out var l) && string.IsNullOrEmpty(l.Chapter.DownloadedPath) ? l
                : null;

            // An unfinished download whose chapter id went stale: find the chapter again by
            // title and chapter label, and move the pages to its current key so a Resume finds them.
            if (lib == null && keyId != null && info?.Group != null)
            {
                var match = censored.Where(c => c.Manga == info.Group && MangaDownloadService.ChapterLabel(c.Chapter) == info.Title).ToList();
                if (match.Count == 1)
                {
                    var newKey = $"manga-chapter-{match[0].Chapter.Id}";
                    if (_vault.Collection(newKey).Count == 0)
                    {
                        await _vault.RekeyCollectionAsync(key, newKey);
                        key = newKey;
                        keyId = match[0].Chapter.Id;
                        lib = match[0];
                    }
                }
            }
            var chapterId = lib?.Chapter.Id;

            if (info == null && lib is { } found)
            {
                await _vault.DescribeCollectionAsync(key, MangaDownloadService.ChapterLabel(found.Chapter), found.Manga,
                    found.Chapter.ChapterSort, save: false);
                info = _vault.GetCollectionInfo(key);
                named = true;
            }

            var read = ChapterName.Parse(info?.Title);
            var imported = keyId == null;
            list.Add(new VaultAlbumVm
            {
                Owner = this,
                Key = key,
                Title = info?.Title ?? "Untitled",
                Group = info?.Group ?? "Other",
                Read = read,
                // Read from the name each time: albums imported earlier were numbered by the first number in it.
                Sort = imported ? read.Chapter ?? (info?.Sort < 0 ? info.Sort : null) : info?.Sort,
                Volume = read.Volume ?? info?.Volume,
                OpenedAt = info?.OpenedAt,
                IsRead = lib?.Chapter.IsRead == true,
                ExpectedPages = info?.ExpectedPages ?? (lib is { Chapter.Pages: > 0 } lp ? lp.Chapter.Pages : null),
                DownloadUnfinished = lib is { } lc && string.IsNullOrEmpty(lc.Chapter.DownloadedPath),
                Size = pages.Sum(p => p.Size),
                LastPage = lib?.Chapter.LastReadPage ?? info?.LastPage ?? 0,
                AddedAt = info?.AddedAt is { } at && at != default ? at : pages.Max(p => p.AddedAt),
                Pages = pages,
                IsFavourite = info?.Favourite == true,
                ChapterId = chapterId,
                MangaId = lib?.MangaId,
            });
        }
        if (named) await _vault!.FlushAsync();
        return list;
    }

    private void ApplyFilter()
    {
        var words = (Filter ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Match(string s) => words.All(w => s.Contains(w, StringComparison.OrdinalIgnoreCase));

        ShowVideos(_allVideos.Where(v => Match(v.Title) && !(UnfinishedOnly && v.IsFinished)).ToList());

        this.RaisePropertyChanged(nameof(NoVideoMatch));
        ShowPictures();
    }

    private IEnumerable<T> Sorted<T>(IEnumerable<T> items, Func<T, string> name, Func<T, DateTime> added, Func<T, DateTime?> opened, Func<T, long> size)
    {
        var byName = items.OrderBy(name, NaturalComparer.Instance);
        return SortBy switch
        {
            SortNewest => byName.OrderByDescending(added),
            SortOpened => byName.OrderByDescending(i => opened(i) ?? DateTime.MinValue),
            SortLargest => byName.OrderByDescending(size),
            _ => byName,
        };
    }

    // ── Videos ────────────────────────────────────────────────────────

    private async Task PlayAsync(VaultItemVm item)
    {
        // The section it's in is the playlist, so "next" is the show's next episode.
        var ordered = (VideoGroups.FirstOrDefault(g => g.Videos.Contains(item))?.Videos ?? [item]).ToList();
        var playlist = ordered.Select(v => new PlaybackItem(v.Title, VaultId: v.Entry.Id)).ToList();
        await PlayerLauncher.PlayAsync(playlist, ordered.IndexOf(item));
    }

    private async Task DeleteAsync(VaultItemVm item)
    {
        if (_vault == null || !await Confirm($"Delete “{item.Title}”?", "It's removed from the vault for good. There's no Recycle Bin for the vault.", "Delete for good")) return;
        await ChangeAsync(() => _vault.RemoveAsync(item.Entry.Id));
    }

    // ── Manga & images ────────────────────────────────────────────────

    private async Task ReadAlbumAsync(VaultAlbumVm album)
    {
        if (_vault != null) _ = _vault.TouchAsync(album.Key); // the reader needn't wait for that to be written
        // A chapter of a title still in the library opens like any chapter: progress is
        // tracked and the reader flows on into the next one.
        if (album.MangaId is { } mangaId && album.ChapterId is { } chapterId && OpenLibraryChapter != null
            && await OpenLibraryChapter(mangaId, chapterId))
            return;

        var group = _allGroups.FirstOrDefault(g => g.Albums.Any(a => a.Key == album.Key));
        var albums = group?.Albums ?? [album];
        if (OpenAlbums != null) await OpenAlbums(albums, albums.FindIndex(a => a.Key == album.Key));
    }

    private async Task DeleteAlbumAsync(VaultAlbumVm album)
    {
        if (!await Confirm($"Delete “{album.ShownTitle}”?", $"{album.Group}, {album.PageCount} pages. It's removed from the vault for good.", "Delete for good")) return;
        await ChangeAsync(() => RemoveAlbumsAsync([album]));
    }

    private async Task DeleteGroupAsync(VaultGroupVm group)
    {
        // A search narrows the group to what matches, and only that goes.
        if (!await Confirm($"Delete all {group.Albums.Count} of “{group.Name}”?",
                $"{VaultService.FormatSize(group.Albums.Sum(a => a.Size))}. They're removed from the vault for good.", "Delete them for good")) return;
        if (await ChangeAsync(() => RemoveAlbumsAsync(group.Albums))) Status = $"Deleted {group.Albums.Count} from “{group.Name}”.";
    }

    private async Task RemoveAlbumsAsync(IReadOnlyList<VaultAlbumVm> albums)
    {
        var downloads = App.Services?.GetService<IMangaDownloadService>();
        // A library chapter also forgets it was downloaded, so its row offers Download again.
        foreach (var album in albums.Where(a => a.ChapterId != null && downloads != null))
            await downloads!.DeleteChapterDownloadAsync(new MangaChapter
            {
                Id = album.ChapterId!.Value, DownloadedPath = MangaDownloadService.VaultPathPrefix + album.Key,
            });
        var rest = albums.Where(a => a.ChapterId == null || downloads == null).Select(a => a.Key).ToList();
        if (rest.Count > 0) await _vault!.RemoveManyAsync([], rest);
    }

    // ── Importing ─────────────────────────────────────────────────────

    private VaultImportPlan? _pendingPlan;
    public VaultImportPlan? PendingPlan
    {
        get => _pendingPlan;
        set
        {
            this.RaiseAndSetIfChanged(ref _pendingPlan, value);
            this.RaisePropertyChanged(nameof(HasPlan));
            this.RaisePropertyChanged(nameof(CanNamePlan));
        }
    }
    public bool HasPlan => _pendingPlan != null;

    private string _planSummary = string.Empty;
    public string PlanSummary { get => _planSummary; set => this.RaiseAndSetIfChanged(ref _planSummary, value); }

    private string _planPreview = string.Empty;
    public string PlanPreview { get => _planPreview; set => this.RaiseAndSetIfChanged(ref _planPreview, value); }

    private string _planWarning = string.Empty;
    public string PlanWarning { get => _planWarning; set => this.RaiseAndSetIfChanged(ref _planWarning, value); }

    private bool _deleteOriginals = true;
    public bool DeleteOriginals { get => _deleteOriginals; set => this.RaiseAndSetIfChanged(ref _deleteOriginals, value); }

    private bool _isImporting;
    public bool IsImporting { get => _isImporting; set => this.RaiseAndSetIfChanged(ref _isImporting, value); }

    private string _importProgress = string.Empty;
    public string ImportProgress { get => _importProgress; set => this.RaiseAndSetIfChanged(ref _importProgress, value); }

    private double _importPercent;
    public double ImportPercent { get => _importPercent; set => this.RaiseAndSetIfChanged(ref _importPercent, value); }

    private string _planNotes = string.Empty;
    /// <summary>What's in the picked folder but won't be imported, and why.</summary>
    public string PlanNotes { get => _planNotes; set => this.RaiseAndSetIfChanged(ref _planNotes, value); }

    private string _planGroup = string.Empty;
    /// <summary>The title the albums will be listed under; can be changed before importing when there's one.</summary>
    public string PlanGroup { get => _planGroup; set => this.RaiseAndSetIfChanged(ref _planGroup, value); }
    public bool CanNamePlan => _pendingPlan is { Albums.Count: > 0 } p && p.Albums.Select(a => a.Group).Distinct().Count() == 1;

    private CancellationTokenSource? _importCts;

    /// <summary>Before an import: the vault must open and its drive answer, or nothing is touched.</summary>
    private async Task<bool> CanImportAsync()
    {
        try
        {
            await _vault!.EnsureReadyAsync();
            _vault.CheckReachable();
            return true;
        }
        catch (Exception)
        {
            await LoadAsync();
            Status = "Nothing was imported, and nothing was removed.";
            return false;
        }
    }

    private async Task AddFolderAsync()
    {
        if (_vault == null || TopLevel() is not { } top) return;
        if (!await CanImportAsync()) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a folder to move into the vault",
            AllowMultiple = true,
        });
        await PlanAsync(folders.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    /// <summary>Folders and files dropped on the page.</summary>
    public async Task AddPathsAsync(IReadOnlyList<string> paths)
    {
        if (_vault == null || IsImporting || !await CanImportAsync()) return;
        await PlanAsync(paths);
    }

    private async Task PlanAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        IsBusy = true;
        Status = "Looking through it…";
        try
        {
            var plan = await Task.Run(() => new VaultImporter(_vault!).PlanPaths(paths));
            await ShowPlanAsync(plan, paths.Count == 1 && Directory.Exists(paths[0]) ? Path.GetFileName(paths[0].TrimEnd(Path.DirectorySeparatorChar)) : null);
        }
        catch (Exception ex) { Status = $"Couldn't read that: {ex.Message}"; }
        finally { IsBusy = false; }
    }

    private async Task AddFilesAsync()
    {
        if (_vault == null || TopLevel() is not { } top) return;
        if (!await CanImportAsync()) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose files to move into the vault",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Videos, images and comic archives")
                {
                    Patterns = VaultImporter.VideoExtensions.Concat(VaultImporter.ImageExtensions)
                        .Concat(VaultImporter.ArchiveExtensions).Select(e => "*" + e).ToList(),
                },
            ],
        });
        await PlanAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    private async Task ShowPlanAsync(VaultImportPlan plan, string? folderName)
    {
        static string Names(IReadOnlyList<string> names) => string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");
        var notes = new List<string>();
        if (plan.AlreadyStored.Count > 0) notes.Add($"In the vault already, left where {(plan.AlreadyStored.Count == 1 ? "it is" : "they are")}: {Names(plan.AlreadyStored)}.");
        if (plan.Unreadable.Count > 0) notes.Add($"Can't be opened, so not imported or hidden: {Names(plan.Unreadable)}. Comics have to be .cbz or .zip.");
        PlanNotes = string.Join("\n", notes);

        if (plan.IsEmpty)
        {
            PendingPlan = null;
            Status = notes.Count > 0 ? $"Nothing to import. {PlanNotes}" : "Nothing to import there: no videos, images or .cbz/.zip archives.";
            return;
        }
        PlanGroup = plan.Albums.FirstOrDefault()?.Group ?? string.Empty;

        PlanSummary = folderName == null ? $"Import {plan.Describe()}?" : $"Import “{folderName}”: {plan.Describe()}?";

        var names = plan.Albums.Select(a => a.Group != null && a.Group != a.Title ? $"{a.Group} › {a.Title}" : a.Title)
            .OrderBy(n => n, NaturalComparer.Instance)
            .Concat(plan.Videos.Select(Path.GetFileName)).OfType<string>().ToList();
        PlanPreview = string.Join("\n", names.Take(6)) + (names.Count > 6 ? $"\n… and {names.Count - 6} more" : "");

        PlanWarning = _vault?.FreeBytes() is { } free && free < plan.TotalBytes
            ? $"The vault's drive has {VaultService.FormatSize(free)} free, and this needs {VaultService.FormatSize(plan.TotalBytes)}."
            : await WarningForAsync(plan);
        Status = string.Empty;
        PendingPlan = plan;
    }

    /// <summary>Picking the library (or a whole drive) by mistake would encrypt everything in it.</summary>
    private static async Task<string> WarningForAsync(VaultImportPlan plan)
    {
        if (plan.Root == null) return string.Empty;
        if (Path.GetPathRoot(plan.Root)?.TrimEnd(Path.DirectorySeparatorChar) == plan.Root.TrimEnd(Path.DirectorySeparatorChar))
            return "This is a whole drive. Everything on it that's a video or image would be moved into the vault.";

        if (App.Services?.GetService<IConfigService>() is { } config)
        {
            var library = await config.GetValueAsync("LibraryPath", string.Empty);
            if (!string.IsNullOrWhiteSpace(library))
            {
                var lib = Path.GetFullPath(library).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var root = plan.Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (lib.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return "This folder contains your whole Library. Importing it would move every episode into the vault.";
            }
        }
        return plan.Videos.Count > 50 ? "That's a lot of videos — check this is the folder you meant." : string.Empty;
    }

    private async Task ImportAsync()
    {
        if (_vault == null || PendingPlan is not { } plan) return;
        if (CanNamePlan && PlanGroup.Trim() is { Length: > 0 } name)
            for (var i = 0; i < plan.Albums.Count; i++) plan.Albums[i] = plan.Albums[i] with { Group = name };
        ImportPercent = 0;
        IsImporting = true;
        _importCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<string>(s => ImportProgress = s);
            var overall = new Progress<double>(p => ImportPercent = p * 100);
            var result = await Task.Run(() => new VaultImporter(_vault).ImportAsync(plan, DeleteOriginals, progress, _importCts.Token, overall));

            var bits = new List<string>();
            if (result.Videos > 0) bits.Add($"{result.Videos} video(s)");
            if (result.Albums > 0) bits.Add($"{result.Albums} album(s), {result.Pages} pages");
            var what = bits.Count == 0 ? "Nothing" : string.Join(" and ", bits);
            Status = result.Errors.Count == 0
                ? $"{what} added.{(DeleteOriginals ? " The originals were removed." : "")}"
                : $"{what} added. {result.Errors.Count} couldn't be — left where they were: {string.Join("; ", result.Errors.Take(3))}";
            if (result.Albums > 0 && result.Videos == 0) SelectedTab = 1;
            else if (result.Videos > 0 && result.Albums == 0) SelectedTab = 0;
        }
        catch (OperationCanceledException)
        {
            Status = "Import stopped. What finished is in the vault; everything else was left where it was.";
        }
        catch (Exception ex) { Status = $"Import failed: {ex.Message}"; }
        finally
        {
            IsImporting = false;
            ImportProgress = string.Empty;
            PendingPlan = null;
            _importCts?.Dispose();
            _importCts = null;
            await LoadAsync();
        }
    }

    private async Task MoveMangaAsync()
    {
        var downloads = App.Services?.GetService<IMangaDownloadService>();
        if (downloads == null) return;
        IsBusy = true;
        try
        {
            var moved = await downloads.MoveAdultDownloadsIntoVaultAsync(new Progress<string>(s => Status = s));
            Status = moved == 0
                ? "Nothing to move — every adult manga download is already in the vault."
                : $"{moved} chapter(s) moved into the vault; their folders were removed.";
        }
        catch (Exception ex) { Status = $"Move failed: {ex.Message}"; }
        finally
        {
            IsBusy = false;
            await LoadAsync();
        }
    }

    // ── Keeping secret mode private ───────────────────────────────────

    private void SetPin()
    {
        if (string.IsNullOrWhiteSpace(NewPin) || NewPin.Length < 4) { Status = "Use at least 4 characters."; return; }
        if (NewPin != ConfirmPin) { Status = "The two entries don't match."; return; }
        SecretPin.Set(NewPin);
        NewPin = ConfirmPin = null;
        this.RaisePropertyChanged(nameof(UsingBuiltInCode));
        Status = "Unlock code changed. The built-in code no longer works.";
    }

    private async Task ExportKeyAsync()
    {
        if (_vault == null || TopLevel() is not { } top) return;
        if (string.IsNullOrEmpty(Passphrase) || Passphrase.Length < 8)
        {
            Status = "Choose a passphrase of at least 8 characters for the backup first.";
            return;
        }
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save vault key backup",
            SuggestedFileName = "sentrychan-key.bak",
        });
        if (file?.TryGetLocalPath() is not { } path) return;

        await _vault.ExportKeyAsync(path, Passphrase);
        Passphrase = null;
        NeedsKeyBackup = false;
        Status = "Key backup saved. Keep it and its passphrase somewhere safe — without both, the vault can't be opened on a new PC.";
    }

    private async Task ImportKeyAsync()
    {
        if (_vault == null || TopLevel() is not { } top) return;
        if (string.IsNullOrEmpty(Passphrase)) { Status = "Enter the backup's passphrase first."; return; }
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open vault key backup" });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;

        var ok = await _vault.ImportKeyAsync(path, Passphrase);
        Passphrase = null;
        Status = ok ? "Key restored." : "That backup and passphrase don't open this vault.";
        if (ok) await LoadAsync();
    }

    private void ClearImageCache()
    {
        var removed = Controls.AsyncImage.ClearDiskCache();
        Controls.AsyncImage.ClearMemoryCache();
        Status = $"Image cache cleared ({removed} file(s)). Covers load again as you browse.";
    }

    private static TopLevel? TopLevel() =>
        Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d ? d.MainWindow : null;
}
