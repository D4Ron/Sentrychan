using Microsoft.EntityFrameworkCore;
using ReactiveUI;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.Core.Models.Api;
using Sentrychan.Core.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>
/// A show that isn't in the library: what it is, and following it. Airing Today, Seasonal and Latest all
/// add shows from here, so you see which one you're adding, and where you are in it is asked in words
/// ("only what comes next") instead of as a number that could mean watched or downloaded.
/// </summary>
public class AnimePreviewViewModel : ViewModelBase
{
    private readonly ISeriesService? _seriesService;
    private readonly IDbContextFactory<AppDbContext>? _db;
    private readonly bool _isPrivate;
    private AnimeResult _show;

    public AnimePreviewViewModel(AnimeResult show, ISeriesService? seriesService, IDbContextFactory<AppDbContext>? db,
        IReadOnlyList<Series> library, bool isPrivate = false, string pageUrl = "")
    {
        (_show, _seriesService, _db, _isPrivate, PageUrl) = (show, seriesService, db, isPrivate, pageUrl);
        _inLibrary = show.MalId > 0 && library.Any(s => s.MalId == show.MalId);
        var key = LibraryShows.ShowKey(show.Title);
        if (!_inLibrary && library.FirstOrDefault(s => !s.IsCensored && ShowLibrary.KeyOf(s) == key) is { } family)
            JoinsText = $"You already have {LibraryShows.ShowTitle(family.Title)}. This goes in with it, as another season.";

        AddCommand = ReactiveCommand.CreateFromTask(AddAsync, this.WhenAnyValue(x => x.IsBusy, x => x.InLibrary, (busy, mine) => !busy && !mine));
        CloseCommand = ReactiveCommand.Create(() => CloseRequested?.Invoke());
        OpenPageCommand = ReactiveCommand.Create(() => { Sentrychan.UI.Services.ShellLauncher.OpenLink(PageUrl); });
    }

    public event Action? CloseRequested;
    /// <summary>The new library row, once it's there.</summary>
    public Series? Added { get; private set; }

    public ReactiveCommand<Unit, Unit> AddCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenPageCommand { get; }
    public ReactiveCommand<Unit, Unit> CloseCommand { get; }

    // ── What it is ─────────────────────────────────────────────────

    public string Title => _show.DisplayTitle;
    public string? OtherTitle => _show.Title != Title ? _show.Title : null;
    public string PosterUrl => _show.LargeImageUrl;
    public string PageUrl { get; }
    public bool HasPage => PageUrl.Length > 0;
    public string? JoinsText { get; }
    public string AirLine => AirTimes.Line(_show, DateTimeOffset.Now);

    public IReadOnlyList<string> Facts
    {
        get
        {
            var facts = new List<string>();
            if (_show.Type is { Length: > 0 } type) facts.Add(_show.IsShort ? "Short episodes" : type);
            if (_show.Episodes is > 0 and var n && _show.Type != "Movie") facts.Add(n == 1 ? "1 episode" : $"{n} episodes");
            if (_show.Season is { Length: > 1 } s && _show.Year is { } year) facts.Add($"{char.ToUpperInvariant(s[0])}{s[1..]} {year}");
            else if (_show.Year is { } y) facts.Add(y.ToString());
            if (_show.Studios.FirstOrDefault()?.Name is { Length: > 0 } studio) facts.Add(studio);
            if (_show.Score is > 0 and var score) facts.Add($"Rated {score:0.0}");
            facts.AddRange(_show.Genres.Take(4).Select(g => g.Name));
            return facts;
        }
    }

    private bool _isLoading;
    public bool IsLoading { get => _isLoading; private set { this.RaiseAndSetIfChanged(ref _isLoading, value); this.RaisePropertyChanged(nameof(Synopsis)); } }
    public string Synopsis => string.IsNullOrWhiteSpace(_show.Synopsis)
        ? IsLoading ? "Looking it up…" : "Nobody has written what it's about yet."
        : _show.Synopsis.Trim();

    /// <summary>Fills in what the page that opened this didn't know. The names and the length it's added with come from here too.</summary>
    public async Task LoadAsync(IAnimeApiService api)
    {
        if (_show.MalId <= 0) return;
        IsLoading = true;
        try
        {
            if (await api.GetAnimeByIdAsync(_show.MalId) is { } full)
            {
                if (full.LargeImageUrl.Length == 0) full.Images = _show.Images;
                full.NextEpisode ??= _show.NextEpisode;
                full.NextEpisodeAt ??= _show.NextEpisodeAt;
                _show = full;
                foreach (var name in new[]
                         {
                             nameof(Title), nameof(OtherTitle), nameof(PosterUrl), nameof(AirLine), nameof(Facts), nameof(AsksWhere), nameof(CanTakeNewOnly),
                             nameof(NewOnlyText), nameof(FromStartText), nameof(MostWatched), nameof(IsOver), nameof(StartHint), nameof(CanAdd),
                         }) this.RaisePropertyChanged(name);
            }
        }
        catch (Exception) { /* what we came with is still shown */ }
        finally { IsLoading = false; }
    }

    // ── Adding it ──────────────────────────────────────────────────

    private bool _inLibrary;
    public bool InLibrary { get => _inLibrary; private set { this.RaiseAndSetIfChanged(ref _inLibrary, value); this.RaisePropertyChanged(nameof(CanAdd)); } }
    public bool CanAdd => !InLibrary && _show.MalId > 0;
    /// <summary>Too new to be tied to an entry the library can follow.</summary>
    public bool IsUnlinked => !InLibrary && _show.MalId <= 0;

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => this.RaiseAndSetIfChanged(ref _isBusy, value); }

    private int? Aired => _show.AiredEpisodes(DateTimeOffset.Now);
    private string? Status => AiringStatusNormalizer.Normalize(_show.Status);
    public bool IsOver => Status == AiringStatusNormalizer.Finished;

    /// <summary>Nothing to ask about a show that hasn't begun, or a film.</summary>
    public bool AsksWhere => Status != AiringStatusNormalizer.NotYetAired && Aired != 0 && _show.Type != "Movie" && _show.Episodes != 1;
    public bool CanTakeNewOnly => !IsOver && Aired is > 0;
    public string NewOnlyText => $"Only what comes next, from episode {(Aired ?? 0) + 1}";
    public string FromStartText => IsOver ? "I haven't watched it yet" : "From episode 1";
    public int MostWatched => Aired ?? _show.Episodes ?? 9999;
    public string StartHint => IsOver
        ? "It's over, so the feeds won't bring it. Get it with Download all episodes on its page."
        : Status == AiringStatusNormalizer.NotYetAired ? "It's followed from its first episode."
        : "Episodes that are already out, you get with Download all episodes on its page.";

    private int _choice;
    /// <summary>0 from the start, 1 only new ones, 2 watched up to <see cref="WatchedUpTo"/>.</summary>
    public int Choice
    {
        get => _choice;
        set { this.RaiseAndSetIfChanged(ref _choice, value); this.RaisePropertyChanged(nameof(FromStart)); this.RaisePropertyChanged(nameof(NewOnly)); this.RaisePropertyChanged(nameof(Watched)); }
    }
    public bool FromStart { get => Choice == 0; set { if (value) Choice = 0; } }
    public bool NewOnly { get => Choice == 1; set { if (value) Choice = 1; } }
    public bool Watched { get => Choice == 2; set { if (value) Choice = 2; } }

    private decimal? _watchedUpTo = 1;
    public decimal? WatchedUpTo { get => _watchedUpTo; set { this.RaiseAndSetIfChanged(ref _watchedUpTo, value); } }

    private bool _withoutAsking;
    public bool WithoutAsking { get => _withoutAsking; set => this.RaiseAndSetIfChanged(ref _withoutAsking, value); }

    private string? _problem;
    public string? Problem { get => _problem; private set => this.RaiseAndSetIfChanged(ref _problem, value); }

    internal Series NewRow()
    {
        var watched = AsksWhere && Watched ? Math.Clamp((int)(WatchedUpTo ?? 0), 0, MostWatched) : 0;
        var row = NewSeries.From(_show, watched > 0 ? watched : AsksWhere && NewOnly && CanTakeNewOnly ? Aired!.Value : -1);
        row.AutoDownload = WithoutAsking && !IsOver;
        row.IsCensored |= _isPrivate;
        return row;
    }

    private async Task AddAsync()
    {
        if (_seriesService == null || !CanAdd) return;
        IsBusy = true;
        Problem = null;
        try
        {
            var row = NewRow();
            var added = await _seriesService.AddAsync(row, PosterUrl);
            InLibrary = true;
            // The service hands the row back untouched when the show was already there.
            if (added.Id > 0)
            {
                if (Watched && row.LastEpisodeNumber > 0 && _db != null)
                {
                    await using var db = await _db.CreateDbContextAsync();
                    await WatchProgress.SeenUpToAsync(db, added.Id, row.LastEpisodeNumber);
                }
                Added = added;
            }
            CloseRequested?.Invoke();
        }
        catch (Exception ex) { Problem = "It wasn't added: " + ex.Message; }
        finally { IsBusy = false; }
    }
}
