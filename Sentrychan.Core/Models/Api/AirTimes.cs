using System.Globalization;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Models.Api;

/// <summary>
/// When a show airs, in the viewer's own time. The pages used to print the Japanese weekday and hour,
/// and only for shows with an episode still to come, so half a season sat under "no date".
/// </summary>
public static class AirTimes
{
    /// <summary>The next episode and when it airs, moved on by whole weeks when the stored date has passed.</summary>
    public static (int Episode, DateTimeOffset At)? Next(AnimeResult show, DateTimeOffset now)
    {
        if (show.NextEpisode is not { } episode || show.NextEpisodeAt is not { } at) return null;
        while (at <= now)
        {
            at = at.AddDays(7);
            episode++;
            if (show.Episodes is { } all && episode > all) return null;
        }
        return (episode, at.ToLocalTime());
    }

    /// <summary>The weekday it airs on here: of the next episode, else of the first.</summary>
    public static DayOfWeek? Day(AnimeResult show)
    {
        if (show.NextEpisodeAt is { } at) return at.ToLocalTime().DayOfWeek;
        return Start(show) is { } start && show.StartDayKnown ? start.DayOfWeek : null;
    }

    public static DateTime? Start(AnimeResult show) =>
        DateTimeOffset.TryParse(show.Aired?.From, CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ? from.Date : null;

    /// <summary>"Ep 5 Fri 17:30", "Starts 8 January", "Finished, 12 episodes".</summary>
    public static string Line(AnimeResult show, DateTimeOffset now)
    {
        var c = CultureInfo.InvariantCulture;
        if (Next(show, now) is { } next)
        {
            var days = (next.At.Date - now.ToLocalTime().Date).Days;
            var when = days switch
            {
                0 => "today " + next.At.ToString("HH:mm", c),
                1 => "tomorrow " + next.At.ToString("HH:mm", c),
                < 7 => next.At.ToString("ddd HH:mm", c),
                _ => "on " + next.At.ToString("d MMM", c),
            };
            return next.Episode == 1 ? $"Starts {(days >= 7 ? when[3..] : when)}" : $"Ep {next.Episode} {when}";
        }
        var status = AiringStatusNormalizer.Normalize(show.Status);
        if (status == AiringStatusNormalizer.NotYetAired)
            return Start(show) is not { } start ? "No date yet"
                : show.StartDayKnown ? $"Starts {start.ToString(start.Year == now.Year ? "d MMMM" : "d MMMM yyyy", c)}"
                : show.StartMonthKnown ? $"Starts in {start.ToString("MMMM yyyy", c)}" : $"Sometime in {start.Year}";
        if (status == AiringStatusNormalizer.Finished)
            return show.Type == "Movie" ? "Out now" : show.Episodes is > 1 and var n ? $"Finished, {n} episodes" : "Finished";
        return status == AiringStatusNormalizer.Airing ? "On air" : string.Empty;
    }
}
