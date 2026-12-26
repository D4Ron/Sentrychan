using Sentrychan.Core.Library;
using Sentrychan.Core.Models;

namespace Sentrychan.Tests;

public class AirInfoTests
{
    private static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    private static Series Show(string status, int? total, int? next = null, double inDays = 0) => new()
    {
        AiringStatus = status, TotalEpisodes = total, NextEpisode = next, NextEpisodeAt = next == null ? null : Now.AddDays(inDays),
    };

    [Fact]
    public void The_last_aired_episode_is_known_from_the_next_one()
    {
        Assert.Equal(5, AirInfo.LastAired(Show("Currently Airing", 12, 6, 2), Now));
        Assert.Equal(6, AirInfo.LastAired(Show("Currently Airing", 12, 6, -1), Now));
        Assert.Equal(6, AirInfo.LastAired(Show("Currently Airing", 12, 6, -40), Now)); // old news: no guessing upwards
        Assert.Equal(12, AirInfo.LastAired(Show("Finished Airing", 12), Now));
        Assert.Equal(0, AirInfo.LastAired(Show("Not yet aired", 12), Now));
        Assert.Equal(0, AirInfo.LastAired(Show("Not yet aired", 12, 1, 9), Now));
        Assert.Null(AirInfo.LastAired(Show("Currently Airing", 12), Now));
    }

    [Fact]
    public void An_episodes_date_counts_in_weeks_and_the_last_one_is_kept_when_a_show_ends()
    {
        var show = Show("Currently Airing", 12, 11, 2);
        Assert.Equal(Now.AddDays(9), AirInfo.At(show, 12));
        Assert.Equal(Now.AddDays(-5), AirInfo.At(show, 10));

        Assert.True(AirInfo.Note(show, 12, new DateTimeOffset(Now.AddDays(-3))));
        Assert.False(AirInfo.Note(show, null, null));
        show.AiringStatus = "Finished Airing";
        Assert.True(AirInfo.JustFinished(show, Now));
        Assert.False(AirInfo.JustFinished(show, Now.AddDays(60)));
    }
}
