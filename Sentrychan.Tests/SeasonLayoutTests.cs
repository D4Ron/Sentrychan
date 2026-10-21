using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;

namespace Sentrychan.Tests;

public class SeasonLayoutTests
{
    /// <summary>A season chain and nothing else — all the layout reads.</summary>
    internal sealed class Chain(params ResolvedAnime[] chain) : ITitleResolverService
    {
        public bool IsReady => true;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ParsedRelease ParseRelease(string releaseName) => throw new NotSupportedException();
        public ResolvedAnime? ResolveRelease(string releaseName) => null;
        public ResolvedAnime? ResolveTitle(string title, int season = 1) => null;
        public List<ResolvedAnime> Search(string query, int limit = 20) => [];
        public ResolvedAnime? GetByMalId(int malId) => chain.FirstOrDefault(a => a.MalId == malId);
        public IReadOnlyList<ResolvedAnime> GetSeasonChain(int malId) => chain.Any(a => a.MalId == malId) ? chain : [];
    }

    internal static ResolvedAnime A(int id, string title, int? eps, int year = 2020, string status = "FINISHED") =>
        new(id, title, eps, null, null, year, "FALL", status, "TV");

    internal static readonly ResolvedAnime[] Mushoku =
    [
        A(1, "Mushoku Tensei: Isekai Ittara Honki Dasu", 11, 2021),
        A(2, "Mushoku Tensei: Isekai Ittara Honki Dasu Part 2", 12, 2021),
        A(3, "Mushoku Tensei II: Isekai Ittara Honki Dasu", 12, 2023),
        A(4, "Mushoku Tensei II: Isekai Ittara Honki Dasu Part 2", 12, 2024),
        A(5, "Mushoku Tensei III: Isekai Ittara Honki Dasu", 14, 2026, "ONGOING"),
    ];

    [Fact]
    public void Parts_continue_their_season_and_can_be_kept_apart()
    {
        var r = new Chain(Mushoku);
        Assert.Equal(
            [new(1, 0), new(1, 11), new(2, 0), new(2, 12), new SeasonPlacement(3, 0)],
            Mushoku.Select(a => SeasonLayout.Place(r, a.MalId, a.CanonicalTitle, separateParts: false)));
        Assert.Equal([1, 2, 3, 4, 5],
            Mushoku.Select(a => SeasonLayout.Place(r, a.MalId, a.CanonicalTitle, separateParts: true)!.Season));
        // Tracked under a release-style title, the season is the same.
        Assert.Equal(new SeasonPlacement(3, 0), SeasonLayout.Place(r, 5, "Mushoku Tensei S3", false));
    }

    private static readonly ResolvedAnime[] Bleach =
    [
        A(269, "Bleach", 366, 2004),
        A(41467, "Bleach: Sennen Kessen-hen", 13, 2022),
        A(53998, "Bleach: Sennen Kessen-hen - Ketsubetsu-tan", 13, 2023),
        A(56784, "Bleach: Sennen Kessen-hen - Soukoku-tan", 14, 2024),
        A(60636, "Bleach: Sennen Kessen-hen - Kashin-tan", 12, 2026, "ONGOING"),
    ];

    [Fact]
    public void An_arc_named_on_its_own_gets_its_own_folder_from_season_1()
    {
        var r = new Chain(Bleach);
        Assert.Equal(new SeasonPlacement(1, 0, 2022), SeasonLayout.Place(r, 41467, Bleach[1].CanonicalTitle, false));
        Assert.Equal(new SeasonPlacement(1, 40, 2022), SeasonLayout.Place(r, 60636, Bleach[4].CanonicalTitle, false));
        Assert.Equal(new SeasonPlacement(1, 0), SeasonLayout.Place(r, 269, "Bleach", false));
        Assert.Equal(LibraryShows.ShowKey("Bleach: Sennen Kessen-hen"), LibraryShows.ShowKey(Bleach[4].CanonicalTitle));
        Assert.NotEqual(LibraryShows.ShowKey("Bleach"), LibraryShows.ShowKey(Bleach[4].CanonicalTitle));
    }

    [Fact]
    public void A_season_with_its_own_name_tracked_under_the_shows_title_stays_in_the_shows_folder()
    {
        var r = new Chain(
            A(40748, "Jujutsu Kaisen", 24, 2020),
            A(51009, "Jujutsu Kaisen 2nd Season", 23, 2023),
            A(57658, "Jujutsu Kaisen: Shimetsu Kaiyuu - Zenpen", 12, 2026),
            A(63824, "Jujutsu Kaisen: Shimetsu Kaiyuu - Kouhen", null, 2026, "UPCOMING"));
        Assert.Equal(new SeasonPlacement(3, 0), SeasonLayout.Place(r, 57658, "Jujutsu Kaisen S3", false));
        Assert.Equal(new SeasonPlacement(3, 12), SeasonLayout.Place(r, 63824, "Jujutsu Kaisen S3 Part 2", false));
        Assert.Equal(new SeasonPlacement(1, 12, 2026), SeasonLayout.Place(r, 63824, "Jujutsu Kaisen: Shimetsu Kaiyuu - Kouhen", false));
    }

    [Fact]
    public void A_later_cour_is_filed_in_its_arcs_folder_with_the_season_numbers_continued()
    {
        var before = SeasonLayout.Resolver;
        SeasonLayout.Resolver = new Chain(Bleach);
        try
        {
            var cour2 = new Series { Id = 2, MalId = 53998, Title = Bleach[2].CanonicalTitle, Year = 2023 };
            var (relative, renamed) = LibraryFiling.Destination(NamingTemplate.Default, cour2, [cour2],
                "[Grp] Bleach - Sennen Kessen-hen - Ketsubetsu-tan - 01 (1080p).mkv", 1, 1);
            Assert.True(renamed);
            Assert.Equal(Path.Combine("Bleach Sennen Kessen-hen (2022)", "Season 01", "Bleach Sennen Kessen-hen S01E14.mkv"), relative);

            var separate = new Series { Id = 2, MalId = 53998, Title = Bleach[2].CanonicalTitle, Year = 2023, SeparateParts = true };
            Assert.Equal(Path.Combine("Bleach Sennen Kessen-hen (2022)", "Season 02", "Bleach Sennen Kessen-hen S02E01.mkv"),
                LibraryFiling.Destination(NamingTemplate.Default, separate, [separate], "x - 01.mkv", 1, 1).Relative);
        }
        finally { SeasonLayout.Resolver = before; }
    }

    private static readonly ResolvedAnime[] ReZero =
    [
        A(31240, "Re:Zero kara Hajimeru Isekai Seikatsu", 25, 2016),
        A(39587, "Re:Zero kara Hajimeru Isekai Seikatsu 2nd Season", 13, 2020),
        A(42203, "Re:Zero kara Hajimeru Isekai Seikatsu 2nd Season Part 2", 12, 2021),
    ];

    // The layout of a real batch (Oct 2026) that filed endings, director's-cut episodes and season 2's
    // second half as season 1's episodes, and left season 1's own episodes behind as "already there".
    private static string[] ReZeroBatch(string root)
    {
        string F(string folder, string name) => Path.Combine(root, folder, name + ".mkv");
        var files = new List<string> { F("NC", "ED 01"), F("NC", "ED 01v2"), F("NC", "ED 02"), F("NC", "ED 03"), F("NC", "ED 04") };
        files.AddRange(Enumerable.Range(1, 4).Select(i => F("NC", $"OP {i:00}")));
        files.AddRange(Enumerable.Range(1, 25).Select(i => F("[Grp] Re Zero", $"[Grp] Re Zero - {i:00}")));
        files.AddRange(Enumerable.Range(1, 13).Select(i => F("[Grp] Re Zero Director's Cut", $"[Grp] Re Zero Director's Cut - {i:00}")));
        files.Add(F("[Grp] Re Zero OVAs (Movie)", "[Grp] Re Zero Memory Snow"));
        files.Add(F("[Grp] Re Zero OVAs (Movie)", "[Grp] Re Zero Frozen Bonds"));
        files.AddRange(Enumerable.Range(1, 25).Select(i => F("[Grp] Re Zero Season 02", $"[Grp] Re Zero Season 02 - {i:00}")));
        return files.ToArray();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_batch_of_several_seasons_cuts_and_extras_files_each_where_it_belongs(bool seasonFamilyKnown)
    {
        var before = SeasonLayout.Resolver;
        SeasonLayout.Resolver = seasonFamilyKnown ? new Chain(ReZero) : null;
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "[Grp] Re Zero (Season 01 + Season 02 + Director's Cut + OVAs + Movies)");
            var series = new Series { Id = 33, MalId = 31240, Title = "Re:Zero kara Hajimeru Isekai Seikatsu", SeasonNumber = 1, TotalEpisodes = 25, Year = 2016 };
            var plan = BatchFiling.Plan(NamingTemplate.Default, series, [series], root, ReZeroBatch(root));
            var to = plan.ToDictionary(p => Path.GetRelativePath(root, p.Source), p => p);
            const string show = "ReZero kara Hajimeru Isekai Seikatsu (2016)";
            string At(params string[] parts) => Path.Combine([show, .. parts]);

            Assert.Equal(At("Extras", "ED 01.mkv"), to[Path.Combine("NC", "ED 01.mkv")].Relative);
            Assert.Equal(At("Extras", "OP 04.mkv"), to[Path.Combine("NC", "OP 04.mkv")].Relative);
            Assert.Null(to[Path.Combine("NC", "ED 02.mkv")].Episode);

            var s1e05 = to[Path.Combine("[Grp] Re Zero", "[Grp] Re Zero - 05.mkv")];
            Assert.Equal(At("Season 01", "ReZero kara Hajimeru Isekai Seikatsu S01E05.mkv"), s1e05.Relative);
            Assert.Equal((33, 5), (s1e05.SeriesId, s1e05.Episode));

            var s2e14 = to[Path.Combine("[Grp] Re Zero Season 02", "[Grp] Re Zero Season 02 - 14.mkv")];
            Assert.Equal(At("Season 02", "ReZero kara Hajimeru Isekai Seikatsu S02E14.mkv"), s2e14.Relative);
            Assert.Null(s2e14.Episode); // not an episode of the season-1 series it was downloaded for

            Assert.Equal(At("Re Zero Director's Cut", "[Grp] Re Zero Director's Cut - 05.mkv"),
                to[Path.Combine("[Grp] Re Zero Director's Cut", "[Grp] Re Zero Director's Cut - 05.mkv")].Relative);
            Assert.Equal(At("Season 00", "[Grp] Re Zero Memory Snow.mkv"),
                to[Path.Combine("[Grp] Re Zero OVAs (Movie)", "[Grp] Re Zero Memory Snow.mkv")].Relative);

            Assert.All(plan, p => Assert.NotNull(p.Relative));
            Assert.Equal(plan.Count, plan.Select(p => p.Relative).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(Enumerable.Range(1, 25), plan.Where(p => p.SeriesId == 33).Select(p => p.Episode!.Value).Order());
        }
        finally { SeasonLayout.Resolver = before; }
    }

    [Fact]
    public void With_renaming_off_a_batch_keeps_its_release_names_in_the_season_folders()
    {
        var root = Path.Combine(Path.GetTempPath(), "batch");
        var series = new Series { Id = 33, MalId = 0, Title = "Re:Zero kara Hajimeru Isekai Seikatsu", SeasonNumber = 1, TotalEpisodes = 25, Year = 2016 };
        var plan = BatchFiling.Plan(NamingTemplate.Default.WithRenaming(false), series, [series], root, ReZeroBatch(root));

        var s2e14 = plan.Single(p => p.Source.EndsWith("Season 02 - 14.mkv"));
        Assert.Equal(Path.Combine("ReZero kara Hajimeru Isekai Seikatsu (2016)", "Season 02", "[Grp] Re Zero Season 02 - 14.mkv"), s2e14.Relative);
        Assert.All(plan, p => Assert.False(p.Renamed));
        Assert.Equal(25, plan.Count(p => p.SeriesId == 33)); // still counted as the series' episodes
    }

    [Fact]
    public void Two_files_of_one_batch_never_take_the_same_name()
    {
        var root = Path.Combine(Path.GetTempPath(), "batch");
        var series = new Series { Id = 7, Title = "Show", SeasonNumber = 1, TotalEpisodes = 12, Year = 2020 };
        // Two releases of episode 3 in one download: neither may win the name and push the other out.
        string[] files = [Path.Combine(root, "a", "[A] Show - 03.mkv"), Path.Combine(root, "b", "[B] Show - 03.mkv"), Path.Combine(root, "a", "[A] Show - 04.mkv")];
        var plan = BatchFiling.Plan(NamingTemplate.Default, series, [series], root, files);

        Assert.Equal(Path.Combine("Show (2020)", "Season 01", "[A] Show - 03.mkv"), plan[0].Relative);
        Assert.Equal(Path.Combine("Show (2020)", "Season 01", "[B] Show - 03.mkv"), plan[2].Relative);
        Assert.Equal(Path.Combine("Show (2020)", "Season 01", "Show S01E04.mkv"), plan[1].Relative);
        Assert.Null(plan[0].Episode);
    }
}
