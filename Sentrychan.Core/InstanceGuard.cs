namespace Sentrychan.Core;

/// <summary>
/// One Sentrychan at a time (Program.cs holds <see cref="InstanceMutex"/>), and none at the same
/// time as a "Sentrychan Preview" from when that was an app of its own. Someone may still have one
/// installed: both work the same library and download folder, and would download and file everything
/// twice. If it's running at startup, this app starts with monitoring, downloads and filing paused.
///
/// Decided once at startup. If the other app quits, restarting this one resumes normally —
/// deliberately not automatic, so a half-finished download in one app is never picked up by the
/// other mid-flight.
/// </summary>
public static class InstanceGuard
{
    // The names every earlier build used, so an updated app and an older one still see each other.
    public const string InstanceMutex        = @"Global\Sentrychan_SingleInstance";
    public const string PreviewInstanceMutex = @"Global\SentrychanPreview_SingleInstance";

    /// <summary>True when an old Sentrychan Preview was running as this app started; see the class notes.</summary>
    public static bool PausedForOtherInstance { get; private set; }

    /// <summary>What the banner (and anything refused because of the pause) tells the user.</summary>
    public const string PausedMessage =
        "Sentrychan Preview is still running, so monitoring and downloads are paused here and nothing " +
        "downloads twice. Close it and restart Sentrychan to resume.";

    /// <summary>Called once at startup, after this app has taken its own instance mutex.</summary>
    public static void CheckOtherInstance()
    {
        if (IsHeldElsewhere(PreviewInstanceMutex)) PausedForOtherInstance = true;
    }

    /// <summary>
    /// Whether another process currently owns the named mutex. Merely existing isn't enough: on
    /// Linux and macOS a crashed process can leave the backing file behind, so the mutex is
    /// probed — if it can be taken (or was abandoned), nobody is running.
    /// </summary>
    public static bool IsHeldElsewhere(string mutexName)
    {
        Mutex? mutex;
        try
        {
            if (!Mutex.TryOpenExisting(mutexName, out mutex)) return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Exists but belongs to another Windows account's session. Assume it's live: pausing
            // needlessly is recoverable, downloading everything twice is not.
            return true;
        }

        using (mutex)
        {
            try
            {
                if (!mutex.WaitOne(0)) return true;
            }
            catch (AbandonedMutexException)
            {
                // The owner died without releasing it; we now own it.
            }
            mutex.ReleaseMutex();
            return false;
        }
    }
}
