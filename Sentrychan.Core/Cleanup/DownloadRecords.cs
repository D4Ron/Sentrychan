using Sentrychan.Core.Models;

namespace Sentrychan.Core.Cleanup;

/// <summary>Why a line on the Downloads page has served its purpose.</summary>
public enum StaleReason { FileGone, ListedTwice, Superseded, OldFailure, OldFinish }

/// <summary>
/// Picks the download records nobody needs any more. Only ever records of what's over: a download that
/// runs, waits or is paused is never one of them, however old it is.
/// </summary>
public static class DownloadRecords
{
    /// <summary>How long a finished download stays listed while its file is still there.</summary>
    public static readonly TimeSpan FinishedKept = TimeSpan.FromDays(30);

    /// <summary>How long a failure stays, so there's time to see it and try again.</summary>
    public static readonly TimeSpan FailureKept = TimeSpan.FromDays(7);

    /// <summary>Looks at the files too, so call it off the UI thread.</summary>
    /// <param name="library">The library folder. While it can't be reached, no file counts as gone.</param>
    public static IReadOnlyDictionary<int, StaleReason> FindStale(IReadOnlyCollection<DownloadJob> jobs, string? library, DateTime now)
    {
        var filesAnswer = string.IsNullOrWhiteSpace(library) || Directory.Exists(library);

        // A file filed twice (a repair, a second try) is one episode: its latest record is enough.
        var latest = jobs.Where(j => j.Status == JobStatus.Completed && HasPath(j))
            .GroupBy(j => j.FinalFilePath!, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(j => (j.CompletedAt ?? j.CreatedAt, j.Id))!.Id).ToHashSet();

        // What came of an episode in the end, or is about to.
        var settled = jobs.Where(j => j.Status != JobStatus.Failed && j is { SeriesId: not null, EpisodeNumber: > 0 })
            .Select(j => (j.SeriesId, j.EpisodeNumber)).ToHashSet();
        var settledTorrents = jobs.Where(j => j.Status != JobStatus.Failed && !string.IsNullOrEmpty(j.TorrentHash))
            .Select(j => j.TorrentHash!).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var stale = new Dictionary<int, StaleReason>();
        foreach (var job in jobs)
            if (ReasonFor(job) is { } reason) stale[job.Id] = reason;
        return stale;

        StaleReason? ReasonFor(DownloadJob job)
        {
            if (job.Status == JobStatus.Completed)
            {
                if (HasPath(job) && !latest.Contains(job.Id)) return StaleReason.ListedTwice;
                if (HasPath(job) && filesAnswer && IsGone(job.FinalFilePath!)) return StaleReason.FileGone;
                return now - (job.CompletedAt ?? job.CreatedAt) > FinishedKept ? StaleReason.OldFinish : null;
            }
            if (job.Status != JobStatus.Failed) return null;
            if ((job.EpisodeNumber > 0 && settled.Contains((job.SeriesId, job.EpisodeNumber)))
                || (!string.IsNullOrEmpty(job.TorrentHash) && settledTorrents.Contains(job.TorrentHash))) return StaleReason.Superseded;
            return now - LastTouched(job) > FailureKept ? StaleReason.OldFailure : null;
        }
    }

    /// <summary>A private download's record says only that it's in the vault; there's no file to look for.</summary>
    private static bool HasPath(DownloadJob job) => !string.IsNullOrEmpty(job.FinalFilePath) && job.FinalFilePath != "vault";

    private static bool IsGone(string path) => !File.Exists(path) && !Directory.Exists(path) && CleanupService.DriveAnswers(path);

    // One that was tried again last night isn't an old failure, whenever it was first added.
    private static DateTime LastTouched(DownloadJob job) =>
        new[] { job.CreatedAt, job.QueuedAt ?? DateTime.MinValue, job.CompletedAt ?? DateTime.MinValue }.Max();
}
