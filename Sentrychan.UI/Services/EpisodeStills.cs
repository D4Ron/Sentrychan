using Sentrychan.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.Services;

/// <summary>
/// A still for each episode in the library, made once and kept in the app's cache. Only for files that lie
/// open in the library: private ones live in the vault, which keeps its own stills encrypted.
/// </summary>
public static class EpisodeStills
{
    private static readonly SemaphoreSlim One = new(1, 1);
    private static readonly HashSet<string> NoPicture = []; // tried since the start; these files show none
    private static bool _tidied;

    public static string Folder => AppPaths.Combine("cache", "stills");

    /// <summary>Named after the file's size and time, not its path: tidying the library renames and moves files.</summary>
    private static string? PathFor(string video)
    {
        try { return new FileInfo(video) is { Exists: true } f ? Path.Combine(Folder, $"{f.Length:x}-{f.LastWriteTimeUtc.Ticks:x}.jpg") : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The still if there is one already.</summary>
    public static string? Find(string video)
    {
        if (PathFor(video) is not { } path || !File.Exists(path)) return null;
        // Looked at within the last months: kept.
        try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(30)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return path;
    }

    /// <summary>Makes the missing ones in order, one at a time, and tells of each. Stops when asked to, between two frames.</summary>
    public static async Task MakeAsync(IReadOnlyList<string> videos, Action<string, string> made, CancellationToken ct)
    {
        if (!VideoSupport.IsAvailable) return;
        VideoFrameGrabber? grabber = null;
        try
        {
            await One.WaitAsync(ct);
            try
            {
                foreach (var video in videos)
                {
                    ct.ThrowIfCancellationRequested();
                    var (path, have) = await Task.Run(() => (PathFor(video), Find(video)), ct);
                    if (path == null || NoPicture.Contains(path)) continue;
                    if (have != null) { made(video, have); continue; }
                    try
                    {
                        // Loading VLC on the UI thread freezes the app.
                        grabber ??= await Task.Run(() => new VideoFrameGrabber(), ct);
                        var still = await Task.Run(() =>
                        {
                            // Others may still rename, replace or delete the file meanwhile.
                            using var file = new FileStream(video, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            return grabber.Grab(file, ct);
                        }, ct);
                        if (still == null) { NoPicture.Add(path); continue; }
                        Directory.CreateDirectory(Folder);
                        await File.WriteAllBytesAsync(path + ".part", still.Jpeg, ct);
                        File.Move(path + ".part", path, overwrite: true);
                        made(video, path);
                    }
                    catch (Exception e) when (e is not OperationCanceledException) { NoPicture.Add(path); }
                }
            }
            finally
            {
                if (grabber != null) await Task.Run(grabber.Dispose);
                One.Release();
            }
        }
        catch (OperationCanceledException) { /* the page was left */ }
        if (!_tidied) { _tidied = true; _ = Task.Run(ForgetOld); }
    }

    /// <summary>Stills of files that are gone are never asked for again; half a year later they go too.</summary>
    private static void ForgetOld()
    {
        try
        {
            foreach (var file in new DirectoryInfo(Folder).EnumerateFiles().Where(f => DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(180)).ToList()) file.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
