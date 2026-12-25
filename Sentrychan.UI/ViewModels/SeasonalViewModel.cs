using Avalonia.Threading;
using ReactiveUI;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.Core.Models.Api;
using Sentrychan.Core.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>One show of a season, on its card.</summary>
public sealed class SeasonShowVm(AnimeResult show) : ViewModelBase
{
    private AnimeResult _show = show;
    private bool _isInLibrary, _isShowInLibrary;

    public AnimeResult Show
    {
        get => _show;
        set
        {
            if (ReferenceEquals(_show, value)) return;
            _show = value;
            foreach (var name in new[] { nameof(Title), nameof(PosterUrl), nameof(AirLine), nameof(Facts), nameof(Score), nameof(HasScore), nameof(IsSequel) }) this.RaisePropertyChanged(name);
        }
    }

    public string Title => Show.DisplayTitle;
    public string PosterUrl => Show.LargeImageUrl;
    public string AirLine => AirTimes.Line(Show, DateTimeOffset.Now);
    public string Score => $"{Show.Score:0.0}";
    public bool HasScore => Show.Score is > 0;
    public bool IsFilm => Show.Type == "Movie";
    public bool IsExtra => Show.Type is "Movie" or "OVA" or "Special";

    /// <summary>The database's own link first; the title says it for shows it hasn't linked yet.</summary>
    public bool IsSequel => Show.Relations.Any(r => r.Relation == "Prequel") || SeasonDetector.HasSeasonIndicator(Show.Title);

    public string Facts
    {
        get
        {
            var kind = Show.IsShort ? "Short" : IsFilm ? "Film" : Show.Type ?? "";
            var genres = string.Join(", ", Show.Genres.Take(2).Select(g => g.Name));
            return string.Join(" · ", new[] { kind, genres }.Where(t => t.Length > 0));
        }
    }

    public bool IsInLibrary { get => _isInLibrary; set { this.RaiseAndSetIfChanged(ref _isInLibrary, value); this.RaisePropertyChanged(nameof(Badge)); this.RaisePropertyChanged(nameof(ActionText)); } }
    /// <summary>Another season of it is in the library.</summary>
    public bool IsShowInLibrary { get => _isShowInLibrary; set { this.RaiseAndSetIfChanged(ref _isShowInLibrary, value); this.RaisePropertyChanged(nameof(Badge)); } }
    public string? Badge => IsInLibrary ? "Yours" : IsShowInLibrary ? "You know this one" : null;
    public string ActionText => IsInLibrary ? "Open" : "Add";
}

public sealed record DayOption(string Label, DayOfWeek? Day, bool IsUndated = false)
{
    public override string ToString() => Label;
}

/// <summary>A pile of the season's shows, and how many are in it.</summary>
public sealed class SeasonPile(string name, Func<SeasonShowVm, bool> holds) : ViewModelBase
{
    private int _count;
    public string Name { get; } = name;
    public Func<SeasonShowVm, bool> Holds { get; } = holds;
    public int Count { get => _count; set { this.RaiseAndSetIfChanged(ref _count, value); this.RaisePropertyChanged(nameof(Label)); } }
    public string Label => Count > 0 ? $"{Name} {Count}" : Name;
}

/// <summary>
/// What airs in a season. It opens on the one that's on now and says so; the list shows at once from
/// what's stored and fills in behind it.
/// </summary>
public sealed class SeasonalViewModel : ViewModelBase
{
    private const int Step = 40;

    private readonly IAnimeApiService _api;
    private readonly ISeriesService _library;
    private readonly Func<AnimeResult, Task> _open;
    private readonly Func<bool> _isPrivate;
    private readonly Func<DateTime> _today;
    private readonly Dictionary<string, SeasonShowVm> _cards = [];
    private List<SeasonShowVm> _shows = [], _running = [], _wanted = [];
    private CancellationTokenSource? _loading;
    private int _limit = Step;

    public SeasonalViewModel(IAnimeApiService api, ISeriesService library, Func<AnimeResult, Task> open, Func<bool>? isPrivate = null, Func<DateTime>? today = null)
    {
        (_api, _library, _open, _isPrivate, _today) = (api, library, open, isPrivate ?? (() => false), today ?? (() => DateTime.Today));
        _season = Now;
        Piles =
        [
            new("Everything", _ => true), new("New", s => !s.IsSequel && !s.IsExtra), new("Returning", s => s.IsSequel && !s.IsExtra),
            new("Films and specials", s => s.IsExtra), new("Still running", _ => true),
        ];
        _pile = Piles[0];
        var day = _today().DayOfWeek;
        Days =
        [
            new("Any day", null),
            .. Enumerable.Range(1, 7).Select(i => (DayOfWeek)(i % 7)).Select(d => new DayOption(d == day ? $"{d} (today)" : d.ToString(), d)),
            new("No date", null, IsUndated: true),
        ];
        _day = Days[0];
        for (var y = Now.Year + 1; y >= 1980; y--) Years.Add(y);

        LoadCommand = ReactiveCommand.CreateFromTask(() => LoadAsync());
        RefreshCommand = ReactiveCommand.CreateFromTask(() => LoadAsync(refresh: true));
        PreviousCommand = ReactiveCommand.Create(() => { Season = Season.Previous; });
        NextCommand = ReactiveCommand.Create(() => { Season = Season.Next; });
        NowCommand = ReactiveCommand.Create(() => { Season = Now; });
        OpenCommand = ReactiveCommand.CreateFromTask<SeasonShowVm>(async s => { await _open(s.Show); await MarkMineAsync(); });
        ClearCommand = ReactiveCommand.Create(() => { Find = ""; Day = Days[0]; Genre = AnyGenre; });
    }

    public ReactiveCommand<Unit, Unit> LoadCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshCommand { get; }
    public ReactiveCommand<Unit, Unit> PreviousCommand { get; }
    public ReactiveCommand<Unit, Unit> NextCommand { get; }
    public ReactiveCommand<Unit, Unit> NowCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearCommand { get; }
    public ReactiveCommand<SeasonShowVm, Unit> OpenCommand { get; }

    // ── Which season ───────────────────────────────────────────────

    private AnimeSeason Now => AnimeSeason.At(_today());

    private AnimeSeason _season;
    public AnimeSeason Season
    {
        get => _season;
        set
        {
            if (_season == value) return;
            _season = value;
            foreach (var name in new[]
                     {
                         nameof(Season), nameof(SeasonTitle), nameof(SeasonWhen), nameof(SeasonMonths), nameof(IsNow), nameof(PreviousText), nameof(NextText),
                         nameof(SelectedYear), nameof(SelectedSeasonName),
                     }) this.RaisePropertyChanged(name);
            if (!IsNow && Pile == Piles[^1]) Pile = Piles[0];
            _cards.Clear();
            _shows = _running = [];
            Filter();
            _ = LoadAsync();
        }
    }

    public string SeasonTitle => Season.Title;
    public string SeasonMonths => Season.Months;
    public string SeasonWhen => Season.When(_today());
    public bool IsNow => Season == Now;
    public string PreviousText => Season.Previous.Title;
    public string NextText => Season.Next.Title;

    public ObservableCollection<int> Years { get; } = [];
    public IReadOnlyList<string> SeasonNames => AnimeSeason.Names;
    public int SelectedYear { get => Season.Year; set { if (value > 0) Season = Season with { Year = value }; } }
    public string SelectedSeasonName
    {
        get => Season.Name;
        set { if (Array.IndexOf(AnimeSeason.Names, value) is >= 0 and var q) Season = Season with { Quarter = q }; }
    }

    // ── Loading ────────────────────────────────────────────────────

    private bool _isLoading, _isUpdating;
    /// <summary>Nothing to show yet.</summary>
    public bool IsLoading { get => _isLoading; private set => this.RaiseAndSetIfChanged(ref _isLoading, value); }
    /// <summary>The list is on screen, and fresher news of it is on its way.</summary>
    public bool IsUpdating { get => _isUpdating; private set => this.RaiseAndSetIfChanged(ref _isUpdating, value); }

    private string _problem = "";
    public string Problem { get => _problem; private set => this.RaiseAndSetIfChanged(ref _problem, value); }

    public async Task LoadAsync(bool refresh = false)
    {
        _loading?.Cancel();
        var mine = _loading = new CancellationTokenSource();
        var season = Season;
        IsLoading = _shows.Count == 0;
        IsUpdating = true;
        Problem = "";
        try
        {
            await MarkMineAsync();
            await Task.Run(() => _api.LoadSeasonAsync(season, list => Dispatcher.UIThread.Post(() =>
            {
                if (_loading == mine) Take(list);
            }), refresh, mine.Token), mine.Token);
        }
        catch (OperationCanceledException) when (mine.IsCancellationRequested) { return; }
        catch (Exception ex) { if (_loading == mine) Problem = "The season list isn't answering: " + ex.Message; }
        // Behind the lists still queued for the screen, so "nothing here" doesn't flash before the last one.
        Dispatcher.UIThread.Post(() =>
        {
            if (_loading != mine) return;
            IsLoading = IsUpdating = false;
            RaiseEmpty();
        });
    }

    private void Take(SeasonList list)
    {
        _shows = Cards(list.Shows);
        _running = Cards(list.Running);
        if (_shows.Count > 0) IsLoading = false;
        IsUpdating = !list.IsComplete;

        var genres = _shows.Concat(_running).SelectMany(s => s.Show.Genres.Select(g => g.Name)).Distinct().Order().ToList();
        if (!genres.SequenceEqual(Genres.Skip(1)))
        {
            var keep = Genre;
            // The first one stays: a box whose picked line is taken away shows nothing at all.
            while (Genres.Count > 1) Genres.RemoveAt(Genres.Count - 1);
            foreach (var g in genres) Genres.Add(g);
            _genre = AnyGenre;
            this.RaisePropertyChanged(nameof(Genre));
            if (Genres.Contains(keep)) Genre = keep;
        }
        Mark();
        Filter();
    }

    // A card is kept while its show is: its picture is already on screen.
    private List<SeasonShowVm> Cards(IEnumerable<AnimeResult> shows)
    {
        var cards = new List<SeasonShowVm>();
        foreach (var show in shows)
        {
            if (show.IsAdult && !_isPrivate()) continue;
            if (_cards.TryGetValue(show.Title, out var card)) card.Show = show;
            else _cards[show.Title] = card = new SeasonShowVm(show);
            if (!cards.Contains(card)) cards.Add(card);
        }
        return cards;
    }

    private HashSet<int> _mine = [];
    private HashSet<string> _myShows = [];

    private async Task MarkMineAsync()
    {
        var rows = await _library.GetAllAsync();
        _mine = rows.Select(s => s.MalId).ToHashSet();
        _myShows = rows.Where(s => !s.IsCensored || _isPrivate()).Select(ShowLibrary.KeyOf).ToHashSet();
        Mark();
    }

    private void Mark()
    {
        foreach (var card in _shows.Concat(_running))
        {
            card.IsInLibrary = card.Show.MalId > 0 && _mine.Contains(card.Show.MalId);
            card.IsShowInLibrary = _myShows.Contains(LibraryShows.ShowKey(card.Show.Title));
        }
    }

    // ── What of it is shown ────────────────────────────────────────

    public const string AnyGenre = "Any genre";

    public IReadOnlyList<SeasonPile> Piles { get; }
    public IReadOnlyList<DayOption> Days { get; }
    public ObservableCollection<string> Genres { get; } = [AnyGenre];
    public IReadOnlyList<string> Sorts { get; } = ["Most popular", "Best rated", "Airs next", "Name"];
    public ObservableCollection<SeasonShowVm> Shown { get; } = [];

    private SeasonPile _pile;
    public SeasonPile Pile { get => _pile; set { if (value == null) return; this.RaiseAndSetIfChanged(ref _pile, value); Filter(); } }
    private DayOption _day;
    public DayOption Day { get => _day; set { if (value == null) return; this.RaiseAndSetIfChanged(ref _day, value); Filter(); } }
    private string _genre = AnyGenre;
    public string Genre { get => _genre; set { if (value == null) return; this.RaiseAndSetIfChanged(ref _genre, value); Filter(); } }
    private string _sort = "Most popular";
    public string Sort { get => _sort; set { if (value == null) return; this.RaiseAndSetIfChanged(ref _sort, value); Filter(); } }
    private string _find = "";
    public string Find { get => _find; set { this.RaiseAndSetIfChanged(ref _find, value ?? ""); Filter(); } }

    public bool IsEmpty => !IsLoading && Shown.Count == 0;
    public bool IsFiltered => _shows.Count > 0;
    public string EmptyTitle => IsFiltered ? "None of those." : "Nothing here.";
    public string EmptyText => Pile == Piles[^1] && !IsNow ? "Shows that run on are only listed for the season that's on now."
        : IsFiltered ? "No show this season fits all of that."
        : Problem.Length > 0 ? Problem : Season.Start > Now.Start ? "Nothing is announced for it yet." : "The season list came back empty.";
    public string? EmptyAction => IsFiltered ? "Show them all" : "Try again";
    public System.Windows.Input.ICommand EmptyCommand => IsFiltered ? ClearCommand : RefreshCommand;

    private void Filter()
    {
        foreach (var pile in Piles) pile.Count = pile == Piles[^1] ? _running.Count : _shows.Count(pile.Holds);

        IEnumerable<SeasonShowVm> shows = Pile == Piles[^1] ? _running : _shows.Where(Pile.Holds);
        if (Day.IsUndated) shows = shows.Where(s => AirTimes.Day(s.Show) == null);
        else if (Day.Day is { } day) shows = shows.Where(s => AirTimes.Day(s.Show) == day);
        if (Genre != AnyGenre) shows = shows.Where(s => s.Show.Genres.Any(g => g.Name == Genre));
        if (LibraryShows.Key(Find) is { Length: > 0 } key)
            shows = shows.Where(s => s.Show.Titles.Select(t => t.Title).Append(s.Title).Any(t => LibraryShows.Key(t).Contains(key)));
        var now = DateTimeOffset.Now;
        _wanted = (Sort switch
        {
            "Best rated" => shows.OrderByDescending(s => s.Show.Score ?? 0),
            "Airs next" => shows.OrderBy(s => AirTimes.Next(s.Show, now)?.At ?? DateTimeOffset.MaxValue),
            "Name" => shows.OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => shows,
        }).ToList();
        _limit = Step;
        Draw();
    }

    /// <summary>The page has been scrolled near its end. A whole season at once takes seconds to lay out.</summary>
    public void ShowMore()
    {
        if (_limit >= _wanted.Count) return;
        _limit += Step;
        Draw();
    }

    // Changes only the places that differ, so cards that stay don't blink.
    private void Draw()
    {
        var count = Math.Min(_limit, _wanted.Count);
        for (var i = 0; i < count; i++)
        {
            if (i >= Shown.Count) Shown.Add(_wanted[i]);
            else if (!ReferenceEquals(Shown[i], _wanted[i])) Shown[i] = _wanted[i];
        }
        while (Shown.Count > count) Shown.RemoveAt(Shown.Count - 1);
        RaiseEmpty();
    }

    private void RaiseEmpty()
    {
        foreach (var name in new[] { nameof(IsEmpty), nameof(IsFiltered), nameof(EmptyTitle), nameof(EmptyText), nameof(EmptyAction), nameof(EmptyCommand) }) this.RaisePropertyChanged(name);
    }
}
