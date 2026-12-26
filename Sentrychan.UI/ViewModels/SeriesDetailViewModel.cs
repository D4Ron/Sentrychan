using ReactiveUI;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Models.Api;
using Sentrychan.Core.Data;
using Sentrychan.Core.Library;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Sentrychan.UI.Services;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

public enum ShowPage { Show, Season, Folder }

/// <summary>A poster on the show page, like Jellyfin's: one of its seasons, or a folder of its other files.</summary>
public sealed class SeasonCardVm : ViewModelBase
{
    private readonly string? _showPoster;

    public SeasonCardVm(ShowSeasonItem item, bool selected, string? showPoster)
    {
        Item = item;
        _isSelected = selected;
        _showPoster = showPoster;
    }

    public ShowSeasonItem Item { get; }
    public string Label => Item.Label;
    public bool IsSide => Item.Kind != ShowSeasonKind.Season;

    public string? Poster =>
        (Item.Row?.PosterPath is { Length: > 0 } own ? own : Item.Entry?.PictureUrl) is { Length: > 0 } art ? art : _showPoster;

    /// <summary>Seasons you have stand out; the ones only known of, and folders of odds and ends, recede.</summary>
    public double PosterOpacity => IsSide ? 0.28 : Item.Row == null && Item.FilesOnDisk == 0 ? 0.42 : 1;

    /// <summary>"2016 · 25 episodes", "4 files".</summary>
    public string Sub
    {
        get
        {
            if (IsSide) return Item.FilesOnDisk == 1 ? "1 file" : $"{Item.FilesOnDisk} files";
            var year = Item.Entry?.Year ?? Item.Row?.Year;
            var episodes = Item.Row?.TotalEpisodes ?? Item.Entry?.Episodes;
            return string.Join(" · ", new[]
            {
                year?.ToString(),
                episodes is { } n ? (n == 1 ? "1 episode" : $"{n} episodes") : null,
            }.Where(p => p != null));
        }
    }

    /// <summary>Where it stands, when that isn't plain: "Not added", "Airing", "Not followed", "4 on disk".</summary>
    public string Detail
    {
        get
        {
            if (IsSide) return string.Empty;
            if (Item.Row is { } row)
            {
                if (row.MonitoringState != MonitoringState.Active) return "Not followed";
                return Sentrychan.Core.Services.AiringStatusNormalizer.Normalize(row.AiringStatus)
                    == Sentrychan.Core.Services.AiringStatusNormalizer.Airing ? "Airing" : string.Empty;
            }
            if (Item.FilesOnDisk > 0) return $"{Item.FilesOnDisk} on disk";
            return Item.Entry?.Status == "UPCOMING" ? "Upcoming" : "Not added";
        }
    }

    public bool HasDetail => Detail.Length > 0;

    /// <summary>What has been watched of it.</summary>
    public WatchState Watched { get; init; } = WatchState.None;

    private int? Left => Item.Row is { TotalEpisodes: > 0 and var total } ? Watched.Left(total) : null;

    /// <summary>All caught up: the check mark on the poster.</summary>
    public bool IsFinished => Left <= 0;

    /// <summary>Episodes still to go, on the poster's corner.</summary>
    public string? LeftText => Left is > 0 and var left ? left.ToString() : null;
    public bool HasLeft => Left > 0;

    public double Progress => Item.Row is { TotalEpisodes: > 0 and var total } ? 100.0 * (total - Watched.Left(total)) / total : 0;
    public bool HasProgress => Progress is > 0 and < 100;

    public bool CanAdd => Item.Row == null && Item.Entry != null;

    public string Tip => CanAdd
        ? "Adds this season to the show without following it. Nothing downloads until you switch monitoring on."
        : Item.Label;

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => this.RaiseAndSetIfChanged(ref _isSelected, value); }
}

public sealed record ShowFileVm(string Name, string FilePath, string Size);

public partial class SeriesDetailViewModel : ViewModelBase
{
    private readonly ISeriesService _seriesService;
    private readonly IAnimeApiService _animeApiService;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ITitleAliasService _titleAliasService;
    private readonly IRssMonitorService _rssMonitorService;
    private readonly IVideoFileLocator _fileLocator;

    private Series _series;
    public Series Series
    {
        get => _series;
        set 
        {
            this.RaiseAndSetIfChanged(ref _series, value);
            this.RaisePropertyChanged(nameof(CurrentEpisode));
            this.RaisePropertyChanged(nameof(TotalEpisodesDisplay));
            this.RaisePropertyChanged(nameof(SeparateParts));
            this.RaisePropertyChanged(nameof(HasParts));
        }
    }

    // Per-series exceptions to the library naming template; saved as soon as they change.
    public bool TidyExcluded
    {
        get => Series.TidyExcluded;
        set
        {
            if (Series.TidyExcluded == value) return;
            Series.TidyExcluded = value;
            this.RaisePropertyChanged();
            _ = SaveLibraryOptionsAsync();
        }
    }

    public bool SeparateParts
    {
        get => Series.SeparateParts;
        set
        {
            if (Series.SeparateParts == value) return;
            Series.SeparateParts = value;
            this.RaisePropertyChanged();
            _ = SaveLibraryOptionsAsync();
        }
    }

    /// <summary>Only a show whose parts/cours share a season has anything to keep apart.</summary>
    public bool HasParts => SeasonLayout.Resolver is { IsReady: true } r && Series is { MalId: > 0 } s
        && SeasonLayout.Place(r, s.MalId, s.Title, false) != SeasonLayout.Place(r, s.MalId, s.Title, true);

    public bool KeepFileNames
    {
        get => Series.KeepFileNames;
        set
        {
            if (Series.KeepFileNames == value) return;
            Series.KeepFileNames = value;
            this.RaisePropertyChanged();
            _ = SaveLibraryOptionsAsync();
        }
    }

    private async Task SaveLibraryOptionsAsync()
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            await db.Series.Where(s => s.Id == Series.Id).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.TidyExcluded, Series.TidyExcluded)
                .SetProperty(s => s.KeepFileNames, Series.KeepFileNames)
                .SetProperty(s => s.SeparateParts, Series.SeparateParts));
        }
        catch (Exception ex) { Console.WriteLine($"[SeriesDetail] library options not saved: {ex.Message}"); }
    }

    // This show's own release-group rule; saved as soon as it changes. Empty/"Use my setting"
    // follows Settings → General.
    public const string GroupModeDefault = "Use my setting";
    public string[] GroupModeOptions { get; } =
        [GroupModeDefault, SettingsViewModel.GroupModePrefer, SettingsViewModel.GroupModeOnly, SettingsViewModel.GroupModeAny];

    public string GroupMode
    {
        get => string.IsNullOrWhiteSpace(Series.GroupMode)
            ? GroupModeDefault
            : SettingsViewModel.GroupModeLabel(Sentrychan.Core.Services.ReleaseGroupPolicy.ParseMode(Series.GroupMode));
        set
        {
            var stored = value == GroupModeDefault || string.IsNullOrEmpty(value)
                ? null
                : SettingsViewModel.GroupModeFromLabel(value).ToString();
            if (Series.GroupMode == stored) return;
            Series.GroupMode = stored;
            this.RaisePropertyChanged();
            _ = SaveGroupRuleAsync();
        }
    }

    public string SeriesGroups
    {
        get => Series.PreferredGroups ?? string.Empty;
        set
        {
            var stored = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (Series.PreferredGroups == stored) return;
            Series.PreferredGroups = stored;
            this.RaisePropertyChanged();
            _ = SaveGroupRuleAsync();
        }
    }

    private async Task SaveGroupRuleAsync()
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            await db.Series.Where(s => s.Id == Series.Id).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.GroupMode, Series.GroupMode)
                .SetProperty(s => s.PreferredGroups, Series.PreferredGroups));
        }
        catch (Exception ex) { Console.WriteLine($"[SeriesDetail] release-group rule not saved: {ex.Message}"); }
    }

    /// <summary>
    /// The number groups give this season's episode 1, as the user typed it (Series.EpisodeNumberOffset + 1);
    /// empty works it out from the season chain.
    /// </summary>
    public string EpisodeOneNumber
    {
        get => Series.EpisodeNumberOffset is { } offset ? (offset + 1).ToString() : string.Empty;
        set
        {
            int? offset = int.TryParse(value?.Trim().TrimStart('#'), out var n) && n >= 1 ? n - 1 : null;
            if (Series.EpisodeNumberOffset == offset) return;
            Series.EpisodeNumberOffset = offset;
            this.RaisePropertyChanged();
            _ = SaveNumberingAsync();
        }
    }

    /// <summary>What an empty box means for this show.</summary>
    public string EpisodeOneWatermark => _automaticFirst is { } first ? $"{first} (worked out)" : "1 (same as here)";

    private async Task SaveNumberingAsync()
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            await db.Series.Where(s => s.Id == Series.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.EpisodeNumberOffset, Series.EpisodeNumberOffset));
            BuildFamilyLine();
            await BuildEpisodeGridAsync(Series, DownloadHistory.ToList(), CancellationToken.None);
        }
        catch (Exception ex) { Console.WriteLine($"[SeriesDetail] numbering not saved: {ex.Message}"); }
    }

    /// <summary>Opens another season of this show; set by the main window.</summary>
    public Func<Series, Task>? OpenSeason { get; init; }

    /// <summary>The dialog for the user's own torrents, with this show chosen.</summary>
    public Func<Series, Task>? AddOwn { get; init; }

    /// <summary>Takes an episode to the watch party page.</summary>
    public Func<Series, int, Task>? WatchTogether { get; init; }

    private ObservableCollection<SeasonCardVm> _seasonTabs = new();
    /// <summary>The show's seasons and side folders, this season's selected.</summary>
    public ObservableCollection<SeasonCardVm> SeasonTabs
    {
        get => _seasonTabs;
        private set
        {
            this.RaiseAndSetIfChanged(ref _seasonTabs, value);
            this.RaisePropertyChanged(nameof(HasSeasonTabs));
            this.RaisePropertyChanged(nameof(HasOtherSeasons));
            this.RaisePropertyChanged(nameof(ShowInBreadcrumb));
            RaiseHero();
        }
    }
    public bool HasSeasonTabs => SeasonTabs.Count > 1;

    /// <summary>Removing this season leaves the show: worth offering beside the card's "remove everything".</summary>
    public bool HasOtherSeasons => SeasonTabs.Count(t => t.Item.Row != null) > 1;
    public string ShowTitle => LibraryShows.ShowTitle(Series.Title);

    private ShowPage _page = ShowPage.Season;
    /// <summary>The show and its seasons, one season, or a folder with files but no episodes of its own.</summary>
    public ShowPage Page
    {
        get => _page;
        private set
        {
            this.RaiseAndSetIfChanged(ref _page, value);
            this.RaisePropertyChanged(nameof(IsShowView));
            this.RaisePropertyChanged(nameof(IsSeasonView));
            this.RaisePropertyChanged(nameof(IsFolderView));
            this.RaisePropertyChanged(nameof(ShowInBreadcrumb));
            RaiseHero();
            MakeStills();
        }
    }
    public bool IsShowView => Page == ShowPage.Show;
    public bool IsSeasonView => Page == ShowPage.Season;
    public bool IsFolderView => Page == ShowPage.Folder;

    /// <summary>Open on the show rather than this season, for a show with seasons to pick from.</summary>
    public bool OpenShowFirst { init { if (value) _page = ShowPage.Show; } }

    public bool ShowInBreadcrumb => !IsShowView && HasSeasonTabs;

    private AnimeResult? _showMetadata;
    /// <summary>The first season's details: a show's page shouldn't open on a later season's story.</summary>
    private AnimeResult? ShowMetadata
    {
        get => _showMetadata;
        set { _showMetadata = value; RaiseHero(); }
    }

    private AnimeResult? HeroDetails => IsShowView ? ShowMetadata ?? Metadata : Metadata;

    private SeasonCardVm? MyCard => SeasonTabs.FirstOrDefault(t => t.Item.Row?.Id == Series.Id);
    private string? ShowPoster => SeasonTabs.FirstOrDefault(t => !t.IsSide)?.Poster;

    public string HeroTitle => Page switch
    {
        ShowPage.Show => ShowTitle,
        ShowPage.Folder => FolderTitle,
        _ => HasSeasonTabs ? MyCard?.Label ?? Series.Title : Series.Title,
    };

    /// <summary>The page's place in the breadcrumb.</summary>
    public string PageLabel => IsShowView || !HasSeasonTabs ? (IsShowView ? ShowTitle : Series.Title) : HeroTitle;

    public string? HeroEyebrow => !IsShowView && HasSeasonTabs ? ShowTitle : null;
    public bool HasEyebrow => HeroEyebrow != null;
    public string? HeroPoster => IsSeasonView ? (Series.PosterPath is { Length: > 0 } own ? own : ShowPoster) : ShowPoster ?? Series.PosterPath;
    public string? HeroSynopsis => IsFolderView ? null : CleanSynopsis(HeroDetails?.Synopsis);

    public bool HasFamilyLine => IsSeasonView && !string.IsNullOrEmpty(FamilyLine);
    public bool ShowRecommendations => !IsFolderView && Recommendations.Count > 0;

    private static readonly System.Text.RegularExpressions.Regex SynopsisCredit = new(
        @"\s*(?:[\(\[](?:Source|Written by)\b|\n\s*Notes?:)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// The story alone: synopses go on to a credit ("(Source: Crunchyroll)") and notes about the
    /// release, which the hero has no room for.
    /// </summary>
    public static string? CleanSynopsis(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var credit = SynopsisCredit.Match(text);
        var story = credit is { Success: true, Index: > 0 } ? text[..credit.Index] : text;
        return System.Text.RegularExpressions.Regex.Replace(story, @"\s*\n\s*\n\s*", "\n").Trim();
    }

    public string? BannerUrl => (HeroDetails ?? ShowMetadata)?.BannerUrl ?? ShowMetadata?.BannerUrl;
    public bool HasBanner => BannerUrl != null;
    public bool NoBanner => BannerUrl == null;

    public IReadOnlyList<string> HeroGenres => IsFolderView ? [] : (HeroDetails?.Genres ?? []).Select(g => g.Name).Take(6).ToList();

    /// <summary>"2016 – 2026 · 4 seasons · Finished · ★ 8.2", "2026 · 19 episodes · Finished".</summary>
    public string HeroMeta
    {
        get
        {
            var parts = new List<string?>();
            if (IsFolderView)
                parts.Add(FolderFiles.Count == 1 ? "1 file" : $"{FolderFiles.Count} files");
            else if (IsShowView)
            {
                var seasons = SeasonTabs.Where(t => !t.IsSide).ToList();
                var years = seasons.Select(t => t.Item.Entry?.Year ?? t.Item.Row?.Year).OfType<int>().ToList();
                if (years.Count > 0) parts.Add(years.Min() == years.Max() ? years.Min().ToString() : $"{years.Min()} – {years.Max()}");
                var count = seasons.Select(t => t.Item.Season).Distinct().Count();
                parts.Add(count == 1 ? "1 season" : $"{count} seasons");
                parts.Add(seasons.Any(t => t.Detail == "Airing" || t.Item.Entry?.Status == "ONGOING") ? "Airing" : null);
            }
            else
            {
                parts.Add((Series.Year ?? Metadata?.Year)?.ToString());
                parts.Add(Series.TotalEpisodes is { } n ? (n == 1 ? "1 episode" : $"{n} episodes") : null);
                parts.Add(Sentrychan.Core.Services.AiringStatusNormalizer.Normalize(Series.AiringStatus) switch
                {
                    Sentrychan.Core.Services.AiringStatusNormalizer.Airing => "Airing",
                    Sentrychan.Core.Services.AiringStatusNormalizer.Finished => "Finished",
                    Sentrychan.Core.Services.AiringStatusNormalizer.NotYetAired => "Upcoming",
                    _ => null,
                });
            }
            if (!IsFolderView && HeroDetails?.Score is > 0 and var score) parts.Add($"★ {score:F1}");
            return string.Join("  ·  ", parts.Where(p => !string.IsNullOrEmpty(p)));
        }
    }

    private WatchPlace? _place;

    /// <summary>The episode the main button is about, when it's one of this page's and its file isn't here.</summary>
    private EpisodeStatusVm? NotHereYet =>
        _filesKnown && (_place == null ? !IsShowView : _place.Season.Id == Series.Id)
            ? EpisodeGrid.FirstOrDefault(t => t.EpisodeNumber == (_place?.Episode ?? 1) && t.Status is EpisodeStatus.Missing or EpisodeStatus.Pending)
            : null;
    private bool _filesKnown;

    /// <summary>"Continue season 2, episode 8": the page's main button plays where you are, or fetches it.</summary>
    public string ContinueText
    {
        get
        {
            if (NotHereYet is { } missing)
                return missing.Status == EpisodeStatus.Pending ? $"Episode {missing.EpisodeNumber} is on its way" : $"Look for episode {missing.EpisodeNumber}";
            if (_place is not { } at) return IsShowView ? $"Go to {MyCard?.Label ?? "this season"}" : "Play episode 1";
            var season = HasSeasonTabs && (IsShowView || at.Season.Id != Series.Id)
                ? SeasonTabs.FirstOrDefault(t => t.Item.Row?.Id == at.Season.Id)?.Label is { } label ? $"{label.ToLowerInvariant()}, " : "" : "";
            return $"{(at.IsStarted ? "Continue" : "Play")} {season}episode {at.Episode}";
        }
    }

    /// <summary>"You're at episode 8 of 12." Says what's known, and nothing about what was downloaded.</summary>
    public string PlaceText
    {
        get
        {
            var total = Series.TotalEpisodes;
            if (_state.Seen.Count == 0 && _state.Started == null) return "Not started yet.";
            if (_state.Next(total) is not { } next) return "You've watched all of it.";
            var of = total is > 0 ? $" of {total}" : "";
            return _state.Started == next ? $"You stopped in the middle of episode {next}{of}." : $"Next up is episode {next}{of}.";
        }
    }

    private WatchState _state = WatchState.None;

    private void RaiseHero()
    {
        foreach (var name in new[]
                 {
                     nameof(HeroTitle), nameof(PageLabel), nameof(HeroEyebrow), nameof(HasEyebrow), nameof(HeroPoster), nameof(HeroSynopsis),
                     nameof(BannerUrl), nameof(HasBanner), nameof(NoBanner), nameof(HeroGenres), nameof(HeroMeta), nameof(ContinueText), nameof(PlaceText), nameof(CanContinue),
                     nameof(HasFamilyLine), nameof(ShowRecommendations),
                 })
            this.RaisePropertyChanged(name);
    }

    private string _folderTitle = string.Empty;
    public string FolderTitle { get => _folderTitle; private set => this.RaiseAndSetIfChanged(ref _folderTitle, value); }

    private ObservableCollection<ShowFileVm> _folderFiles = new();
    public ObservableCollection<ShowFileVm> FolderFiles { get => _folderFiles; private set => this.RaiseAndSetIfChanged(ref _folderFiles, value); }

    public int CurrentEpisode => Series.LastEpisodeNumber;
    /// <summary>" (#18)": the current episode's number counted straight through, when the show has one.</summary>
    public string CurrentAbsoluteText => _absoluteOffset is { } offset && Series.LastEpisodeNumber > 0 ? $" (#{offset + Series.LastEpisodeNumber})" : string.Empty;
    public string TotalEpisodesDisplay => Series?.TotalEpisodes?.ToString() ?? "?";

    private AnimeResult? _metadata;
    public AnimeResult? Metadata
    {
        get => _metadata;
        set
        {
            this.RaiseAndSetIfChanged(ref _metadata, value);
            RaiseHero();
        }
    }

    public ObservableCollection<AnimeResult> Recommendations { get; } = new();
    public ObservableCollection<WatchHistoryEntry> WatchHistory { get; } = new();
    public ObservableCollection<DownloadJob> DownloadHistory { get; } = new();
    public ObservableCollection<TitleAlias> Aliases { get; } = new();

    private ObservableCollection<EpisodeStatusVm> _episodeGrid = new();
    /// <summary>Replaced whole once built: adding 170 tiles one by one laid the page out 170 times.</summary>
    public ObservableCollection<EpisodeStatusVm> EpisodeGrid { get => _episodeGrid; private set => this.RaiseAndSetIfChanged(ref _episodeGrid, value); }

    // Long histories show their latest entries; the rest one click away.
    private const int HistoryShown = 8;
    private bool _showAllHistory;
    public bool ShowAllHistory
    {
        get => _showAllHistory;
        set
        {
            this.RaiseAndSetIfChanged(ref _showAllHistory, value);
            this.RaisePropertyChanged(nameof(WatchHistoryShown));
            this.RaisePropertyChanged(nameof(DownloadHistoryShown));
        }
    }
    public IEnumerable<WatchHistoryEntry> WatchHistoryShown => ShowAllHistory ? WatchHistory : WatchHistory.Take(HistoryShown);
    public IEnumerable<DownloadJob> DownloadHistoryShown => ShowAllHistory ? DownloadHistory : DownloadHistory.Take(HistoryShown);
    public bool HasMoreHistory => !ShowAllHistory && (WatchHistory.Count > HistoryShown || DownloadHistory.Count > HistoryShown);
    public string ShowAllHistoryText => $"Show all ({WatchHistory.Count} watched, {DownloadHistory.Count} downloads)";

    private bool _isLoading;
    /// <summary>Only while the page's own data loads — a fraction of a second.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        set => this.RaiseAndSetIfChanged(ref _isLoading, value);
    }

    private string? _detailsStatus;
    /// <summary>Shown where the synopsis goes while details load from MyAnimeList, or when they can't.</summary>
    public string? DetailsStatus { get => _detailsStatus; private set => this.RaiseAndSetIfChanged(ref _detailsStatus, value); }

    /// <summary>
    /// Where this season sits in its show, and the numbers groups counting straight through give it:
    /// "Season 3 of Jujutsu Kaisen · #48–59 counted straight through". Empty for a single season.
    /// </summary>
    public string? FamilyLine { get; private set; }

    public string QualityPreferenceChoice
    {
        get => string.IsNullOrEmpty(Series.QualityPreference) ? "Any" : Series.QualityPreference;
        set
        {
            Series.QualityPreference = value == "Any" ? null : value;
            this.RaisePropertyChanged();
            _ = SaveQualityAsync();
        }
    }
    public string[] QualityOptions { get; } = ["Any", "1080p", "720p", "480p"];

    private async Task SaveQualityAsync()
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            await db.Series.Where(s => s.Id == Series.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.QualityPreference, Series.QualityPreference));
        }
        catch (Exception ex) { Console.WriteLine($"[SeriesDetail] quality not saved: {ex.Message}"); }
    }

    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleMonitoringCommand { get; }
    public ReactiveCommand<string, Unit> AddAliasCommand { get; }
    public ReactiveCommand<TitleAlias, Unit> RemoveAliasCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshMetadataCommand { get; }

    public SeriesDetailViewModel(
        Series series,
        ISeriesService seriesService,
        IAnimeApiService animeApiService,
        IDbContextFactory<AppDbContext> dbFactory,
        ITitleAliasService titleAliasService,
        IRssMonitorService rssMonitorService,
        IVideoFileLocator fileLocator)
    {
        _series = series;
        _seriesService = seriesService;
        _animeApiService = animeApiService;
        _dbFactory = dbFactory;
        _titleAliasService = titleAliasService;
        _rssMonitorService = rssMonitorService;
        _fileLocator = fileLocator;

        BackCommand = ReactiveCommand.Create(() => 
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.SetCurrentView(AppView.Library);
            }
        });

        ToggleMonitoringCommand = ReactiveCommand.CreateFromTask(async ct => 
        {
            Series.MonitoringState = Series.MonitoringState == MonitoringState.Active ? MonitoringState.Paused : MonitoringState.Active;
            using var db = await _dbFactory.CreateDbContextAsync(ct);
            db.Series.Update(Series);
            await db.SaveChangesAsync(ct);
            this.RaisePropertyChanged(nameof(Series));
            await LoadSeasonTabsAsync(ct);
        });

        AddAliasCommand = ReactiveCommand.CreateFromTask<string>(async (alias, ct) => 
        {
            if (string.IsNullOrWhiteSpace(alias)) return;
            await _titleAliasService.AddAliasAsync(Series.Id, alias, ct);
            await LoadAliasesAsync(ct);
        });

        RemoveAliasCommand = ReactiveCommand.CreateFromTask<TitleAlias>(async (alias, ct) => 
        {
            await _titleAliasService.RemoveAliasAsync(alias.Id, ct);
            await LoadAliasesAsync(ct);
        });

        RefreshMetadataCommand = ReactiveCommand.CreateFromTask(async ct =>
        {
            await LoadMetadataAsync(ct);
            await RefreshSeriesInfoAsync(ct);
        });

        MarkEpisodeDownloadedCommand = ReactiveCommand.CreateFromTask<int>(MarkEpisodeDownloadedAsync);
        MarkEpisodeMissingCommand = ReactiveCommand.CreateFromTask<int>(MarkEpisodeMissingAsync);
        SetCurrentEpisodeCommand = ReactiveCommand.CreateFromTask<int>(SetCurrentEpisodeAsync);
        PlayEpisodeCommand = ReactiveCommand.CreateFromTask<int>(PlayEpisodeAsync);
        AddOwnCommand = ReactiveCommand.CreateFromTask(() => AddOwn?.Invoke(Series) ?? Task.CompletedTask);
        WatchTogetherCommand = ReactiveCommand.CreateFromTask<int>(ep => WatchTogether?.Invoke(Series, ep) ?? Task.CompletedTask);
        OpenSeasonTabCommand = ReactiveCommand.CreateFromTask<SeasonCardVm>(OpenSeasonTabAsync);
        ShowOverviewCommand = ReactiveCommand.Create(() => { Page = ShowPage.Show; });
        ContinueCommand = ReactiveCommand.CreateFromTask(ContinueAsync);
        SeenUpToCommand = ReactiveCommand.CreateFromTask<int>((ep, ct) => ChangeWatchedAsync(db => WatchProgress.SeenUpToAsync(db, Series.Id, ep, ct), ct));
        ToggleSeenCommand = ReactiveCommand.CreateFromTask<int>((ep, ct) => ChangeWatchedAsync(db => _state.Seen.Contains(ep)
            ? WatchProgress.NotSeenAsync(db, Series.Id, ep, ct) : WatchProgress.RecordAsync(db, Series.Id, ep, seen: true, ct: ct), ct));
        OpenEpisodeCommand = ReactiveCommand.CreateFromTask<int>(OpenEpisodeAsync);
        PlayFileCommand = ReactiveCommand.CreateFromTask<ShowFileVm>(PlayFileAsync);

        _ = InitializeAsync(CancellationToken.None);
    }

    /// <summary>
    /// The page's own data first — episodes, history, aliases, all local — then the details from
    /// MyAnimeList in the background. It used to wait for MyAnimeList (details, then recommendations)
    /// before even building the episode grid, behind a dark overlay: minutes when the API is slow or
    /// down, as it was on 2026-10-06.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        try
        {
            BuildFamilyLine();
            await Task.WhenAll(LoadWatchHistoryAsync(ct), LoadDownloadHistoryAsync(ct), LoadAliasesAsync(ct));
            await BuildEpisodeGridAsync(Series, DownloadHistory.ToList(), ct);
            await LoadSeasonTabsAsync(ct);
        }
        finally
        {
            IsLoading = false;
        }
        _ = LoadOnlineDetailsAsync(ct);
    }

    private async Task LoadSeasonTabsAsync(CancellationToken ct)
    {
        if (Series.Id == 0) return;   // a preview of something not in the library
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var rows = await db.Series.AsNoTracking().ToListAsync(ct);
            var library = (await db.AppConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Key == "LibraryPath", ct))?.Value;
            var series = Series;
            var items = await Task.Run(() => ShowLibrary.Seasons(series, rows, SeasonLayout.Resolver, library), ct);
            var showPoster = items.Where(i => i.Kind == ShowSeasonKind.Season)
                .Select(i => i.Row?.PosterPath is { Length: > 0 } own ? own : i.Entry?.PictureUrl).FirstOrDefault(p => !string.IsNullOrEmpty(p));
            var watched = await WatchProgress.LoadAsync(db, ct);
            _place = WatchProgress.PlaceIn(items.Select(i => i.Row).OfType<Series>().ToList(), watched);
            SeasonTabs = new ObservableCollection<SeasonCardVm>(items.Select(i => new SeasonCardVm(i, i.Row?.Id == series.Id, showPoster)
            {
                Watched = i.Row is { } row && watched.TryGetValue(row.Id, out var state) ? state : WatchState.None,
            }));
            RaiseHero();
            if (IsShowView && !HasSeasonTabs) Page = ShowPage.Season;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Console.WriteLine($"[SeriesDetail] seasons not listed: {ex.Message}"); }
    }

    /// <summary>The show's story and art come from its first season, whichever season this page was opened from.</summary>
    private async Task LoadShowDetailsAsync(CancellationToken ct)
    {
        var first = SeasonTabs.FirstOrDefault(t => !t.IsSide)?.Item;
        var malId = first?.Entry?.MalId ?? first?.Row?.MalId ?? 0;
        if (malId <= 0 || malId == Series.MalId) { ShowMetadata = Metadata; return; }
        await Task.Delay(400, ct);   // the API allows a few requests a second
        ShowMetadata = await _animeApiService.GetAnimeByIdAsync(malId, ct);
    }

    public ReactiveCommand<SeasonCardVm, Unit> OpenSeasonTabCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowOverviewCommand { get; }
    public ReactiveCommand<Unit, Unit> ContinueCommand { get; }
    public ReactiveCommand<int, Unit> SeenUpToCommand { get; }
    public ReactiveCommand<int, Unit> ToggleSeenCommand { get; }
    /// <summary>A click on a tile: plays the episode, or looks for it when it isn't here.</summary>
    public ReactiveCommand<int, Unit> OpenEpisodeCommand { get; }
    public Func<Series, int, Task>? LookForEpisode { get; init; }
    public bool CanContinue => Series.Id > 0 && !IsFolderView && (IsShowView || _state.Next(Series.TotalEpisodes) != null);
    public ReactiveCommand<ShowFileVm, Unit> PlayFileCommand { get; }

    public async Task OpenSeasonTabAsync(SeasonCardVm tab, CancellationToken ct)
    {
        var item = tab.Item;
        if (item.Row is { } row)
        {
            if (row.Id != Series.Id) { if (OpenSeason != null) await OpenSeason(row); return; }
            Page = ShowPage.Season;
            Select(tab);
            return;
        }

        if (item is { Entry: { } entry, Season: { } season })
        {
            var added = ShowLibrary.NewSeason(entry, season, Series);
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            db.Series.Add(added);
            await db.SaveChangesAsync(ct);
            if (OpenSeason != null) await OpenSeason(added);
            return;
        }

        var files = await Task.Run(() => item.Folders.SelectMany(ShowLibrary.VideosIn)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f => new ShowFileVm(System.IO.Path.GetFileName(f), f, Sentrychan.Core.Vault.VaultService.FormatSize(new System.IO.FileInfo(f).Length)))
            .ToList(), ct);
        FolderFiles = new ObservableCollection<ShowFileVm>(files);
        FolderTitle = item.Label;
        Page = ShowPage.Folder;
        Select(tab);
    }

    private void Select(SeasonCardVm tab)
    {
        foreach (var t in SeasonTabs) t.IsSelected = t == tab;
    }

    private async Task PlayFileAsync(ShowFileVm file, CancellationToken ct)
    {
        var playlist = FolderFiles.Select(f => new PlaybackItem(f.Name, FilePath: f.FilePath)).ToList();
        await PlayerLauncher.PlayAsync(playlist, FolderFiles.IndexOf(file));
    }

    private async Task LoadOnlineDetailsAsync(CancellationToken ct)
    {
        DetailsStatus = "Asking about this show…";
        try
        {
            await LoadMetadataAsync(ct);
            await LoadShowDetailsAsync(ct);
            DetailsStatus = Metadata == null ? "AniList and MyAnimeList aren't answering. The details come back when they do." : null;
            if (Metadata == null) return;
            await RefreshSeriesInfoAsync(ct);
            // Spaced from the details request: the API allows a few requests a second.
            await Task.Delay(400, ct);
            await LoadRecommendationsAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DetailsStatus = "Details couldn't be loaded: " + ex.Message;
        }
    }

    private void BuildFamilyLine()
    {
        string? line = null;
        _automaticFirst = null;
        if (App.Services?.GetService(typeof(ITitleResolverService)) is ITitleResolverService { IsReady: true } resolver)
        {
            var chain = resolver.GetSeasonChain(Series.MalId);
            var mine = chain.ToList().FindIndex(a => a.MalId == Series.MalId);
            if (chain.Count >= 2 && mine >= 0)
                line = $"Season {Sentrychan.Core.Services.ReleaseMatcher.SeasonsOf(chain)[mine]} of {chain[0].CanonicalTitle}";
            // What the chain says, whatever the user has set — the box's watermark.
            var automatic = new Series { MalId = Series.MalId, Title = Series.Title, TotalEpisodes = Series.TotalEpisodes };
            if (Sentrychan.Core.Services.ReleaseMatcher.AbsoluteForms(resolver, automatic, 1) is [var first, ..])
                _automaticFirst = first.Number;
        }

        _absoluteOffset = Series.EpisodeNumberOffset is { } user ? (user > 0 ? user : null) : _automaticFirst - 1;
        if (_absoluteOffset is { } offset)
        {
            var numbers = Series.TotalEpisodes is > 0 and var total ? $"#{offset + 1}–{offset + total}" : $"from #{offset + 1}";
            line = (line == null ? "" : line + " · ") + numbers + " counted straight through"
                   + (Series.EpisodeNumberOffset != null ? " (your setting)" : "");
        }
        FamilyLine = line;
        this.RaisePropertyChanged(nameof(FamilyLine));
        this.RaisePropertyChanged(nameof(HasFamilyLine));
        this.RaisePropertyChanged(nameof(EpisodeOneWatermark));
        this.RaisePropertyChanged(nameof(CurrentAbsoluteText));
    }

    private int? _absoluteOffset;
    private int? _automaticFirst;

    /// <summary>
    /// Brings this show's stored status and episode count up to date (the library pass does it twice
    /// a day; this page shouldn't show a "1 episode" placeholder in the meantime), and redraws what
    /// depends on them.
    /// </summary>
    private async Task RefreshSeriesInfoAsync(CancellationToken ct)
    {
        if (App.Services?.GetService(typeof(Sentrychan.Core.Services.AiringStatusRefreshService))
                is not Sentrychan.Core.Services.AiringStatusRefreshService refresher)
            return;
        try
        {
            var report = await refresher.RefreshAsync(ct, [Series.Id]);
            if (report.Refreshed + report.Corrected == 0) return;
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            if (await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == Series.Id, ct) is not { } fresh) return;
            Series.AiringStatus = fresh.AiringStatus;
            Series.TotalEpisodes = fresh.TotalEpisodes;
            Series.Year = fresh.Year;
            Series.MediaType = fresh.MediaType;
            this.RaisePropertyChanged(nameof(Series));
            this.RaisePropertyChanged(nameof(TotalEpisodesDisplay));
            BuildFamilyLine();
            await BuildEpisodeGridAsync(Series, DownloadHistory.ToList(), ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Console.WriteLine($"[SeriesDetail] show info not refreshed: {ex.Message}"); }
    }

    private async Task LoadMetadataAsync(CancellationToken ct)
    {
        Metadata = await _animeApiService.GetAnimeByIdAsync(Series.MalId, ct);
    }

    private async Task LoadWatchHistoryAsync(CancellationToken ct)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var history = await db.WatchHistory
            .Where(w => w.SeriesId == Series.Id && w.Source != WatchSource.Manual)
            .OrderByDescending(w => w.WatchedAt).ThenByDescending(w => w.EpisodeNumber)
            .ToListAsync(ct);
        
        WatchHistory.Clear();
        foreach (var entry in history) WatchHistory.Add(entry);
        RaiseHistory();
    }

    private void RaiseHistory()
    {
        this.RaisePropertyChanged(nameof(WatchHistoryShown));
        this.RaisePropertyChanged(nameof(DownloadHistoryShown));
        this.RaisePropertyChanged(nameof(HasMoreHistory));
        this.RaisePropertyChanged(nameof(ShowAllHistoryText));
    }

    public ReactiveCommand<Unit, Unit> ShowAllHistoryCommand => _showAllHistoryCommand ??=
        ReactiveCommand.Create(() => { ShowAllHistory = true; RaiseHistory(); });
    private ReactiveCommand<Unit, Unit>? _showAllHistoryCommand;

    private async Task LoadDownloadHistoryAsync(CancellationToken ct)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var downloads = await db.DownloadJobs
            .Where(j => j.SeriesId == Series.Id)
            .OrderByDescending(j => j.CreatedAt)
            .ToListAsync(ct);
        
        DownloadHistory.Clear();
        foreach (var job in downloads) DownloadHistory.Add(job);
        RaiseHistory();
    }

    private async Task LoadAliasesAsync(CancellationToken ct)
    {
        var aliases = await _titleAliasService.GetForSeriesAsync(Series.Id, ct);
        Aliases.Clear();
        foreach (var a in aliases) Aliases.Add(a);
    }

    private async Task LoadRecommendationsAsync(CancellationToken ct)
    {
        var recs = await _animeApiService.GetAnimeRecommendationsAsync(Series.MalId, ct);
        Recommendations.Clear();
        foreach (var r in recs.Take(6)) Recommendations.Add(r);
        this.RaisePropertyChanged(nameof(ShowRecommendations));
    }

    public ReactiveCommand<int, System.Reactive.Unit> MarkEpisodeDownloadedCommand { get; }
    public ReactiveCommand<int, System.Reactive.Unit> MarkEpisodeMissingCommand { get; }
    public ReactiveCommand<int, System.Reactive.Unit> SetCurrentEpisodeCommand { get; }
    public ReactiveCommand<int, System.Reactive.Unit> PlayEpisodeCommand { get; }
    public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> AddOwnCommand { get; private set; } = null!;
    public ReactiveCommand<int, System.Reactive.Unit> WatchTogetherCommand { get; private set; } = null!;

    private string? _playStatus;
    public string? PlayStatus { get => _playStatus; set => this.RaiseAndSetIfChanged(ref _playStatus, value); }

    /// <summary>
    /// Plays an episode, queueing every later episode that's on disk behind it so "next"
    /// carries on through the season.
    /// </summary>
    private async Task PlayEpisodeAsync(int episode, CancellationToken ct)
    {
        var total = Math.Min(Series.TotalEpisodes ?? Math.Max(Series.LastEpisodeNumber, episode), MaxEpisodes);
        var playlist = new List<PlaybackItem>();
        var start = -1;
        var files = await _fileLocator.FindVideoFilesAsync(Series.Title, Math.Max(total, episode), ct);
        for (int ep = 1; ep <= Math.Max(total, episode); ep++)
        {
            if (!files.TryGetValue(ep, out var path)) continue;
            if (ep == episode) start = playlist.Count;
            playlist.Add(new PlaybackItem($"{Series.Title} · Episode {ep}", FilePath: path, SeriesId: Series.Id, Episode: ep));
        }

        if (start < 0)
        {
            PlayStatus = $"Episode {episode} isn't on disk.";
            return;
        }
        PlayStatus = null;
        await PlayerLauncher.PlayAsync(playlist, start);
    }

    /// <summary>The grid's upper bound: a 1,000-episode show would lay out a thousand tiles.</summary>
    private const int MaxEpisodes = 500;

    private async Task BuildEpisodeGridAsync(Series series, List<DownloadJob> jobs, CancellationToken ct)
    {
        int total = series.TotalEpisodes ?? Math.Max(series.LastEpisodeNumber, 1);
        total = Math.Min(total, MaxEpisodes);

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var manuallyMarked = await db.WatchHistory
            .Where(w => w.SeriesId == series.Id && w.Source == WatchSource.Manual)
            .Select(w => w.EpisodeNumber)
            .ToHashSetAsync(ct);

        // Every episode is looked up on disk once, not once per episode: watched ones too, which
        // people clear out, and the tile should say so rather than read as still there.
        IReadOnlyDictionary<int, string> onDisk = await _fileLocator.FindVideoFilesAsync(series.Title, total, ct)
                                                  ?? new Dictionary<int, string>();
        var jobByEpisode = jobs.GroupBy(j => j.EpisodeNumber).ToDictionary(g => g.Key, g => g.First());

        // Played to the end before the app kept track of that: the player's own memory of the file says so.
        var states = await WatchProgress.LoadAsync(db, ct);
        _state = states.GetValueOrDefault(series.Id) ?? WatchState.None;
        var remembered = onDisk.Where(f => !_state.Seen.Contains(f.Key) && _state.Started != f.Key
                && PlaybackPositionStore.Get(f.Value) is { Duration: > 0 } p && p.Position / p.Duration >= WatchProgress.SeenAt).Select(f => f.Key).ToList();
        if (remembered.Count > 0 && series.Id > 0)
        {
            foreach (var ep in remembered) await WatchProgress.RecordAsync(db, series.Id, ep, seen: true, at: series.AddedAt, ct: ct);
            _state = (await WatchProgress.LoadAsync(db, ct)).GetValueOrDefault(series.Id) ?? WatchState.None;
        }
        var next = _state.Seen.Count > 0 || _state.Started != null ? _state.Next(series.TotalEpisodes) : null;

        var tiles = new List<EpisodeStatusVm>(total);
        for (int ep = 1; ep <= total; ep++)
        {
            jobByEpisode.TryGetValue(ep, out var job);
            var here = manuallyMarked.Contains(ep) || onDisk.ContainsKey(ep);
            var status =
                _state.Seen.Contains(ep) ? (here ? EpisodeStatus.Watched : EpisodeStatus.NotOnDisk)
                : here ? EpisodeStatus.Downloaded
                : job is { Status: JobStatus.Pending or JobStatus.Downloading } ? EpisodeStatus.Pending
                : EpisodeStatus.Missing;

            tiles.Add(new EpisodeStatusVm
            {
                EpisodeNumber = ep,
                Status = status,
                IsCurrentEpisode = ep == next,
                IsSkipped = !here && ep <= series.LastEpisodeNumber && !_state.Seen.Contains(ep),
                DownloadedAt = job?.CompletedAt,
                Absolute = _absoluteOffset is { } offset ? offset + ep : null,
            });
        }
        await PreparePicturesAsync(tiles, onDisk, db, ct);
        EpisodeGrid = new ObservableCollection<EpisodeStatusVm>(tiles);
        _filesKnown = true;
        RaiseHero();
        MakeStills();
    }

    private async Task ChangeWatchedAsync(Func<AppDbContext, Task> change, CancellationToken ct)
    {
        await using (var db = await _dbFactory.CreateDbContextAsync(ct)) await change(db);
        WatchTracker.Raise(Series.Id);
        await RefreshWatchedAsync(ct);
    }

    /// <summary>Something was watched while this page was open.</summary>
    public async Task RefreshWatchedAsync(CancellationToken ct = default)
    {
        await LoadWatchHistoryAsync(ct);
        await BuildEpisodeGridAsync(Series, DownloadHistory.ToList(), ct);
        await LoadSeasonTabsAsync(ct);
    }

    private async Task ContinueAsync(CancellationToken ct)
    {
        if (_place is { } at && at.Season.Id != Series.Id && OpenSeason != null)
        {
            // Another season's page takes over; it opens where you are, with the button to go on.
            await OpenSeason(at.Season);
            return;
        }
        if (IsShowView) Page = ShowPage.Season;
        if (NotHereYet?.Status == EpisodeStatus.Pending) PlayStatus = "Its download hasn't finished yet. Downloads shows how far it is.";
        else if (_place != null || !HasSeasonTabs) await OpenEpisodeAsync(_place?.Episode ?? 1, ct);
    }

    private async Task OpenEpisodeAsync(int episode, CancellationToken ct)
    {
        if (await _fileLocator.FindVideoFileAsync(Series.Title, episode, ct) != null) await PlayEpisodeAsync(episode, ct);
        else if (LookForEpisode != null && Series.Id > 0) await LookForEpisode(Series, episode);
        else PlayStatus = $"Episode {episode} isn't on disk.";
    }

    private async Task MarkEpisodeDownloadedAsync(int ep, CancellationToken ct)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        bool exists = await db.WatchHistory.AnyAsync(
            w => w.SeriesId == Series.Id && w.EpisodeNumber == ep && w.Source == WatchSource.Manual, ct);
            
        if (!exists)
        {
            db.WatchHistory.Add(new WatchHistoryEntry
            {
                SeriesId = Series.Id,
                EpisodeNumber = ep,
                WatchedAt = DateTime.UtcNow,
                Source = WatchSource.Manual
            });
            await db.SaveChangesAsync(ct);
        }

        var tile = EpisodeGrid.FirstOrDefault(e => e.EpisodeNumber == ep);
        if (tile != null) tile.Status = EpisodeStatus.Downloaded;
    }

    private async Task MarkEpisodeMissingAsync(int ep, CancellationToken ct)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entries = await db.WatchHistory
            .Where(w => w.SeriesId == Series.Id && w.EpisodeNumber == ep && w.Source == WatchSource.Manual)
            .ToListAsync(ct);
            
        if (entries.Any())
        {
            db.WatchHistory.RemoveRange(entries);
            await db.SaveChangesAsync(ct);
        }

        var tile = EpisodeGrid.FirstOrDefault(e => e.EpisodeNumber == ep);
        if (tile != null) 
        {
            var job = DownloadHistory.FirstOrDefault(j => j.EpisodeNumber == ep);
            if (job == null) tile.Status = EpisodeStatus.Missing;
            else
            {
                var filePath = await _fileLocator.FindVideoFileAsync(Series.Title, ep, ct);
                tile.Status = filePath != null ? EpisodeStatus.Downloaded : EpisodeStatus.Pending;
            }
        }
    }

    private async Task SetCurrentEpisodeAsync(int clickedEp, CancellationToken ct)
    {
        // Everything up to it counts as had: feeds only bring what comes after.
        var newLastEpisode = Math.Max(0, clickedEp);

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var series = await db.Series.FindAsync(Series.Id);
        if (series == null) return;
        
        series.LastEpisodeNumber = newLastEpisode;
        await db.SaveChangesAsync(ct);

        Series.LastEpisodeNumber = newLastEpisode;
        this.RaisePropertyChanged(nameof(CurrentEpisode));
        this.RaisePropertyChanged(nameof(CurrentAbsoluteText));
        await BuildEpisodeGridAsync(Series, DownloadHistory.ToList(), ct);
    }
}
