using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;

namespace Sentrychan.Tests;

/// <summary>Shows grouped from their seasons, and the searches that have to find a season inside a show.</summary>
public sealed class ShowLibraryTests : IDisposable
{
    private readonly string _library = Directory.CreateTempSubdirectory("sentrychan-shows-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_library, recursive: true); } catch { }
    }

    private static Series Row(int id, string title, int season = 1, string? status = "Finished Airing", int? total = 12, int mal = 0) => new()
    {
        Id = id, MalId = mal == 0 ? id : mal, Title = title, SeasonNumber = season, AiringStatus = status,
        TotalEpisodes = total, AddedAt = DateTime.UtcNow.AddMonths(-3),
    };

    private void Video(params string[] parts)
    {
        var path = Path.Combine([_library, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    [Fact]
    public void Seasons_of_a_show_share_one_card_named_after_the_show()
    {
        var shows = ShowLibrary.Group([
            Row(1, "Re:Zero kara Hajimeru Isekai Seikatsu"),
            Row(2, "Grand Blue S3"),
            Row(3, "Re:Zero kara Hajimeru Isekai Seikatsu 2nd Season", 2),
        ]);

        Assert.Equal(["Re:Zero kara Hajimeru Isekai Seikatsu", "Grand Blue"], shows.Select(s => s.Title));
        Assert.Equal([1, 3], shows[0].Seasons.Select(s => s.Id));
        Assert.Equal("2 seasons", shows[0].Badge);
        Assert.Equal("S3", shows[1].Badge);
    }

    [Fact]
    public void Adult_and_ordinary_entries_never_share_a_card()
    {
        var hidden = Row(2, "Show Season 2", 2);
        hidden.IsCensored = true;
        Assert.Equal(2, ShowLibrary.Group([Row(1, "Show"), hidden]).Count);
    }

    [Fact]
    public void A_card_leads_with_what_airs_then_what_is_new_then_the_latest()
    {
        var one = Row(1, "Show");
        var two = Row(2, "Show Season 2", 2);
        var three = Row(3, "Show Season 3", 3);
        var show = ShowLibrary.Group([one, two, three])[0];
        Assert.Equal(3, show.Lead().Id);
        Assert.Equal(1, show.Lead(1).Id);

        two.AddedAt = DateTime.UtcNow;
        Assert.Equal(2, ShowLibrary.Group([one, two, three])[0].Lead().Id);
        Assert.Equal("S2 new", ShowLibrary.Group([one, two, three])[0].Badge);

        one.AiringStatus = "Currently Airing";
        Assert.Equal(1, ShowLibrary.Group([one, two, three])[0].Lead().Id);
    }

    [Theory]
    [InlineData("rezero", null)]
    [InlineData("re zero", null)]
    [InlineData("Re:Zero kara", null)]
    [InlineData("re zero season 4", 4)]
    [InlineData("rezero s4", 4)]
    [InlineData("Starting Life", null)]
    public void The_library_box_finds_a_show_by_any_name_and_a_season_inside_it(string query, int? season)
    {
        var first = Row(1, "Re:Zero kara Hajimeru Isekai Seikatsu");
        first.AlternativeTitlesJson = """["Re:ZERO -Starting Life in Another World-"]""";
        var show = ShowLibrary.Group([first, Row(4, "Re:Zero kara Hajimeru Isekai Seikatsu 4th Season", 4)])[0];

        Assert.True(ShowSearch.Matches(show, query, out var wanted));
        Assert.Equal(season, wanted);
        Assert.False(ShowSearch.Matches(show, "bleach", out _));
    }

    [Fact]
    public void A_title_with_a_number_in_it_is_not_taken_for_a_season()
    {
        var show = ShowLibrary.Group([Row(1, "Kaiju No. 8")])[0];
        Assert.True(ShowSearch.Matches(show, "Kaiju No. 8", out var season));
        Assert.Null(season);
    }

    [Fact]
    public void The_download_hub_finds_the_season_a_search_means()
    {
        Series[] rows = [Row(1, "Re:Zero kara Hajimeru Isekai Seikatsu"), Row(4, "Re:Zero kara Hajimeru Isekai Seikatsu 4th Season", 4), Row(9, "Grand Blue S3")];

        Assert.Equal(4, ShowSearch.Find(rows, "re zero kara hajimeru isekai seikatsu season 4")!.Id);
        Assert.Equal(1, ShowSearch.Find(rows, "Re:Zero kara Hajimeru Isekai Seikatsu S1")!.Id);
        Assert.Equal(9, ShowSearch.Find(rows, "Grand Blue 1080p")!.Id); // longer than the title
        Assert.Null(ShowSearch.Find(rows, "Bleach"));
        Assert.Null(ShowSearch.Find(rows, "a"));
    }

    [Fact]
    public void A_release_found_by_title_goes_to_the_season_it_says()
    {
        var one = Row(1, "Show");
        var two = Row(2, "Show Season 2", 2);
        Series[] rows = [one, two];

        Assert.Equal((two, 3), ShowSearch.ForRelease(rows, one, "[Grp] Show S2 - 03 (1080p).mkv", 3));
        Assert.Equal((one, 3), ShowSearch.ForRelease(rows, one, "[Grp] Show - 03 (1080p).mkv", 3));
        // A season that isn't tracked: no episode here, so nothing can call it season 1's duplicate.
        Assert.Equal((one, (int?)null), ShowSearch.ForRelease(rows, one, "[Grp] Show S4 - 03 (1080p).mkv", 3));
    }

    private static readonly ResolvedAnime[] ReZero =
    [
        SeasonLayoutTests.A(31240, "Re:Zero kara Hajimeru Isekai Seikatsu", 25, 2016),
        SeasonLayoutTests.A(39587, "Re:Zero kara Hajimeru Isekai Seikatsu 2nd Season", 13, 2020),
        SeasonLayoutTests.A(42203, "Re:Zero kara Hajimeru Isekai Seikatsu 2nd Season Part 2", 12, 2021),
        SeasonLayoutTests.A(61316, "Re:Zero kara Hajimeru Isekai Seikatsu 4th Season", 19, 2026),
    ];

    [Fact]
    public void A_show_page_lists_known_seasons_with_what_is_on_disk()
    {
        const string show = "ReZero kara Hajimeru Isekai Seikatsu (2016)";
        Video(show, "Season 04", "[Grp] Show S4 - 01.mkv");
        Video(show, "Season 04", "[Grp] Show S4 - 02.mkv");
        Video(show, "Season 05", "[Grp] Show S5 - 01.mkv");
        Video(show, "Season 00", "Memory Snow.mkv");
        Video(show, "Extras", "NCOP.mkv");
        Video(show, "Re Zero Director's Cut", "Cut - 01.mkv");
        var series = Row(33, "Re:Zero kara Hajimeru Isekai Seikatsu", total: 25, mal: 31240);

        var items = ShowLibrary.Seasons(series, [series], new SeasonLayoutTests.Chain(ReZero), _library);

        Assert.Equal(["Season 1", "Season 2", "Season 2 Part 2", "Season 4", "Season 5", "Specials", "Re Zero Director's Cut", "Extras"],
            items.Select(i => i.Label));
        Assert.Equal(33, items[0].Row!.Id);
        Assert.Null(items[1].Row);
        Assert.Equal(2, items[3].FilesOnDisk);
        Assert.Equal(61316, items[3].Entry!.MalId);
        Assert.Null(items[4].Entry);   // only on disk: the database doesn't know it
        Assert.Equal(1, items[^1].FilesOnDisk);
    }

    [Fact]
    public void A_show_tracked_under_its_own_name_keeps_it_for_added_seasons_but_arcs_stay_out()
    {
        var chain = new SeasonLayoutTests.Chain(
            SeasonLayoutTests.A(1, "Shiguang Dailiren", 11, 2021),
            SeasonLayoutTests.A(2, "Shiguang Dailiren II", 12, 2023),
            SeasonLayoutTests.A(3, "Shiguang Dailiren: Yingdu Pian", 6, 2024),
            SeasonLayoutTests.A(4, "Shiguang Dailiren III", 12, 2026));
        var series = Row(20, "Link Click S3", 3, mal: 4);

        var items = ShowLibrary.Seasons(series, [series], chain, null);

        Assert.Equal(["Season 1", "Season 2", "Season 3"], items.Select(i => i.Label));
        var added = ShowLibrary.NewSeason(items[1].Entry!, 2, series);
        Assert.Equal("Link Click S2", added.Title);
        Assert.Equal(MonitoringState.Paused, added.MonitoringState);
        Assert.Equal("Link Click", ShowLibrary.NewSeason(items[0].Entry!, 1, series).Title);
    }

    [Fact]
    public void A_show_keeps_the_folder_it_has()
    {
        Directory.CreateDirectory(Path.Combine(_library, "Black Clover"));
        Directory.CreateDirectory(Path.Combine(_library, "Hunter x Hunter (1999)"));

        Assert.Equal(Path.Combine("Black Clover", "Season 01", "x.mkv"),
            LibraryFiling.InExistingShowFolder(_library, Path.Combine("Black Clover (2017)", "Season 01", "x.mkv")));
        // Same name, another year: another show.
        Assert.Equal(Path.Combine("Hunter x Hunter (2011)", "Season 01", "x.mkv"),
            LibraryFiling.InExistingShowFolder(_library, Path.Combine("Hunter x Hunter (2011)", "Season 01", "x.mkv")));
        Assert.Equal(Path.Combine("Other", "Season 01", "x.mkv"),
            LibraryFiling.InExistingShowFolder(_library, Path.Combine("Other", "Season 01", "x.mkv")));
    }

    [Theory]
    [InlineData("A story.\n\n(Source: Crunchyroll)\n\nNote: Screened early.", "A story.")]
    [InlineData("A story. (Source: Anime News Network)\n\nNotes:", "A story.")]
    [InlineData("One part.\n\nAnother part.\n\nNotes: Aired on a Tuesday.", "One part.\nAnother part.")]
    [InlineData("A story about (sourcing) ingredients.", "A story about (sourcing) ingredients.")]
    public void The_hero_shows_the_story_without_its_credits(string synopsis, string story) =>
        Assert.Equal(story, Sentrychan.UI.ViewModels.SeriesDetailViewModel.CleanSynopsis(synopsis));

    [Theory]
    [InlineData("Extras", true)]
    [InlineData("NC", true)]
    [InlineData("OVAs", true)]
    [InlineData("Re Zero Director's Cut", true)]
    [InlineData("Season 01", false)]
    [InlineData("Part 2", false)]
    public void Side_folders_are_told_from_seasons(string folder, bool side) =>
        Assert.Equal(side, BatchFiling.IsSideFolder(folder));
}
