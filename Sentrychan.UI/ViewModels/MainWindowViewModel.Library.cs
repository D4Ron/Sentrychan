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

// The library shelf: its sections, search, watched state, scans, and what a card's menu does.
public partial class MainWindowViewModel
{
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

    private static string MapStatus(string? offlineStatus) => offlineStatus switch
    {
        "ONGOING"  => "Currently Airing",
        "UPCOMING" => "Not yet aired",
        "FINISHED" => "Finished Airing",
        _          => offlineStatus ?? string.Empty
    };

    /// <summary>From Airing Today: what's known about a show there, opened for reading and adding.</summary>
    public Task ShowAnimePreviewAsync(int malId, string title, string posterUrl, int? episodes, string status, int? year, string pageUrl) =>
        AddShowAsync(new Sentrychan.Core.Models.Api.AnimeResult
        {
            MalId = malId, Title = title, Episodes = episodes, Status = status, Year = year,
            Images = new() { Jpg = new() { LargeImageUrl = posterUrl } },
        }, pageUrl: pageUrl);

    /// <summary>A show from Seasonal: its page when it's in the library, else what it is and the way to add it.</summary>
    public async Task OpenShowAsync(Sentrychan.Core.Models.Api.AnimeResult show)
    {
        if (show.MalId > 0 && _allSeries.FirstOrDefault(s => s.MalId == show.MalId) is { } mine) await OpenSeriesDetailsAsync(mine, onSeason: true);
        else await AddShowAsync(show, show.IsAdult);
    }

    /// <summary>
    /// Shows a show and lets it be added. True when it's in the library afterwards. One that couldn't be
    /// identified goes to the search with its name, so the right one is picked instead of guessed.
    /// </summary>
    public async Task<bool> AddShowAsync(Sentrychan.Core.Models.Api.AnimeResult show, bool isPrivate = false, string pageUrl = "")
    {
        if (GetMainWindow() is not { } owner || _seriesService == null) return false;
        if (show.MalId <= 0 && show.Relations.Count == 0 && show.Aired == null)
        {
            // Private releases are in no database worth searching: they get an entry of the user's own.
            if (!isPrivate || _dbContextFactory == null) { await OpenAddSeriesAsync(show.Title); return false; }
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            var own = await Sentrychan.Core.Library.OwnTorrents.CreateEntryAsync(db, show.Title, isFilm: false, isPrivate: true);
            if (string.IsNullOrEmpty(own.PosterPath)) { own.PosterPath = show.LargeImageUrl; await db.SaveChangesAsync(); }
            AddSeriesToLibrary(own);
            return true;
        }

        var vm = new AnimePreviewViewModel(show, _seriesService, _dbContextFactory, _allSeries, isPrivate, pageUrl);
        if (_apiService != null) _ = vm.LoadAsync(_apiService);
        await new Sentrychan.UI.Views.Dialogs.AnimePreviewDialog(vm).ShowDialog(owner);
        if (vm.Added != null) AddSeriesToLibrary(vm.Added);
        return vm.InLibrary;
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
        }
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
        // Its downloads go first: their records are removed with the show, and the torrents would run on
        // with nothing left to say whose they are.
        if (_downloadQueue != null && _dbContextFactory != null)
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            var open = db.DownloadJobs.Where(j => j.SeriesId == series.Id
                && (j.Status == Sentrychan.Core.Models.JobStatus.Pending || j.Status == Sentrychan.Core.Models.JobStatus.Downloading)).Select(j => j.Id).ToList();
            if (open.Count > 0) await _downloadQueue.RemoveAsync(open);
        }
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
}
