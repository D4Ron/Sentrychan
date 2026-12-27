using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using ReactiveUI;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;

namespace Sentrychan.UI.ViewModels;

/// <summary>
/// In-app manga reader. Paged (one image at a time) or long-strip/webtoon (all pages
/// stacked, vertical scroll). Persists per-chapter page position for resume, marks a
/// chapter read when finished, and flows into the next/previous chapter at the edges.
/// Licensed/externally-hosted chapters have no in-app pages — those show an
/// "open on the web" fallback.
/// </summary>
public partial class MangaReaderViewModel : ViewModelBase
{
    private readonly IMangaService _mangaService;
    private readonly IMangaSourceService _source;
    private readonly Action _onClose;
    private readonly List<MangaChapter> _chapters; // ascending
    private CancellationTokenSource? _loadCts;

    // Preview mode: reading a source result that isn't in the library yet. Chapter ids
    // are transient (0), so reading position isn't persisted until the user adds it.
    private readonly IReadOnlyList<MangaChapterInfo>? _previewInfos;
    private readonly Action? _onAdded;

    private readonly IConfigService? _config;

    // Vault albums aren't library chapters: their position is kept in the vault, not the database.
    private readonly Func<MangaChapter, int, Task>? _savePosition;

    /// <summary>AppConfig key for the remembered reader mode (true = webtoon/long-strip).</summary>
    public const string ReaderModeKey = "MangaReaderWebtoon";

    public Manga Manga { get; }

    /// <summary>Source name, for AsyncImage to pick the right Referer when streaming pages.</summary>
    public string SourceName => Manga.Source;

    /// <summary>Text (novel) mode vs image (manga) mode — fixed per title.</summary>
    public bool IsNovel => Manga.IsNovel;

    /// <summary>Current chapter's prose (novel mode); paragraphs separated by blank lines.</summary>
    private string _chapterText = string.Empty;
    public string ChapterText { get => _chapterText; private set => this.RaiseAndSetIfChanged(ref _chapterText, value); }

    /// <summary>AppConfig key for the remembered novel reading font size.</summary>
    public const string NovelFontKey = "NovelReaderFontSize";
    private double _novelFontSize = 17;
    public double NovelFontSize
    {
        get => _novelFontSize;
        private set { this.RaiseAndSetIfChanged(ref _novelFontSize, value); this.RaisePropertyChanged(nameof(NovelLineHeight)); }
    }

    /// <summary>Comfortable line spacing that scales with the chosen font size.</summary>
    public double NovelLineHeight => Math.Round(_novelFontSize * 1.7);

    /// <summary>All pages of the current chapter (long-strip binds to this).</summary>
    public ObservableCollection<string> Pages { get; } = [];

    private int _chapterIndex;
    private MangaChapter Current => _chapters[_chapterIndex];

    private int _pageIndex;
    public int PageIndex
    {
        get => _pageIndex;
        private set
        {
            this.RaiseAndSetIfChanged(ref _pageIndex, value);
            this.RaisePropertyChanged(nameof(CurrentPageUrl));
            this.RaisePropertyChanged(nameof(PageIndicator));
            PrefetchAround();
        }
    }

    /// <summary>Preloads the next couple of pages (and the previous) so paging is instant.</summary>
    private void PrefetchAround()
    {
        if (IsLongStrip) return; // long-strip renders all pages already
        Sentrychan.UI.Controls.AsyncImage.Prefetch(
            new[] { _pageIndex + 1, _pageIndex + 2, _pageIndex - 1 }.Where(i => i >= 0 && i < Pages.Count).Select(i => Pages[i]).ToList(), SourceName);
    }

    public string? CurrentPageUrl =>
        Pages.Count > 0 && _pageIndex >= 0 && _pageIndex < Pages.Count ? Pages[_pageIndex] : null;

    private bool _isLongStrip;
    public bool IsLongStrip
    {
        get => _isLongStrip;
        set
        {
            this.RaiseAndSetIfChanged(ref _isLongStrip, value);
            this.RaisePropertyChanged(nameof(IsPaged));
            this.RaisePropertyChanged(nameof(ShowPagedImages));
            this.RaisePropertyChanged(nameof(ShowWebtoonImages));
        }
    }
    public bool IsPaged => !_isLongStrip;

    // Image panels never show for a novel (text mode), whatever the image sub-mode is.
    public bool ShowPagedImages   => IsPaged && !IsNovel;
    public bool ShowWebtoonImages => IsLongStrip && !IsNovel;

    private bool _isLoading;
    public bool IsLoading { get => _isLoading; set => this.RaiseAndSetIfChanged(ref _isLoading, value); }

    private bool _isExternalOnly;
    public bool IsExternalOnly { get => _isExternalOnly; set => this.RaiseAndSetIfChanged(ref _isExternalOnly, value); }

    // ── Preview-mode reminder state ─────────────────────────────────
    private bool _isPreview;
    public bool IsPreview
    {
        get => _isPreview;
        private set { this.RaiseAndSetIfChanged(ref _isPreview, value); this.RaisePropertyChanged(nameof(ShowPreviewBanner)); }
    }

    private bool _previewHidden;
    /// <summary>The reminder shows only while previewing and not dismissed.</summary>
    public bool ShowPreviewBanner => _isPreview && !_previewHidden;

    // ── Paged-mode zoom ─────────────────────────────────────────────
    private double _zoomLevel = 1.0;
    public double ZoomLevel { get => _zoomLevel; private set => this.RaiseAndSetIfChanged(ref _zoomLevel, value); }

    private bool _isAdding;
    public bool IsAdding { get => _isAdding; private set => this.RaiseAndSetIfChanged(ref _isAdding, value); }

    private bool _addedToLibrary;
    public bool AddedToLibrary { get => _addedToLibrary; private set => this.RaiseAndSetIfChanged(ref _addedToLibrary, value); }

    private string _chapterHeading = string.Empty;
    public string ChapterHeading { get => _chapterHeading; set => this.RaiseAndSetIfChanged(ref _chapterHeading, value); }

    public string PageIndicator => Pages.Count == 0 ? "" : $"{_pageIndex + 1} / {Pages.Count}";

    private ReactiveCommand<Unit, Unit>? _retryPage;
    /// <summary>A page that didn't come: asks the source where the pages are again, as addresses can run out.</summary>
    public ReactiveCommand<Unit, Unit> RetryPageCommand => _retryPage ??= ReactiveCommand.CreateFromTask(async () =>
    {
        var page = _pageIndex;
        await LoadChapterAsync(_chapterIndex, resume: false, startAt: page);
    });

    public ReactiveCommand<Unit, Unit> NextPageCommand { get; }
    public ReactiveCommand<Unit, Unit> PrevPageCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleModeCommand { get; }
    public ReactiveCommand<Unit, Unit> CloseCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenExternalCommand { get; }
    public ReactiveCommand<Unit, Unit> AddToLibraryCommand { get; }
    public ReactiveCommand<Unit, Unit> SetPagedCommand { get; }
    public ReactiveCommand<Unit, Unit> SetWebtoonCommand { get; }
    public ReactiveCommand<Unit, Unit> NextChapterCommand { get; }
    public ReactiveCommand<Unit, Unit> PrevChapterCommand { get; }
    public ReactiveCommand<Unit, Unit> IncreaseFontCommand { get; }
    public ReactiveCommand<Unit, Unit> DecreaseFontCommand { get; }
    public ReactiveCommand<Unit, Unit> ZoomInCommand { get; }
    public ReactiveCommand<Unit, Unit> ZoomOutCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetZoomCommand { get; }
    public ReactiveCommand<Unit, Unit> HidePreviewCommand { get; }

    public MangaReaderViewModel(
        Manga manga, List<MangaChapter> chaptersAscending, int startChapterIndex,
        IMangaService mangaService, IMangaSourceService source, Action onClose,
        bool isPreview = false, IReadOnlyList<MangaChapterInfo>? previewInfos = null, Action? onAdded = null,
        bool startLongStrip = false, IConfigService? config = null, double novelFontSize = 17,
        Func<MangaChapter, int, Task>? savePosition = null)
    {
        _savePosition = savePosition;
        Manga = manga;
        _chapters = chaptersAscending;
        _chapterIndex = Math.Clamp(startChapterIndex, 0, Math.Max(0, chaptersAscending.Count - 1));
        _mangaService = mangaService;
        _source = source;
        _onClose = onClose;
        _isPreview = isPreview;
        _previewInfos = previewInfos;
        _onAdded = onAdded;
        _config = config;
        _isLongStrip = startLongStrip; // honour the remembered mode
        _novelFontSize = Math.Clamp(novelFontSize, 12, 30);

        InitNovel();
        NextPageCommand   = ReactiveCommand.CreateFromTask(NextPageAsync);
        PrevPageCommand   = ReactiveCommand.CreateFromTask(PrevPageAsync);
        ToggleModeCommand = ReactiveCommand.Create(() => SetMode(!IsLongStrip));
        SetPagedCommand   = ReactiveCommand.Create(() => SetMode(false));
        SetWebtoonCommand = ReactiveCommand.Create(() => SetMode(true));
        NextChapterCommand = ReactiveCommand.CreateFromTask(() => GoToChapterAsync(Step(+1), fromStart: true));
        PrevChapterCommand = ReactiveCommand.CreateFromTask(() => GoToChapterAsync(Step(-1), fromStart: true));
        IncreaseFontCommand = ReactiveCommand.Create(() => SetFont(_novelFontSize + 1));
        DecreaseFontCommand = ReactiveCommand.Create(() => SetFont(_novelFontSize - 1));
        ZoomInCommand     = ReactiveCommand.Create(() => ZoomBy(0.25));
        ZoomOutCommand    = ReactiveCommand.Create(() => ZoomBy(-0.25));
        ResetZoomCommand  = ReactiveCommand.Create(() => SetZoom(1.0));
        HidePreviewCommand = ReactiveCommand.Create(() =>
            { _previewHidden = true; this.RaisePropertyChanged(nameof(ShowPreviewBanner)); });
        CloseCommand      = ReactiveCommand.CreateFromTask(CloseAsync);
        OpenExternalCommand = ReactiveCommand.Create(OpenExternal);
        AddToLibraryCommand = ReactiveCommand.CreateFromTask(AddToLibraryAsync);
    }

    /// <summary>Switches the reader mode and remembers the choice for next time.</summary>
    private void SetMode(bool longStrip)
    {
        if (IsLongStrip == longStrip) return;
        IsLongStrip = longStrip;
        if (_config != null) _ = _config.SetValueAsync(ReaderModeKey, longStrip);
    }

    /// <summary>Adjusts (and remembers) the novel reading font size.</summary>
    private void SetFont(double size)
    {
        size = Math.Clamp(size, 12, 30);
        if (Math.Abs(size - _novelFontSize) < 0.1) return;
        NovelFontSize = size;
        if (_config != null) _ = _config.SetValueAsync(NovelFontKey, size);
    }

    /// <summary>Paged-mode zoom (1× fits the window; up to 4×). Called by buttons and Ctrl+wheel.</summary>
    public void ZoomBy(double delta) => SetZoom(_zoomLevel + delta);
    private void SetZoom(double z)
    {
        z = Math.Clamp(z, 1.0, 4.0);
        if (Math.Abs(z - _zoomLevel) < 0.001) return;
        ZoomLevel = z;
    }

    public async Task InitializeAsync()
    {
        if (IsNovel) await LoadNovelLookAsync();
        await LoadChapterAsync(_chapterIndex, resume: true);
    }

    private async Task LoadChapterAsync(int index, bool resume, int startAt = 0)
    {
        if (index < 0 || index >= _chapters.Count) return;

        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        _chapterIndex = index;
        IsLoading = true;
        IsExternalOnly = false;
        LoadError = null;
        ZoomLevel = 1.0; // each chapter starts fit-to-window
        Pages.Clear();
        ChapterText = string.Empty;
        SetPlace(0);
        var chapter = Current;
        ChapterHeading = HeadingFor(chapter, IsNovel);
        foreach (var p in new[] { nameof(HasText), nameof(HasNextChapter), nameof(HasPrevChapter), nameof(NextChapterName) }) this.RaisePropertyChanged(p);

        try
        {
            // Novel: fetch the chapter's prose and render as text (no image pages).
            if (IsNovel)
            {
                await LoadTextAsync(chapter, resume, ct);
                return;
            }

            // Prefer downloaded pages (offline, instant); fall back to streaming.
            var urls = LocalPagesOrNull(chapter) ?? await _source.GetPageUrlsAsync(chapter.SourceId, dataSaver: false, ct);
            if (ct.IsCancellationRequested) return;

            if (urls.Count == 0)
            {
                IsExternalOnly = true;
                PageIndex = 0;
                this.RaisePropertyChanged(nameof(PageIndicator));
                return;
            }

            foreach (var u in urls) Pages.Add(u);

            var start = resume ? Math.Clamp(chapter.LastReadPage, 0, urls.Count - 1) : Math.Clamp(startAt, 0, urls.Count - 1);
            PageIndex = start;
            this.RaisePropertyChanged(nameof(PageIndicator));
            this.RaisePropertyChanged(nameof(CurrentPageUrl));

            // Landing directly on the final page (or a 1-page chapter) counts as read.
            KeepPlaceSoon(markRead: PageIndex >= urls.Count - 1);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* superseded */ }
        // It used to end as an empty page that never said why.
        catch (Exception ex) { if (!ct.IsCancellationRequested) LoadError = $"The source didn't answer. {ex.Message}"; }
        finally { if (!ct.IsCancellationRequested) IsLoading = false; }
    }

    private static string HeadingFor(MangaChapter c, bool novel)
    {
        // Novels usually carry a real chapter title ("1. Good Morning Brother"); fall back to number.
        if (novel && !string.IsNullOrWhiteSpace(c.Title)) return c.Title!;
        if (string.IsNullOrEmpty(c.ChapterNumber))
            return string.IsNullOrWhiteSpace(c.Title) ? "Oneshot" : c.Title!; // vault albums carry their folder name
        return $"Chapter {c.ChapterNumber}";
    }

    /// <summary>Downloaded chapters read from disk — returns sorted local image paths, or null.</summary>
    private static List<string>? LocalPagesOrNull(MangaChapter chapter)
    {
        // Vault chapter: pages are encrypted entries, served to the image control as
        // "vault:<id><ext>" and decrypted in memory only.
        if (chapter.DownloadedPath?.StartsWith(Sentrychan.Core.Services.MangaDownloadService.VaultPathPrefix) == true)
        {
            var vault = App.Services?.GetService(typeof(Sentrychan.Core.Vault.VaultService)) as Sentrychan.Core.Vault.VaultService;
            var key = chapter.DownloadedPath[Sentrychan.Core.Services.MangaDownloadService.VaultPathPrefix.Length..];
            var pages = vault?.IsReady == true ? vault.Collection(key) : [];
            return pages.Count > 0
                ? pages.Select(p => Controls.AsyncImage.VaultScheme + p.Id + p.Extension).ToList()
                : null;
        }

        // A vault download that stopped part-way: the pages it did save read instantly and
        // offline, rather than waiting on the source for all of them again.
        if (string.IsNullOrEmpty(chapter.DownloadedPath) && chapter.Id > 0
            && App.Services?.GetService(typeof(Sentrychan.Core.Vault.VaultService)) is Sentrychan.Core.Vault.VaultService { IsReady: true } v)
        {
            var partial = v.Collection($"manga-chapter-{chapter.Id}");
            if (partial.Count > 0)
                return partial.Select(p => Controls.AsyncImage.VaultScheme + p.Id + p.Extension).ToList();
        }

        if (string.IsNullOrEmpty(chapter.DownloadedPath) || !System.IO.Directory.Exists(chapter.DownloadedPath))
            return null;

        var files = System.IO.Directory.EnumerateFiles(chapter.DownloadedPath)
            .Where(Sentrychan.Core.MangaLibrary.ComicArchive.IsPage)
            .OrderBy(System.IO.Path.GetFileName, Sentrychan.Core.Vault.NaturalComparer.Instance)
            .ToList();
        return files.Count > 0 ? files : null;
    }

    private async Task NextPageAsync()
    {
        // A chapter of a novel is read once its end was on screen; going past it early doesn't count.
        if (IsNovel) { await GoToChapterAsync(Step(+1), fromStart: true); return; }

        if (IsExternalOnly || LoadError != null) { await GoToChapterAsync(Step(+1), fromStart: true); return; }

        if (_pageIndex < Pages.Count - 1)
        {
            PageIndex++;
            KeepPlaceSoon(markRead: _pageIndex >= Pages.Count - 1);
        }
        else
        {
            // Past the last page → mark read and roll into the next chapter.
            KeepPlaceSoon(markRead: true);
            await GoToChapterAsync(Step(+1), fromStart: true);
        }
    }

    private async Task PrevPageAsync()
    {
        if (IsNovel) { await GoToChapterAsync(Step(-1), fromStart: true); return; }

        if (_pageIndex > 0) { PageIndex--; KeepPlaceSoon(markRead: false); }
        else await GoToChapterAsync(Step(-1), fromStart: false);
    }

    /// <summary>The next chapter by number: a source can list one several times, from different groups.</summary>
    private int Step(int direction) => Sentrychan.Core.MangaLibrary.ChapterOrder.Step(_chapters, _chapterIndex, direction);

    private async Task GoToChapterAsync(int index, bool fromStart)
    {
        if (index < 0 || index >= _chapters.Count) return;
        await KeepPlaceAsync();
        // When paging backwards into the previous chapter, open it at its last page.
        await LoadChapterAsync(index, resume: !fromStart);
        if (!fromStart && Pages.Count > 0)
        {
            PageIndex = Pages.Count - 1;
            this.RaisePropertyChanged(nameof(PageIndicator));
        }
    }

    /// <summary>Called by the view when the long strip scrolls to the bottom.</summary>
    public void OnReachedEnd()
    {
        if (IsLongStrip && Pages.Count > 0) KeepPlaceSoon(markRead: true);
    }

    // Turning a page waited for the last one to be written down: several database steps on the UI's
    // thread, during which a click did nothing. Now they follow behind, and pages passed quickly are
    // written once.
    private readonly object _placeLock = new();
    private readonly List<(MangaChapter Chapter, int Position, bool MarkRead)> _places = [];
    private Task _keepingPlace = Task.CompletedTask;

    private void KeepPlaceSoon(bool markRead)
    {
        var (chapter, position) = (Current, Position);
        if (_savePosition != null) chapter.LastReadPage = position;
        lock (_placeLock)
        {
            var at = _places.FindIndex(p => p.Chapter == chapter);
            if (at >= 0) _places[at] = (chapter, position, markRead || _places[at].MarkRead);
            else _places.Add((chapter, position, markRead));
            if (_places.Count == 1 && at < 0 && _keepingPlace.IsCompleted) _keepingPlace = Task.Run(KeepPlacesAsync);
        }
    }

    private async Task KeepPlacesAsync()
    {
        while (true)
        {
            (MangaChapter Chapter, int Position, bool MarkRead) next;
            lock (_placeLock)
            {
                if (_places.Count == 0) { _keepingPlace = Task.CompletedTask; return; }
                next = _places[0];
                _places.RemoveAt(0);
            }
            await PersistAsync(next.Chapter, next.Position, next.MarkRead);
        }
    }

    private Task PersistAsync(bool markRead) => PersistAsync(Current, Position, markRead);

    private async Task PersistAsync(MangaChapter chapter, int position, bool markRead)
    {
        if (_savePosition != null)
        {
            chapter.LastReadPage = position;
            try { await _savePosition(chapter, position); } catch { /* best-effort */ }
            return;
        }
        // Transient preview chapters have id 0 — nothing to persist until it's added.
        if (IsNovel) { chapter.LastReadPage = position; chapter.IsRead |= markRead; }
        if (chapter.Id == 0) return;
        try { await _mangaService.SaveReadingPositionAsync(chapter.Id, position, markRead); }
        catch { /* progress save is best-effort */ }
    }

    /// <summary>
    /// Preview-mode "add to library": persists the manga, gives the in-memory chapters
    /// their real DB ids so reading progress starts tracking from here on, and clears the
    /// reminder banner. Reading continues uninterrupted either way.
    /// </summary>
    private async Task AddToLibraryAsync()
    {
        if (!IsPreview || IsAdding) return;
        IsAdding = true;
        try
        {
            var added = await _mangaService.AddAsync(Manga);
            Manga.Id = added.Id;

            if (_previewInfos is { Count: > 0 })
            {
                var synced = await _mangaService.SyncChaptersAsync(added.Id, _previewInfos);
                var idBySource = synced
                    .GroupBy(c => c.SourceId)
                    .ToDictionary(g => g.Key, g => g.First().Id);
                foreach (var c in _chapters)
                    if (idBySource.TryGetValue(c.SourceId, out var id)) c.Id = id;
            }

            IsPreview = false;
            AddedToLibrary = true;
            _onAdded?.Invoke();
            await PersistAsync(markRead: false); // carry the current position over

            // Let the confirmation linger briefly, then get out of the reader's way.
            _ = Task.Run(async () =>
            {
                await Task.Delay(4000);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => AddedToLibrary = false);
            });
        }
        catch { /* stay in the reader even if the add failed */ }
        finally { IsAdding = false; }
    }

    private void OpenExternal()
    {
        try
        {
            var url = _source.GetChapterWebUrl(Current.SourceId);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private async Task CloseAsync()
    {
        _loadCts?.Cancel();
        await _keepingPlace; // the page behind this one shows how far it's read
        await KeepPlaceAsync();
        _onClose();
    }
}
