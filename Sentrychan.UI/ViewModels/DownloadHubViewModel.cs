using ReactiveUI;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using CodeHollow.FeedReader;

namespace Sentrychan.UI.ViewModels;

public class DownloadHubViewModel : ViewModelBase
{
    private readonly IReleaseProviders _releases;
    private readonly IDownloadPickerService _picker;
    private readonly IDbContextFactory<Sentrychan.Core.Data.AppDbContext> _dbFactory;
    private readonly IDownloadBackendRouter? _backendRouter;

    public ObservableCollection<ReleaseResultRowVm> SearchResults { get; } = new();
    public ObservableCollection<ReleaseResultRowVm> TrendingResults { get; } = new();

    // Search needs a release provider, and only a source pack supplies one.
    public bool HasSearchProvider => _releases?.HasSearch == true;
    public const string NoProviderMessage =
        "I have nowhere to search yet. Import a source pack in Settings → Sources.";

    private string _searchQuery = string.Empty;
    public string SearchQuery
    {
        get => _searchQuery;
        set => this.RaiseAndSetIfChanged(ref _searchQuery, value);
    }

    private bool _isSearching;
    public bool IsSearching
    {
        get => _isSearching;
        set => this.RaiseAndSetIfChanged(ref _isSearching, value);
    }

    private bool _isLoadingTrending;
    public bool IsLoadingTrending
    {
        get => _isLoadingTrending;
        set => this.RaiseAndSetIfChanged(ref _isLoadingTrending, value);
    }

    private string _statusMessage = string.Empty;
    public string StatusMessage
    {
        get => _statusMessage;
        set => this.RaiseAndSetIfChanged(ref _statusMessage, value);
    }

    // True when the user hasn't searched yet — show trending instead of results
    private bool _isShowingTrending = true;
    public bool IsShowingTrending
    {
        get => _isShowingTrending;
        set
        {
            this.RaiseAndSetIfChanged(ref _isShowingTrending, value);
            this.RaisePropertyChanged(nameof(IsShowingResults));
        }
    }
    public bool IsShowingResults => !_isShowingTrending;

    // When search matches a library series, these are set
    private string _libraryMatchTitle = string.Empty;
    public string LibraryMatchTitle
    {
        get => _libraryMatchTitle;
        set
        {
            this.RaiseAndSetIfChanged(ref _libraryMatchTitle, value);
            this.RaisePropertyChanged(nameof(HasLibraryMatch));
        }
    }
    public bool HasLibraryMatch => !string.IsNullOrEmpty(_libraryMatchTitle);
    private int _libraryMatchSeriesId;

    // What the page shows in each state.
    public bool IsBusy => IsSearching || (IsShowingTrending && IsLoadingTrending && TrendingResults.Count == 0);
    public bool IsEmpty => !IsBusy && (IsShowingTrending ? TrendingResults.Count == 0 : SearchResults.Count == 0);
    public bool ShowStatusLine => !IsBusy && !IsEmpty && StatusMessage.Length > 0;
    public bool HasNotice => HasLibraryMatch || ShowStatusLine;
    public Controls.SentryPose EmptyPose => HasSearchProvider ? IsShowingTrending ? Controls.SentryPose.Idle : Controls.SentryPose.Error : Controls.SentryPose.Sleep;
    public string EmptyTitle => !HasSearchProvider ? "Nowhere to look" : IsShowingTrending ? "What are we looking for?" : "Not a trace.";
    public string EmptyText => StatusMessage.Length > 0 ? StatusMessage : "Type a name above and press Enter.";

    private void RaiseState()
    {
        foreach (var name in new[] { nameof(IsBusy), nameof(IsEmpty), nameof(ShowStatusLine), nameof(HasNotice), nameof(EmptyPose), nameof(EmptyTitle), nameof(EmptyText) })
            this.RaisePropertyChanged(name);
    }

    private readonly Sentrychan.UI.Services.ReleaseCovers? _covers;
    private CancellationTokenSource? _coversCts;

    /// <summary>Pictures for the rows just listed; those for the list before stop being looked for.</summary>
    private void FindCovers(IEnumerable<ReleaseResultRowVm> rows)
    {
        _coversCts?.Cancel();
        _coversCts = new CancellationTokenSource();
        if (_covers != null) _ = _covers.FindAsync(rows.ToList(), SecretMode, _coversCts.Token);
    }

    private int _trendingTurn;
    private CancellationTokenSource? _searchCts;

    public ReactiveCommand<Unit, Unit> SearchCommand { get; }
    public ReactiveCommand<ReleaseResultRowVm, Unit> DownloadResultCommand { get; }
    public ReactiveCommand<Unit, Unit> ChangeDownloadMethodCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowTrendingCommand { get; }
    public ReactiveCommand<Unit, Unit> FillGapsForMatchCommand { get; }

    private readonly Sentrychan.UI.Services.IThemeService? _themeService;
    private bool SecretMode => _themeService?.IsSecretMode ?? false;

    public DownloadHubViewModel(
        IReleaseProviders releases,
        IDownloadPickerService picker,
        IDbContextFactory<Sentrychan.Core.Data.AppDbContext> dbFactory,
        IDownloadBackendRouter? backendRouter = null,
        Sentrychan.UI.Services.IThemeService? themeService = null,
        Sentrychan.UI.Services.ReleaseCovers? covers = null)
    {
        _covers = covers;
        _releases = releases;
        _picker = picker;
        _dbFactory = dbFactory;
        _backendRouter = backendRouter;
        _themeService = themeService;

        SearchCommand = ReactiveCommand.CreateFromTask(ExecuteSearchAsync);
        DownloadResultCommand = ReactiveCommand.CreateFromTask<ReleaseResultRowVm>(ExecuteDownloadResultAsync);

        ChangeDownloadMethodCommand = ReactiveCommand.CreateFromTask(async ct =>
        {
            await _picker.ClearRememberedChoiceAsync(DownloadContext.Hub, ct);
            await _picker.PickBackendAsync(DownloadContext.Hub, ct);
        });

        ShowTrendingCommand = ReactiveCommand.Create(() =>
        {
            IsShowingTrending = true;
            SearchResults.Clear();
            LibraryMatchTitle = string.Empty;
            StatusMessage = string.Empty;
            FindCovers(TrendingResults.Where(r => r.CoverUrl == null));
        });

        FillGapsForMatchCommand = ReactiveCommand.Create(() =>
        {
            // Navigate to the matched series detail — delegate to MainWindowViewModel
            if (Avalonia.Application.Current?.ApplicationLifetime is
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow?.DataContext is MainWindowViewModel mvm)
            {
                // Trigger fill gaps via the series ID
                mvm.OpenSeriesDetailByIdCommand?.Execute(_libraryMatchSeriesId).Subscribe();
            }
        });

        SearchResults.CollectionChanged += (_, _) => RaiseState();
        TrendingResults.CollectionChanged += (_, _) => RaiseState();
        this.WhenAnyValue(x => x.IsSearching, x => x.IsLoadingTrending, x => x.IsShowingTrending, x => x.StatusMessage, x => x.LibraryMatchTitle).Subscribe(_ => RaiseState());

        // Load trending in background — don't block UI
        _ = LoadTrendingAsync(CancellationToken.None);
    }

    /// <summary>Opening the page keeps what was found last time; without anything found, the popular list is refreshed.</summary>
    public void Visit()
    {
        if (IsShowingTrending) _ = LoadTrendingAsync(CancellationToken.None);
    }

    /// <summary>Secret mode was switched: starts over for the mode it is in now.</summary>
    public void RefreshForMode()
    {
        // Everything found for the other mode goes at once, what was typed included; a search still
        // running mustn't bring it back.
        _searchCts?.Cancel();
        _coversCts?.Cancel();
        IsShowingTrending = true;
        SearchResults.Clear();
        TrendingResults.Clear();
        SearchQuery = string.Empty;
        LibraryMatchTitle = string.Empty;
        StatusMessage = string.Empty;
        _ = LoadTrendingAsync(CancellationToken.None);
    }

    private async Task LoadTrendingAsync(CancellationToken ct)
    {
        this.RaisePropertyChanged(nameof(HasSearchProvider));
        if (!HasSearchProvider)
        {
            StatusMessage = NoProviderMessage;
            return;
        }
        // Said before the source packs were loaded; the results below would contradict it.
        if (StatusMessage == NoProviderMessage) StatusMessage = string.Empty;

        var turn = ++_trendingTurn;
        IsLoadingTrending = true;
        try
        {
            // An empty query returns the provider's newest releases, sorted here by seeders.
            var results = await _releases.SearchAsync(string.Empty, quality: null, secretMode: SecretMode, ct: ct);
            var top = results.OrderByDescending(r => r.Seeders).Take(40);

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (turn != _trendingTurn) return; // asked for the other mode
                TrendingResults.Clear();
                foreach (var r in top)
                    TrendingResults.Add(new ReleaseResultRowVm(r, DownloadResultCommand));
                if (IsShowingTrending) FindCovers(TrendingResults);
            });
        }
        catch
        {
            // Trending is best-effort; silently ignore failures
        }
        finally
        {
            if (turn == _trendingTurn) IsLoadingTrending = false;
        }
    }

    private async Task ExecuteSearchAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(SearchQuery)) return;

        if (!HasSearchProvider)
        {
            IsShowingTrending = false;
            SearchResults.Clear();
            StatusMessage = NoProviderMessage;
            return;
        }

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var linkedCt = CancellationTokenSource.CreateLinkedTokenSource(ct, _searchCts.Token).Token;

        IsSearching = true;
        IsShowingTrending = false;
        StatusMessage = string.Empty;
        SearchResults.Clear();
        LibraryMatchTitle = string.Empty;

        try
        {
            var results = await _releases.SearchAsync(SearchQuery, secretMode: SecretMode, ct: linkedCt);
            var sorted = results.OrderByDescending(r => r.Seeders).Take(50);

            foreach (var r in sorted)
                SearchResults.Add(new ReleaseResultRowVm(r, DownloadResultCommand));
            FindCovers(SearchResults);

            StatusMessage = results.Count == 0
                ? "No release matches that. Fewer words often find more."
                : $"{results.Count} results";

            // Check if search query matches a library series
            await CheckLibraryMatchAsync(SearchQuery, linkedCt);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusMessage = $"The search didn't work: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
        }
    }

    private async Task CheckLibraryMatchAsync(string query, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var rows = await db.Series.AsNoTracking().ToListAsync(ct);
            var series = Sentrychan.Core.Library.ShowSearch.Find(rows, query);

            if (series != null)
            {
                LibraryMatchTitle = series.Title;
                _libraryMatchSeriesId = series.Id;
            }
        }
        catch { }
    }

    private async Task ExecuteDownloadResultAsync(ReleaseResultRowVm row, CancellationToken ct)
    {
        var rawResult = row.GetUnderlyingResult();

        string downloadUrl = !string.IsNullOrEmpty(rawResult.MagnetLink)
            ? rawResult.MagnetLink
            : rawResult.TorrentUrl;

        if (string.IsNullOrEmpty(downloadUrl))
        {
            StatusMessage = "No download link available for this result.";
            return;
        }

        // Same duplicate rule as every other download path (this one adds the job itself).
        var queue = App.Services?.GetService(typeof(Sentrychan.Core.Services.DownloadQueueManager)) as Sentrychan.Core.Services.DownloadQueueManager;
        var duplicate = queue == null ? null
            : await queue.FindDuplicateAsync(downloadUrl, 0, 0, rawResult.Title, rawResult.Title, ct: ct);
        if (duplicate != null)
        {
            StatusMessage = $"Not downloading again — {duplicate}.";
            return;
        }

        var backend = await _picker.PickBackendAsync(DownloadContext.Hub, ct);
        if (backend == null) return;

        StatusMessage = $"Sending to {backend.Name}...";

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var envPath = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "DownloadPath", ct))?.Value ?? "";

            var safeName = string.Concat(rawResult.Title
                .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var savePath = string.IsNullOrEmpty(safeName)
                ? envPath
                : System.IO.Path.Combine(envPath, safeName);

            // Same rule as the download queue: secret-mode or adult-index downloads are private —
            // registered with the vault before the backend sees them, encrypted on arrival, and
            // never given a folder named after them.
            var vault = App.Services?.GetService(typeof(Sentrychan.Core.Vault.VaultService)) as Sentrychan.Core.Vault.VaultService;
            var secret = (App.Services?.GetService(typeof(ISecretModeService)) as ISecretModeService)?.IsSecretModeActive == true;
            var releases = App.Services?.GetService(typeof(IReleaseProviders)) as IReleaseProviders;
            var isPrivate = vault != null && (secret || releases?.IsAdultFeed(downloadUrl) == true);
            if (isPrivate)
            {
                await vault!.MarkPrivateAsync([downloadUrl, rawResult.Title], ct);
                savePath = envPath;
            }

            var handle = await backend.AddAsync(downloadUrl, savePath, rawResult.Title, ct);
            if (isPrivate && handle != null) await vault!.MarkPrivateAsync([handle], ct);
            if (handle != null && await db.DownloadJobs.AnyAsync(j => j.TorrentHash == handle &&
                    (j.Status == JobStatus.Downloading || j.Status == JobStatus.Pending), ct))
            {
                StatusMessage = "Not downloading again — that release is already downloading.";
            }
            else if (handle != null)
            {
                db.DownloadJobs.Add(new DownloadJob
                {
                    DownloadLink     = downloadUrl,
                    RssTitle         = isPrivate ? Sentrychan.Core.Vault.Privacy.Placeholder : rawResult.Title,
                    ExpectedFileName = rawResult.Title,
                    Backend          = Enum.TryParse<DownloadBackend>(backend.BackendType, true, out var b)
                                        ? b : DownloadBackend.FDM,
                    TorrentHash      = handle,
                    CreatedAt        = DateTime.UtcNow,
                    Status           = JobStatus.Downloading
                });
                await db.SaveChangesAsync(ct);
                row.MarkDownloaded();
                StatusMessage = $"Enqueued: {rawResult.Title}";
            }
            else
            {
                StatusMessage = $"Download failed via {backend.Name}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Download failed: {ex.Message}";
        }
    }
}
