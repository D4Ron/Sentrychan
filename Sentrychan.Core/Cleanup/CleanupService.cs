using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.MangaLibrary;
using Sentrychan.Core.MihonBridge;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.Cleanup;

/// <summary>One kind of thing that can go, with what it amounts to.</summary>
/// <param name="Suggested">Nothing is lost by it, so it's ticked from the start.</param>
/// <param name="Examples">A few of them by name, for the user to recognise.</param>
public sealed record CleanupItem(string Key, string Title, string Explanation, int Count, long Bytes, bool Suggested, IReadOnlyList<string> Examples);

public sealed record CleanupResult(int Removed, long Bytes, int Failed);

/// <summary>
/// Finds what the app has left lying around — entries for files that are gone, images nothing shows
/// any more, unfinished pages, empty folders — and removes what the user picks.
///
/// What the app can make again is deleted. Anything of the user's own goes to the Recycle Bin, or
/// stays when there's no Recycle Bin to put it in. Adult titles are never looked at: this runs from
/// ordinary Settings, and the vault has its own check.
/// </summary>
public sealed class CleanupService(IDbContextFactory<AppDbContext> dbFactory, ILogger<CleanupService> logger)
{
    /// <summary>Sends a file or folder to the Recycle Bin; replaced in tests.</summary>
    public Func<string, bool> Recycle { get; init; } = RecycleBin.Send;

    private sealed record Find(CleanupItem Item, Func<CancellationToken, Task<CleanupResult>> Clean);

    public async Task<IReadOnlyList<CleanupItem>> ScanAsync(CancellationToken ct = default) =>
        (await FindAsync(ct)).Select(f => f.Item).ToList();

    /// <summary>Looks again, then removes the kinds picked: what's there may have changed since it was shown.</summary>
    public async Task<CleanupResult> CleanAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
    {
        var total = new CleanupResult(0, 0, 0);
        foreach (var find in (await FindAsync(ct)).Where(f => keys.Contains(f.Item.Key)))
        {
            ct.ThrowIfCancellationRequested();
            var r = await find.Clean(ct);
            logger.LogInformation("[Cleanup] {What}: {Removed} removed, {Failed} left", find.Item.Key, r.Removed, r.Failed);
            total = new CleanupResult(total.Removed + r.Removed, total.Bytes + r.Bytes, total.Failed + r.Failed);
        }
        return total;
    }

    private Task<List<Find>> FindAsync(CancellationToken ct) => Task.Run(async () =>
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var library = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "LibraryPath", ct))?.Value;
        if (string.IsNullOrWhiteSpace(library) || !Directory.Exists(library)) library = null;

        var finds = new List<Find?>
        {
            await FilesToSortAsync(db, ct),
            await MissingChaptersAsync(db, ct),
            UnfinishedPages(library),
            EmptyFolders(library),
            await UnusedPostersAsync(db, ct),
            Files("logs", "Old logs", "What the app wrote down more than a week ago. Only useful for finding the cause of a recent problem.",
                Under(AppPaths.Logs).Where(f => DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(7)), suggested: true),
            OldBridgeServers(),
            Files("images", "Saved covers and pages", "Kept so pages open at once. They're downloaded again as you browse.",
                Under(AppPaths.Combine("cache", "images")).Concat(Under(AppPaths.Combine("cache", "comics"))), suggested: false),
            await ReadChaptersAsync(db, ct),
            OldLibraries(),
        };
        return finds.OfType<Find>().ToList();
    }, ct);

    // ── Records ───────────────────────────────────────────────────────

    /// <summary>
    /// Forgets entries in Files to sort whose file was moved or deleted since. One on a drive that
    /// isn't connected stays: the file may well be there when it's back.
    /// </summary>
    public static async Task<int> ForgetMissingFilesAsync(AppDbContext db, CancellationToken ct = default)
    {
        var gone = await MissingFilesAsync(db, ct);
        if (gone.Count == 0) return 0;
        db.UnmatchedFiles.RemoveRange(gone);
        await db.SaveChangesAsync(ct);
        return gone.Count;
    }

    private static async Task<List<UnmatchedFile>> MissingFilesAsync(AppDbContext db, CancellationToken ct) =>
        (await db.UnmatchedFiles.Where(f => !f.IsResolved).ToListAsync(ct))
            .Where(f => !File.Exists(f.FilePath) && DriveAnswers(f.FilePath)).ToList();

    private async Task<Find?> FilesToSortAsync(AppDbContext db, CancellationToken ct)
    {
        var gone = await MissingFilesAsync(db, ct);
        return gone.Count == 0 ? null : new Find(
            new("sort", "Files to sort that are gone", "Entries for files that were moved or deleted since. Only the entries go.",
                gone.Count, 0, true, Some(gone.Select(f => f.FileName))),
            async token =>
            {
                await using var fresh = await dbFactory.CreateDbContextAsync(token);
                return new CleanupResult(await ForgetMissingFilesAsync(fresh, token), 0, 0);
            });
    }

    private async Task<Find?> MissingChaptersAsync(AppDbContext db, CancellationToken ct)
    {
        var gone = (await PlainChaptersAsync(db, ct)).Where(c => !Directory.Exists(c.Chapter.DownloadedPath) && DriveAnswers(c.Chapter.DownloadedPath!)).ToList();
        return gone.Count == 0 ? null : new Find(
            new("chapters", "Chapters whose files are gone", "Marked as downloaded, but their folder isn't there. They can be downloaded again afterwards.",
                gone.Count, 0, true, Some(gone.Select(Name))),
            token => ForgetDownloadsAsync(gone.Select(c => c.Chapter.Id).ToList(), token));
    }

    private async Task<CleanupResult> ForgetDownloadsAsync(IReadOnlyList<int> ids, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var row in await db.MangaChapters.Where(c => ids.Contains(c.Id)).ToListAsync(ct)) row.DownloadedPath = null;
        await db.SaveChangesAsync(ct);
        return new CleanupResult(ids.Count, 0, 0);
    }

    // ── Files ─────────────────────────────────────────────────────────

    private async Task<Find?> ReadChaptersAsync(AppDbContext db, CancellationToken ct)
    {
        var bookmarked = (await db.MangaChapterBookmarks.Select(b => b.ChapterId).ToListAsync(ct)).ToHashSet();
        var read = (await PlainChaptersAsync(db, ct))
            .Where(c => LibraryQuery.IsRead(c.Manga, c.Chapter) && !bookmarked.Contains(c.Chapter.Id) && Directory.Exists(c.Chapter.DownloadedPath)).ToList();
        if (read.Count == 0) return null;
        return new Find(
            new("read", "Chapters you've read", "Downloaded chapters you've finished, except bookmarked ones. They go to the Recycle Bin and can be downloaded again.",
                read.Count, read.Sum(c => Size(c.Chapter.DownloadedPath!)), false, Some(read.Select(Name))),
            async token =>
            {
                var gone = new List<int>();
                long bytes = 0;
                foreach (var (_, chapter) in read)
                {
                    token.ThrowIfCancellationRequested();
                    var size = Size(chapter.DownloadedPath!);
                    if (!Recycle(chapter.DownloadedPath!)) continue;
                    gone.Add(chapter.Id);
                    bytes += size;
                }
                await ForgetDownloadsAsync(gone, token);
                return new CleanupResult(gone.Count, bytes, read.Count - gone.Count);
            });
    }

    private static async Task<List<(Manga Manga, MangaChapter Chapter)>> PlainChaptersAsync(AppDbContext db, CancellationToken ct) =>
        (await db.MangaChapters.AsNoTracking().Include(c => c.Manga)
            .Where(c => c.DownloadedPath != null && c.DownloadedPath != "" && !c.DownloadedPath.StartsWith(MangaDownloadService.VaultPathPrefix)
                        && !c.Manga!.IsCensored).ToListAsync(ct))
        .Select(c => (c.Manga!, c)).ToList();

    private static string Name((Manga Manga, MangaChapter Chapter) c) => $"{c.Manga.Title}, {MangaDownloadService.ChapterLabel(c.Chapter)}";

    private static Find? UnfinishedPages(string? library) => library == null ? null
        : Files("pages", "Unfinished pages", "Pages whose download was cut off.",
            Under(Path.Combine(library, "Manga")).Concat(Under(Path.Combine(library, "Novels"))).Where(f => f.Extension == ".part" && DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(1)), suggested: true);

    private static Find? EmptyFolders(string? library)
    {
        if (library == null) return null;
        // Kept by the app, or watched by the user, even with nothing in them.
        string[] keep = ["_Unmatched", "_Standalone", "Manga", "Novels"];
        var empty = new List<string>();
        foreach (var top in Folders(library).Where(d => !keep.Contains(d.Name, StringComparer.OrdinalIgnoreCase))) Look(top);
        return empty.Count == 0 ? null : new Find(
            new("folders", "Empty folders in the library", "Left behind when their files were moved or removed.", empty.Count, 0, true,
                Some(empty.Select(e => Path.GetRelativePath(library, e)))),
            _ =>
            {
                var removed = 0;
                // Never recursive: a file that arrived meanwhile makes the folder stay.
                foreach (var dir in empty.OrderByDescending(d => d.Length))
                    try { Directory.Delete(dir); removed++; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return Task.FromResult(new CleanupResult(removed, 0, empty.Count - removed));
            });

        bool Look(DirectoryInfo dir)
        {
            bool isEmpty;
            try
            {
                // A new folder may be about to be filled.
                isEmpty = DateTime.UtcNow - dir.CreationTimeUtc > TimeSpan.FromHours(1);
                foreach (var sub in dir.EnumerateDirectories()) isEmpty &= Shown(sub) && Look(sub);
                isEmpty &= !dir.EnumerateFiles().Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            if (isEmpty) empty.Add(dir.FullName);
            return isEmpty;
        }
    }

    private static async Task<Find?> UnusedPostersAsync(AppDbContext db, CancellationToken ct)
    {
        var used = (await db.Series.Select(s => s.PosterPath).ToListAsync(ct))
            .Concat(await db.Manga.Select(m => m.CoverPath).ToListAsync(ct))
            .Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.GetFileName(p!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Files("posters", "Posters nothing uses", "Pictures of shows that aren't in your library any more, or that got a new one.",
            Under(AppPaths.Combine("ImageCache")).Where(f => !used.Contains(f.Name)), suggested: true);
    }

    private static Find? OldBridgeServers()
    {
        var old = Folders(Path.Combine(AppPaths.MihonBridge, "server"))
            .Where(d => d.Name.StartsWith('v') && d.Name != BridgeRelease.Version).ToList();
        return Files("bridge", "Old Mihon extension servers", "Versions replaced by a newer one. Your extensions and their settings stay.",
            old.SelectMany(d => Under(d.FullName)), suggested: true, folders: old.Select(d => d.FullName).ToList());
    }

    private Find? OldLibraries()
    {
        var old = Folders(AppPaths.DataDir).Where(d => d.Name.StartsWith("before-", StringComparison.Ordinal)).ToList();
        return old.Count == 0 ? null : new Find(
            new("libraries", "Libraries set aside earlier", "What was here before another library was brought in. Keep it until you're sure nothing is missing. It goes to the Recycle Bin.",
                old.Count, old.Sum(d => Size(d.FullName)), false, Some(old.Select(d => d.Name))),
            _ =>
            {
                var removed = 0;
                long bytes = 0;
                foreach (var dir in old)
                {
                    var size = Size(dir.FullName);
                    if (!Recycle(dir.FullName)) continue;
                    removed++;
                    bytes += size;
                }
                return Task.FromResult(new CleanupResult(removed, bytes, old.Count - removed));
            });
    }

    // ── Helpers ───────────────────────────────────────────────────────

    /// <summary>Files the app can make again, so they're deleted outright.</summary>
    private static Find? Files(string key, string title, string explanation, IEnumerable<FileInfo> files, bool suggested, IReadOnlyList<string>? folders = null)
    {
        var list = files.ToList();
        return list.Count == 0 ? null : new Find(
            new(key, title, explanation, list.Count, list.Sum(f => f.Length), suggested, Some(list.Select(f => f.Name))),
            _ =>
            {
                var removed = 0;
                long bytes = 0;
                foreach (var f in list)
                    try { var size = f.Length; f.Delete(); removed++; bytes += size; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: today's log, a cover on screen */ }
                foreach (var dir in folders ?? [])
                    try { Directory.Delete(dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return Task.FromResult(new CleanupResult(removed, bytes, list.Count - removed));
            });
    }

    private static readonly EnumerationOptions Everything = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

    private static List<FileInfo> Under(string dir) =>
        Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*", Everything).ToList() : [];

    private static List<DirectoryInfo> Folders(string dir) =>
        Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateDirectories().Where(Shown).ToList() : [];

    // The vault, the torrent engine's folder and Windows' own are nobody's to tidy.
    private static bool Shown(DirectoryInfo dir) => !dir.Name.StartsWith('.') && !dir.Name.StartsWith('$') && !dir.Attributes.HasFlag(FileAttributes.System);

    private static long Size(string dir) => Under(dir).Sum(f => f.Length);

    internal static bool DriveAnswers(string path)
    {
        try { return Path.GetPathRoot(path) is { Length: > 0 } root && Directory.Exists(root) && (root.StartsWith(@"\\") || new DriveInfo(root).IsReady); }
        catch { return false; }
    }

    private static List<string> Some(IEnumerable<string> names) => names.Take(5).ToList();
}
