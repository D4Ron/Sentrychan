using Sentrychan.Core.Library;
using Xunit;

namespace Sentrychan.Tests;

/// <summary>
/// The ways names in the wild say which season and episode they are. Titles are invented; the shapes aren't.
/// An episode of -1 means "none", a season of -1 "doesn't say".
/// </summary>
public sealed class ReleaseNameShapesTests
{
    [Theory]
    // The everyday shapes
    [InlineData("[Group] Night Patrol - 05 (1080p) [ABCD1234].mkv", "Night Patrol", -1, 5)]
    [InlineData("[Group] Night Patrol - 05v2 (1080p).mkv", "Night Patrol", -1, 5)]
    [InlineData("[Group] Night Patrol - 1151 (1080p).mkv", "Night Patrol", -1, 1151)]
    [InlineData("[Group] Night Patrol S2 - 05 (1080p).mkv", "Night Patrol", 2, 5)]
    [InlineData("[Group] Night Patrol - S02E05 (WEB 1080p).mkv", "Night Patrol", 2, 5)]
    [InlineData("Night.Patrol.S02E05.1080p.WEB-DL.AAC2.0.H.264-GRP.mkv", "Night Patrol", 2, 5)]
    [InlineData("Night.Patrol.S02E05.The.Long.Watch.1080p.WEB.H.264-GRP.mkv", "Night Patrol", 2, 5)]
    [InlineData("Night Patrol S02E05-The Long Watch.mkv", "Night Patrol", 2, 5)]
    [InlineData("Night Patrol 2nd Season - 05.mkv", "Night Patrol", 2, 5)]
    [InlineData("[Group] Night Patrol Season 2 - 05.mkv", "Night Patrol", 2, 5)]
    // Words around the number
    [InlineData("Night Patrol Episode 5.mkv", "Night Patrol", -1, 5)]
    [InlineData("Night Patrol Ep 05 [720p].mkv", "Night Patrol", -1, 5)]
    [InlineData("Night Patrol Ep.05.mkv", "Night Patrol", -1, 5)]
    [InlineData("Night Patrol EP05.mkv", "Night Patrol", -1, 5)]
    [InlineData("Night Patrol E05.mkv", "Night Patrol", -1, 5)]
    [InlineData("Night Patrol Season 2 Episode 5.mkv", "Night Patrol", 2, 5)]
    [InlineData("Night Patrol - Season 2 - Episode 05 - The Long Watch.mkv", "Night Patrol", 2, 5)]
    [InlineData("Night Patrol S2 E5.mkv", "Night Patrol", 2, 5)]
    [InlineData("Night Patrol S02 - E05.mkv", "Night Patrol", 2, 5)]
    [InlineData("Night Patrol S02EP05.mkv", "Night Patrol", 2, 5)]
    [InlineData("Night Patrol 2x05.mkv", "Night Patrol", 2, 5)]
    [InlineData("[Group] Night Patrol - 05 END [1080p].mkv", "Night Patrol", -1, 5)]
    [InlineData("[Group][Night Patrol][05][1080p].mkv", "Night Patrol", -1, 5)]
    [InlineData("[Group] Night Patrol [05][1080p][HEVC].mkv", "Night Patrol", -1, 5)]
    [InlineData("[Group] Night Patrol 第05話 [1080p].mkv", "Night Patrol", -1, 5)]
    [InlineData("[Group] 夜回り 第2期 第05話 [1080p].mkv", "夜回り", 2, 5)]
    [InlineData("[Group] Night Patrol #05.mkv", "Night Patrol", -1, 5)]
    [InlineData("05 - The Long Watch.mkv", "", -1, 5)]
    [InlineData("E05.mkv", "", -1, 5)]
    [InlineData("Episode 05.mkv", "", -1, 5)]
    [InlineData("S02E05.mkv", "", 2, 5)]
    // Numbers that belong to the title
    [InlineData("[Group] Room 86 - 05 [1080p].mkv", "Room 86", -1, 5)]
    [InlineData("[Group] 86 Lanterns - 05 [1080p].mkv", "86 Lanterns", -1, 5)]
    [InlineData("[Group] Night Patrol 2 - 05 [1080p].mkv", "Night Patrol", 2, 5)]
    // Numbers that are something else
    [InlineData("Night Patrol 2024 [1080p].mkv", "Night Patrol", -1, -1)]
    [InlineData("Night Patrol (2024) [1080p].mkv", "Night Patrol", -1, -1)]
    [InlineData("Night Patrol (2024) - 05 [1080p].mkv", "Night Patrol", -1, 5)]
    [InlineData("Night Patrol (2024) - S01E05 - The Long Watch [1080p].mkv", "Night Patrol", 1, 5)]
    [InlineData("Night.Patrol.2024.1080p.BluRay.x264-GRP.mkv", "Night Patrol", -1, -1)]
    [InlineData("[Group] Night Patrol - 12.5 [1080p].mkv", "Night Patrol", -1, -1)]
    // Parts
    [InlineData("[Group] Night Patrol Part 2 - 05.mkv", "Night Patrol", 2, 5)]
    [InlineData("[Group] Night Patrol S3 Part 2 - 05.mkv", "Night Patrol", 3, 5)]
    // Season zero and specials
    [InlineData("Night Patrol S00E03.mkv", "Night Patrol", 0, 3)]
    public void One_episode(string name, string title, int season, int episode)
    {
        var p = ReleaseNameParser.Parse(name);
        Assert.Equal((title, season, episode, false), (p.Title, p.Season ?? -1, p.Episode ?? -1, p.IsEpisodeRange));
    }

    [Theory]
    [InlineData("[Group] Night Patrol (01-12) [1080p]", -1)]
    [InlineData("[Group] Night Patrol 01-12 [1080p]", -1)]
    [InlineData("[Group] Night Patrol - 01 ~ 12 [1080p]", -1)]
    [InlineData("[Group] Night Patrol S02E01-E12 [1080p]", 2)]
    [InlineData("[Group] Night Patrol S02E01-12 [1080p]", 2)]
    [InlineData("[Group] Night Patrol S2 (01-12) [1080p]", 2)]
    [InlineData("Night Patrol S02E01E02.mkv", 2)]
    public void Several_episodes(string name, int season)
    {
        var p = ReleaseNameParser.Parse(name);
        Assert.True(p.IsEpisodeRange, "a range");
        Assert.Equal(season, p.Season ?? -1);
        Assert.StartsWith("Night Patrol", p.Title);
    }

    [Theory]
    [InlineData("[Group] Night Patrol - OVA 2.mkv")]
    [InlineData("[Group] Night Patrol OVA - 02 [1080p].mkv")]
    [InlineData("[Group] Night Patrol - SP2 [1080p].mkv")]
    [InlineData("[Group] Night Patrol - Special 2.mkv")]
    [InlineData("[Group] Night Patrol - S02SP02.mkv")]
    public void Specials(string name)
    {
        var p = ReleaseNameParser.Parse(name);
        Assert.True(p.IsSpecial);
        Assert.Equal(("Night Patrol", 2), (p.Title, p.Episode));
    }

    [Fact]
    public void Every_reader_agrees()
    {
        var feed = new Sentrychan.Core.Services.TitleResolverService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Sentrychan.Core.Services.TitleResolverService>.Instance);
        var old = new Sentrychan.Core.Services.EpisodeNormalizer();
        foreach (var name in new[]
                 {
                     "[Group] Night Patrol S2 - 05 (1080p).mkv", "Night Patrol S02EP05.mkv", "[Group] 夜回り 第2期 第05話 [1080p].mkv",
                     "Night Patrol S02E05-The Long Watch.mkv", "Night Patrol 2nd Season - 05.mkv", "Night Patrol 2x05.mkv",
                 })
        {
            var file = ReleaseNameParser.Parse(name);
            var release = feed.ParseRelease(name);
            Assert.Equal((name, file.Title, file.Season, file.Episode), (name, release.Title, (int?)release.Season, release.Episode));
            Assert.Equal(5, old.ExtractEpisodeNumber(name));
        }
        Assert.Null(feed.ParseRelease("Night Patrol 2024 [1080p].mkv").Episode);
        Assert.True(feed.ParseRelease("[Group] Night Patrol S02E01-E12 [1080p]").IsBatch);
        var part = feed.ParseRelease("[Group] Night Patrol Part 2 - 05.mkv");
        Assert.Equal((2, true), (part.Part ?? 0, part.SeasonIsPart));
        Assert.Equal((3, 2, false), feed.ParseRelease("[Group] Night Patrol S3 Part 2 - 05.mkv") is var p ? (p.Season, p.Part ?? 0, p.SeasonIsPart) : default);
    }
}
