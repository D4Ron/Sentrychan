namespace Sentrychan.Core.Models;

public enum JobStatus { Pending, Downloading, Completed, Failed }
public enum DownloadBackend { SystemDefault, FDM, QBittorrent, MonoTorrent }

public class DownloadJob
{
    public int Id { get; set; }

    /// <summary>Null for standalone downloads (series not in the library).</summary>
    public int? SeriesId { get; set; }
    public int EpisodeNumber { get; set; }
    public string DownloadLink { get; set; } = string.Empty;
    public string RssTitle { get; set; } = string.Empty;
    public JobStatus Status { get; set; } = JobStatus.Pending;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public string? TorrentHash { get; set; }
    public string? ExpectedFileName { get; set; }
    public string? FinalFilePath { get; set; }
    public DownloadBackend Backend { get; set; } = DownloadBackend.SystemDefault;

    /// <summary>
    /// Its place in the queue: waiting downloads start in this order. Null for rows from before the
    /// queue could be reordered, which keep the order they were added in (see <see cref="QueueOrder"/>).
    /// </summary>
    public DateTime? QueuedAt { get; set; }

    /// <summary>Paused by the user: it holds no slot and stays paused across restarts.</summary>
    public bool IsPaused { get; set; }

    /// <summary>How far it had got when it was last held or paused, 0–100. The live figure comes from the engine.</summary>
    public double Progress { get; set; }

    /// <summary>
    /// When it was last seen to have got further. A torrent that nobody shares stays at the same percentage
    /// through every restart, and this is what says for how long.
    /// </summary>
    public DateTime? MovedAt { get; set; }

    /// <summary>Why it failed, in words for the user.</summary>
    public string? FailureReason { get; set; }

    public DateTime QueueOrder => QueuedAt ?? CreatedAt;

    // Navigation — null for standalone downloads
    public Series? Series { get; set; }
}
