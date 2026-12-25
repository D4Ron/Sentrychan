using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;
using Sentrychan.Core.Models.Api;
using Sentrychan.Core.Services;
using Sentrychan.Core.Services.AniList;
using Sentrychan.Tests.UiSmoke;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;
using Sentrychan.UI.Views.Dialogs;

namespace Sentrychan.Tests;

/// <summary>The Seasonal page: which season it is, when shows air here, and what adding one stores.</summary>
public sealed class SeasonalTests
{
    [Theory]
    [InlineData("2026-12-25", "Fall 2026", "On now, 7 days left", "Winter 2027")]
    [InlineData("2027-01-01", "Winter 2027", "On now, week 1 of 13", "Spring 2027")]
    [InlineData("2027-06-30", "Spring 2027", "On now, 1 day left", "Summer 2027")]
    public void The_season_is_the_quarter_the_day_is_in(string day, string title, string when, string next)
    {
        var today = DateTime.Parse(day);
        var season = AnimeSeason.At(today);
        Assert.Equal((title, when, next), (season.Title, season.When(today), season.Next.Title));
        Assert.Equal(season, season.Next.Previous);
        Assert.Equal("Over", season.Previous.When(today));
    }

    [Fact]
    public void A_coming_season_says_how_far_off_it_is()
    {
        var today = new DateTime(2026, 12, 25);
        Assert.Equal("Starts in 7 days", new AnimeSeason(2027, 0).When(today));
        Assert.Equal("Starts in 3 months", new AnimeSeason(2027, 1).When(today));
        Assert.Equal("January to March", new AnimeSeason(2027, 0).Months);
    }

    private static readonly DateTimeOffset Noon = new(DateTime.Today.AddHours(12));

    private static AnimeResult Show(string title = "Show", string status = "Currently Airing", int? next = null, DateTimeOffset? at = null, int? episodes = 12, int id = 5) => new()
    {
        MalId = id, Title = title, Status = status, NextEpisode = next, NextEpisodeAt = at, Episodes = episodes, Type = "TV", Aired = new(),
        Titles = [new() { Type = "Default", Title = title }],
    };

    [Fact]
    public void Air_times_are_in_the_viewers_own_day_and_move_on_with_the_weeks()
    {
        Assert.Equal("Ep 5 today 17:30", AirTimes.Line(Show(next: 5, at: Noon.AddHours(5.5)), Noon));
        // Stored ten days ago: two episodes have aired since.
        var stale = Show(next: 5, at: Noon.AddDays(-10));
        Assert.Equal(7, AirTimes.Next(stale, Noon)!.Value.Episode);
        Assert.Equal(6, stale.AiredEpisodes(Noon));
        Assert.Equal(12, Show(next: 12, at: Noon.AddDays(-20)).AiredEpisodes(Noon));
        Assert.Equal(Noon.AddHours(5).ToUniversalTime().ToLocalTime().DayOfWeek, AirTimes.Day(Show(next: 1, at: Noon.AddHours(5).ToUniversalTime())));
    }

    [Fact]
    public void A_date_nobody_gave_is_not_shown_as_the_first_of_january()
    {
        var show = Show(status: "Not yet aired");
        show.Aired = new AnimeAired { From = "2027-01-01T00:00:00+00:00" };
        (show.StartMonthKnown, show.StartDayKnown) = (false, false);
        Assert.Equal("Sometime in 2027", AirTimes.Line(show, new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero)));
        Assert.Null(AirTimes.Day(show));
        show.StartMonthKnown = true;
        Assert.Equal("Starts in January 2027", AirTimes.Line(show, new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero)));
        show.StartDayKnown = true;
        Assert.Equal(DayOfWeek.Friday, AirTimes.Day(show));
    }

    // ── Adding ─────────────────────────────────────────────────────

    [Fact]
    public void A_show_is_stored_with_every_name_its_year_and_its_kind()
    {
        var show = Show("Romaji Name");
        (show.TitleEnglish, show.TitleJapanese, show.Year) = ("English Name", "日本語", 2027);
        show.Titles.Add(new() { Type = "Synonym", Title = "Short Name" });
        var row = NewSeries.From(show);
        Assert.Equal(("Romaji Name", "English Name", 2027, "TV", -1), (row.Title, row.OriginalTitle, row.Year!.Value, row.MediaType, row.LastEpisodeNumber));
        Assert.All(new[] { "English Name", "Short Name" }, n => Assert.Contains(n, row.AlternativeTitlesJson));
    }

    [Fact]
    public void Where_you_are_in_a_show_is_asked_in_words()
    {
        AnimePreviewViewModel Vm(AnimeResult s) => new(s, null, null, []);
        var airing = Vm(Show(next: 5, at: DateTimeOffset.Now.AddDays(2)));
        Assert.True(airing.AsksWhere && airing.CanTakeNewOnly);
        Assert.Equal("Only what comes next, from episode 5", airing.NewOnlyText);
        Assert.Equal(-1, airing.NewRow().LastEpisodeNumber);
        airing.NewOnly = true;
        Assert.Equal(4, airing.NewRow().LastEpisodeNumber);
        airing.Watched = true;
        airing.WatchedUpTo = 90;
        Assert.Equal(4, airing.NewRow().LastEpisodeNumber); // no further than what has aired

        Assert.False(Vm(Show(status: "Not yet aired")).AsksWhere);
        var over = Vm(Show(status: "Finished Airing"));
        over.WithoutAsking = true;
        Assert.False(over.CanTakeNewOnly);
        Assert.False(over.NewRow().AutoDownload);
    }

    [Fact]
    public void A_show_too_new_to_follow_is_listed_but_not_added()
    {
        var vm = new AnimePreviewViewModel(Show(id: 0), null, null, []);
        Assert.True(vm.IsUnlinked);
        Assert.False(vm.CanAdd);
    }

    // ── The request budget ─────────────────────────────────────────

    private sealed class Counter : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var answer = new HttpResponseMessage { Content = new StringContent("""{"data":{"Page":{"pageInfo":{"hasNextPage":true},"media":[{"id":1,"title":{"romaji":"A"}}]}}}""") };
            answer.Headers.Add("X-RateLimit-Limit", "10");
            return Task.FromResult(answer);
        }
    }

    [Fact]
    public async Task Background_work_leaves_requests_for_the_page_that_is_open()
    {
        var web = new Counter();
        var client = new AniListClient(NullLogger<AniListClient>.Instance, web);
        using var stop = new CancellationTokenSource();
        var background = client.PagesAsync("type: ANIME", "", new(), "id", 60, background: true, stop.Token);
        await Task.Delay(TimeSpan.FromSeconds(6));
        Assert.Equal(5, web.Calls); // of 10 a minute, it stops at the floor of 5
        var page = await client.SeasonPageAsync(2027, "Winter", 1).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(page.HasMore);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => background);
    }

    // ── The page ───────────────────────────────────────────────────

    private static AnimeResult Card(int id, string title, string type = "TV", double score = 0, int? next = null, int days = 1, string status = "Currently Airing", params string[] genres)
    {
        var show = Show(title, status, next, next == null ? null : DateTimeOffset.Now.AddDays(days), id: id);
        (show.Type, show.Score) = (type, score);
        show.Genres = genres.Select(g => new AnimeTag { Name = g }).ToList();
        return show;
    }

    [AvaloniaFact]
    public async Task The_page_opens_on_this_season_sorts_it_into_piles_and_marks_yours()
    {
        List<AnimeResult> shows =
        [
            Card(1, "Lantern Harbor", score: 8.2, next: 12, genres: ["Drama", "Fantasy"]), Card(2, "Clockwork Orchard Season 2", score: 7.9, next: 11, days: 2, genres: "Comedy"),
            Card(3, "The Paper Comet", "Movie", 8.6, status: "Finished Airing", genres: "Drama"), Card(4, "Midnight Ferry Club", score: 7.1, next: 9, days: 3, genres: ["Slice of Life", "Mystery"]),
            .. Enumerable.Range(10, 60).Select(i => Card(i, $"Show number {i}", next: 3, days: i % 7)),
        ];
        var adult = Card(99, "Not for this page");
        adult.Rating = "Rx - Hentai";
        var api = new Seasons { List = new SeasonList([.. shows, adult], [Card(500, "Long Voyage", next: 1100)], DateTime.UtcNow, true) };
        var library = new Rows([new Series { MalId = 1, Title = "Lantern Harbor" }, new Series { MalId = 77, Title = "Clockwork Orchard" }]);
        AnimeResult? opened = null;
        var vm = new SeasonalViewModel(api, library, s => { opened = s; return Task.CompletedTask; }, today: () => new DateTime(2026, 12, 25));
        var window = new Window { Width = 1200, Height = 860, Content = new SeasonalView { DataContext = vm } };
        window.Show();
        await vm.LoadAsync();
        Settle();

        Assert.Equal(("Fall 2026", true, "On now, 7 days left"), (vm.SeasonTitle, vm.IsNow, vm.SeasonWhen));
        Assert.Equal([64, 62, 1, 1, 1], vm.Piles.Select(p => p.Count));
        Assert.Equal(40, vm.Shown.Count);
        vm.ShowMore();
        Assert.Equal(64, vm.Shown.Count);
        Assert.Equal(["Yours", "You know this one", null], vm.Shown.Take(3).Select(s => s.Badge));
        Capture(window, "seasonal");

        vm.Pile = vm.Piles[4];
        Assert.Equal("Long Voyage", Assert.Single(vm.Shown).Title);
        vm.Pile = vm.Piles[0];
        vm.Genre = "Drama";
        vm.Sort = "Best rated";
        Assert.Equal(["The Paper Comet", "Lantern Harbor"], vm.Shown.Select(s => s.Title));
        vm.Find = "nothing like it";
        Assert.True(vm.IsEmpty && vm.IsFiltered);
        vm.ClearCommand.Execute().Subscribe();
        Assert.Equal(40, vm.Shown.Count);
        vm.OpenCommand.Execute(vm.Shown[0]).Subscribe();
        Assert.NotNull(opened);

        vm.NextCommand.Execute().Subscribe();
        Assert.Equal(("Winter 2027", false, "Starts in 7 days"), (vm.SeasonTitle, vm.IsNow, vm.SeasonWhen));
        Assert.Equal(new AnimeSeason(2027, 0), api.Asked.Last());
        window.Close();
    }

    [AvaloniaFact]
    public void The_add_dialog_draws()
    {
        var show = Card(5, "Lantern Harbor 2nd Season", score: 8.2, next: 5, genres: ["Drama", "Fantasy"]);
        (show.TitleEnglish, show.Synopsis, show.Year, show.Season) = ("The Harbor of Lanterns Season 2", "A keeper of lost lights comes back to the harbor she left, and finds the lanterns have been keeping something of their own.", 2026, "fall");
        show.Studios = [new() { Name = "Studio Kite" }];
        var vm = new AnimePreviewViewModel(show, null, null, [new Series { MalId = 1, Title = "Lantern Harbor" }]);
        Assert.NotNull(vm.JoinsText);
        var dialog = new AnimePreviewDialog(vm);
        dialog.Show();
        Capture(dialog.Host(), "add-show");
        dialog.Close();
    }

    private static void Settle(int rounds = 8) { for (var i = 0; i < rounds; i++) Dispatcher.UIThread.RunJobs(); }

    private static void Capture(TopLevel window, string name)
    {
        Settle();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, name + ".png"));
    }

    private sealed class Seasons : IAnimeApiService
    {
        public SeasonList List = new([], [], DateTime.UtcNow, true);
        public readonly List<AnimeSeason> Asked = [];
        public Task LoadSeasonAsync(AnimeSeason season, Action<SeasonList> onList, bool refresh = false, CancellationToken ct = default)
        {
            Asked.Add(season);
            onList(List);
            return Task.CompletedTask;
        }
        public Task<List<AnimeResult>> SearchAnimeAsync(string q, string? s = null, int l = 12, CancellationToken ct = default) => Task.FromResult(new List<AnimeResult>());
        public Task<AnimeResult?> GetAnimeByIdAsync(int malId, CancellationToken ct = default) => Task.FromResult<AnimeResult?>(null);
        public Task<List<AnimeCharacter>> GetAnimeCharactersAsync(int malId, CancellationToken ct = default) => Task.FromResult(new List<AnimeCharacter>());
        public Task<List<AnimeResult>> GetSeasonalAnimeAsync(int y, string s, CancellationToken ct = default) => Task.FromResult(new List<AnimeResult>());
        public Task<List<AnimeResult>> GetScheduleAsync(string d, CancellationToken ct = default) => Task.FromResult(new List<AnimeResult>());
        public Task<List<AnimeResult>> GetAnimeRecommendationsAsync(int m, CancellationToken ct = default) => Task.FromResult(new List<AnimeResult>());
        public Task<string?> GetCachedImagePathAsync(string u, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<List<AnimeResult>> GetUserWatchingAsync(string u, CancellationToken ct = default) => Task.FromResult(new List<AnimeResult>());
    }

    private sealed class Rows(List<Series> rows) : ISeriesService
    {
        public Task<List<Series>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(rows);
        public Task<Series?> GetByMalIdAsync(int malId, CancellationToken ct = default) => Task.FromResult(rows.FirstOrDefault(r => r.MalId == malId));
        public Task<Series> AddAsync(Series series, string? imageUrl = null, CancellationToken ct = default) => Task.FromResult(series);
        public Task<bool> RemoveAsync(int malId, CancellationToken ct = default) => Task.FromResult(false);
        public Task UpdateLastEpisodeAsync(int malId, int episodeNumber, CancellationToken ct = default) => Task.CompletedTask;
        public Task AddAliasAsync(int malId, string alias, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdatePosterPathAsync(int seriesId, string posterPath, CancellationToken ct = default) => Task.CompletedTask;
    }
}
