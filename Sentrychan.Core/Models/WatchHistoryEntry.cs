using System;

namespace Sentrychan.Core.Models;

public class WatchHistoryEntry
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public int EpisodeNumber { get; set; }
    public DateTime WatchedAt { get; set; } = DateTime.UtcNow;
    public string Source { get; set; } = "Manual"; // see WatchSource

    // Navigation
    public Series? Series { get; set; }
}

public static class WatchSource
{
    /// <summary>"Mark as downloaded": the user has it, whatever the disk says. Not about watching.</summary>
    public const string Manual = "Manual";
    /// <summary>Watched to the end, here or by the user's word.</summary>
    public const string Seen = "Seen";
    /// <summary>Begun, and left in the middle.</summary>
    public const string Started = "Started";
    public const string WatchParty = "Watch Party";
}
