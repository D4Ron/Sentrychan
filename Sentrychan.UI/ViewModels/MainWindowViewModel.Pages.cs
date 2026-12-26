using Avalonia.Controls;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ReactiveUI;
using Sentrychan.Core.Data;
using Sentrychan.Core.Events;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.UI.Views.Dialogs;
using System;
using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unit = System.Reactive.Unit;
using Sentrychan.Core.Services;
using System.IO;
using Sentrychan.UI.Services;
using Sentrychan.UI.Interfaces;
using System.Windows.Input;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Sentrychan.Core;

namespace Sentrychan.UI.ViewModels;

// The pages and how you get to them.
public partial class MainWindowViewModel
{

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set => this.RaiseAndSetIfChanged(ref _isLoading, value);
    }

    private DownloadsViewModel? _downloadsVm;
    public DownloadsViewModel? DownloadsVm
    {
        get => _downloadsVm;
        set => this.RaiseAndSetIfChanged(ref _downloadsVm, value);
    }

    private DownloadHubViewModel? _downloadHubVm;
    public DownloadHubViewModel? DownloadHubVm
    {
        get => _downloadHubVm;
        set => this.RaiseAndSetIfChanged(ref _downloadHubVm, value);
    }

    private bool _isShowingDownloadHub;
    public bool IsShowingDownloadHub
    {
        get => _isShowingDownloadHub;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingDownloadHub, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private UnmatchedResolverViewModel? _unmatchedResolverVm;
    public UnmatchedResolverViewModel? UnmatchedResolverVm
    {
        get => _unmatchedResolverVm;
        set => this.RaiseAndSetIfChanged(ref _unmatchedResolverVm, value);
    }

    private FileManagementViewModel? _fileManagementVm;
    public FileManagementViewModel? FileManagementVm
    {
        get => _fileManagementVm;
        set => this.RaiseAndSetIfChanged(ref _fileManagementVm, value);
    }

    private bool _isShowingFiles;
    public bool IsShowingFiles
    {
        get => _isShowingFiles;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingFiles, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    // ── Watch Party ────────────────────────────────────────────────
    public PartyViewModel? PartyVm { get; private set; }

    /// <summary>The party's video has the whole screen: no sidebar, no bars.</summary>
    public bool IsCinema => IsShowingWatchParty && PartyVm?.IsCinema == true;

    private bool _isShowingWatchParty;
    public bool IsShowingWatchParty
    {
        get => _isShowingWatchParty;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingWatchParty, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private SeasonalViewModel? _seasonalVm;
    public SeasonalViewModel? SeasonalVm
    {
        get => _seasonalVm;
        set => this.RaiseAndSetIfChanged(ref _seasonalVm, value);
    }

    private LatestArrivalsViewModel? _latestArrivalsVm;
    public LatestArrivalsViewModel? LatestArrivalsVm
    {
        get => _latestArrivalsVm;
        set => this.RaiseAndSetIfChanged(ref _latestArrivalsVm, value);
    }

    private bool _isShowingLatest;
    public bool IsShowingLatest
    {
        get => _isShowingLatest;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingLatest, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private NewsViewModel? _newsVm;
    public NewsViewModel? NewsVm
    {
        get => _newsVm;
        set => this.RaiseAndSetIfChanged(ref _newsVm, value);
    }

    private bool _isShowingNews;
    public bool IsShowingNews
    {
        get => _isShowingNews;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingNews, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    // ── Manga (Stage 1) ────────────────────────────────────────────
    private MangaLibraryViewModel? _mangaLibraryVm;
    public MangaLibraryViewModel? MangaLibraryVm
    {
        get => _mangaLibraryVm;
        set => this.RaiseAndSetIfChanged(ref _mangaLibraryVm, value);
    }

    // Novels reuse the manga library view, but in "novel mode" (own sources + library),
    // so light/web-novel sources aren't crowded in with the comic sources.
    private MangaLibraryViewModel? _novelLibraryVm;
    public MangaLibraryViewModel? NovelLibraryVm
    {
        get => _novelLibraryVm;
        set => this.RaiseAndSetIfChanged(ref _novelLibraryVm, value);
    }

    private bool _isShowingNovels;
    public bool IsShowingNovels
    {
        get => _isShowingNovels;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingNovels, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private AnimeQuizViewModel? _animeQuizVm;
    public AnimeQuizViewModel? AnimeQuizVm
    {
        get => _animeQuizVm;
        set => this.RaiseAndSetIfChanged(ref _animeQuizVm, value);
    }

    private bool _isShowingQuiz;
    public bool IsShowingQuiz
    {
        get => _isShowingQuiz;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingQuiz, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        }
    }

    private BattleRoyaleViewModel? _battleRoyaleVm;
    public BattleRoyaleViewModel? BattleRoyaleVm
    {
        get => _battleRoyaleVm;
        set => this.RaiseAndSetIfChanged(ref _battleRoyaleVm, value);
    }

    private bool _isShowingBattle;
    public bool IsShowingBattle
    {
        get => _isShowingBattle;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingBattle, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        }
    }

    private MangaDetailViewModel? _mangaDetailVm;
    public MangaDetailViewModel? MangaDetailVm
    {
        get => _mangaDetailVm;
        set => this.RaiseAndSetIfChanged(ref _mangaDetailVm, value);
    }

    // ── Manga screens style (Settings → Appearance) ────────────────
    public const string MangaUiStyleKey = "MangaUiStyle";

    private bool _isMihonMangaUi;
    /// <summary>The Mihon-style manga screens instead of the classic ones. Opt-in for now.</summary>
    public bool IsMihonMangaUi
    {
        get => _isMihonMangaUi;
        set
        {
            this.RaiseAndSetIfChanged(ref _isMihonMangaUi, value);
            this.RaisePropertyChanged(nameof(IsClassicMangaUi));
        }
    }
    public bool IsClassicMangaUi => !IsMihonMangaUi;

    private Sentrychan.UI.ViewModels.Mihon.MihonMangaViewModel? _mihonMangaVm;
    public Sentrychan.UI.ViewModels.Mihon.MihonMangaViewModel? MihonMangaVm
    {
        get => _mihonMangaVm;
        set => this.RaiseAndSetIfChanged(ref _mihonMangaVm, value);
    }

    private Sentrychan.UI.ViewModels.Mihon.MihonMangaViewModel? _mihonNovelVm;
    public Sentrychan.UI.ViewModels.Mihon.MihonMangaViewModel? MihonNovelVm
    {
        get => _mihonNovelVm;
        set => this.RaiseAndSetIfChanged(ref _mihonNovelVm, value);
    }

    /// <summary>Re-reads the manga screens style — after Settings saves.</summary>
    public async Task ReloadMangaUiStyleAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            IsMihonMangaUi = (await db.AppConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Key == MangaUiStyleKey))?.Value == "Mihon";
        }
        catch { /* keep the current style */ }
    }

    private Sentrychan.UI.ViewModels.Mihon.MihonMangaViewModel? CreateMihonVm(bool novels)
    {
        if (App.Services == null) return null;
        if (App.Services.GetService(typeof(IMangaService)) is not IMangaService mangaService
            || App.Services.GetService(typeof(IMangaSourceRegistry)) is not IMangaSourceRegistry registry
            || App.Services.GetService(typeof(IMangaDownloadService)) is not IMangaDownloadService downloads
            || App.Services.GetService(typeof(Sentrychan.Core.MangaLibrary.MangaLibraryService)) is not Sentrychan.Core.MangaLibrary.MangaLibraryService library)
            return null;
        var secret = App.Services.GetService(typeof(ISecretModeService)) as ISecretModeService;
        var config = App.Services.GetService(typeof(IConfigService)) as IConfigService;
        var updater = App.Services.GetService(typeof(Sentrychan.Core.Services.MangaUpdateService)) as Sentrychan.Core.Services.MangaUpdateService;

        var vm = new Sentrychan.UI.ViewModels.Mihon.MihonMangaViewModel(library, mangaService, registry, downloads, secret, config, novels,
            openTitle: m => _ = OpenMangaDetailAsync(m),
            openReader: (m, chapterId) => _ = OpenReaderAsync(m, chapterId),
            checkForUpdates: updater == null ? null : async () => (await updater.CheckForUpdatesAsync()).WithNewChapters);
        vm.BrowseHost.ReadPreview = (result, source) => OpenPreviewReaderAsync(result, source);
        return vm;
    }

    private bool _isShowingManga;
    public bool IsShowingManga
    {
        get => _isShowingManga;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingManga, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private bool _isShowingMangaDetail;
    public bool IsShowingMangaDetail
    {
        get => _isShowingMangaDetail;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingMangaDetail, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private MangaReaderViewModel? _mangaReaderVm;
    public MangaReaderViewModel? MangaReaderVm
    {
        get => _mangaReaderVm;
        set => this.RaiseAndSetIfChanged(ref _mangaReaderVm, value);
    }

    private bool _isShowingMangaReader;
    public bool IsShowingMangaReader
    {
        get => _isShowingMangaReader;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingMangaReader, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
            // Chrome (sidebar/topbar) is hidden while reading — see IsChromeVisible.
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        }
    }

    private bool _isShowingSeasonal;
    public bool IsShowingSeasonal
    {
        get => _isShowingSeasonal;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingSeasonal, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private SeriesDetailViewModel? _seriesDetailVm;
    public SeriesDetailViewModel? SeriesDetailVm
    {
        get => _seriesDetailVm;
        set
        {
            if (value != _seriesDetailVm && _seriesDetailVm != null) _seriesDetailVm.OnScreen = false;
            this.RaiseAndSetIfChanged(ref _seriesDetailVm, value);
            if (value != null) value.OnScreen = IsShowingSeriesDetail;
        }
    }

    private bool _isShowingSeriesDetail;
    public bool IsShowingSeriesDetail
    {
        get => _isShowingSeriesDetail;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingSeriesDetail, value);
            if (SeriesDetailVm != null) SeriesDetailVm.OnScreen = value;
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    // ── Computed Properties ────────────────────────────────────────
    public string MonitorButtonText => IsMonitoring ? "Stop Monitoring" : "Start Monitoring";

    // Which entry of the sidebar is lit: a title's page belongs to the shelf it was opened from.
    private AppView _section = AppView.Library;
    public bool IsLibrarySection => _section == AppView.Library;
    public bool IsMangaSection => _section == AppView.Manga;
    public bool IsNovelSection => _section == AppView.Novels;
    public bool IsQuizSection => _section == AppView.Quiz;

    public string CurrentPageTitle => IsShowingFiles ? "Downloads"
        : IsShowingDownloadHub ? "Search"
        : IsShowingLatest ? "Latest"
        : IsShowingManga ? "Manga"
        : IsShowingNovels ? "Novels"
        : IsShowingQuiz ? "Quiz"
        : IsShowingBattle ? "Opening battle"
        : IsShowingMangaDetail ? (_section == AppView.Novels ? "Novels" : "Manga")
        : IsShowingNews ? "News"
        : IsShowingSeasonal ? "Seasonal"
        : IsShowingSeriesDetail ? "Library"
        : IsShowingWatchParty ? "Watch party"
        : IsShowingVault ? "Vault"
        : IsShowingSettings ? "Settings"
        : "Library";

    private void ShowVault()
    {
        if (!IsSecretMode) return;
        VaultVm ??= new VaultViewModel((title, body) => ShowToast(title, body))
        {
            OpenAlbums = OpenVaultAlbumsAsync,
            OpenLibraryChapter = OpenVaultChapterAsync,
        };
        SetCurrentView(AppView.Vault);
        _ = VaultVm.LoadAsync();
    }

    /// <summary>A vault chapter of a title still in the library: the normal reader, returning to the vault.</summary>
    private async Task<bool> OpenVaultChapterAsync(int mangaId, int chapterId)
    {
        if (App.Services?.GetService(typeof(IMangaService)) is not IMangaService mangaService) return false;
        var manga = await mangaService.GetByIdAsync(mangaId);
        if (manga == null) return false;
        await OpenReaderAsync(manga, chapterId, onClose: ShowVault);
        return true;
    }

    /// <summary>
    /// Imported albums (and chapters whose title left the library) aren't library chapters:
    /// they read as one "manga" whose chapters are the albums of their group, with the
    /// position kept in the vault's encrypted index.
    /// </summary>
    private async Task OpenVaultAlbumsAsync(System.Collections.Generic.IReadOnlyList<VaultAlbumVm> albums, int start)
    {
        if (App.Services == null || albums.Count == 0) return;
        if (App.Services.GetService(typeof(IMangaService)) is not IMangaService mangaService) return;
        if (App.Services.GetService(typeof(IMangaSourceRegistry)) is not IMangaSourceRegistry registry) return;
        if (App.Services.GetService(typeof(Sentrychan.Core.Vault.VaultService)) is not Sentrychan.Core.Vault.VaultService vault) return;

        var prefix = Sentrychan.Core.Services.MangaDownloadService.VaultPathPrefix;
        var manga = new Manga { Title = albums[0].Group, Source = "Local", IsCensored = true };
        var chapters = albums.Select(a => new MangaChapter
        {
            Title = a.Title,
            DownloadedPath = prefix + a.Key,
            LastReadPage = a.LastPage,
            Pages = a.PageCount,
        }).ToList();

        var config = App.Services.GetService(typeof(IConfigService)) as IConfigService;
        var webtoon = config != null && await config.GetValueAsync(MangaReaderViewModel.ReaderModeKey, false);

        MangaReaderVm = new MangaReaderViewModel(manga, chapters, start, mangaService, registry.Get("Local"),
            onClose: ShowVault, startLongStrip: webtoon, config: config,
            savePosition: (c, page) => vault.SaveCollectionPageAsync(c.DownloadedPath![prefix.Length..], page));
        SetCurrentView(AppView.MangaReader);
        await MangaReaderVm.InitializeAsync();
    }
    public ReactiveCommand<Unit, Unit> RescanLibraryCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowDownloadHubCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowFilesCommand { get; }
    public ReactiveCommand<Unit, Unit> AddSeriesCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowSettingsCommand { get; }
    public ReactiveCommand<Series, Unit> OpenSeriesDetailsCommand { get; }
    public ReactiveCommand<Series, Unit> ChangePosterCommand { get; }
    public ReactiveCommand<Series, Unit> DownloadPosterCommand { get; }
    public ReactiveCommand<Series, Unit> LookForEpisodeCommand { get; }
    public ReactiveCommand<Series, Unit> DownloadAllMissingCommand { get; }
    public ReactiveCommand<Series, Unit> RemoveSeriesCommand { get; }
    public ReactiveCommand<Series, Unit> RemoveSeasonCommand { get; }
    public ReactiveCommand<Unit, Unit> PlayWelcomeCommand { get; }
    public ReactiveCommand<Unit, Unit> GoBackToLibraryCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowWatchPartyCommand { get; }
    public ReactiveCommand<int, Unit>? OpenSeriesDetailByIdCommand { get; private set; }

    // ── Account ────────────────────────────────────────────────────
    private AccountViewModel? _accountVm;
    public AccountViewModel? AccountVm
    {
        get => _accountVm;
        set => this.RaiseAndSetIfChanged(ref _accountVm, value);
    }

    private async Task CheckMangaUpdatesAsync()
    {
        var svc = App.Services?.GetService(typeof(Sentrychan.Core.Services.MangaUpdateService))
            as Sentrychan.Core.Services.MangaUpdateService;
        if (svc == null) return;
        // The other app checks the same follows and would notify about every chapter too.
        if (IsPausedForOtherInstance) return;

        var report = await svc.CheckForUpdatesAsync(CancellationToken.None);
        if (report.WithNewChapters == 0) return;

        // New chapters on a followed manga are "important".
        foreach (var (title, message) in report.Updates)
            NotifyUser(title, message, important: true);

        // If the manga library is open, refresh it so new-chapter counts show.
        if (IsShowingManga) await (MangaLibraryVm?.LoadAsync() ?? Task.CompletedTask);
        if (IsShowingNovels) await (NovelLibraryVm?.LoadAsync() ?? Task.CompletedTask);
    }

    // Settings is a page. Its view model lives for the session, so unsaved edits survive
    // leaving the page; it's only (re)loaded from the database when there's nothing pending.
    private SettingsViewModel? _settingsVm;
    public SettingsViewModel? SettingsVm
    {
        get => _settingsVm;
        set => this.RaiseAndSetIfChanged(ref _settingsVm, value);
    }

    private bool _isShowingSettings;
    public bool IsShowingSettings
    {
        get => _isShowingSettings;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingSettings, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private async Task OpenSettingsAsync()
    {
        if (_dbContextFactory == null || _apiService == null || _seriesService == null) return;
        if (SettingsVm == null)
        {
            var vm = new SettingsViewModel(
                _dbContextFactory, _apiService, _seriesService,
                _themeService!, GetMainWindow()!,
                App.Services.GetRequiredService<IDownloadBackendRouter>(),
                _rssMonitor,
                App.Services.GetRequiredService<IDownloadFolderWatcher>())
            {
                OpenAccount = OpenAccountDialogAsync,
                OpenSourcesGuide = ShowSourcesGuideAsync,
                ImportSources = ImportSourcesAsync,
                CheckSources = () => ShowSourcesCheckAsync(null, live: false),
                AiFilterChanged = () => { ReloadForMode(); RebuildLibraryLists(); },
            };
            // Appearance settings that live on the main window follow a save.
            vm.Saved += () =>
            {
                BackgroundImagePath = vm.BackgroundImagePath;
                _ = ReloadMangaUiStyleAsync();
            };
            SettingsVm = vm;
        }

        SetCurrentView(AppView.Settings);
        if (!SettingsVm.IsDirty) await SettingsVm.LoadAsync();
        SettingsVm.RssFeedsVm?.LoadFeedsCommand.Execute().Subscribe();
    }

    private async Task OpenAccountDialogAsync()
    {
        if (AccountVm == null) return;
        var dialog = new Sentrychan.UI.Views.Dialogs.AccountDialog { DataContext = AccountVm };
        await dialog.ShowDialog(GetMainWindow()!);
    }

    private static Window? GetMainWindow() =>
        Avalonia.Application.Current?.ApplicationLifetime
            is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.MainWindow : null;

    public async Task OpenSettingsAtAsync(int tab)
    {
        await OpenSettingsAsync();
        if (SettingsVm != null) SettingsVm.SelectedTab = tab;
    }

    public void SetCurrentView(AppView view)
    {
        IsShowingLibrary = view == AppView.Library;
        IsShowingSeasonal = view == AppView.Seasonal;
        IsShowingDownloadHub = view == AppView.DownloadHub;
        IsShowingSeriesDetail = view == AppView.SeriesDetail;
        IsShowingWatchParty = view == AppView.WatchParty;
        IsShowingFiles = view == AppView.Files;
        IsShowingLatest = view == AppView.Latest;
        IsShowingNews = view == AppView.News;
        IsShowingManga = view == AppView.Manga;
        IsShowingNovels = view == AppView.Novels;
        IsShowingQuiz = view == AppView.Quiz;
        IsShowingBattle = view == AppView.Battle;
        IsShowingMangaDetail = view == AppView.MangaDetail;
        IsShowingMangaReader = view == AppView.MangaReader;
        IsShowingVault = view == AppView.Vault;
        IsShowingSettings = view == AppView.Settings;
        // These keep playing audio while merely hidden — stop them when navigating away.
        if (view != AppView.WatchParty) PartyVm?.Leave();
        if (view != AppView.Quiz) AnimeQuizVm?.StopPlayback();
        if (view != AppView.Battle) BattleRoyaleVm?.StopPlayback();

        _section = view switch
        {
            AppView.SeriesDetail => AppView.Library,
            AppView.Battle => AppView.Quiz,
            AppView.MangaDetail or AppView.MangaReader => _section == AppView.Novels ? AppView.Novels : AppView.Manga,
            _ => view,
        };
        foreach (var name in new[] { nameof(IsLibrarySection), nameof(IsMangaSection), nameof(IsNovelSection), nameof(IsQuizSection), nameof(CurrentPageTitle) })
            this.RaisePropertyChanged(name);
    }

    /// <summary>
    /// Opens the reader for a manga at the given chapter (by DB id). Called from the
    /// detail view's chapter rows and the Continue button.
    /// </summary>
    public async Task OpenReaderAsync(Manga manga, int chapterId, Action? onClose = null)
    {
        if (App.Services == null) return;
        var mangaService = App.Services.GetService(typeof(IMangaService)) as IMangaService;
        var registry = App.Services.GetService(typeof(IMangaSourceRegistry)) as IMangaSourceRegistry;
        if (mangaService == null || registry == null) return;
        var source = registry.Get(manga.Source);

        // Load the manga's chapters in ascending order so the reader can flow between them.
        var full = await mangaService.GetByIdAsync(manga.Id);
        if (full == null) return;
        var ordered = full.Chapters.OrderBy(c => c.ChapterSort ?? double.MaxValue).ToList();
        var startIndex = ordered.FindIndex(c => c.Id == chapterId);
        if (startIndex < 0) startIndex = 0;

        var config = App.Services.GetService(typeof(IConfigService)) as IConfigService;
        var webtoon = config != null && await config.GetValueAsync(MangaReaderViewModel.ReaderModeKey, false);
        var novelFont = config != null ? await config.GetValueAsync(MangaReaderViewModel.NovelFontKey, 17.0) : 17.0;

        MangaReaderVm = new MangaReaderViewModel(full, ordered, startIndex, mangaService, source,
            onClose: onClose ?? (() => _ = ReturnFromReaderAsync(full)),
            startLongStrip: webtoon, config: config, novelFontSize: novelFont);
        SetCurrentView(AppView.MangaReader);
        await MangaReaderVm.InitializeAsync();
    }

    /// <summary>From a card straight to the page: the first chapter not read yet. Closing goes back to the shelf.</summary>
    private async Task ContinueReadingAsync(Manga manga)
    {
        if (App.Services?.GetService(typeof(IMangaService)) is not IMangaService mangaService) return;
        var chapters = (await mangaService.GetByIdAsync(manga.Id))?.Chapters.OrderBy(c => c.ChapterSort ?? double.MaxValue).ToList() ?? [];
        // Added but never opened: its page fetches the chapters first.
        if (chapters.Count == 0) { await OpenMangaDetailAsync(manga); return; }
        var next = chapters.FirstOrDefault(c => !Sentrychan.Core.MangaLibrary.LibraryQuery.IsRead(manga, c)) ?? chapters[0];
        await OpenReaderAsync(manga, next.Id, onClose: manga.IsNovel ? ShowNovels : ShowManga);
    }

    private async Task ReturnFromReaderAsync(Manga manga)
    {
        // Re-open the detail view so freshly-read chapters and progress show.
        await OpenMangaDetailAsync(manga);
    }

    private void ShowManga()
    {
        if (IsMihonMangaUi)
        {
            MihonMangaVm ??= CreateMihonVm(novels: false);
            SetCurrentView(AppView.Manga);
            _ = MihonMangaVm?.LoadTabAsync();
            return;
        }
        if (MangaLibraryVm == null && App.Services != null)
        {
            var mangaService = App.Services.GetService(typeof(IMangaService)) as IMangaService;
            var registry = App.Services.GetService(typeof(IMangaSourceRegistry)) as IMangaSourceRegistry;
            if (mangaService == null || registry == null) return;
            var secret = App.Services.GetService(typeof(Sentrychan.Core.Interfaces.ISecretModeService))
                as Sentrychan.Core.Interfaces.ISecretModeService;
            MangaLibraryVm = new MangaLibraryViewModel(mangaService, registry, secret,
                m => _ = OpenMangaDetailAsync(m));
            // Let a search/browse result be read without adding it to the library.
            MangaLibraryVm.PreviewReadHandler = (result, source) => OpenPreviewReaderAsync(result, source);
            MangaLibraryVm.SourcesHandler = () => OpenSettingsAtAsync(SettingsViewModel.SourcesTab);
        }
        SetCurrentView(AppView.Manga);
        _ = MangaLibraryVm?.LoadAsync();
    }

    private void ShowNovels()
    {
        if (IsMihonMangaUi)
        {
            MihonNovelVm ??= CreateMihonVm(novels: true);
            SetCurrentView(AppView.Novels);
            _ = MihonNovelVm?.LoadTabAsync();
            return;
        }
        if (NovelLibraryVm == null && App.Services != null)
        {
            var mangaService = App.Services.GetService(typeof(IMangaService)) as IMangaService;
            var registry = App.Services.GetService(typeof(IMangaSourceRegistry)) as IMangaSourceRegistry;
            if (mangaService == null || registry == null) return;
            var secret = App.Services.GetService(typeof(Sentrychan.Core.Interfaces.ISecretModeService))
                as Sentrychan.Core.Interfaces.ISecretModeService;
            NovelLibraryVm = new MangaLibraryViewModel(mangaService, registry, secret,
                m => _ = OpenMangaDetailAsync(m), novelMode: true);
            NovelLibraryVm.PreviewReadHandler = (result, source) => OpenPreviewReaderAsync(result, source);
            NovelLibraryVm.ReadHandler = ContinueReadingAsync;
            NovelLibraryVm.SourcesHandler = () => OpenSettingsAtAsync(SettingsViewModel.SourcesTab);
        }
        SetCurrentView(AppView.Novels);
        _ = NovelLibraryVm?.LoadAsync();
    }

    private void ShowQuiz()
    {
        if (AnimeQuizVm == null && App.Services != null
            && App.Services.GetService(typeof(IAnimeQuizService)) is IAnimeQuizService quiz)
        {
            AnimeQuizVm = new AnimeQuizViewModel(quiz) { OnOpenBattleRoyale = ShowBattle };
            // Opens on the setup screen — no network work on nav, so clicking Quiz is instant.
        }
        SetCurrentView(AppView.Quiz);
    }

    private void ShowBattle()
    {
        if (BattleRoyaleVm == null && App.Services != null
            && App.Services.GetService(typeof(IAnimeQuizService)) is IAnimeQuizService quiz)
        {
            BattleRoyaleVm = new BattleRoyaleViewModel(quiz) { OnOpenQuiz = ShowQuiz };
        }
        SetCurrentView(AppView.Battle);
    }

    /// <summary>
    /// Opens the reader for a search/browse result WITHOUT adding it to the library.
    /// Chapters are fetched straight from the source; nothing is persisted. The reader
    /// shows a reminder offering to add it, which then starts tracking progress.
    /// </summary>
    public async Task OpenPreviewReaderAsync(MangaResultVm resultVm, IMangaSourceService source)
    {
        if (App.Services == null) return;
        if (App.Services.GetService(typeof(IMangaService)) is not IMangaService mangaService) return;

        var r = resultVm.Result;
        var manga = new Manga
        {
            Source                = source.SourceName,
            SourceId              = r.SourceId,
            Title                 = r.Title,
            OriginalTitle         = r.OriginalTitle,
            AlternativeTitlesJson = System.Text.Json.JsonSerializer.Serialize(r.AltTitles),
            Description           = r.Description,
            CoverPath             = r.CoverUrl,
            Status                = r.Status,
            Year                  = r.Year,
            TotalChapters         = r.LastChapter,
            IsCensored            = r.IsAdult || source.IsAdultSource,
            IsNovel               = source.IsNovel
        };

        System.Collections.Generic.List<Sentrychan.Core.Interfaces.MangaChapterInfo> infos;
        try { infos = await source.GetChaptersAsync(r.SourceId, "en"); }
        catch { infos = []; }

        var ordered = infos.OrderBy(i => i.ChapterSort ?? double.MaxValue).ToList();
        var chapters = ordered.Select(i => new MangaChapter
        {
            SourceId        = i.SourceId,
            ChapterNumber   = i.ChapterNumber,
            ChapterSort     = i.ChapterSort,
            Volume          = i.Volume,
            Title           = i.Title,
            Language        = i.Language,
            ScanlationGroup = i.ScanlationGroup,
            Pages           = i.Pages,
            PublishedAt     = i.PublishedAt
        }).ToList();

        var config = App.Services.GetService(typeof(IConfigService)) as IConfigService;
        var webtoon = config != null && await config.GetValueAsync(MangaReaderViewModel.ReaderModeKey, false);
        var novelFont = config != null ? await config.GetValueAsync(MangaReaderViewModel.NovelFontKey, 17.0) : 17.0;

        MangaReaderVm = new MangaReaderViewModel(
            manga, chapters, 0, mangaService, source,
            onClose: source.IsNovel ? ShowNovels : ShowManga,
            isPreview: !resultVm.IsInLibrary,
            previewInfos: ordered,
            onAdded: () =>
            {
                resultVm.IsInLibrary = true;
                if (source.IsNovel) _ = NovelLibraryVm?.LoadAsync();
                else _ = MangaLibraryVm?.LoadAsync();
            },
            startLongStrip: webtoon, config: config, novelFontSize: novelFont);
        SetCurrentView(AppView.MangaReader);
        await MangaReaderVm.InitializeAsync();
    }

    private async Task OpenMangaDetailAsync(Manga manga)
    {
        if (App.Services == null) return;
        var mangaService = App.Services.GetService(typeof(IMangaService)) as IMangaService;
        var registry = App.Services.GetService(typeof(IMangaSourceRegistry)) as IMangaSourceRegistry;
        var downloader = App.Services.GetService(typeof(IMangaDownloadService)) as IMangaDownloadService;
        if (mangaService == null || registry == null || downloader == null) return;

        var source = registry.Get(manga.Source); // route to the manga's own source

        // Back returns to whichever section this title lives in (Manga vs Novels).
        Action back = manga.IsNovel ? ShowNovels : ShowManga;
        MangaDetailVm?.Detach();
        var library = App.Services.GetService(typeof(Sentrychan.Core.MangaLibrary.MangaLibraryService))
            as Sentrychan.Core.MangaLibrary.MangaLibraryService;
        MangaDetailVm = new MangaDetailViewModel(manga, mangaService, source, downloader, back,
            chapterId => _ = OpenReaderAsync(manga, chapterId), library)
        {
            // After a migration the title lives on another source; open it there.
            MigratedTo = migrated => _ = OpenMangaDetailAsync(migrated),
        };
        SetCurrentView(AppView.MangaDetail);
        await MangaDetailVm.InitializeAsync();
    }

    public void ShowWatchParty()
    {
        SetCurrentView(AppView.WatchParty);
        _ = PartyVm?.VisitAsync();
    }

    private PartyViewModel NewParty(AccountViewModel account)
    {
        var logs = App.Services!.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();
        var party = new PartyViewModel(_dbContextFactory!, _fileLocator!, new Sentrychan.Core.Party.PartyBeacon(new Microsoft.Extensions.Logging.Logger<Sentrychan.Core.Party.PartyBeacon>(logs)),
            account, _accountService, new Microsoft.Extensions.Logging.Logger<PartyViewModel>(logs))
        {
            CopyText = text => GetMainWindow()?.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask,
            PickVideo = PickVideoAsync,
            LookFor = LookForPartyEpisodeAsync,
            Toast = ShowToast,
            IsPrivateMode = () => IsSecretMode,
            GoThere = ShowWatchParty,
            Planner = App.Services!.GetService<Sentrychan.Core.Party.PartyPlanner>(),
            Notify = (title, text) => App.Services!.GetService<Sentrychan.Core.Interfaces.INotificationService>()?.Notify(title, text),
        };
        party.WhenAnyValue(p => p.IsCinema).Subscribe(_ =>
        {
            foreach (var name in new[] { nameof(IsCinema), nameof(SidebarWidth), nameof(ShowsTopBar), nameof(ShowsHeader) }) this.RaisePropertyChanged(name);
        });
        return party;
    }

    private static async Task<string?> PickVideoAsync()
    {
        if (GetMainWindow() is not { } window) return null;
        var files = await window.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "Pick the episode",
            FileTypeFilter = [new Avalonia.Platform.Storage.FilePickerFileType("Video") { Patterns = ["*.mkv", "*.mp4", "*.avi", "*.webm", "*.mov", "*.m4v", "*.ts"] }],
        });
        return files.FirstOrDefault()?.Path is { IsFile: true } path ? path.LocalPath : null;
    }

    /// <summary>A guest without the episode: the search dialog for shows they have, the search page for the rest.</summary>
    private async Task LookForPartyEpisodeAsync(Sentrychan.Core.Party.PartyMedia media)
    {
        if (media.MalId != 0 && _allSeries.FirstOrDefault(s => s.MalId == media.MalId) is { } mine) { await LookForEpisodeAsync(mine, null, media.Episode); return; }
        SetCurrentView(AppView.DownloadHub);
        if (DownloadHubVm == null) return;
        DownloadHubVm.Visit();
        DownloadHubVm.SearchQuery = media.Episode > 0 ? $"{media.Title} {media.Episode:00}" : media.Title;
        DownloadHubVm.SearchCommand.Execute().Subscribe();
    }

    private async Task WatchTogetherAsync(Series series, int episode)
    {
        SetCurrentView(AppView.WatchParty);
        if (PartyVm != null) await PartyVm.PrepareAsync(series, episode);
    }

    /// <summary>From a card: the show, when it has seasons to choose from.</summary>
    public Task OpenSeriesDetailsAsync(Series series) => OpenSeriesDetailsAsync(series, onSeason: false);

    private async Task OpenSeriesDetailsAsync(Series series, bool onSeason)
    {
        var seasons = series.Id > 0 && !series.OpensOnSeason && !onSeason
            ? Sentrychan.Core.Library.ShowLibrary.Seasons(series, _allSeries, Sentrychan.Core.Library.SeasonLayout.Resolver, null).Count
            : 0;
        SeriesDetailVm = NewSeriesDetail(series, openShow: seasons > 1);
        SetCurrentView(AppView.SeriesDetail);
        await SeriesDetailVm.InitializeAsync();
    }

    private SeriesDetailViewModel NewSeriesDetail(Series series, bool openShow = false)
    {
        var locator = App.Services.GetRequiredService<IVideoFileLocator>();
        return new SeriesDetailViewModel(series, _seriesService, _apiService!, _dbContextFactory!, _titleAliasService!, _rssMonitor, locator)
        {
            OpenSeason = OpenSeasonAsync,
            OpenShowFirst = openShow,
            WatchTogether = WatchTogetherAsync,
            AddOwn = show => AddOwnTorrentsAsync(forShow: show),
            LookForEpisode = (show, episode) => LookForEpisodeAsync(show, null, episode),
        };
    }

    /// <summary>A season tab: the library's own copy of it, so the page and the card stay in step.</summary>
    private async Task OpenSeasonAsync(Series season)
    {
        if (_allSeries.All(s => s.Id != season.Id)) await LoadSeriesAsync();
        SeriesDetailVm = NewSeriesDetail(_allSeries.FirstOrDefault(s => s.Id == season.Id) ?? season);
        SetCurrentView(AppView.SeriesDetail);
        await SeriesDetailVm.InitializeAsync();
    }

    /// <summary>
    /// Synchronously navigates to the series detail view (without awaiting initialization).
    /// Used by DownloadAllMissingCommand to navigate before triggering the download.
    /// </summary>
    private void OpenSeriesDetails(Series series)
    {
        if (App.Services == null) return;
        SeriesDetailVm = NewSeriesDetail(series);
        SetCurrentView(AppView.SeriesDetail);
        _ = SeriesDetailVm.InitializeAsync();
    }

    private void ShowNews()
    {
        if (NewsVm == null && App.Services?.GetService(typeof(Sentrychan.Core.News.NewsDesks)) is Sentrychan.Core.News.NewsDesks desks)
        {
            var secret = IsSecretMode;
            NewsVm = new NewsViewModel(desks.For(secret), () => NewsInterestsAsync(secret))
            {
                OpenInterest = OpenFromNews,
                CopyText = async text =>
                {
                    if (GetMainWindow()?.Clipboard is not { } clipboard) return;
                    await clipboard.SetTextAsync(text);
                    ShowToast("Copied", "The link is on the clipboard.");
                },
                ShowSources = page => GetMainWindow() is { } window ? new Sentrychan.UI.Views.Dialogs.NewsSourcesDialog(page).ShowDialog(window) : Task.CompletedTask,
            };
        }
        SetCurrentView(AppView.News);
        _ = NewsVm?.OpenAsync();
    }

    private async Task<Sentrychan.Core.News.NewsInterests> NewsInterestsAsync(bool secret)
    {
        if (_dbContextFactory == null) return new([], []);
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        return new(await db.Series.AsNoTracking().ToListAsync(), await db.Manga.AsNoTracking().ToListAsync(), includePrivate: secret);
    }

    private void OpenFromNews(Sentrychan.Core.News.NewsInterest of)
    {
        if (of.Title != null) _ = OpenMangaDetailAsync(of.Title);
        else if (of.Show != null) _ = OpenSeriesDetailsAsync(_allSeries.FirstOrDefault(s => s.Id == of.Show.Id) ?? of.Show);
    }

    private void ShowLatest()
    {
        if (LatestArrivalsVm == null && _apiService != null && _dbContextFactory != null)
        {
            var normalizer = App.Services?.GetService(typeof(IEpisodeNormalizer)) as IEpisodeNormalizer;
            if (normalizer == null || _themeService == null) return;

            LatestArrivalsVm = new LatestArrivalsViewModel(
                _dbContextFactory, _apiService, _seriesService, normalizer,
                this, _themeService, async anime =>
                {
                    var series = new Series
                    {
                        MalId = anime.MalId,
                        Title = anime.Title,
                        PosterPath = anime.LargeImageUrl,
                        TotalEpisodes = anime.Episodes,
                        AiringStatus = Sentrychan.Core.Services.AiringStatusNormalizer.Normalize(anime.Status)
                    };
                    await OpenSeriesDetailsAsync(series);
                });
        }
        SetCurrentView(AppView.Latest);
        _ = LatestArrivalsVm?.InitializeAsync();
    }

    private void ShowSeasonal()
    {
        if (SeasonalVm == null && _apiService != null && _dbContextFactory != null)
        {
            SeasonalVm = new SeasonalViewModel(_apiService, _seriesService, OpenShowAsync, () => IsSecretMode);
        }
        SeasonalVm?.LoadCommand.Execute().Subscribe();
        SetCurrentView(AppView.Seasonal);
    }
}
