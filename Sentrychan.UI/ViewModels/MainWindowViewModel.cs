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
    Library, Seasonal,
    SeriesDetail, DownloadHub, WatchParty, Files, Latest, News,
    Manga, MangaDetail, MangaReader, Novels, Quiz, Battle, Vault, Settings
}

public partial class MainWindowViewModel : ViewModelBase,
    INotificationHandler<NewEpisodeFoundEvent>,
    INotificationHandler<MonitorStatusEvent>,
    INotificationHandler<NewFileArrivedEvent>,
    INotificationHandler<UndoableEpisodeUpdateEvent>,
    INotificationHandler<UnmatchedFileEvent>,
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
            this.RaisePropertyChanged(nameof(MonitorStatusText));
        }
    }

    /// <summary>Sidebar label. Used to be the hardcoded literal "Monitoring Active".</summary>
    public string MonitorStatusText =>
        IsMonitoring ? "Monitoring active"
        : IsPausedForOtherInstance ? (InstanceGuard.OtherInstance ? "Paused — other app running" : "Paused — pick a library first")
        : "Monitoring paused";

    /// <summary>
    /// The other flavour (stable or preview) was already running when this one started, so
    /// monitoring and downloads are paused here for the session. Shown as a banner.
    /// </summary>
    public bool IsPausedForOtherInstance => InstanceGuard.Paused;
    public string OtherInstanceMessage => InstanceGuard.PausedMessage;

    // ── Background image ───────────────────────────────────────────
    private string _backgroundImagePath = string.Empty;
    public string BackgroundImagePath
    {
        get => _backgroundImagePath;
        set
        {
            this.RaiseAndSetIfChanged(ref _backgroundImagePath, value);
        }
    }

    /// <summary>Downloads running or waiting, for the sidebar.</summary>
    public string? DownloadsBadge => DownloadsVm?.Badge;

    // ── Commands ───────────────────────────────────────────────────
    public ReactiveCommand<Unit, Unit> ToggleMonitoringCommand { get; }
    public ReactiveCommand<Unit, Unit> ManualCheckCommand { get; }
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
        set
        {
            if (value != _vaultVm) _vaultVm?.StopThumbnails();
            this.RaiseAndSetIfChanged(ref _vaultVm, value);
        }
    }

    private bool _isShowingVault;
    public bool IsShowingVault
    {
        get => _isShowingVault;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingVault, value);
            if (!value) VaultVm?.StopThumbnails();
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
        NewsVm?.Close();
        NewsVm = null;
        if (IsShowingManga) ShowManga();
        else if (IsShowingNovels) ShowNovels();
        else if (IsShowingLatest) ShowLatest();
        else if (IsShowingNews) ShowNews();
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
        ShowSeriesCommand = ReactiveCommand.Create(() => SetCurrentView(AppView.Library));
        ShowSeasonalCommand = ReactiveCommand.Create(ShowSeasonal);
        ShowLatestCommand = ReactiveCommand.Create(ShowLatest);
        ShowNewsCommand = ReactiveCommand.Create(ShowNews);
        ShowMangaCommand = ReactiveCommand.Create(ShowManga);
        ShowNovelsCommand = ReactiveCommand.Create(ShowNovels);
        ShowQuizCommand = ReactiveCommand.Create(ShowQuiz);
        RescanLibraryCommand = ReactiveCommand.CreateFromTask(() => RescanLibraryAsync(silent: false));
        ShowDownloadHubCommand = ReactiveCommand.Create(() =>
        {
            SetCurrentView(AppView.DownloadHub);
            DownloadHubVm?.Visit();
        });
        AddSeriesCommand = ReactiveCommand.CreateFromTask(OpenAddSeriesAsync);
        ShowSettingsCommand = ReactiveCommand.CreateFromTask(OpenSettingsAsync);
        OpenSeriesDetailsCommand = ReactiveCommand.CreateFromTask<Series>(OpenSeriesDetailsAsync);
        ChangePosterCommand = ReactiveCommand.CreateFromTask<Series>(OpenPosterOptionsAsync);
        DownloadPosterCommand = ReactiveCommand.CreateFromTask<Series>(DownloadPosterAsync);
        LookForEpisodeCommand = ReactiveCommand.CreateFromTask<Series>(LookForEpisodeAsync);
        DownloadAllMissingCommand = ReactiveCommand.CreateFromTask<Series>(DownloadAllEpisodesAsync);
        RemoveSeriesCommand = ReactiveCommand.CreateFromTask<Series>(RemoveShowAsync);
        RemoveSeasonCommand = ReactiveCommand.CreateFromTask<Series>(RemoveSeasonAsync);
        PlayWelcomeCommand = ReactiveCommand.Create(() => { });
        GoBackToLibraryCommand = ReactiveCommand.Create(() => SetCurrentView(AppView.Library));
        ShowWatchPartyCommand  = ReactiveCommand.Create(ShowWatchParty);
        OpenSeriesDetailByIdCommand = ReactiveCommand.CreateFromTask<int>(async (id, ct) =>
        {
            await using var db = await _dbContextFactory!.CreateDbContextAsync(ct);
            var series = await db.Series.FindAsync(new object[] { id }, ct);
            if (series != null) OpenSeriesDetails(series);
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
        DownloadsVm.Tell = (title, body) => ShowToast(title, body);
        if (downloadQueue != null)
            downloadQueue.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = PruneInboxAsync());
        // Populate immediately so the poll loop has rows to merge progress into
        DownloadsVm.LoadJobsCommand.Execute().Subscribe();
        DownloadHubVm = new DownloadHubViewModel(
            App.Services.GetRequiredService<IReleaseProviders>(),
            App.Services.GetRequiredService<IDownloadPickerService>(),
            dbContextFactory,
            App.Services.GetRequiredService<IDownloadBackendRouter>(),
            _themeService,
            new Sentrychan.UI.Services.ReleaseCovers(dbContextFactory, App.Services.GetService<ITitleResolverService>(), apiService, App.Services.GetService<IReleaseProviders>())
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
        }
        else
        {
            _rssMonitor.Resume();
            IsMonitoring = true;
            await _rssMonitor.ManualCheckAsync();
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

}
