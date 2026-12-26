using Sentrychan.Core.Models;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Library;

/// <summary>
/// Which episodes of a series exist yet. The library only knew how many a season will have, so nothing
/// could tell an episode that was missed from one that hasn't been shown: the feeds were trusted to have
/// everything, and gaps were searched for in the future.
/// </summary>
public static class AirInfo
{
    /// <summary>How long after its broadcast an episode is given to turn up before it's gone looking for.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromHours(4);

    /// <summary>
    /// The last episode shown by then; 0 when it hasn't begun, null when that isn't known. Never a guess
    /// upwards: with old information it's the last one that surely aired.
    /// </summary>
    public static int? LastAired(Series series, DateTime utcNow)
    {
        var status = AiringStatusNormalizer.Normalize(series.AiringStatus);
        int? last = series.NextEpisode is > 0 and var next && series.NextEpisodeAt is { } at
            ? utcNow >= at ? next : next - 1
            : null;
        if (status == AiringStatusNormalizer.Finished) return series.TotalEpisodes is > 0 ? series.TotalEpisodes : last;
        if (last == null) return status == AiringStatusNormalizer.NotYetAired ? 0 : null;
        return series.TotalEpisodes is > 0 and var total ? Math.Min(last.Value, total) : last;
    }

    /// <summary>When an episode is (or was) shown, counting in weeks from the one that's known.</summary>
    public static DateTime? At(Series series, int episode) =>
        series.NextEpisode is > 0 and var next && series.NextEpisodeAt is { } at ? at.AddDays(7.0 * (episode - next)) : null;

    /// <summary>
    /// Over, but only just: its last episode may still have to arrive. A show is marked as finished the
    /// day its last episode is broadcast, which is often before anyone has released it.
    /// </summary>
    public static bool JustFinished(Series series, DateTime utcNow) =>
        AiringStatusNormalizer.Normalize(series.AiringStatus) == AiringStatusNormalizer.Finished
        && series.NextEpisodeAt is { } at && utcNow - at < TimeSpan.FromDays(30);

    /// <summary>
    /// Keeps the date of the next episode. When there is no next one the last known date stays: it's when
    /// the final episode went out.
    /// </summary>
    /// <returns>True when something changed.</returns>
    public static bool Note(Series series, int? next, DateTimeOffset? at)
    {
        if (next is not > 0 || at == null) return false;
        var utc = at.Value.UtcDateTime;
        if (series.NextEpisode == next && series.NextEpisodeAt == utc) return false;
        (series.NextEpisode, series.NextEpisodeAt) = (next, utc);
        return true;
    }
}
