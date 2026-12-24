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
 
public enum AppView
{
    Library, Seasonal, Downloads,
    SeriesDetail, DownloadHub, WatchParty, Files, Latest, News,
    Manga, MangaDetail, MangaReader, Novels, Quiz, Battle, Vault, Settings
}

public class MainWindowViewModel : ViewModelBase,
    INotificationHandler<NewEpisodeFoundEvent>,
    INotificationHandler<MonitorStatusEvent>,
    INotificationHandler<NewFileArrivedEvent>,
    INotificationHandler<UndoableEpisodeUpdateEvent>,
    INotificationHandler<UnmatchedFileEvent>,
    INotificationHandler<MultiSourceEpisodeEvent>,
    INotificationHandler<DownloadConfirmationEvent>
{
    private readonly ISeriesService _seriesService;
    private readonly IRssMonitorService _rssMonitor;
    private readonly IAnimeApiService? _apiService;
    private readonly IAniDbApiService? _aniDbService;
    private readonly Sentrychan.Core.Services.AniDb.AniDbUdpClient? _aniDbClient;
    private readonly IThemeService? _themeService;
    private readonly QuoteService? _quoteService;
    private readonly IDbContextFactory<AppDbContext>? _dbContextFactory;
    private readonly DownloadQueueManager? _downloadQueue;
    private readonly IVideoFileLocator? _fileLocator;
    private readonly ITitleAliasService? _titleAliasService;
    private readonly Sentrychan.Core.Interfaces.IAccountService? _accountService;
    private readonly Sentrychan.Core.Services.AniDbCoverService? _aniDbCoverService;

    // Set to true once the Avalonia dispatcher is ready.
    // MediatR handlers must not touch Dispatcher.UIThread before this is set,
    // because background services (RSS monitor) can publish events before
    // Avalonia has initialized its platform backend.
    private volatile bool _uiReady;
    public void MarkUiReady() => _uiReady = true;

    // Undo state for episode number updates triggered by file movement
    private UndoableEpisodeUpdateEvent? _pendingUndo;

    // Messages for the corner of the window (Controls/ToastHost).
    private readonly System.Reactive.Subjects.Subject<Controls.ToastMessage> _toastRequest = new();
    public IObservable<Controls.ToastMessage> ToastRequest => _toastRequest.AsObservable();

    /// <summary>Show a short message. Safe to call from any thread. Without a kind, the title decides its mood.</summary>
    public void ShowToast(string title, string body, Controls.ToastKind? kind = null) =>
        ShowToast(new Controls.ToastMessage(title, body, kind ?? Controls.ToastMessage.Guess(title)));

    public void ShowToast(Controls.ToastMessage message) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _toastRequest.OnNext(message));

    /// <summary>
    /// Central notification gate. Respects the user's notification level (Off / Important
    /// / All) and Windows-vs-in-app preference. "Important" events (episode/chapter added,
    /// download complete) can fire Windows toasts; routine events stay in-app and only at
    /// the "All" level. Everything used to call TrayService.ShowNotification directly,
    /// which — combined with multiple instances — is what made notifications feel spammy.
    /// </summary>
    public void NotifyUser(string title, string body, bool important)
    {
        if (!Sentrychan.Core.Services.NotificationSettings.ShouldShow(important)) return;

        if (Sentrychan.Core.Services.NotificationSettings.ToWindows(important))
            TrayService.ShowNotification(title, body);
        else
            ShowToast(title, body);
    }

    // ── Observable Properties ──────────────────────────────────────
    private string _statusText = "● Idle";
    public string StatusText
    {
        get => _statusText;
        set => this.RaiseAndSetIfChanged(ref _statusText, value);
    }

    private string _statusColor = "#808080";
    public string StatusColor
    {
        get => _statusColor;
        set => this.RaiseAndSetIfChanged(ref _statusColor, value);
    }

    private string _lastCheckText = "Last check: Never";
    public string LastCheckText
    {
        get => _lastCheckText;
        set => this.RaiseAndSetIfChanged(ref _lastCheckText, value);
    }

    private bool _isSidebarExpanded = true;
    public bool IsSidebarExpanded
    {
        get => _isSidebarExpanded;
        set
        {
            this.RaiseAndSetIfChanged(ref _isSidebarExpanded, value);
            this.RaisePropertyChanged(nameof(SidebarWidth));
        }
    }

    // ── Layout ─────────────────────────────────────────────────────
    private bool _isSidebarHidden;
    public bool IsSidebarHidden
    {
        get => _isSidebarHidden;
        set
        {
            this.RaiseAndSetIfChanged(ref _isSidebarHidden, value);
            this.RaisePropertyChanged(nameof(SidebarWidth));
            this.RaisePropertyChanged(nameof(SidebarToggleTip));
        }
    }

    /// <summary>214 when shown, 0 when hidden or in Top Bar layout.</summary>
    public double SidebarWidth =>
        IsSidebarLayout && !IsSidebarHidden && !IsCinema ? 214 : 0;

    public bool ShowsTopBar => IsTopBarLayout && !IsCinema;
    public bool ShowsHeader => !IsCinema;

    public string SidebarToggleTip => IsSidebarHidden ? "Show sidebar" : "Hide sidebar";

    public string[] LayoutModes { get; } = ["Sidebar", "Top Bar"];

    private string _layoutMode = "Sidebar";
    public string LayoutMode
    {
        get => _layoutMode;
        set
        {
            this.RaiseAndSetIfChanged(ref _layoutMode, value);
            this.RaisePropertyChanged(nameof(IsSidebarLayout));
            this.RaisePropertyChanged(nameof(IsTopBarLayout));
            this.RaisePropertyChanged(nameof(ShowsTopBar));
            this.RaisePropertyChanged(nameof(SidebarWidth));
        }
    }

    public bool IsSidebarLayout => LayoutMode == "Sidebar";
    public bool IsTopBarLayout => LayoutMode == "Top Bar";

    private bool _isMonitoring;
    public bool IsMonitoring
    {
        get => _isMonitoring;
        set
        {
            this.RaiseAndSetIfChanged(ref _isMonitoring, value);
            this.RaisePropertyChanged(nameof(MonitorButtonText));
            this.RaisePropertyChanged(nameof(MonitorButtonColor));
            this.RaisePropertyChanged(nameof(MonitorStatusText));
        }
    }

    /// <summary>Sidebar label. Used to be the hardcoded literal "Monitoring Active".</summary>
    public string MonitorStatusText =>
        IsMonitoring ? "Monitoring active"
        : IsPausedForOtherInstance ? "Paused — other app running"
        : "Monitoring paused";

    /// <summary>
    /// The other flavour (stable or preview) was already running when this one started, so
    /// monitoring and downloads are paused here for the session. Shown as a banner.
    /// </summary>
    public bool IsPausedForOtherInstance => InstanceGuard.PausedForOtherInstance;
    public string OtherInstanceMessage => InstanceGuard.PausedMessage;

    private bool _hasPendingEpisodes;
    public bool HasPendingEpisodes
    {
        get => _hasPendingEpisodes;
        set => this.RaiseAndSetIfChanged(ref _hasPendingEpisodes, value);
    }

    private int _pendingCount;
    public int PendingCount
    {
        get => _pendingCount;
        set
        {
            this.RaiseAndSetIfChanged(ref _pendingCount, value);
            HasPendingEpisodes = value > 0;
            this.RaisePropertyChanged(nameof(PendingButtonText));
        }
    }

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

    private bool _isShowingDownloads;
    public bool IsShowingDownloads
    {
        get => _isShowingDownloads;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingDownloads, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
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

    private bool _isShowingUnmatchedResolver;
    public bool IsShowingUnmatchedResolver
    {
        get => _isShowingUnmatchedResolver;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingUnmatchedResolver, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
            this.RaisePropertyChanged(nameof(IsShowingLibrary));
        }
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

    // ── Background image ───────────────────────────────────────────
    private string _backgroundImagePath = string.Empty;
    public string BackgroundImagePath
    {
        get => _backgroundImagePath;
        set
        {
            this.RaiseAndSetIfChanged(ref _backgroundImagePath, value);
            this.RaisePropertyChanged(nameof(HasBackgroundImage));
        }
    }
    public bool HasBackgroundImage => !string.IsNullOrEmpty(_backgroundImagePath)
                                      && File.Exists(_backgroundImagePath);

    // ── Unmatched-file notification banner ────────────────────────
    private bool _showUnmatchedBanner;
    public bool ShowUnmatchedBanner
    {
        get => _showUnmatchedBanner;
        set => this.RaiseAndSetIfChanged(ref _showUnmatchedBanner, value);
    }

    private string _unmatchedBannerText = string.Empty;
    public string UnmatchedBannerText
    {
        get => _unmatchedBannerText;
        set => this.RaiseAndSetIfChanged(ref _unmatchedBannerText, value);
    }

    private string _unmatchedFolderPath = string.Empty;
    public string UnmatchedFolderPath
    {
        get => _unmatchedFolderPath;
        set => this.RaiseAndSetIfChanged(ref _unmatchedFolderPath, value);
    }

    public ReactiveCommand<Unit, Unit> DismissUnmatchedBannerCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenUnmatchedFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowUnmatchedResolverCommand { get; }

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
            this.RaisePropertyChanged(nameof(IsChromeVisible));
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        }
    }

    /// <summary>The reader takes over the whole window, so the nav chrome hides for it.</summary>
    public bool IsChromeVisible => !IsShowingMangaReader;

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
        set => this.RaiseAndSetIfChanged(ref _seriesDetailVm, value);
    }

    private bool _isShowingSeriesDetail;
    public bool IsShowingSeriesDetail
    {
        get => _isShowingSeriesDetail;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingSeriesDetail, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    private bool _isLibraryEmpty;
    public bool IsLibraryEmpty
    {
        get => _isLibraryEmpty;
        set
        {
            this.RaiseAndSetIfChanged(ref _isLibraryEmpty, value);
            this.RaisePropertyChanged(nameof(IsShowingLibraryEmptyState));
        }
    }

    public bool IsShowingLibraryEmptyState => IsShowingLibrary && IsLibraryEmpty;

    public bool HasAiring => AiringList.Any();
    public bool HasCompleted => CompletedList.Any();
    public bool HasRecent => RecentList.Any();
    public bool HasCensored => CensoredList.Any() && (_themeService?.IsSecretMode ?? false);
    public bool HasOther => OtherList.Any();
    public bool ShowAllSeriesFallback => !HasAiring && !HasRecent && !HasCompleted && !HasCensored && !HasOther && FilteredSeriesList.Any();

    // ── Library category filter ────────────────────────────────────
    public string[] LibraryCategories { get; } = ["All", "Recently Added", "Currently Airing", "Completed", "Other"];

    private string _libraryCategory = "All";
    public string LibraryCategory
    {
        get => _libraryCategory;
        set
        {
            this.RaiseAndSetIfChanged(ref _libraryCategory, value);
            RaiseSectionVisibility();
        }
    }

    private bool CatShows(string cat) =>
        LibraryCategory == "All" || LibraryCategory == cat;

    // Sections respect both content presence AND the active category chip.
    public bool ShowRecentSection    => HasRecent    && CatShows("Recently Added");
    public bool ShowAiringSection    => HasAiring    && CatShows("Currently Airing");
    public bool ShowCompletedSection => HasCompleted && CatShows("Completed");
    public bool ShowOtherSection     => HasOther     && CatShows("Other");
    public bool ShowCensoredSection  => HasCensored  && LibraryCategory == "All";

    private void RaiseSectionVisibility()
    {
        this.RaisePropertyChanged(nameof(ShowRecentSection));
        this.RaisePropertyChanged(nameof(ShowKeepWatching));
        this.RaisePropertyChanged(nameof(ShowAiringSection));
        this.RaisePropertyChanged(nameof(ShowCompletedSection));
        this.RaisePropertyChanged(nameof(ShowOtherSection));
        this.RaisePropertyChanged(nameof(ShowCensoredSection));
    }

    private bool _isShowingLibrary;
    public bool IsShowingLibrary
    {
        get => _isShowingLibrary;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingLibrary, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
            this.RaisePropertyChanged(nameof(CurrentPageCountText));
        }
    }

    // ── Computed Properties ────────────────────────────────────────
    public string MonitorButtonText => IsMonitoring ? "Stop Monitoring" : "Start Monitoring";
    public string MonitorButtonColor => IsMonitoring ? "#F44336" : "#00C853";
    public string PendingButtonText => $"⚠️ Pending ({PendingCount})";

    // Which entry of the sidebar is lit: a title's page belongs to the shelf it was opened from.
    private AppView _section = AppView.Library;
    public bool IsLibrarySection => _section == AppView.Library;
    public bool IsMangaSection => _section == AppView.Manga;
    public bool IsNovelSection => _section == AppView.Novels;
    public bool IsQuizSection => _section == AppView.Quiz;

    /// <summary>Downloads running or waiting, for the sidebar.</summary>
    public string? DownloadsBadge => DownloadsVm?.Badge;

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
        : IsShowingUnmatchedResolver ? "Unmatched Files"
        : IsShowingVault ? "Vault"
        : IsShowingSettings ? "Settings"
        : "Library";

    // ── Collections ────────────────────────────────────────────────
    public ObservableCollection<Series> SeriesList { get; } = [];
    public ObservableCollection<Series> AiringList { get; } = [];
    public ObservableCollection<Series> CompletedList { get; } = [];
    public ObservableCollection<Series> RecentList { get; } = [];
    public ObservableCollection<Series> CensoredList { get; } = [];

    /// <summary>Catch-all so nothing is ever dropped: unknown/missing/upcoming statuses.</summary>
    public ObservableCollection<Series> OtherList { get; } = [];

    /// <summary>Filtered "all series" set backing the fallback grid and the search results.</summary>
    public ObservableCollection<Series> FilteredSeriesList { get; } = [];

    // ── Airing Today (Library right panel) ─────────────────────────
    public ObservableCollection<AiringTodayRowVm> AiringTodayList { get; } = [];

    private bool _hasAiringToday;
    public bool HasAiringToday
    {
        get => _hasAiringToday;
        set => this.RaiseAndSetIfChanged(ref _hasAiringToday, value);
    }

    private string _airingTodayStatus = "Looking at the schedule…";
    public string AiringTodayStatus
    {
        get => _airingTodayStatus;
        set => this.RaiseAndSetIfChanged(ref _airingTodayStatus, value);
    }

    public string TodayLabel => DateTime.Now.ToString("dddd");

    /// <summary>
    /// Loads today's schedule (MAL broadcast data, or a source pack's schedule when one is
    /// loaded; times already localized). The user's own library shows are matched, pinned
    /// to the top and badged. Best-effort, cached, background.
    /// </summary>
    private async Task LoadAiringTodayAsync()
    {
        var schedule = App.Services?.GetService(typeof(IAiringScheduleService)) as IAiringScheduleService;
        if (schedule == null) return;

        try
        {
            // A dead connection can take minutes to give up; the rail should say so sooner.
            var entries = await schedule.GetTodayAsync().WaitAsync(TimeSpan.FromSeconds(45));
            var resolver = App.Services?.GetService(typeof(ITitleResolverService)) as ITitleResolverService;

            var rows = new List<AiringTodayRowVm>();
            foreach (var e in entries)
            {
                // Resolve to a canonical anime (MAL id + poster). MAL-sourced entries carry
                // their id already; anything else is matched by title.
                ResolvedAnime? res = resolver?.IsReady == true ? ResolveScheduleTitle(resolver, e.Title) : null;
                int malId = e.MalId > 0 ? e.MalId : res?.MalId ?? 0;
                bool inLib = malId > 0 && _allSeries.Any(s => s.MalId == malId);

                var entry = e;
                var resolved = res;
                rows.Add(new AiringTodayRowVm(
                    e.Title, e.PosterUrl, e.Time, inLibrary: inLib,
                    onOpen: () => _ = ShowAnimePreviewAsync(
                        malId,
                        resolved?.CanonicalTitle is { Length: > 0 } ct ? ct : entry.Title,
                        string.IsNullOrEmpty(resolved?.PictureUrl) ? entry.PosterUrl : resolved!.PictureUrl!,
                        resolved?.Episodes,
                        MapStatus(resolved?.Status),
                        resolved?.Year,
                        entry.PageUrl)));
            }

            var ordered = rows.OrderByDescending(r => r.InLibrary).ToList();

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                AiringTodayList.Clear();
                foreach (var row in ordered) AiringTodayList.Add(row);
                HasAiringToday = AiringTodayList.Count > 0;
                AiringTodayStatus = AiringTodayList.Count > 0 ? string.Empty : "Nothing airs today.";
                this.RaisePropertyChanged(nameof(TodayLabel));
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AiringToday] load failed: {ex.Message}");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                AiringTodayStatus = "The schedule didn't answer. I'll try again later.");
        }
    }

    /// <summary>
    /// A schedule title as the entry that's on air today. Schedules write seasons as "S2"
    /// ("Clevatess S2"), which a plain title lookup doesn't read — it found nothing or the first
    /// season, so the entry had no MAL id and Add did nothing. And a show MAL splits into cours
    /// keeps its first cour's name ("Bleach - Sennen Kessen Hen"), which resolves to a finished
    /// entry: whatever is airing today is the first cour of that show that hasn't finished.
    /// </summary>
    private static ResolvedAnime? ResolveScheduleTitle(ITitleResolverService resolver, string title)
    {
        var season = SeasonDetector.DetectSeason(title);
        var res = (season > 1 ? resolver.ResolveTitle(SeasonDetector.ExtractBaseTitle(title), season) : null)
                  ?? resolver.ResolveTitle(title);
        if (res is not { MalId: > 0 } || res.Status != "FINISHED") return res;

        var chain = resolver.GetSeasonChain(res.MalId);
        var after = chain.SkipWhile(a => a.MalId != res.MalId).Skip(1).ToList();
        return after.FirstOrDefault(a => a.Status == "ONGOING")
               ?? after.FirstOrDefault(a => a.Status == "UPCOMING")
               ?? res;
    }

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private static string MapStatus(string? offlineStatus) => offlineStatus switch
    {
        "ONGOING"  => "Currently Airing",
        "UPCOMING" => "Not yet aired",
        "FINISHED" => "Finished Airing",
        _          => offlineStatus ?? string.Empty
    };

    /// <summary>
    /// Opens the lightweight anime preview popup with a direct "Add to Library"
    /// action. Enriches the synopsis from Jikan by-id (that endpoint works even
    /// when search is down). malId 0 → falls back to opening the source page.
    /// </summary>
    public async Task ShowAnimePreviewAsync(
        int malId, string title, string posterUrl, int? episodes,
        string status, int? year, string pageUrl)
    {
        var owner = GetMainWindow();
        if (owner == null || _seriesService == null) return;

        bool inLibrary = malId > 0 && _allSeries.Any(s => s.MalId == malId);
        var vm = new AnimePreviewViewModel(
            _seriesService, this, malId, title, posterUrl, episodes, status, year, inLibrary, pageUrl);

        var dialog = new Sentrychan.UI.Views.Dialogs.AnimePreviewDialog(vm);

        // Fetch the synopsis in the background — the by-id endpoint is reliable.
        if (malId > 0 && _apiService != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var details = await _apiService.GetAnimeByIdAsync(malId);
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => vm.SetSynopsis(details?.Synopsis));
                }
                catch { Avalonia.Threading.Dispatcher.UIThread.Post(() => vm.SetSynopsis(null)); }
            });
        }
        else vm.SetSynopsis(null);

        await dialog.ShowDialog(owner);
    }

    // Full, unfiltered library — the source of truth that search filters against.
    private readonly List<Series> _allSeries = [];

    /// <summary>Live text from the topbar search box; re-filters the library as you type.</summary>
    private string _librarySearchText = string.Empty;
    public string LibrarySearchText
    {
        get => _librarySearchText;
        set
        {
            this.RaiseAndSetIfChanged(ref _librarySearchText, value);
            RebuildLibraryLists();
        }
    }

    /// <summary>Topbar count — page-aware, and shows match count while searching.
    /// Censored series are hidden outside secret mode, so exclude them from the count too.</summary>
    public string CurrentPageCountText
    {
        get
        {
            if (!IsShowingLibrary) return string.Empty;
            bool secret = _themeService?.IsSecretMode ?? false;
            int total = Sentrychan.Core.Library.ShowLibrary.Group(secret ? _allSeries : _allSeries.Where(s => !s.IsCensored)).Count;
            if (!string.IsNullOrWhiteSpace(LibrarySearchText))
            {
                int visible = secret
                    ? FilteredSeriesList.Count
                    : FilteredSeriesList.Count(s => !s.IsCensored);
                return $"{visible} of {total}";
            }
            return total == 1 ? "1 show" : $"{total} shows";
        }
    }
    /// <summary>Shows in the middle of being watched, whose next episode is here. Latest first.</summary>
    public ObservableCollection<KeepWatchingVm> KeepWatching { get; } = [];
    public bool ShowKeepWatching => KeepWatching.Count > 0 && LibraryCategory == "All" && string.IsNullOrWhiteSpace(LibrarySearchText);
    public ReactiveCommand<KeepWatchingVm, Unit> KeepWatchingCommand => _keepWatchingCommand ??= ReactiveCommand.CreateFromTask<KeepWatchingVm>(async w =>
    {
        await OpenSeriesDetailsAsync(w.Season, onSeason: true);
        SeriesDetailVm?.OpenEpisodeCommand.Execute(w.Episode).Subscribe();
    });
    private ReactiveCommand<KeepWatchingVm, Unit>? _keepWatchingCommand;

    private IReadOnlyDictionary<int, Sentrychan.Core.Library.WatchState> _watched = new Dictionary<int, Sentrychan.Core.Library.WatchState>();

    /// <summary>An episode was watched somewhere: the library's cards and shelf follow.</summary>
    private async Task WatchedChangedAsync(int seriesId)
    {
        await LoadWatchedAsync();
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            RebuildLibraryLists();
            if (IsShowingSeriesDetail && SeriesDetailVm is { } page && page.Series.Id == seriesId) await page.RefreshWatchedAsync();
        });
    }

    private async Task LoadWatchedAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            _watched = await Sentrychan.Core.Library.WatchProgress.LoadAsync(db);
        }
        catch (Exception ex) { Console.WriteLine($"[Library] watched episodes not loaded: {ex.Message}"); }
    }

    private void RebuildKeepWatching(IEnumerable<Sentrychan.Core.Library.ShowGroup> shows)
    {
        KeepWatching.Clear();
        var open = new List<(DateTime At, KeepWatchingVm Card)>();
        foreach (var show in shows)
        {
            if (show.Seasons.Any(x => x.IsCensored)) continue;
            if (Sentrychan.Core.Library.WatchProgress.PlaceIn(show.Seasons, _watched) is not { } place) continue;
            // Caught up with what there is: nothing to keep watching until the next one lands.
            if (!place.IsStarted && place.Episode > place.Season.LastEpisodeNumber) continue;
            var at = show.Seasons.Max(x => _watched.TryGetValue(x.Id, out var w) ? w.LastAt : DateTime.MinValue);
            if (DateTime.UtcNow - at > TimeSpan.FromDays(120)) continue;
            open.Add((at, new KeepWatchingVm(place.Season, place.Episode, place.IsStarted, show)));
        }
        foreach (var (_, card) in open.OrderByDescending(o => o.At).Take(6)) KeepWatching.Add(card);
        this.RaisePropertyChanged(nameof(ShowKeepWatching));
    }
    public ObservableCollection<NewEpisodeFoundEvent> PendingEpisodes { get; } = [];

    /// <summary>
    /// Episodes where the monitor found multiple release groups and needs the user to pick one.
    /// Bound to the source-picker notification strip in MainWindow.axaml.
    /// </summary>
    public ObservableCollection<SourcePickVm> SourcePicks { get; } = [];

    private bool _hasSourcePicks;
    public bool HasSourcePicks
    {
        get => _hasSourcePicks;
        set => this.RaiseAndSetIfChanged(ref _hasSourcePicks, value);
    }

    /// <summary>
    /// Episodes awaiting user confirmation before downloading.
    /// Populated when AutoDownload=false on the series.
    /// </summary>
    public ObservableCollection<DownloadConfirmVm> PendingConfirms { get; } = [];

    public bool HasPendingConfirms => PendingConfirms.Count > 0;

    /// <summary>
    /// Whether the floating "New Episodes" inbox shows its full list (true) or is
    /// collapsed to just its header bar (false). Toggled from the inbox header.
    /// </summary>
    private bool _isPendingInboxExpanded = true;
    public bool IsPendingInboxExpanded
    {
        get => _isPendingInboxExpanded;
        set => this.RaiseAndSetIfChanged(ref _isPendingInboxExpanded, value);
    }

    /// <summary>User hid the inbox entirely; a small pill offers to reopen it.</summary>
    private bool _isInboxHidden;
    public bool IsInboxHidden
    {
        get => _isInboxHidden;
        set
        {
            this.RaiseAndSetIfChanged(ref _isInboxHidden, value);
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        }
    }

    // The floating inbox is bottom-right where the quiz/reader put their controls — hide it there.
    public bool InboxVisible => HasPendingConfirms && !IsInboxHidden && !IsShowingQuiz && !IsShowingBattle && !IsShowingMangaReader;
    public bool InboxPillVisible => HasPendingConfirms && IsInboxHidden && !IsShowingQuiz && !IsShowingBattle && !IsShowingMangaReader;

    // ── Commands ───────────────────────────────────────────────────
    public ReactiveCommand<Unit, Unit> ToggleMonitoringCommand { get; }
    public ReactiveCommand<Unit, Unit> ManualCheckCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshSeriesCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenPendingCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowSeriesCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowSeasonalCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowLatestCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowNewsCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowMangaCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowNovelsCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowQuizCommand { get; }

    // ── Vault (secret mode only) ───────────────────────────────────
    public ReactiveCommand<Unit, Unit> ShowVaultCommand { get; } = ReactiveCommand.Create(() => { });

    /// <summary>Drives the nav entries that exist only in secret mode.</summary>
    public bool IsSecretMode => _themeService?.IsSecretMode ?? false;

    private VaultViewModel? _vaultVm;
    public VaultViewModel? VaultVm
    {
        get => _vaultVm;
        set => this.RaiseAndSetIfChanged(ref _vaultVm, value);
    }

    private bool _isShowingVault;
    public bool IsShowingVault
    {
        get => _isShowingVault;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingVault, value);
            this.RaisePropertyChanged(nameof(CurrentPageTitle));
        }
    }

    /// <summary>
    /// Everything that shows different things in secret mode, in one place. Leaving it, whatever
    /// belongs to it is off the screen before this returns; reloading comes after.
    /// </summary>
    private void OnSecretModeChanged(bool secret)
    {
        this.RaisePropertyChanged(nameof(IsSecretMode));

        SettingsVm?.SecretModeChanged();

        // What's open may be private: its title, a page of it, a question about it.
        if (!secret)
        {
            LeavingSecretMode?.Invoke();
            LibrarySearchText = string.Empty;
            if (IsShowingMangaDetail && IsPrivateManga(MangaDetailVm?.Manga) || IsShowingMangaReader && IsPrivateManga(MangaReaderVm?.Manga))
                SetCurrentView(_section); // back to its shelf
            if (IsShowingVault) SetCurrentView(AppView.Library);
            if (IsShowingSeriesDetail && SeriesDetailVm?.Series.IsCensored == true) SetCurrentView(AppView.Library);
            VaultVm = null;
        }
        // One left behind the page on screen counts too: "Back" would bring it up again.
        if (!secret && IsPrivateManga(MangaDetailVm?.Manga)) MangaDetailVm = null;
        if (!secret && IsPrivateManga(MangaReaderVm?.Manga)) MangaReaderVm = null;
        if (!secret) PartyVm?.LeavePrivateRoom();
        ReloadForMode();

        if (secret)
        {
            // The welcome covers the window first; revealing the shelf under it would fight the
            // animation for the UI thread.
            PlayWelcomeCommand.Execute().Subscribe();
            Avalonia.Threading.DispatcherTimer.RunOnce(() =>
            {
                RebuildLibraryLists();
                _ = FetchAniDbCoversAsync(CancellationToken.None);
            }, TimeSpan.FromMilliseconds(800));
        }
        else RebuildLibraryLists();
    }

    /// <summary>
    /// The shelves and lists of both kinds start over: what was searched, opened and scrolled to in
    /// one mode has no place in the other.
    /// </summary>
    private void ReloadForMode()
    {
        MangaLibraryVm = null; NovelLibraryVm = null; MihonMangaVm = null; MihonNovelVm = null; LatestArrivalsVm = null;
        if (IsShowingManga) ShowManga();
        else if (IsShowingNovels) ShowNovels();
        else if (IsShowingLatest) ShowLatest();
        else if (IsShowingWatchParty) ShowWatchParty();
        DownloadHubVm?.RefreshForMode();
        DownloadsVm?.LoadJobsCommand.Execute().Subscribe();
        SortInbox();
    }

    /// <summary>For the window: close the dialogs and messages that may be about private things.</summary>
    public event Action? LeavingSecretMode;

    private static bool IsPrivateManga(Manga? manga) =>
        manga != null && (manga.IsCensored || (App.Services?.GetService(typeof(IMangaSourceRegistry)) as IMangaSourceRegistry)
            ?.Sources.FirstOrDefault(s => s.SourceName == manga.Source)?.IsAdultSource == true);

    // New episodes of private shows wait here until secret mode is on.
    private readonly List<DownloadConfirmVm> _privateConfirms = [];

    private bool IsPrivateSeries(int id) => _allSeries.FirstOrDefault(s => s.Id == id)?.IsCensored == true;

    private void SortInbox()
    {
        if (IsSecretMode)
        {
            foreach (var card in _privateConfirms) PendingConfirms.Add(card);
            _privateConfirms.Clear();
        }
        else
            foreach (var card in PendingConfirms.Where(c => IsPrivateSeries(c.SeriesId)).ToList())
            {
                PendingConfirms.Remove(card);
                _privateConfirms.Add(card);
            }
        RaiseInbox();
    }

    private void RaiseInbox()
    {
        this.RaisePropertyChanged(nameof(HasPendingConfirms));
        this.RaisePropertyChanged(nameof(InboxVisible));
        this.RaisePropertyChanged(nameof(InboxPillVisible));
    }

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
    public ReactiveCommand<Unit, Unit> GoBackToMangaCommand { get; }
    public ReactiveCommand<Unit, Unit> RescanLibraryCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowDownloadsCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowDownloadHubCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowFilesCommand { get; }
    public ReactiveCommand<Unit, Unit> AddSeriesCommand { get; }
    public ReactiveCommand<Unit, Unit> AddFeedCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowSettingsCommand { get; }
    public ReactiveCommand<Series, Unit> OpenSeriesDetailsCommand { get; }
    public ReactiveCommand<Series, Unit> ChangePosterCommand { get; }
    public ReactiveCommand<Series, Unit> DownloadPosterCommand { get; }
    public ReactiveCommand<Series, Unit> LookForEpisodeCommand { get; }
    public ReactiveCommand<Series, Unit> DownloadAllMissingCommand { get; }
    public ReactiveCommand<Series, Unit> RemoveSeriesCommand { get; }
    public ReactiveCommand<Series, Unit> RemoveSeasonCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleSidebarCommand { get; }
    public ReactiveCommand<Unit, Unit> PlayWelcomeCommand { get; }
    public ReactiveCommand<Unit, Unit> GoBackToLibraryCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowAccountCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowWatchPartyCommand { get; }
    public ReactiveCommand<int, Unit>? OpenSeriesDetailByIdCommand { get; private set; }

    // ── Account ────────────────────────────────────────────────────
    private AccountViewModel? _accountVm;
    public AccountViewModel? AccountVm
    {
        get => _accountVm;
        set => this.RaiseAndSetIfChanged(ref _accountVm, value);
    }

    // ── Design-time constructor ────────────────────────────────────
    public MainWindowViewModel()
    {
        _seriesService = null!;
        _rssMonitor = null!;
        
        ToggleMonitoringCommand = ReactiveCommand.CreateFromTask(ToggleMonitoringAsync);
        ManualCheckCommand = ReactiveCommand.CreateFromTask(ManualCheckAsync);
        RefreshSeriesCommand = ReactiveCommand.CreateFromTask(LoadSeriesAsync);
        OpenPendingCommand = ReactiveCommand.Create(() => { });
        ShowSeriesCommand = ReactiveCommand.Create(() => SetCurrentView(AppView.Library));
        ShowSeasonalCommand = ReactiveCommand.Create(ShowSeasonal);
        ShowLatestCommand = ReactiveCommand.Create(ShowLatest);
        ShowNewsCommand = ReactiveCommand.Create(ShowNews);
        ShowMangaCommand = ReactiveCommand.Create(ShowManga);
        ShowNovelsCommand = ReactiveCommand.Create(ShowNovels);
        ShowQuizCommand = ReactiveCommand.Create(ShowQuiz);
        GoBackToMangaCommand = ReactiveCommand.Create(ShowManga);
        RescanLibraryCommand = ReactiveCommand.CreateFromTask(() => RescanLibraryAsync(silent: false));
        ShowDownloadsCommand = ReactiveCommand.Create(() => {
            SetCurrentView(AppView.Downloads);
            DownloadsVm?.LoadJobsCommand.Execute().Subscribe();
        });
        ShowDownloadHubCommand = ReactiveCommand.Create(() =>
        {
            SetCurrentView(AppView.DownloadHub);
            DownloadHubVm?.Visit();
        });
        AddSeriesCommand = ReactiveCommand.CreateFromTask(OpenAddSeriesAsync);
        AddFeedCommand = ReactiveCommand.CreateFromTask(OpenAddFeedAsync);
        ShowSettingsCommand = ReactiveCommand.CreateFromTask(OpenSettingsAsync);
        OpenSeriesDetailsCommand = ReactiveCommand.CreateFromTask<Series>(OpenSeriesDetailsAsync);
        ChangePosterCommand = ReactiveCommand.CreateFromTask<Series>(OpenPosterOptionsAsync);
        DownloadPosterCommand = ReactiveCommand.CreateFromTask<Series>(DownloadPosterAsync);
        LookForEpisodeCommand = ReactiveCommand.CreateFromTask<Series>(LookForEpisodeAsync);
        DownloadAllMissingCommand = ReactiveCommand.Create<Series>(_ => { });
        RemoveSeriesCommand = ReactiveCommand.CreateFromTask<Series>(RemoveShowAsync);
        RemoveSeasonCommand = ReactiveCommand.CreateFromTask<Series>(RemoveSeasonAsync);
        ToggleSidebarCommand = ReactiveCommand.Create(() => { IsSidebarExpanded = !IsSidebarExpanded; });
        PlayWelcomeCommand = ReactiveCommand.Create(() => { });
        GoBackToLibraryCommand = ReactiveCommand.Create(() => SetCurrentView(AppView.Library));
        DismissUnmatchedBannerCommand = ReactiveCommand.Create(() => { ShowUnmatchedBanner = false; });
        OpenUnmatchedFolderCommand = ReactiveCommand.Create(() =>
        {
            Services.ShellLauncher.OpenFolder(UnmatchedFolderPath);
        });
        ShowAccountCommand      = ReactiveCommand.Create(() => { });
        ShowWatchPartyCommand  = ReactiveCommand.Create(() => { });
        OpenSeriesDetailByIdCommand = ReactiveCommand.Create<int>(_ => { });
        ShowUnmatchedResolverCommand = ReactiveCommand.Create(() => { });
        ShowFilesCommand = ReactiveCommand.Create(() => SetCurrentView(AppView.Files));
        SetCurrentView(AppView.Library);
    }

    // ── Runtime constructor ────────────────────────────────────────
    public MainWindowViewModel(
        ISeriesService seriesService,
        IRssMonitorService rssMonitor,
        IAnimeApiService apiService,
        IAniDbApiService aniDbService,
        IDbContextFactory<AppDbContext> dbContextFactory,
        DownloadQueueManager downloadQueue,
        Sentrychan.Core.Services.AniDb.AniDbUdpClient aniDbClient,
        IThemeService themeService,
        QuoteService quoteService,
        IVideoFileLocator fileLocator,
        ITitleAliasService titleAliasService)
    {
        _seriesService  = seriesService;
        _rssMonitor     = rssMonitor;
        _apiService     = apiService;
        _aniDbService   = aniDbService;
        _dbContextFactory = dbContextFactory;
        _downloadQueue  = downloadQueue;
        _aniDbClient    = aniDbClient;
        _themeService   = themeService;
        _quoteService   = quoteService;
        _fileLocator    = fileLocator;
        _titleAliasService = titleAliasService;
        _accountService = App.Services?.GetService<Sentrychan.Core.Interfaces.IAccountService>();
        _aniDbCoverService = App.Services?.GetService<Sentrychan.Core.Services.AniDbCoverService>();

        // Panic key: out of secret mode, locked, back to the library, private images dropped
        // from memory. Any open player closes itself on the same signal.
        PanicKey.Triggered += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _themeService?.DeactivateSecretMode();
            _themeService?.Lock();
            PartyVm?.LeavePrivateRoom();
            SetCurrentView(AppView.Library);
            MangaReaderVm = null;
            VaultVm = null;
            Sentrychan.UI.Controls.AsyncImage.ClearMemoryCache();
        });
        ShowVaultCommand = ReactiveCommand.Create(ShowVault);

        ToggleMonitoringCommand = ReactiveCommand.CreateFromTask(ToggleMonitoringAsync);
        ManualCheckCommand = ReactiveCommand.CreateFromTask(ManualCheckAsync);
        RefreshSeriesCommand = ReactiveCommand.CreateFromTask(LoadSeriesAsync);
        OpenPendingCommand = ReactiveCommand.Create(() => { });
        ShowSeriesCommand = ReactiveCommand.Create(() => SetCurrentView(AppView.Library));
        ShowSeasonalCommand = ReactiveCommand.Create(ShowSeasonal);
        ShowLatestCommand = ReactiveCommand.Create(ShowLatest);
        ShowNewsCommand = ReactiveCommand.Create(ShowNews);
        ShowMangaCommand = ReactiveCommand.Create(ShowManga);
        ShowNovelsCommand = ReactiveCommand.Create(ShowNovels);
        ShowQuizCommand = ReactiveCommand.Create(ShowQuiz);
        GoBackToMangaCommand = ReactiveCommand.Create(ShowManga);
        RescanLibraryCommand = ReactiveCommand.CreateFromTask(() => RescanLibraryAsync(silent: false));
        ShowDownloadsCommand = ReactiveCommand.Create(() => {
            SetCurrentView(AppView.Downloads);
            DownloadsVm?.LoadJobsCommand.Execute().Subscribe();
        });
        ShowDownloadHubCommand = ReactiveCommand.Create(() =>
        {
            SetCurrentView(AppView.DownloadHub);
            DownloadHubVm?.Visit();
        });
        AddSeriesCommand = ReactiveCommand.CreateFromTask(OpenAddSeriesAsync);
        AddFeedCommand = ReactiveCommand.CreateFromTask(OpenAddFeedAsync);
        ShowSettingsCommand = ReactiveCommand.CreateFromTask(OpenSettingsAsync);
        OpenSeriesDetailsCommand = ReactiveCommand.CreateFromTask<Series>(OpenSeriesDetailsAsync);
        ChangePosterCommand = ReactiveCommand.CreateFromTask<Series>(OpenPosterOptionsAsync);
        DownloadPosterCommand = ReactiveCommand.CreateFromTask<Series>(DownloadPosterAsync);
        LookForEpisodeCommand = ReactiveCommand.CreateFromTask<Series>(LookForEpisodeAsync);
        DownloadAllMissingCommand = ReactiveCommand.CreateFromTask<Series>(DownloadAllEpisodesAsync);
        RemoveSeriesCommand = ReactiveCommand.CreateFromTask<Series>(RemoveShowAsync);
        RemoveSeasonCommand = ReactiveCommand.CreateFromTask<Series>(RemoveSeasonAsync);
        ToggleSidebarCommand = ReactiveCommand.Create(() => { IsSidebarExpanded = !IsSidebarExpanded; });
        PlayWelcomeCommand = ReactiveCommand.Create(() => { });
        GoBackToLibraryCommand = ReactiveCommand.Create(() => SetCurrentView(AppView.Library));
        DismissUnmatchedBannerCommand = ReactiveCommand.Create(() => { ShowUnmatchedBanner = false; });
        OpenUnmatchedFolderCommand = ReactiveCommand.Create(() =>
        {
            Services.ShellLauncher.OpenFolder(UnmatchedFolderPath);
        });
        ShowAccountCommand    = ReactiveCommand.CreateFromTask(OpenAccountDialogAsync);
        ShowWatchPartyCommand  = ReactiveCommand.Create(ShowWatchParty);
        OpenSeriesDetailByIdCommand = ReactiveCommand.CreateFromTask<int>(async (id, ct) =>
        {
            await using var db = await _dbContextFactory!.CreateDbContextAsync(ct);
            var series = await db.Series.FindAsync(new object[] { id }, ct);
            if (series != null) OpenSeriesDetails(series);
        });
        ShowUnmatchedResolverCommand = ReactiveCommand.Create(() =>
        {
            if (_dbContextFactory == null) return;
            var normalizer = App.Services?.GetService(typeof(IEpisodeNormalizer)) as IEpisodeNormalizer;
            var pipeline   = App.Services?.GetService(typeof(IFileMovementPipeline)) as IFileMovementPipeline;
            if (normalizer == null || pipeline == null) return;

            UnmatchedResolverVm = new UnmatchedResolverViewModel(_dbContextFactory, normalizer, pipeline);
            SetCurrentView(AppView.Library); // reset all flags via SetCurrentView, then override
            IsShowingLibrary = false;
            IsShowingUnmatchedResolver = true;
            ShowUnmatchedBanner = false;
        });
        ShowFilesCommand = ReactiveCommand.Create(() =>
        {
            SetCurrentView(AppView.Files);
            FileManagementVm?.Downloads.LoadJobsCommand.Execute().Subscribe();
        });

        _themeService.ThemeChanged += OnSecretModeChanged;

        // Build AccountVm using the injected service
        AccountVm = new AccountViewModel(_accountService!, seriesService) { Tell = (title, body) => NotifyUser(title, body, important: true) };
        PartyVm = NewParty(AccountVm);

        DownloadsVm = new DownloadsViewModel(
            dbContextFactory,
            downloadQueue,
            App.Services.GetRequiredService<IDownloadBackendRouter>());
        DownloadsVm.WhenAnyValue(d => d.Badge).Subscribe(_ => this.RaisePropertyChanged(nameof(DownloadsBadge)));
        DownloadsVm.FindAnother = FindAnotherReleaseAsync;
        Services.WatchTracker.Changed += id => _ = WatchedChangedAsync(id);
        DownloadsVm.AddOwn = () => AddOwnTorrentsAsync();
        if (downloadQueue != null)
            downloadQueue.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = PruneInboxAsync());
        // Populate immediately so the poll loop has rows to merge progress into
        DownloadsVm.LoadJobsCommand.Execute().Subscribe();
        DownloadHubVm = new DownloadHubViewModel(
            App.Services.GetRequiredService<IReleaseProviders>(),
            App.Services.GetRequiredService<IDownloadPickerService>(),
            dbContextFactory,
            App.Services.GetRequiredService<IDownloadBackendRouter>(),
            _themeService
        );

        // Wire up the Files tab — UnmatchedResolverVm is created eagerly here so the
        // FileManagementView can always show both sub-tabs without requiring the banner flow.
        var filesNormalizer = App.Services?.GetService(typeof(IEpisodeNormalizer)) as IEpisodeNormalizer;
        var filesPipeline   = App.Services?.GetService(typeof(IFileMovementPipeline)) as IFileMovementPipeline;
        if (DownloadsVm != null && filesNormalizer != null && filesPipeline != null)
        {
            UnmatchedResolverVm = new UnmatchedResolverViewModel(dbContextFactory, filesNormalizer, filesPipeline);
            FileManagementVm = new FileManagementViewModel(DownloadsVm, UnmatchedResolverVm);
        }

        SetCurrentView(AppView.Library);
        // InitializeAsync runs when the main window opens (MainWindow.OnOpened).

        // Silent startup scan (30s in, so the title resolver is warm): syncs
        // progress with what's actually on disk after out-of-app changes.
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(async _ =>
        {
            try { await RescanLibraryAsync(silent: true); }
            catch (Exception ex) { Console.WriteLine($"[LibraryScan] startup scan failed: {ex.Message}"); }
        });

        // Re-check the library's show info (airing status, episode counts) shortly after startup
        // and twice a day after that — the app lives in the tray for days, and a show that
        // finished airing should move to Completed on its own. Delayed so it never competes with
        // the startup burst (poster loads, RSS check) for the APIs' rate limits.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(45));
            while (true)
            {
                try { await RefreshAiringStatusesAsync(); }
                catch { }
                await Task.Delay(TimeSpan.FromHours(12));
            }
        });

        // Check followed manga for new chapters a bit later, so it never competes with
        // the airing-status pass for API bandwidth. Notifications fire per updated title.
        _ = Task.Delay(TimeSpan.FromSeconds(90)).ContinueWith(async _ =>
        {
            try { await CheckMangaUpdatesAsync(); }
            catch { }
        });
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

    private async Task RefreshAiringStatusesAsync()
    {
        var refresher = App.Services?.GetService(typeof(Sentrychan.Core.Services.AiringStatusRefreshService))
            as Sentrychan.Core.Services.AiringStatusRefreshService;
        if (refresher == null) return;

        var report = await refresher.RefreshAsync(CancellationToken.None);
        if (report.Refreshed == 0 && report.Corrected == 0 && report.AutoRemoved.Count == 0) return;

        await LoadSeriesAsync(); // re-reads the DB and rebuilds the section lists

        if (report.NowFinished > 0)
            ShowToast("Library updated",
                $"{report.NowFinished} series finished airing — moved to Completed");
        if (report.AutoRemoved.Count > 0)
            ShowToast("Auto-removed",
                $"{report.AutoRemoved.Count} completed series removed from library (files kept)");
    }

    /// <summary>
    /// Diffs the anime folder against the library. Progress advances apply
    /// automatically (cursor only ever rises); deleted/unknown folders open the
    /// decisions dialog. Silent mode (startup) applies advances but never
    /// opens UI — issues wait for a manual scan.
    /// </summary>
    private async Task RescanLibraryAsync(bool silent)
    {
        if (App.Services == null) return;
        var scanner = App.Services.GetService(typeof(Sentrychan.Core.Interfaces.ILibraryScanService))
            as Sentrychan.Core.Interfaces.ILibraryScanService;
        if (scanner == null || _apiService == null) return;

        if (!silent) ShowToast("Library scan", "Scanning your anime folder…");

        Sentrychan.Core.Interfaces.LibraryScanReport? report;
        try { report = await scanner.ScanAsync(); }
        catch (Exception ex)
        {
            // The anime folder is set but gone, and it can't be made again (no permission, a drive
            // that isn't connected…): say so, rather than "not configured".
            ShowToast("Anime folder missing", "It couldn't be created again: " + ex.Message);
            return;
        }
        if (report == null)
        {
            if (!silent) ShowToast("Library scan", "Library path not configured (Settings → General).");
            return;
        }
        if (report.RecreatedLibraryFolder is { } recreated)
            ShowToast("Anime folder recreated", $"It was missing, so it was created again: {recreated}");

        if (report.AddedSeasons > 0)
        {
            await LoadSeriesAsync();
            ShowToast("Seasons added", report.AddedSeasons == 1
                ? "A season found in your folders was added to its show. It isn't followed for new episodes."
                : $"{report.AddedSeasons} seasons found in your folders were added to their shows. They aren't followed for new episodes.");
        }

        int advanced = await scanner.ApplyProgressAdvancesAsync(report);
        if (advanced > 0)
        {
            await LoadSeriesAsync();
            ShowToast("Progress synced", $"{advanced} series advanced to match files on disk");
        }

        if (silent) return;

        if (report.HasIssues)
        {
            var vm = new LibraryScanViewModel(report, _seriesService, _apiService, this);
            var dialog = new Sentrychan.UI.Views.Dialogs.LibraryScanDialog { DataContext = vm };
            await dialog.ShowDialog(GetMainWindow()!);
            await LoadSeriesAsync();
        }
        else if (advanced == 0)
        {
            ShowToast("Library scan", "Everything is where it should be.");
        }
    }

    private async Task OpenAddFeedAsync()
    {
        if (_dbContextFactory == null) return;
        var vm = new AddFeedViewModel(_dbContextFactory);
        var dialog = new AddFeedDialog { DataContext = vm };
        await dialog.ShowDialog(GetMainWindow()!);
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

    private int _initStarted;

    /// <summary>Startup work, once. Called when the main window opens — the dialogs need it.</summary>
    public async Task InitializeAsync()
    {
        // This used to run twice (the constructor started it as well as the window), so a new
        // user got every first-run dialog and the tutorial twice, stacked on top of each other.
        if (System.Threading.Interlocked.Exchange(ref _initStarted, 1) == 1) return;
        // Read before the first-run steps below mark themselves done.
        var usedBefore = await WasUsedBeforeAsync();
        await LoadSeriesAsync();
        await LoadAppearanceAsync();
        if (await MaybeOfferPreviewLibraryAsync()) return; // restarting into the copied library
        await MaybeAskStartupOptionsAsync();
        await CheckFirstRunAsync();
        await MaybeShowTutorialAsync();
        await MaybeShowSourcesGuideAsync();
        await MaybeShowWhatsNewAsync(usedBefore);
        await SyncMonitoringStateAsync();
        if (BuildInfo.IsTestBuild) _ = RunFirstStartDiagnosisAsync();
    }

    /// <summary>
    /// Once: what an installer's last page would ask — start at sign-in, and right after a Windows
    /// install (the installer opens the app by itself) whether to open it now at all. The Mac
    /// installer no longer opens the app, so there the question waits for the user's first start.
    /// </summary>
    private async Task MaybeAskStartupOptionsAsync()
    {
        if (!Sentrychan.UI.Services.LoginItem.IsSupported || _dbContextFactory == null) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            if (await db.AppConfigs.AnyAsync(c => c.Key == Sentrychan.UI.Services.LoginItem.AskedKey)) return;
            if (GetMainWindow() is not { } owner) return;

            var justInstalled = App.JustInstalled && OperatingSystem.IsWindows();
            var choices = await new Sentrychan.UI.Views.Dialogs.InstallFinishedDialog(justInstalled)
                .ShowDialog<Sentrychan.UI.Views.Dialogs.InstallChoices?>(owner);
            if (choices == null) return; // closed without answering: ask next time
            Sentrychan.UI.Services.LoginItem.Set(choices.StartAtLogin);
            db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = Sentrychan.UI.Services.LoginItem.AskedKey, Value = choices.StartAtLogin ? "on" : "off" });
            await db.SaveChangesAsync();
            Console.WriteLine($"[Startup] start at sign-in: {choices.StartAtLogin}, open now: {choices.KeepOpen}");

            // "Open now" unticked: the installer's launch was all this was. Quit, the way an
            // installer that never started the app would leave things.
            if (!choices.KeepOpen && Avalonia.Application.Current?.ApplicationLifetime
                    is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d)
                d.Shutdown();
        }
        catch (Exception ex) { Console.WriteLine($"[Startup] start-at-sign-in question failed: {ex}"); }
    }

    /// <summary>Test builds: the "Report a problem" pill in the top bar.</summary>
    public bool IsTestBuild => BuildInfo.IsTestBuild;

    public async Task ShowProblemReportAsync()
    {
        if (GetMainWindow() is { } owner) await new Sentrychan.UI.Views.Dialogs.ProblemReportDialog().ShowDialog(owner);
    }

    /// <summary>
    /// Test builds check themselves once per version, a little after the first start (once the
    /// title database and first-start dialogs have had their turn), and save the result for the
    /// tester to send — so a report exists even if they never think to make one.
    /// </summary>
    private async Task RunFirstStartDiagnosisAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            // The informational version is the package's ("1.0.0-preview.16"); the assembly version never changes.
            var entry = System.Reflection.Assembly.GetEntryAssembly();
            var version = (entry?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                              .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion
                          ?? entry?.GetName().Version?.ToString() ?? "?";
            await using (var db = await _dbContextFactory.CreateDbContextAsync())
                if ((await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Diagnostics.DiagnosticReport.FirstRunKey))?.Value == version)
                    return;

            await Task.Delay(TimeSpan.FromSeconds(20));
            var file = await Sentrychan.UI.Services.Diagnostics.WriteReportAsync("first start of this test version");

            await using (var db = await _dbContextFactory.CreateDbContextAsync())
            {
                var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Diagnostics.DiagnosticReport.FirstRunKey);
                if (row == null) db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = Sentrychan.Core.Diagnostics.DiagnosticReport.FirstRunKey, Value = version });
                else row.Value = version;
                await db.SaveChangesAsync();
            }

            Console.WriteLine($"[Diagnosis] first-start report saved: {file}");
            if (GetMainWindow() is { IsVisible: true } owner)
                await Sentrychan.UI.Views.Dialogs.ProblemReportDialog.ForExisting(file).ShowDialog(owner);
            else ShowToast("Report saved for the developer", file);
        }
        catch (Exception ex) { Console.WriteLine($"[Diagnosis] first-start report failed: {ex}"); }
    }

    /// <summary>An install that has a library or got past the tutorial — not one opening for the first time.</summary>
    private async Task<bool> WasUsedBeforeAsync()
    {
        if (_dbContextFactory == null) return false;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            return await db.Series.AnyAsync() || await db.AppConfigs.AnyAsync(c => c.Key == "TutorialShown");
        }
        catch { return false; }
    }

    /// <summary>Once after an update: the notes that are new since the last start.</summary>
    private async Task MaybeShowWhatsNewAsync(bool usedBefore)
    {
        if (_dbContextFactory == null) return;
        try
        {
            var notes = Sentrychan.UI.Views.Dialogs.WhatsNewDialog.Notes();
            string? lastSeen;
            await using (var db = await _dbContextFactory.CreateDbContextAsync())
                lastSeen = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Updates.Changelog.SeenKey))?.Value;

            var (show, remember) = Sentrychan.Core.Updates.Changelog.Unseen(notes, lastSeen, usedBefore);
            // Remembered first: a crash in the window mustn't bring it back at every start.
            if (remember != null)
            {
                await using var db = await _dbContextFactory.CreateDbContextAsync();
                var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Updates.Changelog.SeenKey);
                if (row == null) db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = Sentrychan.Core.Updates.Changelog.SeenKey, Value = remember });
                else row.Value = remember;
                await db.SaveChangesAsync();
            }
            if (show.Count > 0) await ShowWhatsNewAsync(show, "Since you last opened the app:");
        }
        catch (Exception ex) { Console.WriteLine($"[WhatsNew] {ex.Message}"); }
    }

    /// <summary>Opens the update notes (after an update, or every note from Settings → About).</summary>
    public async Task ShowWhatsNewAsync(IReadOnlyList<Sentrychan.Core.Updates.ChangelogEntry>? entries = null, string? subtitle = null)
    {
        if (GetMainWindow() is not { } owner) return;
        entries ??= Sentrychan.UI.Views.Dialogs.WhatsNewDialog.Notes();
        if (entries.Count == 0) return;
        await new Sentrychan.UI.Views.Dialogs.WhatsNewDialog(entries, subtitle ?? "Every update so far, newest first.").ShowDialog(owner);
    }

    /// <summary>
    /// The app ships with no sources, so a new user would otherwise meet an app that silently finds
    /// nothing. While there are none, the guide opens at every launch until the user opts out.
    /// </summary>
    private async Task MaybeShowSourcesGuideAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            if (await SourcesGuideViewModel.HasAnySourcesAsync(_dbContextFactory)) return;
            if (await SourcesGuideViewModel.IsDismissedAsync(_dbContextFactory)) return;
            await ShowSourcesGuideAsync();
        }
        catch (Exception ex) { Console.WriteLine($"[SourcesGuide] {ex.Message}"); }
    }

    /// <summary>Opens the sources guide (at launch, or from Settings → Sources).</summary>
    public async Task ShowSourcesGuideAsync()
    {
        var owner = GetMainWindow();
        if (owner == null || _dbContextFactory == null) return;
        var vm = new SourcesGuideViewModel(_dbContextFactory, GetMainWindow);
        await vm.RefreshAsync();
        var exit = await new Sentrychan.UI.Views.Dialogs.SourcesGuideDialog { DataContext = vm }
            .ShowDialog<SourcesGuideExit?>(owner);
        if (exit == SourcesGuideExit.FeedSettings) await OpenSettingsAtAsync(SettingsViewModel.DownloadsTab);
        else if (exit == SourcesGuideExit.SourceSettings) await OpenSettingsAtAsync(SettingsViewModel.SourcesTab);
        else if (IsShowingSettings) SettingsVm?.RssFeedsVm?.LoadFeedsCommand.Execute().Subscribe();
    }

    /// <summary>
    /// Imports sources from whatever was picked or dropped, then shows what happened together with
    /// a live check — so a user can see at once whether the import really took.
    /// </summary>
    public async Task ImportSourcesAsync(IReadOnlyList<string> paths)
    {
        string summary;
        try { summary = (await Sentrychan.UI.Services.SourcesFileActions.ImportPathsAsync(paths)).Summary(); }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sources] import failed: {ex}");
            summary = "That couldn't be imported: " + ex.Message;
        }
        if (IsShowingSettings) SettingsVm?.RssFeedsVm?.LoadFeedsCommand.Execute().Subscribe();
        await ShowSourcesCheckAsync(summary, live: true);
    }

    /// <summary>The sources check, optionally under what an import just did.</summary>
    public async Task ShowSourcesCheckAsync(string? importSummary, bool live)
    {
        var owner = GetMainWindow();
        if (owner == null) return;
        var vm = new SourcesCheckViewModel { ImportSummary = importSummary };
        var dialog = new Sentrychan.UI.Views.Dialogs.SourcesCheckDialog { DataContext = vm };
        _ = vm.RunAsync(live);
        await dialog.ShowDialog(owner);
    }

    public async Task OpenSettingsAtAsync(int tab)
    {
        await OpenSettingsAsync();
        if (SettingsVm != null) SettingsVm.SelectedTab = tab;
    }

    /// <summary>Reflect the real monitor state at startup so the button/label are honest.</summary>
    private async Task SyncMonitoringStateAsync()
    {
        try
        {
            var paused = false;
            if (_dbContextFactory != null)
            {
                await using var db = await _dbContextFactory.CreateDbContextAsync();
                paused = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "MonitoringPaused"))?.Value == "true";
            }
            IsMonitoring = !paused && !IsPausedForOtherInstance;
            UpdateStatus(IsMonitoring ? "● Monitoring" : "● Idle", IsMonitoring ? "#00FF00" : "#808080");
        }
        catch { /* leave the default state */ }
    }

    /// <summary>
    /// Once, when an old "Sentrychan Preview" left a library behind: go on with that one or this one
    /// (see PreviewLibraryImport). Closing the dialog asks again next launch. Returns true when the
    /// app is restarting to open the copy.
    /// </summary>
    private async Task<bool> MaybeOfferPreviewLibraryAsync()
    {
        if (_dbContextFactory == null) return false;
        try
        {
            // Copied last session but not restarted since (the restart failed, or was interrupted).
            if (PreviewLibraryImport.IsStaged(AppPaths.DataDir))
            {
                ShowToast("Library copied", "Restart Sentrychan to open the library from Sentrychan Preview.");
                return false;
            }

            await using var db = await _dbContextFactory.CreateDbContextAsync();
            if (await db.AppConfigs.AnyAsync(c => c.Key == PreviewLibraryImport.AnsweredKey)) return false;
            var preview = await Task.Run(() => PreviewLibraryImport.Peek(AppPaths.PreviewDataDir));
            if (preview is null or { IsEmpty: true }) return false;
            var own = new PreviewLibraryImport.Library(await db.Series.CountAsync(), await db.Manga.CountAsync(), await LastUsedAsync(db));

            var owner = GetMainWindow();
            if (owner == null) return false;
            var brought = await new Sentrychan.UI.Views.Dialogs.PreviewLibraryDialog(preview, own).ShowDialog<bool?>(owner);
            if (brought == null) return false;
            if (brought == false)
            {
                db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = PreviewLibraryImport.AnsweredKey, Value = "true" });
                await db.SaveChangesAsync();
                return false;
            }

            Services.LoginItem.ReplacePreview();
            // The copy is swapped in at startup, before the database is opened.
            if (App.Restart == null)
            {
                ShowToast("Library copied", "Restart Sentrychan to open it.");
                return false;
            }
            App.Restart();
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[PreviewImport] {ex.Message}");
            return false;
        }
    }

    // The database file itself was written a moment ago, by this start.
    private static async Task<DateTime> LastUsedAsync(AppDbContext db)
    {
        var times = new List<DateTime?>
        {
            await db.DownloadJobs.MaxAsync(j => (DateTime?)j.CreatedAt),
            await db.WatchHistory.MaxAsync(h => (DateTime?)h.WatchedAt),
            await db.Series.MaxAsync(x => (DateTime?)x.AddedAt),
            await db.Manga.MaxAsync(m => (DateTime?)m.AddedAt),
        };
        return (times.Max() ?? DateTime.UtcNow).ToLocalTime();
    }

    /// <summary>
    /// First-run setup: if the download/library folders aren't configured yet,
    /// prompt for them so monitoring and organizing actually do something.
    /// </summary>
    /// <summary>Shows the skippable how-to tour once, after the folder setup on first launch.</summary>
    private async Task MaybeShowTutorialAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            var shown = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "TutorialShown"))?.Value;
            if (shown == "true") return;

            var owner = GetMainWindow();
            if (owner == null) return;

            await new Sentrychan.UI.Views.Dialogs.TutorialDialog().ShowDialog(owner);

            var e = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "TutorialShown");
            if (e != null) e.Value = "true";
            else db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = "TutorialShown", Value = "true" });
            await db.SaveChangesAsync();
        }
        catch (Exception ex) { Console.WriteLine($"[Tutorial] {ex.Message}"); }
    }

    /// <summary>Re-open the tour on demand (from Settings → About).</summary>
    public async Task ShowTutorialAsync()
    {
        var owner = GetMainWindow();
        if (owner == null) return;
        await new Sentrychan.UI.Views.Dialogs.TutorialDialog().ShowDialog(owner);
    }

    private async Task CheckFirstRunAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            async Task<string?> Get(string k) => (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == k))?.Value;

            var download = await Get("DownloadPath");
            var library  = await Get("LibraryPath");

            // Both already set → nothing to do.
            if (!string.IsNullOrWhiteSpace(download) && !string.IsNullOrWhiteSpace(library)) return;

            // Only prompt once — a user who skipped shouldn't be nagged every launch.
            if (await Get("FirstRunPromptShown") == "true") return;

            var owner = GetMainWindow();
            if (owner == null) return;

            var dialog = new Sentrychan.UI.Views.Dialogs.FirstRunDialog();
            var result = await dialog.ShowDialog<(string Download, string Library)?>(owner);

            async Task Set(string k, string v)
            {
                var e = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == k);
                if (e != null) e.Value = v;
                else db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = k, Value = v });
            }

            await Set("FirstRunPromptShown", "true");
            if (result is { } r)
            {
                if (!string.IsNullOrWhiteSpace(r.Download)) await Set("DownloadPath", r.Download);
                if (!string.IsNullOrWhiteSpace(r.Library)) await Set("LibraryPath", r.Library);
                ShowToast("Setup complete", "Folders saved — you're ready to add series.");
            }
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FirstRun] {ex.Message}");
        }
    }

    private async Task LoadAppearanceAsync()
    {
        if (_dbContextFactory == null) return;
        await ReloadMangaUiStyleAsync();
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            var bgEntry = await db.AppConfigs
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == "BackgroundImagePath");
            BackgroundImagePath = bgEntry?.Value ?? string.Empty;

            var themeEntry = await db.AppConfigs
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == "SelectedTheme");
            var themeName = themeEntry?.Value;
            if (!string.IsNullOrEmpty(themeName))
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _themeService?.ApplyNamedTheme(themeName));

            Controls.PixelSprite.Animate = (await db.AppConfigs.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == SettingsViewModel.AnimationsKey))?.Value != "false";
            Sentrychan.Core.Vault.AiContent.Hide = (await db.AppConfigs.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Vault.AiContent.HideKey))?.Value == "true";

            var layout = (await db.AppConfigs.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == "LayoutMode"))?.Value;
            if (!string.IsNullOrEmpty(layout))
                Avalonia.Threading.Dispatcher.UIThread.Post(() => LayoutMode = layout);
        }
        catch { /* non-fatal */ }
    }

    /// <summary>
    /// Fires when Secret Mode is activated. Fetches AniDB cover URLs for every censored series
    /// that doesn't already have one, then raises PropertyChanged so SeriesCard picks them up.
    /// </summary>
    private async Task FetchAniDbCoversAsync(CancellationToken ct)
    {
        if (_aniDbCoverService == null) return;

        // Snapshot the list — avoid holding the collection across awaits
        var censored = CensoredList.Where(s => s.AniDbCoverUrl == null).ToList();
        foreach (var series in censored)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var url = await _aniDbCoverService.GetCoverUrlAsync(series.Title, ct);
                if (!string.IsNullOrEmpty(url))
                {
                    series.AniDbCoverUrl = url;
                    // Series doesn't implement INPC, so refresh the card by replacing
                    // the item in CensoredList — ObservableCollection fires CollectionChanged
                    // which causes the ItemsControl to re-create the SeriesCard.
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var idx = CensoredList.IndexOf(series);
                        if (idx >= 0)
                        {
                            CensoredList.RemoveAt(idx);
                            CensoredList.Insert(idx, series);
                        }
                    });
                }
            }
            catch { /* non-fatal per-series */ }
        }
    }

    public async Task LoadSeriesAsync()
    {
        if (_seriesService == null) return;
        IsLoading = true;
        try
        {
            var series = await _seriesService.GetAllAsync();
            await LoadWatchedAsync();

            // ALL collection mutations must happen on the UI thread. Callers include
            // background continuations (status refresh, silent library scan); letting
            // them Clear()/Add() off-thread interleaves with UI-thread rebuilds and
            // renders duplicated cards / half-updated sections.
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                SeriesList.Clear();
                _allSeries.Clear();
                foreach (var s in series)
                {
                    SeriesList.Add(s);
                    _allSeries.Add(s);
                }

                // Build the category lists honoring the current search filter.
                RebuildLibraryLists();

                IsLibraryEmpty = !SeriesList.Any();
                this.RaisePropertyChanged(nameof(HasCensored));
            });
        }
        finally { IsLoading = false; }

        // Refresh the "Airing Today" panel against the new library (background)
        _ = LoadAiringTodayAsync();
    }

    /// <summary>
    /// Rebuilds the Airing/Recent/Completed/Censored sections and the fallback grid
    /// from <see cref="_allSeries"/>, applying the current <see cref="LibrarySearchText"/>.
    /// </summary>
    private enum LibraryBucket { Censored, Recent, Airing, Completed, Other }

    /// <summary>
    /// Decides the one section a series belongs to. Returns Other rather than nothing
    /// for unrecognised statuses, so a series can never silently disappear from the
    /// library the way null / "Not yet aired" / junk statuses used to.
    /// </summary>
    private static LibraryBucket Classify(Series s)
    {
        if (s.IsCensored) return LibraryBucket.Censored;
        if ((DateTime.UtcNow - s.AddedAt).TotalDays <= 7) return LibraryBucket.Recent;

        var status = (s.AiringStatus ?? string.Empty).Trim();
        if (IsAiringStatus(status))   return LibraryBucket.Airing;
        if (IsFinishedStatus(status)) return LibraryBucket.Completed;

        // null, "Not yet aired", or anything unexpected.
        return LibraryBucket.Other;
    }

    private static bool IsAiringStatus(string s) =>
        s.Equals("Airing", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Currently Airing", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Ongoing", StringComparison.OrdinalIgnoreCase);

    private static bool IsFinishedStatus(string s) =>
        s.Equals("Finished Airing", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Finished", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Completed", StringComparison.OrdinalIgnoreCase);

    private void RebuildLibraryLists()
    {
        var q = (_librarySearchText ?? string.Empty).Trim();

        AiringList.Clear();
        CompletedList.Clear();
        RecentList.Clear();
        CensoredList.Clear();
        OtherList.Clear();
        FilteredSeriesList.Clear();

        // One card per show, standing for one of its seasons. A search finds a show by any of its
        // seasons' names; one that names a season ("re zero 4") opens the card on that season.
        var shows = Sentrychan.Core.Library.ShowLibrary.Group(_allSeries).ToList();
        RebuildKeepWatching(shows);
        foreach (var show in shows)
        {
            int? wanted = null;
            if (q.Length > 0 && !Sentrychan.Core.Library.ShowSearch.Matches(show, q, out wanted)) continue;
            var s = show.Lead(wanted);
            if (s.IsCensored && Sentrychan.Core.Vault.AiContent.Hides(show.Title)) continue;
            s.ShowName = show.Title;
            s.ShowBadge = show.Badge;
            s.OpensOnSeason = wanted != null;
            var state = _watched.GetValueOrDefault(s.Id) ?? Sentrychan.Core.Library.WatchState.None;
            s.SeenCount = state.Seen.Count;
            s.PlaceText = state.Seen.Count == 0 && state.Started == null
                    ? s.TotalEpisodes is > 0 and var all ? (all == 1 ? "1 episode" : $"{all} episodes") : "Not started"
                : state.Next(s.TotalEpisodes) is not { } next ? "All watched"
                : s.TotalEpisodes is > 0 and var of ? $"Next: {next} of {of}" : $"Next: episode {next}";
            FilteredSeriesList.Add(s);

            // Exclusive buckets — each series appears in exactly one section (no
            // duplication), and CRUCIALLY every series lands in exactly one. The old
            // chain ended at "Finished Airing" with no else, so anything with a null,
            // unexpected, or junk AiringStatus was counted but never rendered.
            switch (Classify(s))
            {
                case LibraryBucket.Censored:  CensoredList.Add(s);  break;
                case LibraryBucket.Recent:    RecentList.Add(s);    break;
                case LibraryBucket.Airing:    AiringList.Add(s);    break;
                case LibraryBucket.Completed: CompletedList.Add(s); break;
                default:                      OtherList.Add(s);     break;
            }
        }

        this.RaisePropertyChanged(nameof(HasAiring));
        this.RaisePropertyChanged(nameof(HasCompleted));
        this.RaisePropertyChanged(nameof(HasRecent));
        this.RaisePropertyChanged(nameof(HasCensored));
        this.RaisePropertyChanged(nameof(HasOther));
        this.RaisePropertyChanged(nameof(ShowAllSeriesFallback));
        this.RaisePropertyChanged(nameof(CurrentPageCountText));
        RaiseSectionVisibility();
    }

    public void AddSeriesToLibrary(Series series)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (SeriesList.Any(s => s.MalId == series.MalId)) return;
            SeriesList.Add(series);
            _allSeries.Add(series);

            // Re-derive the category/fallback lists (honors the active search filter).
            RebuildLibraryLists();

            IsLibraryEmpty = !SeriesList.Any();
            ShowToast("Series added", series.Title);

            // Sweep _Unmatched — the new series may claim files waiting there
            // (reload recomputes suggestions and auto-assigns confirmed matches).
            UnmatchedResolverVm?.LoadCommand.Execute().Subscribe();
        });
    }

    private async Task ToggleMonitoringAsync()
    {
        if (_rssMonitor == null) return;
        // Resuming here would persist "not paused" without monitoring anything; say why instead.
        if (IsPausedForOtherInstance)
        {
            ShowToast("Monitoring paused", OtherInstanceMessage);
            return;
        }
        if (IsMonitoring)
        {
            _rssMonitor.Pause();               // actually halt the background checks
            IsMonitoring = false;
            UpdateStatus("● Idle", "#808080");
        }
        else
        {
            _rssMonitor.Resume();
            IsMonitoring = true;
            UpdateStatus("● Monitoring", "#00FF00");
            await _rssMonitor.ManualCheckAsync();
        }
    }

    private Task OpenAddSeriesAsync() => OpenAddSeriesAsync(null);

    /// <summary>The Add Series search, optionally started on <paramref name="query"/>.</summary>
    public async Task OpenAddSeriesAsync(string? query)
    {
        if (_apiService == null || _seriesService == null) return;
        var vm = new AddSeriesViewModel(_apiService, _seriesService);
        if (!string.IsNullOrWhiteSpace(query)) vm.SearchQuery = query;
        var dialog = new AddSeriesDialog { DataContext = vm };
        await dialog.ShowDialog(GetMainWindow()!);
        if (vm.AddedSeries != null)
        {
            await LoadSeriesAsync();
            // Sweep _Unmatched for files belonging to the new series
            UnmatchedResolverVm?.LoadCommand.Execute().Subscribe();
        }
    }

    private async Task ManualCheckAsync()
    {
        if (_rssMonitor == null) return;
        if (IsPausedForOtherInstance)
        {
            ShowToast("Monitoring paused", OtherInstanceMessage);
            return;
        }
        UpdateStatus("● Checking...", "#FFA726");
        await _rssMonitor.ManualCheckAsync();
    }

    /// <summary>Downloads → Find another: the same search, for the episode that's stuck; what's picked takes its place.</summary>
    private async Task FindAnotherReleaseAsync(DownloadJob job)
    {
        if (job.Series is { } series) await LookForEpisodeAsync(series, job);
    }

    private bool _addingOwn;

    /// <summary>The user's own torrents and magnets: from Downloads, a show's page, or dropped on the window.</summary>
    public async Task AddOwnTorrentsAsync(IReadOnlyList<string>? files = null, Series? forShow = null)
    {
        if (GetMainWindow() is not { } window || _dbContextFactory == null || _addingOwn) return;
        var vm = new AddTorrentsViewModel(_dbContextFactory, _downloadQueue, App.Services?.GetService<ITitleResolverService>(), _seriesService,
            App.Services?.GetService<Sentrychan.Core.Vault.VaultService>(), IsSecretMode, forShow);
        _addingOwn = true;
        try
        {
            var dialog = new Sentrychan.UI.Views.Dialogs.AddTorrentsDialog { DataContext = vm };
            if (files is { Count: > 0 }) _ = vm.AddFilesAsync(files);
            var outcome = await dialog.ShowDialog<string?>(window);
            await LoadSeriesAsync(); // some may have brought an entry with them
            DownloadsVm?.LoadJobsCommand.Execute().Subscribe();
            if (outcome != null) ShowToast("Got it", outcome, Controls.ToastKind.Good);
        }
        finally { _addingOwn = false; }
    }

    private Task LookForEpisodeAsync(Series series) => LookForEpisodeAsync(series, null);

    private async Task LookForEpisodeAsync(Series series, DownloadJob? insteadOf, int? episode = null)
    {
        if (series == null || App.Services == null) return;

        // Don't ask for an episode number we can't search for.
        var releases = App.Services.GetRequiredService<IReleaseProviders>();
        if (!releases.HasSearch)
        {
            ShowToast("No search provider", DownloadHubViewModel.NoProviderMessage);
            return;
        }

        var window = GetMainWindow();
        if (window == null || _downloadQueue == null) return;

        // The dialog does the searching: pick the episode, narrow to a group or type your
        // own query, and choose the release. It searches season-aware per group, so an
        // older episode isn't buried under newer ones the way one broad query buried it.
        var groups = (await App.Services.GetRequiredService<IConfigService>()
                .GetValueAsync("PreferredReleaseGroups", string.Empty, CancellationToken.None))
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // The one after everything downloaded or downloading, so queuing several in a row counts on by itself.
        int next;
        await using (var db = await _dbContextFactory!.CreateDbContextAsync())
            next = (await Sentrychan.Core.Library.EpisodeLedger.LoadAsync(db, series)).Next;

        var dialog = new Sentrychan.UI.Views.Dialogs.FindEpisodeDialog
        {
            DataContext = new FindEpisodeViewModel(series, releases, groups, insteadOf?.EpisodeNumber is > 0 ? insteadOf.EpisodeNumber : episode ?? next)
        };
        var pick = await dialog.ShowDialog<FindEpisodePick?>(window);
        if (pick == null) return;

        var link = !string.IsNullOrEmpty(pick.Release.MagnetLink) ? pick.Release.MagnetLink : pick.Release.TorrentUrl;
        if (string.IsNullOrEmpty(link))
        {
            ShowToast("Can't download", "That release has no download link.");
            return;
        }

        try
        {
            // The user picked this exact release, so no confirmation round-trip via the inbox.
            // A v2 of an episode you already have is a deliberate replacement, not a duplicate.
            if (insteadOf != null) await _downloadQueue.RemoveAsync([insteadOf.Id]);
            var isReRelease = new ReleaseRowVm(pick.Release).HasVersion;
            var outcome = await _downloadQueue.EnqueueAsync(link, series.Id, pick.Episode, series.Title,
                pick.Release.Title, CancellationToken.None, allowExistingFile: isReRelease);
            ToastEnqueue(outcome, $"{series.Title} · Episode {pick.Episode} ({pick.Release.ReleaseGroup})");
        }
        catch (Exception ex)
        {
            ShowToast("Download failed", ex.Message);
        }
    }

    /// <summary>
    /// Batch download: finds every episode of a series that isn't on disk and queues
    /// them all. Prefers a single batch torrent when one exists (offered as the first,
    /// pre-selected row of the review dialog); falls back to per-episode releases.
    /// </summary>
    private async Task DownloadAllEpisodesAsync(Series series)
    {
        if (series == null || App.Services == null || _downloadQueue == null) return;

        var fillGaps = App.Services.GetRequiredService<IFillGapsService>();
        ShowToast("Batch download", $"Scanning {series.Title} for missing episodes…");
        UpdateStatus("● Scanning gaps...", "#FFA726");

        try
        {
            // Run both searches: a batch torrent (one download for everything) and
            // the per-episode gap scan. Both go into one review dialog.
            var batch = await fillGaps.SearchBatchTorrentAsync(series);
            var gaps  = await fillGaps.FindMissingEpisodesAsync(series);

            if (batch == null && gaps.Count == 0)
            {
                ShowToast("Nothing to download", $"{series.Title} — no missing episodes found.");
                return;
            }

            var rows = new List<Sentrychan.Core.Interfaces.FillGapResult>();
            if (batch != null)
            {
                // Batch first, pre-selected. Per-episode rows start deselected so the
                // user doesn't accidentally double-download everything.
                rows.Add(new Sentrychan.Core.Interfaces.FillGapResult
                {
                    EpisodeNumber = 0, // 0 = batch sentinel; shows as "BATCH" in the dialog
                    BestMatch     = batch,
                    IsSelected    = true
                });
                foreach (var g in gaps) g.IsSelected = false;
            }
            rows.AddRange(gaps);

            var vm = new FillGapsViewModel(rows);
            var dialog = new Sentrychan.UI.Views.Dialogs.FillGapsDialog { DataContext = vm };
            var confirmed = await dialog.ShowDialog<List<Sentrychan.Core.Interfaces.FillGapResult>?>(GetMainWindow()!);
            if (confirmed == null) return;

            int queued = 0, repairing = 0, duplicates = 0;
            var repairer = App.Services.GetRequiredService<Sentrychan.Core.Services.EpisodeRepairService>();
            foreach (var pick in confirmed.Where(r => r.IsSelected && r.CanDownload))
            {
                // Damaged copy whose torrent is still cached: fetch only what's missing.
                if (pick.DamagedPath != null && pick.RepairTorrentPath != null &&
                    await repairer.RepairAsync(pick.DamagedPath, pick.RepairTorrentPath,
                                               series.Id, pick.EpisodeNumber, CancellationToken.None))
                {
                    repairing++;
                    continue;
                }

                if (pick.BestMatch == null) continue;
                var link = !string.IsNullOrEmpty(pick.BestMatch.MagnetLink)
                    ? pick.BestMatch.MagnetLink
                    : pick.BestMatch.TorrentUrl;
                if (string.IsNullOrEmpty(link)) continue;

                // Damaged copy with nothing to repair it from: it's replaced, not kept beside
                // the new download. Recycled, so it can still be recovered.
                if (pick.DamagedPath != null)
                    Sentrychan.Core.Services.RecycleBin.Send(pick.DamagedPath);

                var outcome = await _downloadQueue.EnqueueAsync(
                    link, series.Id, pick.EpisodeNumber, series.Title,
                    pick.BestMatch.Title, CancellationToken.None);
                if (outcome.Accepted) queued++;
                else if (outcome.IsDuplicate) duplicates++;
            }

            var parts = new List<string>();
            if (queued > 0)     parts.Add($"{queued} download(s) queued");
            if (repairing > 0)  parts.Add($"{repairing} damaged episode(s) being repaired");
            if (duplicates > 0) parts.Add($"{duplicates} skipped — already downloading or in your library");
            if (parts.Count > 0)
                ShowToast(queued + repairing > 0 ? "Batch download started" : "Nothing new to download",
                    $"{series.Title} · {string.Join(", ", parts)}");
        }
        catch (Exception ex)
        {
            ShowToast("Batch download failed", ex.Message);
        }
        finally
        {
            UpdateStatus(IsMonitoring ? "● Monitoring" : "● Idle", IsMonitoring ? "#00FF00" : "#808080");
        }
    }

    /// <summary>One toast per enqueue outcome, so a refused duplicate is never silent.</summary>
    public void ToastEnqueue(Sentrychan.Core.Services.EnqueueOutcome outcome, string what)
    {
        if (outcome.Accepted)
            ShowToast(outcome.Reason == null ? "Download started" : "Download queued", what);
        else if (outcome.IsDuplicate)
            ShowToast("Already have it", $"{what} — {outcome.Reason}");
        else
            ShowToast("Download failed", $"{what} — {outcome.Reason}");
    }

    /// <summary>A card stands for the whole show, so removing it removes every season. Files stay on disk.</summary>
    private async Task RemoveShowAsync(Series series)
    {
        if (series == null) return;
        var show = Sentrychan.Core.Library.ShowLibrary.Group(_allSeries).FirstOrDefault(g => g.Seasons.Any(s => s.Id == series.Id));
        foreach (var season in show?.Seasons.ToList() ?? [series])
            await RemoveSeriesAsync(season);
    }

    private async Task RemoveSeasonAsync(Series series)
    {
        await RemoveSeriesAsync(series);
        if (IsShowingSeriesDetail) SetCurrentView(AppView.Library);
    }

    private async Task RemoveSeriesAsync(Series series)
    {
        if (_seriesService == null || series == null) return;
        bool success = await _seriesService.RemoveAsync(series.MalId);
        if (success)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                SeriesList.Remove(series);
                _allSeries.RemoveAll(s => s.MalId == series.MalId);

                RebuildLibraryLists();
                IsLibraryEmpty = !SeriesList.Any();
                ShowToast("Removed from the library", series.Title);
            });
        }
    }

    public Task Handle(NewEpisodeFoundEvent notification, CancellationToken ct)
    {
        if (!notification.IsSecondary) return Task.CompletedTask;
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => {
            PendingEpisodes.Add(notification);
            PendingCount = PendingEpisodes.Count;
            if (!notification.IsSilent) NotifyUser("New Episode Found", $"{notification.SeriesTitle} - Episode {notification.EpisodeNumber}", important: false);
        });
        return Task.CompletedTask;
    }

    public Task Handle(MonitorStatusEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => {
            switch (notification.Status)
            {
                case MonitorStatus.CheckStarted: UpdateStatus("● Checking...", "#FFA726"); break;
                case MonitorStatus.CheckCompleted:
                    var now = DateTime.Now;
                    LastCheckText = $"Last check: {now:HH:mm} ({GetRelativeTime(now)})";
                    UpdateStatus(notification.NewEpisodesCount > 0 || notification.PendingCount > 0 ? $"● Found: {notification.NewEpisodesCount} new, {notification.PendingCount} pending" : IsMonitoring ? "● Monitoring" : "● Idle", notification.NewEpisodesCount > 0 || notification.PendingCount > 0 || IsMonitoring ? "#00FF00" : "#808080");
                    if (notification.NewEpisodesCount + notification.PendingCount > 1) NotifyUser("Check Completed", $"Found {notification.NewEpisodesCount} new and {notification.PendingCount} pending episodes.", important: false);
                    _ = LoadSeriesAsync();
                    break;
                case MonitorStatus.Error:
                    UpdateStatus("● Error", "#F44336");
                    ShowToast("Monitor error", notification.ErrorMessage ?? "A feed check failed.");
                    break;
            }
        });
        return Task.CompletedTask;
    }

    public Task Handle(NewFileArrivedEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            // Refresh the library list so the series card shows the updated episode count
            await LoadSeriesAsync();
            await PruneInboxAsync();

            // Keep the Downloads tab in sync with the just-completed job
            DownloadsVm?.LoadJobsCommand.Execute().Subscribe();

            if (notification.SeriesId == 0)
            {
                // Standalone download — not tracked in the library
                NotifyUser("Download complete", $"{notification.SeriesTitle} → _Standalone", important: true);
            }
            else
            {
                NotifyUser("Episode added", $"{notification.SeriesTitle} · Episode {notification.EpisodeNumber}", important: true);
            }

            // If the currently open series detail is for this series, refresh it too
            if (SeriesDetailVm?.Series.Id == notification.SeriesId)
            {
                await SeriesDetailVm.InitializeAsync();
            }
        });
        return Task.CompletedTask;
    }

    public Task Handle(UndoableEpisodeUpdateEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _pendingUndo = notification;

            // Build the undo command — stored so the toast can reference it
            var undoCommand = ReactiveCommand.CreateFromTask(async () =>
            {
                if (_pendingUndo == null) return;
                if (DateTime.UtcNow > _pendingUndo.ExpiresAt)
                {
                    _pendingUndo = null;
                    return;
                }
                // Revert the LastEpisodeNumber
                if (_seriesService != null)
                {
                    await _seriesService.UpdateLastEpisodeAsync(
                        _pendingUndo.MalId,
                        _pendingUndo.PreviousEpisodeNumber);
                    await LoadSeriesAsync();
                }
                _pendingUndo = null;
            });

            // Post activity to cloud feed (fire-and-forget, non-fatal)
            // Never for a private show, or one the library doesn't know: friends would read its name.
            if (_accountService != null && _allSeries.FirstOrDefault(s => s.MalId == notification.MalId) is { IsCensored: false, MalId: > 0 })
                _ = _accountService.PostActivityAsync(
                    "watched_episode",
                    notification.SeriesTitle,
                    notification.MalId,
                    notification.NewEpisodeNumber);

            ShowToast(new Controls.ToastMessage(notification.SeriesTitle, $"Now at episode {notification.NewEpisodeNumber}.",
                Controls.ToastKind.Good, "Undo", undoCommand));
        });
        return Task.CompletedTask;
    }

    public Task Handle(UnmatchedFileEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            UnmatchedFolderPath  = notification.UnmatchedFolderPath;
            UnmatchedBannerText  = $"\"{notification.FileName}\" wasn't matched — moved to _Unmatched";
            ShowUnmatchedBanner  = true;
            NotifyUser("Unmatched file", $"\"{notification.FileName}\" — resolve it in Files → Unmatched", important: false);
        });
        return Task.CompletedTask;
    }

    public Task Handle(MultiSourceEpisodeEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var pick = new SourcePickVm(notification);

            // When user picks a source, enqueue the download and remove the card
            pick.SourceChosen += async candidate =>
            {
                if (_downloadQueue == null || _dbContextFactory == null) return;

                string seriesTitle = notification.SeriesTitle;

                try
                {
                    // Resolve MalId → SeriesId so the job carries the right series.
                    int seriesId = 0;
                    await using (var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None))
                    {
                        var s = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                            .FirstOrDefaultAsync(db.Series, x => x.MalId == notification.MalId);
                        if (s != null) seriesId = s.Id;
                    }

                    var outcome = await _downloadQueue.EnqueueAsync(
                        candidate.DownloadLink,
                        seriesId,
                        notification.EpisodeNumber,
                        seriesTitle,
                        candidate.RssTitle,
                        CancellationToken.None);
                    if (outcome.IsDuplicate)
                        ToastEnqueue(outcome, $"{seriesTitle} · Episode {notification.EpisodeNumber}");
                }
                catch (Exception ex)
                {
                    System.Console.WriteLine($"[SourcePick] Download enqueue failed: {ex.Message}");
                }

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    SourcePicks.Remove(pick);
                    HasSourcePicks = SourcePicks.Count > 0;
                });
            };

            pick.Dismissed += () =>
            {
                SourcePicks.Remove(pick);
                HasSourcePicks = SourcePicks.Count > 0;
            };

            SourcePicks.Add(pick);
            HasSourcePicks = true;
        });

        return Task.CompletedTask;
    }

    private void UpdateStatus(string text, string color) { StatusText = text; StatusColor = color; }

    private async Task OpenPosterOptionsAsync(Series series)
    {
        var files = await GetMainWindow()!.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions { Title = $"Select Poster for {series.Title}", AllowMultiple = false, FileTypeFilter = new[] { Avalonia.Platform.Storage.FilePickerFileTypes.ImageAll } });
        if (files != null && files.Count > 0)
        {
            var coversDir = AppPaths.Combine("Covers");
            Directory.CreateDirectory(coversDir);
            var destPath = Path.Combine(coversDir, $"{series.Id}_{DateTime.Now.Ticks}{Path.GetExtension(files[0].Path.LocalPath)}");
            File.Copy(files[0].Path.LocalPath, destPath, true);
            series.PosterPath = destPath;
            await _seriesService.UpdatePosterPathAsync(series.Id, destPath);
            await LoadSeriesAsync();
        }
    }

    private async Task DownloadPosterAsync(Series series)
    {
        try
        {
            var details = await _apiService!.GetAnimeByIdAsync(series.MalId);
            if (details != null && !string.IsNullOrEmpty(details.LargeImageUrl))
            {
                series.PosterPath = details.LargeImageUrl;
                await _seriesService.UpdatePosterPathAsync(series.Id, details.LargeImageUrl);
                await LoadSeriesAsync();
            }
        }
        catch { }
    }

    public void SetCurrentView(AppView view)
    {
        IsShowingLibrary = view == AppView.Library;
        IsShowingSeasonal = view == AppView.Seasonal;
        IsShowingDownloads = view == AppView.Downloads;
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
        IsShowingUnmatchedResolver = false;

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
        NewsVm ??= new NewsViewModel();
        SetCurrentView(AppView.News);
        _ = NewsVm.InitializeAsync();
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
            var picker = App.Services?.GetService(typeof(IDownloadPickerService)) as IDownloadPickerService;
            SeasonalVm = new SeasonalViewModel(_apiService, _seriesService, this, async anime =>
            {
                var series = new Series { MalId = anime.MalId, Title = anime.Title, PosterPath = anime.LargeImageUrl, TotalEpisodes = anime.Episodes, AiringStatus = Sentrychan.Core.Services.AiringStatusNormalizer.Normalize(anime.Status) };
                await OpenSeriesDetailsAsync(series);
            });
        }
        SeasonalVm?.LoadCommand.Execute().Subscribe();
        SetCurrentView(AppView.Seasonal);
    }

    private static string GetRelativeTime(DateTime dt)
    {
        var diff = DateTime.Now - dt;
        if (diff.TotalMinutes < 1) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        return $"{(int)diff.TotalHours}h ago";
    }

    public Task Handle(DownloadConfirmationEvent notification, CancellationToken ct)
    {
        if (!_uiReady) return Task.CompletedTask;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // Dedupe — the monitor can surface the same episode across checks;
            // don't stack identical cards in the inbox.
            if (PendingConfirms.Concat(_privateConfirms).Any(c => c.SeriesId == notification.SeriesId
                                      && c.EpisodeNumber == notification.EpisodeNumber))
                return;

            var vm = new DownloadConfirmVm(notification);

            vm.DownloadRequested += async card =>
            {
                // Remove immediately so the card disappears on click, regardless
                // of how the async enqueue goes.
                RemovePendingConfirm(card);
                if (_downloadQueue == null) return;
                try
                {
                    var outcome = await _downloadQueue.EnqueueAsync(
                        card.DownloadLink,
                        card.SeriesId,
                        card.EpisodeNumber,
                        card.SeriesTitle,
                        card.RssTitle,
                        CancellationToken.None);
                    ToastEnqueue(outcome, $"{card.SeriesTitle} · Episode {card.EpisodeNumber}");
                }
                catch (Exception ex)
                {
                    System.Console.WriteLine($"[DownloadConfirm] Download enqueue failed: {ex.Message}");
                }
            };

            vm.SkipRequested += async (card, isPermanent) =>
            {
                RemovePendingConfirm(card);
                if (_dbContextFactory == null) return;
                try
                {
                    await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
                    db.SkippedDownloads.Add(new Sentrychan.Core.Models.SkippedDownload
                    {
                        SeriesId      = card.SeriesId,
                        EpisodeNumber = card.EpisodeNumber,
                        IsPermanent   = isPermanent,
                        SkippedAt     = DateTime.UtcNow,
                    });
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    System.Console.WriteLine($"[DownloadConfirm] Skip save failed: {ex.Message}");
                }
            };

            vm.AutoDownloadRequested += async card =>
            {
                // Remove first so the card always disappears on click.
                RemovePendingConfirm(card);

                // Also drop any OTHER pending cards for this series — the user
                // just said "always download this show", so no more asking.
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    foreach (var other in PendingConfirms.Where(c => c.SeriesId == card.SeriesId).ToList())
                        PendingConfirms.Remove(other);
                    this.RaisePropertyChanged(nameof(HasPendingConfirms));
                });

                if (_dbContextFactory != null)
                {
                    try
                    {
                        await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
                        var series = await db.Series.FindAsync(new object[] { card.SeriesId }, CancellationToken.None);
                        if (series != null)
                        {
                            series.AutoDownload = true;
                            await db.SaveChangesAsync(CancellationToken.None);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Console.WriteLine($"[DownloadConfirm] AutoDownload update failed: {ex.Message}");
                    }
                }

                if (_downloadQueue != null)
                {
                    try
                    {
                        await _downloadQueue.EnqueueAsync(
                            card.DownloadLink, card.SeriesId, card.EpisodeNumber,
                            card.SeriesTitle, card.RssTitle, CancellationToken.None);
                        ShowToast("Auto-download on", $"{card.SeriesTitle} — future episodes download automatically");
                    }
                    catch (Exception ex)
                    {
                        System.Console.WriteLine($"[DownloadConfirm] AutoDownload enqueue failed: {ex.Message}");
                    }
                }
            };

            if (!IsSecretMode && IsPrivateSeries(vm.SeriesId))
            {
                _privateConfirms.Add(vm);
                return;
            }
            PendingConfirms.Add(vm);
            IsInboxHidden = false;   // auto-unhide when a new episode arrives
            this.RaisePropertyChanged(nameof(HasPendingConfirms));
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        });

        return Task.CompletedTask;
    }

    private void RemovePendingConfirm(DownloadConfirmVm card)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            PendingConfirms.Remove(card);
            this.RaisePropertyChanged(nameof(HasPendingConfirms));
            this.RaisePropertyChanged(nameof(InboxVisible));
            this.RaisePropertyChanged(nameof(InboxPillVisible));
        });
    }

    /// <summary>
    /// Takes cards out of the inbox once their episode is downloaded or on its way — by whatever route:
    /// a batch, a release picked by hand, a file dropped in.
    /// </summary>
    private async Task PruneInboxAsync()
    {
        if (_dbContextFactory == null || PendingConfirms.Count == 0) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            foreach (var cards in PendingConfirms.GroupBy(c => c.SeriesId).ToList())
            {
                var series = await db.Series.FindAsync(cards.Key);
                var ledger = series == null ? null : await Sentrychan.Core.Library.EpisodeLedger.LoadAsync(db, series);
                foreach (var card in cards.Where(c => ledger == null || ledger.Has(c.EpisodeNumber) || c.EpisodeNumber <= series!.LastEpisodeNumber).ToList())
                    RemovePendingConfirm(card);
            }
        }
        catch (Exception ex) { System.Console.WriteLine($"[Inbox] pruning failed: {ex.Message}"); }
    }
}
