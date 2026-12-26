using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Events;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using System.Text.RegularExpressions;

namespace Sentrychan.Core.Services;

public class FileMovementPipeline : IFileMovementPipeline
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IEpisodeNormalizer _normalizer;
    private readonly ITitleResolverService _titleResolver;
    private readonly IMediator _mediator;
    private readonly ILogger<FileMovementPipeline> _logger;

    private static readonly HashSet<string> VideoExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".avi", ".webm", ".m4v", ".mov", ".flv", ".wmv" };

    private static readonly Regex InvalidFolderCharsPattern =
        new(@"[<>:""/\\|?*\x00-\x1F]", RegexOptions.Compiled);

    // Files someone else has open, each with one check to come. Looked at every few seconds at first, for the
    // program that's just finishing it, then every few minutes: one being watched where it was downloaded
    // is free an hour later, and nothing would announce that.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _lockedFiles = new(StringComparer.OrdinalIgnoreCase);
    internal Func<int, TimeSpan> LockedWait { get; set; } = tries => tries <= QuickLooks ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(5);
    private const int QuickLooks = 10, MostLooks = QuickLooks + 72; // six hours

    // Partial files get re-seen on every watcher event and startup scan; warn once each.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _warnedIncomplete = new(StringComparer.OrdinalIgnoreCase);

    // One thing is filed at a time. The watcher announces a file more than once, the look round finds it as
    // well, and a torrent can finish in the same second: two of them filing one file ended with a record
    // pointing at the place it had just been moved away from.
    private readonly SemaphoreSlim _filing = new(1, 1);

    private readonly Vault.VaultService? _vault;

    public FileMovementPipeline(
        IDbContextFactory<AppDbContext> dbFactory,
        IEpisodeNormalizer normalizer,
        ITitleResolverService titleResolver,
        IMediator mediator,
        ILogger<FileMovementPipeline> logger,
        Vault.VaultService? vault = null)
    {
        _dbFactory     = dbFactory;
        _normalizer    = normalizer;
        _titleResolver = titleResolver;
        _mediator      = mediator;
        _logger        = logger;
        _vault         = vault;
    }

    // ── Entry point 1: Backend completion (qBit / MonoTorrent) ───

    public async Task OnBackendCompletedAsync(
        string torrentHash, string filePath, string originalTitle, CancellationToken ct = default, bool verified = false)
    {
        await _filing.WaitAsync(ct);
        try { await FileTorrentAsync(torrentHash, filePath, originalTitle, ct, verified); }
        finally { _filing.Release(); }
    }

    private async Task FileTorrentAsync(
        string torrentHash,
        string filePath,
        string originalTitle,
        CancellationToken ct,
        bool verified)
    {
        // Private (Sentrykun) downloads never reach the library: encrypted into the vault,
        // plaintext removed, and nothing naming them written to the log or the database.
        if (_vault != null) await EnsureVaultAsync(ct);
        if (_vault != null && _vault.IsPrivateDownload(torrentHash))
        {
            await FileIntoVaultAsync(torrentHash, filePath, ct);
            return;
        }

        _logger.LogInformation(
            "[Pipeline] Backend completion: hash={Hash} path={Path}", torrentHash, filePath);

        // Collect every video file this completion refers to. Single-file torrents
        // report the file directly; multi-file (batch) torrents report the folder.
        var reportedPath = filePath;
        List<string> videoFiles;
        if (File.Exists(filePath))
        {
            videoFiles = [filePath];
        }
        else if (Directory.Exists(filePath))
        {
            videoFiles = Directory.GetFiles(filePath, "*", SearchOption.AllDirectories)
                .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (videoFiles.Count == 0)
            {
                _logger.LogWarning(
                    "[Pipeline] No video file found in torrent folder: {Path}", filePath);
                return;
            }
        }
        else
        {
            _logger.LogWarning("[Pipeline] File not found at reported path: {Path}", filePath);
            return;
        }

        filePath = videoFiles[0];

        // The engine only reports what it believes. Stale resume data for a file that had
        // been moved away once let a torrent "complete" with a quarter of it never written
        // (Mushoku Tensei S3 13, Sep 2026) — so check before filing, even here.
        var damaged = verified ? [] : videoFiles.Where(f => VideoIntegrity.LooksIncomplete(f, ct)).ToList();
        var batchFolder = Directory.Exists(reportedPath) ? reportedPath : null;
        if (damaged.Count > 0)
        {
            _logger.LogError(
                "[Pipeline] Torrent {Hash} reported complete but {Count} file(s) have unwritten regions — " +
                "left in the download folder: {Files}",
                torrentHash, damaged.Count, string.Join(", ", damaged.Select(Path.GetFileName)));
            videoFiles = videoFiles.Except(damaged).ToList();
            LookAgain(db => db.DownloadJobs.Where(j => j.TorrentHash == torrentHash), damaged, batchFolder);
            if (videoFiles.Count == 0) return;
            filePath = videoFiles[0];
        }

        // Look up the DownloadJob by torrent hash — exact match, no parsing needed
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // A hash can have several rows (a repair or retry re-adds the same torrent); the one
        // being completed is the newest still in flight, not whichever row sorts first.
        var job = await db.DownloadJobs
            .Include(j => j.Series)
            .Where(j => j.TorrentHash == torrentHash && j.Status != JobStatus.Completed)
            .OrderByDescending(j => j.Status == JobStatus.Downloading)
            .ThenByDescending(j => j.Id)
            .FirstOrDefaultAsync(ct);

        if (job == null)
        {
            _logger.LogWarning(
                "[Pipeline] No open DownloadJob found for hash {Hash}. " +
                "Falling through to filesystem path.", torrentHash);
            // Treat as a filesystem event so the fuzzy match can still handle it
            await FileFoundAsync(filePath, ct);
            return;
        }

        // If DownloadJob was created without a SeriesId (legacy path), try to
        // resolve the series from the file name using the fuzzy match strategy.
        var series = job.Series;
        if (series == null && job.SeriesId is > 0)
        {
            series = await db.Series.FindAsync(new object[] { job.SeriesId.Value }, ct);
        }
        if (series == null)
        {
            // SeriesId 0 = intentional "just download" (not in library): organize
            // into Library/_Standalone/<title> instead of treating it as unmatched.
            _logger.LogInformation(
                "[Pipeline] DownloadJob {Id} has no Series (SeriesId={SId}) — standalone finalize.",
                job.Id, job.SeriesId);
            await FinalizeStandaloneAsync(job, videoFiles, db, ct);
            return;
        }

        // One file for a known episode. Without an episode, or matched only by its title to a season
        // it says it isn't, it was picked by hand for the show: only the file can say which season it
        // is, so it's planned like a batch of one.
        if (videoFiles.Count == 1 && job.EpisodeNumber > 0 && !await SaysItIsElsewhereAsync(series, filePath, db, ct))
        {
            await FinalizeAsync(job, series, filePath, db, ct);
        }
        else
        {
            // Batch torrent: organize every episode inside it.
            await FinalizeBatchAsync(job, series, videoFiles, batchFolder, db, ct);
        }
    }

    // ── Files that couldn't be filed the first time ───────────────

    /// <summary>When a file left behind is looked at again. A virus scanner or a sleeping drive is done by then.</summary>
    internal TimeSpan[] LookAgainAfter { get; set; } =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];

    /// <summary>
    /// Files of a finished download that stayed behind get more chances. There used to be one: whatever
    /// was busy for that second was left in the download folder for good, with the download marked done —
    /// episodes 9 to 11 of a twelve-episode batch, in one report.
    /// </summary>
    private void LookAgain(Func<AppDbContext, IQueryable<DownloadJob>> which, IReadOnlyList<string> files, string? batchFolder, int attempt = 0)
    {
        if (files.Count == 0 || attempt >= LookAgainAfter.Length) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(LookAgainAfter[attempt]);
                var there = files.Where(File.Exists).ToList();
                if (there.Count == 0) return;
                var ready = there.Where(f => IsFileComplete(f) && !VideoIntegrity.LooksIncomplete(f)).ToList();
                if (ready.Count > 0)
                {
                    await _filing.WaitAsync();
                    try
                    {
                        await using var db = await _dbFactory.CreateDbContextAsync();
                        var job = await which(db).Include(j => j.Series).OrderByDescending(j => j.Id).FirstOrDefaultAsync();
                        if (job == null) return;   // removed from the list meanwhile
                        _logger.LogInformation("[Pipeline] Filing {Count} file(s) that stayed behind the first time", ready.Count);
                        if (job.Series == null) await FinalizeStandaloneAsync(job, ready, db, CancellationToken.None, attempt + 1);
                        else if (ready.Count == 1 && job.EpisodeNumber > 0 && batchFolder == null)
                            await FinalizeAsync(job, job.Series, ready[0], db, CancellationToken.None, attempt + 1);
                        else await FinalizeBatchAsync(job, job.Series, ready, batchFolder, db, CancellationToken.None, attempt + 1);
                    }
                    finally { _filing.Release(); }
                }
                LookAgain(which, there.Except(ready).ToList(), batchFolder, attempt + 1);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "[Pipeline] Looking again at files left behind failed"); }
        });
    }

    /// <summary>
    /// Moves a file, waiting a moment for whoever has it open: right after a download that's usually
    /// the virus scanner or a thumbnailer, and it lets go within seconds.
    /// </summary>
    private static async Task MoveAsync(string from, string to, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(from, to); return; }
            catch (IOException) when (attempt < 4 && File.Exists(from) && !File.Exists(to))
            {
                await Task.Delay(500 << attempt, ct);
            }
        }
    }

    private async Task<bool> SaysItIsElsewhereAsync(Series series, string file, AppDbContext db, CancellationToken ct)
    {
        if (_titleResolver.IsReady
            && ReleaseMatcher.Match(_titleResolver, Path.GetFileNameWithoutExtension(file), series).Verdict == ReleaseVerdict.Yes)
            return false;
        return Library.BatchFiling.Plan(await LoadNamingAsync(db, ct), series, await ShowSeasonsAsync(db, ct),
            await GetConfigValueAsync(db, "DownloadPath", ct), [file]).Single().OutsideSeries;
    }

    /// <summary>
    /// A later season the library doesn't track yet joins its show, unfollowed, so its episodes count
    /// as that season's. Nothing happens when the anime database doesn't know the season.
    /// </summary>
    private async Task<bool> AddFoundSeasonAsync(
        Series from, int season, string file, int? episode, List<Series> showSeasons, AppDbContext db, CancellationToken ct)
    {
        if (!_titleResolver.IsReady) return false;
        var entry = Library.ShowLibrary.EntryFor(_titleResolver, from, showSeasons, season, Path.GetFileNameWithoutExtension(file), episode);
        if (entry == null || showSeasons.Any(s => s.MalId == entry.MalId)) return false;

        var row = Library.ShowLibrary.NewSeason(entry, season, from);
        db.Series.Add(row);
        await db.SaveChangesAsync(ct);
        showSeasons.Add(row);
        _logger.LogInformation("[Pipeline] {Title}: found season {Season} — added to the show, not followed",
            Vault.Privacy.Name(from.Title), season);
        return true;
    }

    private async Task EnsureVaultAsync(CancellationToken ct)
    {
        try { await _vault!.EnsureReadyAsync(ct); }
        catch (Exception ex) { _logger.LogWarning("[Pipeline] Vault unavailable: {Error}", ex.Message); }
    }

    private async Task FileIntoVaultAsync(string torrentHash, string reportedPath, CancellationToken ct)
    {
        var files = File.Exists(reportedPath) ? [reportedPath]
            : Directory.Exists(reportedPath)
                ? Directory.GetFiles(reportedPath, "*", SearchOption.AllDirectories)
                           .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
                           .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();

        var stored = 0;
        foreach (var file in files)
        {
            try
            {
                await _vault!.AddFileAsync(file, CleanReleaseTitle(Path.GetFileName(file)),
                    Vault.VaultKind.Video, deleteSource: true, ct: ct);
                stored++;
            }
            catch (Exception ex)
            {
                _logger.LogError("[Pipeline] A private download couldn't be encrypted into the vault: {Error}", ex.Message);
            }
        }

        // A batch leaves a folder of extras (.nfo, fonts, covers) — plaintext too.
        if (Directory.Exists(reportedPath) && stored == files.Count)
        {
            try { Directory.Delete(reportedPath, recursive: true); } catch { /* best effort */ }
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var jobs = await db.DownloadJobs.Where(j => j.TorrentHash == torrentHash).ToListAsync(ct);
        foreach (var job in jobs)
        {
            await _vault!.ForgetPrivateAsync([job.DownloadLink, job.ExpectedFileName, torrentHash], ct);
            job.Status           = stored > 0 ? JobStatus.Completed : JobStatus.Failed;
            job.CompletedAt      = DateTime.UtcNow;
            job.RssTitle         = Vault.Privacy.Placeholder;
            job.ExpectedFileName = null;
            job.DownloadLink     = string.Empty;
            job.FinalFilePath    = "vault";
        }
        await db.SaveChangesAsync(ct);

        _logger.LogInformation("[Pipeline] Private download stored in the vault ({Count} file(s))", stored);
        await _mediator.Publish(new NewFileArrivedEvent(
            SeriesId: 0, MalId: 0, SeriesTitle: Vault.Privacy.Placeholder, EpisodeNumber: 0,
            FinalFilePath: "vault", WasLastEpisodeUpdated: false), ct);
    }

    /// <summary>
    /// Completion path for downloads with no library series ("just download" from
    /// the Latest page). Files go to Library/_Standalone/&lt;CleanTitle&gt; so they're
    /// organized and easy to find, without polluting _Unmatched.
    /// </summary>
    private async Task FinalizeStandaloneAsync(
        DownloadJob job,
        List<string> videoFiles,
        AppDbContext db,
        CancellationToken ct,
        int attempt = 0)
    {
        var libraryPath = await LibraryPathAsync(db, ct);
        var busy = new List<string>();
        string? left = null;
        string finalPath = videoFiles[0];
        string folderName = "Unknown";

        if (libraryPath != null)
        {
            var sourceName = !string.IsNullOrEmpty(job.RssTitle)
                ? job.RssTitle
                : Path.GetFileName(videoFiles[0]);
            folderName = SanitizeFolderName(
                SeasonDetector.ExtractBaseTitle(CleanReleaseTitle(sourceName)));

            var destDir = Path.Combine(libraryPath, "_Standalone", folderName);
            Directory.CreateDirectory(destDir);

            foreach (var file in videoFiles)
            {
                var destPath = Path.Combine(destDir, Path.GetFileName(file));
                if (File.Exists(destPath) && destPath != file)
                {
                    var collision = ResolveCollision(file, destPath);
                    if (collision == Collision.SameRelease) { finalPath = destPath; continue; }
                    if (collision == Collision.KeepBoth) destPath = FreeName(destPath);
                }
                try
                {
                    if (file != destPath) await MoveAsync(file, destPath, ct);
                    finalPath = destPath;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Pipeline] Standalone move failed for '{File}'", file);
                    busy.Add(file);
                    left = $"{Path.GetFileName(file)} stayed in the download folder: it was in use, or the anime folder couldn't be written to.";
                }
            }

            _logger.LogInformation(
                "[Pipeline] Standalone download organized: {Count} file(s) → _Standalone/{Folder}",
                videoFiles.Count, folderName);
        }
        else
        {
            _logger.LogWarning(
                "[Pipeline] No anime folder to use — standalone download stays at {Path}", finalPath);
        }

        job.Status        = JobStatus.Completed;
        job.CompletedAt   = DateTime.UtcNow;
        job.FinalFilePath = finalPath;
        job.FailureReason = left;
        await db.SaveChangesAsync(ct);
        LookAgain(d => d.DownloadJobs.Where(j => j.Id == job.Id), busy, null, attempt);

        // SeriesId 0 signals "standalone" to the UI handler (different toast).
        await _mediator.Publish(new NewFileArrivedEvent(
            SeriesId: 0,
            MalId: 0,
            SeriesTitle: folderName,
            EpisodeNumber: job.EpisodeNumber,
            FinalFilePath: finalPath,
            WasLastEpisodeUpdated: false), ct);
    }

    /// <summary>
    /// Derives a human-readable folder name from a release title:
    /// "[Group] Mushoku Tensei - 05 (1080p) [ABC].mkv" → "Mushoku Tensei".
    /// </summary>
    private static string CleanReleaseTitle(string raw)
    {
        var s = Path.GetFileNameWithoutExtension(raw);
        s = Regex.Replace(s, @"\[[^\]]*\]", " ");          // [group] / [hash] tags
        s = Regex.Replace(s, @"\([^)]*\)", " ");            // (1080p) etc.
        s = Regex.Replace(s, @"[-_ ]+\d{1,4}(v\d)?\s*$", " "); // trailing episode number
        s = Regex.Replace(s, @"\s{2,}", " ").Trim(' ', '-', '_');
        return string.IsNullOrWhiteSpace(s) ? "Unknown" : s;
    }

    /// <summary>
    /// Completion path for multi-file (batch) torrents. Moves each video into
    /// Library/BaseTitle/Season N, records a per-episode DownloadJob, advances
    /// LastEpisodeNumber to the highest episode found, and completes the batch job.
    /// </summary>
    private async Task FinalizeBatchAsync(
        DownloadJob job,
        Series series,
        List<string> videoFiles,
        string? batchRoot,
        AppDbContext db,
        CancellationToken ct,
        int attempt = 0)
    {
        var libraryPath = await LibraryPathAsync(db, ct);
        if (libraryPath == null)
        {
            _logger.LogWarning("[Pipeline] No anime folder to use — batch stays at source.");
            await CompleteJobAsync(job, series, videoFiles[0], db, ct);
            return;
        }

        var naming = await LoadNamingAsync(db, ct);
        var showSeasons = await ShowSeasonsAsync(db, ct);
        var showFolder = Path.Combine(libraryPath, Library.LibraryFiling.ShowFolder(naming, series, showSeasons));

        // The whole batch is planned before anything moves: a batch can hold several seasons, another
        // cut and extras whose numbers overlap, and filing file by file let the first one to claim a
        // name win it (Re:Zero, Oct 2026: endings and director's-cut episodes filed as season 1's).
        var plan = Library.BatchFiling.Plan(naming, series, showSeasons, batchRoot, videoFiles);

        var addedSeason = false;
        foreach (var item in plan.Where(p => p.OtherSeason != null && p.SeriesId == null))
            addedSeason |= await AddFoundSeasonAsync(series, item.OtherSeason!.Value, item.Source, item.NameEpisode, showSeasons, db, ct);
        if (addedSeason) plan = Library.BatchFiling.Plan(naming, series, showSeasons, batchRoot, videoFiles);

        var otherSeasonProgress = new Dictionary<int, int>();

        int previousEpisode = series.LastEpisodeNumber;
        int maxEpisode      = series.LastEpisodeNumber;
        int movedCount      = 0, leftCount = 0;
        string lastDest     = videoFiles[0];
        var busy            = new List<string>();
        string? leftWhy     = null;

        foreach (var item in plan)
        {
            if (ct.IsCancellationRequested) break;
            var file = item.Source;

            if (item.Relative == null)
            {
                leftCount++;
                leftWhy = item.Note;
                _logger.LogWarning("[Pipeline] Batch: '{File}' left in the download folder — {Why}", Path.GetFileName(file), item.Note);
                continue;
            }

            var destPath = Path.Combine(libraryPath, Library.LibraryFiling.InExistingShowFolder(libraryPath, item.Relative));
            var renamed = item.Renamed;
            var record = item.SeriesId != null;
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            if (File.Exists(destPath) && destPath != file)
            {
                var collision = ResolveCollision(file, destPath);
                if (collision == Collision.SameRelease) continue;
                if (collision == Collision.KeepBoth)
                {
                    // A different file already has that name: this one keeps its release name beside it.
                    var asReleased = Path.Combine(Path.GetDirectoryName(destPath)!, Path.GetFileName(file));
                    if (!renamed || File.Exists(asReleased))
                    {
                        leftCount++;
                        leftWhy = $"the library already has a different \"{Path.GetFileName(destPath)}\"";
                        _logger.LogWarning(
                            "[Pipeline] Batch: '{File}' left in the download folder — the library already has a different '{Existing}'",
                            Path.GetFileName(file), Path.GetFileName(destPath));
                        continue;
                    }
                    destPath = asReleased;
                    renamed = false;
                    record = false;
                }
            }

            try
            {
                if (file != destPath) await MoveAsync(file, destPath, ct);
                movedCount++;
                lastDest = destPath;
                if (renamed) await Library.TidyRecords.MoveOriginAsync(db, file, destPath, ct);
                _logger.LogInformation("[Pipeline] Batch: '{File}' → '{Dest}'{Note}",
                    Path.GetFileName(file), Path.GetRelativePath(libraryPath, destPath), item.Note is { } n ? $" ({n})" : "");
            }
            catch (Exception ex)
            {
                leftCount++;
                leftWhy = "it was in use, or the anime folder couldn't be written to";
                busy.Add(file);
                _logger.LogWarning(ex, "[Pipeline] Batch: move failed for '{File}'", file);
                continue;
            }

            if (record && item.Episode is { } episode)
            {
                db.DownloadJobs.Add(new DownloadJob
                {
                    SeriesId      = item.SeriesId,
                    EpisodeNumber = episode,
                    DownloadLink  = job.DownloadLink,
                    RssTitle      = Path.GetFileName(file),
                    Backend       = job.Backend,
                    Status        = JobStatus.Completed,
                    CreatedAt     = DateTime.UtcNow,
                    CompletedAt   = DateTime.UtcNow,
                    FinalFilePath = destPath
                });
                if (item.SeriesId == series.Id && episode > maxEpisode) maxEpisode = episode;
                else if (item.SeriesId is { } other && other != series.Id)
                    otherSeasonProgress[other] = Math.Max(otherSeasonProgress.GetValueOrDefault(other), episode);
            }
        }

        foreach (var (id, episode) in otherSeasonProgress)
            if (showSeasons.FirstOrDefault(s => s.Id == id) is { } season && episode > season.LastEpisodeNumber)
                season.LastEpisodeNumber = episode;

        job.Status        = JobStatus.Completed;
        job.CompletedAt   = DateTime.UtcNow;
        job.FinalFilePath = showFolder;
        // Shown on the download's row: a file that stays behind shouldn't have to be noticed by chance.
        job.FailureReason = leftCount == 0 ? null
            : $"{leftCount} file{(leftCount == 1 ? "" : "s")} stayed in the download folder: {leftWhy}.";
        LookAgain(d => d.DownloadJobs.Where(j => j.Id == job.Id), busy, batchRoot, attempt);

        bool episodeUpdated = maxEpisode > previousEpisode;
        if (episodeUpdated) series.LastEpisodeNumber = maxEpisode;

        await db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "[Pipeline] Batch complete: {Title} — {Count} file(s) organized, {Left} left in the download folder, LastEp {Old} → {New}",
            series.Title, movedCount, leftCount, previousEpisode, maxEpisode);

        // One event for the whole batch — refreshes the library UI once.
        await _mediator.Publish(new NewFileArrivedEvent(
            SeriesId: series.Id,
            MalId: series.MalId,
            SeriesTitle: series.Title,
            EpisodeNumber: maxEpisode,
            FinalFilePath: lastDest,
            WasLastEpisodeUpdated: episodeUpdated), ct);
    }

    // ── Entry point 2: Filesystem event (FDM / manual) ───────────

    public async Task OnFileSystemEventAsync(string filePath, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(filePath);
        if (!VideoExtensions.Contains(ext)) return;
        if (!File.Exists(filePath)) return;

        // ── File lock check ───────────────────────────────────────
        // FDM holds an exclusive write lock while downloading.
        // If we can't open with FileShare.None, the file is still being written.
        if (!IsFileComplete(filePath))
        {
            // A look is already coming: more events for the same file don't use its chances up.
            if (_lockedFiles.TryAdd(filePath, 0)) _ = WaitForItAsync(filePath, ct);
            return;
        }

        await _filing.WaitAsync(ct);
        try { await FileFoundAsync(filePath, ct); }
        finally { _filing.Release(); }
    }

    private async Task WaitForItAsync(string filePath, CancellationToken ct)
    {
        try
        {
            for (var tries = 1; tries <= MostLooks; tries++)
            {
                await Task.Delay(LockedWait(tries), ct);
                if (!File.Exists(filePath)) return;
                if (tries == QuickLooks) _logger.LogInformation("[Pipeline] Still in use, looking again later: {Path}", filePath);
                if (!IsFileComplete(filePath)) continue;
                _lockedFiles.TryRemove(filePath, out _);
                await OnFileSystemEventAsync(filePath, ct);
                return;
            }
            _logger.LogWarning("[Pipeline] Still in use after hours, left for the next start: {Path}", filePath);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogWarning(ex, "[Pipeline] Filing failed for '{File}'", filePath); }
        finally { _lockedFiles.TryRemove(filePath, out _); }
    }

    /// <summary>Files something found in the download folder. Its turn has come: <see cref="_filing"/> is held.</summary>
    private async Task FileFoundAsync(string filePath, CancellationToken ct)
    {
        if (!File.Exists(filePath)) return;   // filed by whoever was before us

        var fileName = Path.GetFileNameWithoutExtension(filePath);
        var exactName = Path.GetFileName(filePath);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // An unlocked file is not a finished file. A torrent engine pre-allocates the
        // whole file and lets go of it when the app closes, so after a restart a half-done
        // download looks exactly like a finished one to the lock check above. The torrent's
        // own completion event is the only trustworthy signal for files it owns.
        if (await IsOwnedByUnfinishedTorrentAsync(db, exactName, ct))
        {
            _logger.LogDebug("[Pipeline] '{File}' belongs to an unfinished torrent — waiting for it.", exactName);
            return;
        }

        // Safety net for everything else (external downloaders, torrents we lost track of):
        // a zero-filled region means data that never arrived.
        if (VideoIntegrity.LooksIncomplete(filePath, ct))
        {
            if (_warnedIncomplete.TryAdd(filePath, 0))
                _logger.LogWarning("[Pipeline] '{File}' has unwritten regions — not moving an unfinished download.", exactName);
            return;
        }

        _logger.LogInformation("[Pipeline] Filesystem event, file complete: {Path}", filePath);

        // ── Match strategy 1: exact ExpectedFileName lookup ───────
        var jobByName = await db.DownloadJobs
            .Include(j => j.Series)
            .FirstOrDefaultAsync(j =>
                j.ExpectedFileName == exactName &&
                j.Status != JobStatus.Completed, ct);

        if (jobByName != null)
        {
            await FinalizeAsync(jobByName, jobByName.Series, filePath, db, ct);
            return;
        }

        // Organize mode: "Own" (default) only touches files tied to a Sentrychan
        // download or a tracked library series; "Watch" treats the whole folder as an
        // anime dropzone. Anything else is LEFT ALONE — this is a shared Downloads
        // folder, not ours to scavenge.
        var watchFolderMode = (await GetConfigValueAsync(db, "DownloadOrganizeMode", ct)) == "Watch";

        // ── Match strategy 2: canonical-id resolution + episode ───
        var episodeNum =
            (_titleResolver.IsReady ? _titleResolver.ParseRelease(fileName).Episode : null)
            ?? _normalizer.ExtractEpisodeNumber(fileName);

        // A file in a folder of its own: the folder can name the show when the file doesn't
        // ("Show (Season 03)\Abbreviated S03 - 05.mkv"), and may still be another program's download.
        var downloadRoot = await GetConfigValueAsync(db, "DownloadPath", ct);
        var downloadFolder = Library.BatchFiling.TopFolder(downloadRoot, filePath);
        if (episodeNum == null && downloadFolder == null)
        {
            // No episode marker → almost never a tracked episode. Leave it be.
            _logger.LogDebug("[Pipeline] '{File}' has no episode marker — ignoring.", fileName);
            return;
        }

        var everySeries = await db.Series.ToListAsync(ct);
        var allSeries = everySeries.Where(s => s.MonitoringState == MonitoringState.Active).ToList();

        Series? matchedSeries = null;
        var matchedById = false;

        // Resolve the file name to a canonical MAL id (offline synonym DB) and match by id — far
        // more accurate than string fuzzy-matching — cour-aware, so "Show - 48" counted straight
        // through lands on the cour MAL numbers it 8 in, as episode 8.
        if (_titleResolver.IsReady)
        {
            foreach (var series in allSeries)
            {
                var (verdict, episode) = ReleaseMatcher.Match(_titleResolver, fileName, series);
                if (verdict != ReleaseVerdict.Yes) continue;
                matchedSeries = series;
                matchedById = true;
                if (episode is { } e) episodeNum = e;
                break;
            }

            // A season added without following it still gets its own files: not following means
            // nothing new is fetched for it, not that what arrives is left lying around.
            if (matchedSeries == null)
                foreach (var series in everySeries.Where(s => s.MonitoringState != MonitoringState.Active))
                {
                    var (verdict, episode) = ReleaseMatcher.Match(_titleResolver, fileName, series);
                    if (verdict != ReleaseVerdict.Yes) continue;
                    matchedSeries = series;
                    matchedById = true;
                    if (episode is { } e) episodeNum = e;
                    break;
                }
        }

        // Fallback: legacy title fuzzy match
        if (matchedSeries == null)
        {
            foreach (var series in allSeries)
            {
                var allTitles = GetAllTitles(series);
                if (allTitles.Any(t => _normalizer.MatchesTitle(fileName, t)))
                {
                    matchedSeries = series;
                    break;
                }
            }
        }

        if (matchedSeries == null && downloadFolder != null)
        {
            var folderKey = Library.LibraryShows.ShowKey(Library.FolderNameCleaner.Clean(Path.GetFileName(downloadFolder)).Title);
            matchedSeries = everySeries.FirstOrDefault(s => Library.ShowLibrary.KeyOf(s) == folderKey);
        }

        if (matchedSeries == null && episodeNum == null) return;

        if (matchedSeries == null)
        {
            // Not tracked in the library.
            // "Own downloads only" (default): don't touch files we didn't download and
            // the user isn't tracking — leave them in the Downloads folder.
            if (!watchFolderMode)
            {
                _logger.LogDebug(
                    "[Pipeline] '{File}' isn't tracked and wasn't downloaded by Sentrychan — leaving it (Own-downloads mode).",
                    fileName);
                return;
            }

            // "Watch folder" mode: if the resolver can IDENTIFY the anime, file it into
            // _Standalone; if it merely LOOKS like an anime release, send to _Unmatched;
            // otherwise leave it (it's probably not anime at all).
            if (_titleResolver.IsReady)
            {
                var identified = _titleResolver.ResolveRelease(fileName);
                if (identified != null && !string.IsNullOrWhiteSpace(identified.CanonicalTitle))
                {
                    await MoveToStandaloneAsync(filePath, identified, episodeNum!.Value, db, ct);
                    return;
                }
            }

            if (LooksLikeAnimeRelease(fileName))
            {
                _logger.LogInformation("[Pipeline] Unidentified anime-looking file '{File}' → _Unmatched.", fileName);
                await MoveToUnmatchedAsync(filePath, ct);
            }
            else
            {
                _logger.LogDebug("[Pipeline] '{File}' doesn't look like an anime release — ignoring.", fileName);
            }
            return;
        }

        // The title only says which show. A later season the user doesn't track also matches it
        // ("Show S4 - 01" against "Show"), and its episode 1 is not the tracked season's: the
        // file itself decides, by the same rules as a batch (Re:Zero S4, Nov 2026).
        var showSeasons = await ShowSeasonsAsync(db, ct);
        var naming = await LoadNamingAsync(db, ct);
        Library.BatchFile Planned() =>
            Library.BatchFiling.Plan(naming, matchedSeries, showSeasons, downloadRoot, [filePath], trustMatch: matchedById).Single();

        // A folder another program is still writing to: taking a finished file out of its torrent
        // makes it fetch the file again (Re:Zero S4, Nov 2026). It's filed once the folder settles.
        if (downloadFolder != null && !FolderHasSettled(downloadFolder, filePath, ct)) return;

        var placement = Planned();
        if (placement is { OtherSeason: { } otherSeason, SeriesId: null }
            && await AddFoundSeasonAsync(matchedSeries, otherSeason, filePath, placement.NameEpisode, showSeasons, db, ct))
            placement = Planned();

        if (placement.OutsideSeries)
        {
            if (placement.Episode is not { } ownEpisode || showSeasons.FirstOrDefault(s => s.Id == placement.SeriesId) is not { } sibling)
            {
                await FileOutsideSeriesAsync(placement, matchedSeries, db, ct);
                return;
            }
            matchedSeries = sibling;
            episodeNum = ownEpisode;
        }

        if (episodeNum == null) return;   // nothing says which episode, and it isn't bonus material

        // Find or create a DownloadJob for this match
        var jobByEpisode = await db.DownloadJobs
            .FirstOrDefaultAsync(j =>
                j.SeriesId == matchedSeries.Id &&
                j.EpisodeNumber == episodeNum.Value &&
                j.Status != JobStatus.Completed, ct);

        // Same rule as above for releases whose file name differs from the feed title.
        if (jobByEpisode != null && IsTorrentInFlight(jobByEpisode))
        {
            _logger.LogDebug(
                "[Pipeline] '{File}' matches {Title} Ep {Ep}, which a torrent is still downloading — waiting.",
                fileName, matchedSeries.Title, episodeNum.Value);
            return;
        }

        if (jobByEpisode == null)
        {
            // File was downloaded externally (e.g. FDM without going through the hub)
            // Create an implicit job record
            jobByEpisode = new DownloadJob
            {
                SeriesId      = matchedSeries.Id,
                EpisodeNumber = episodeNum.Value,
                DownloadLink  = filePath,
                RssTitle      = fileName,
                Backend       = DownloadBackend.FDM,
                Status        = JobStatus.Downloading,
                CreatedAt     = DateTime.UtcNow,
                Series        = matchedSeries
            };
            db.DownloadJobs.Add(jobByEpisode);
            await db.SaveChangesAsync(ct);
        }

        await FinalizeAsync(jobByEpisode, matchedSeries, filePath, db, ct);
    }

    /// <summary>
    /// Files something of a tracked show that isn't an episode of the tracked series. No download
    /// record and no progress: "Show S4 - 03" must not read as episode 3 of the series.
    /// </summary>
    private async Task FileOutsideSeriesAsync(Library.BatchFile item, Series series, AppDbContext db, CancellationToken ct)
    {
        var libraryPath = await LibraryPathAsync(db, ct);
        if (libraryPath == null || item.Relative == null) return;

        var file = item.Source;
        var destPath = Path.Combine(libraryPath, Library.LibraryFiling.InExistingShowFolder(libraryPath, item.Relative));
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

        if (File.Exists(destPath) && destPath != file)
        {
            var collision = ResolveCollision(file, destPath);
            if (collision == Collision.SameRelease) return;
            if (collision == Collision.KeepBoth)
            {
                // Every season's "NCOP.mkv": each keeps a folder named after what it came with.
                var from = Library.BatchFiling.TopFolder(await GetConfigValueAsync(db, "DownloadPath", ct), file);
                var beside = from == null ? null : Path.Combine(Path.GetDirectoryName(destPath)!,
                    SanitizeFolderName(Library.FolderNameCleaner.Clean(Path.GetFileName(from)).Title), Path.GetFileName(file));
                if (beside == null || File.Exists(beside))
                {
                    _logger.LogWarning("[Pipeline] '{File}' left in the download folder — the library already has a different '{Existing}'",
                        Path.GetFileName(file), Path.GetFileName(destPath));
                    return;
                }
                destPath = beside;
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            }
        }

        try
        {
            await MoveAsync(file, destPath, ct);
            if (item.Renamed) await Library.TidyRecords.MoveOriginAsync(db, file, destPath, ct);
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("[Pipeline] {Title}: '{File}' → '{Dest}' ({Why})",
                Vault.Privacy.Name(series.Title), Path.GetFileName(file), Path.GetRelativePath(libraryPath, destPath), item.Note);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Pipeline] Move failed for '{File}'", file);
        }
    }

    /// <summary>How long a folder of someone else's download must go without a write before it counts as finished.</summary>
    public TimeSpan FolderQuietTime { get; set; } = TimeSpan.FromMinutes(3);

    private const int MaxFolderChecks = 60;
    private readonly Dictionary<string, int> _folderChecks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// False while the folder is still being written to, or a video in it isn't all there yet; the
    /// file is looked at again later. After three hours of that it waits for the next start.
    /// </summary>
    private bool FolderHasSettled(string folder, string filePath, CancellationToken ct)
    {
        string? busy = null;
        try
        {
            var since = DateTime.UtcNow - FolderQuietTime;
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (File.GetLastWriteTimeUtc(path) > since) { busy = "being written to"; break; }
                if (VideoExtensions.Contains(Path.GetExtension(path)) && VideoIntegrity.LooksIncomplete(path, ct)) { busy = "not all there yet"; break; }
            }
        }
        catch (IOException) { busy = "unreadable"; }
        catch (UnauthorizedAccessException) { busy = "unreadable"; }

        if (busy == null)
        {
            lock (_folderChecks) _folderChecks.Remove(filePath);
            return true;
        }

        int checks;
        lock (_folderChecks) _folderChecks[filePath] = checks = _folderChecks.GetValueOrDefault(filePath) + 1;
        _logger.LogDebug("[Pipeline] '{Folder}' is {Why} — waiting before filing '{File}'.",
            Path.GetFileName(folder), busy, Path.GetFileName(filePath));
        if (checks < MaxFolderChecks)
            _ = Task.Delay(FolderQuietTime, ct).ContinueWith(
                async _ => await OnFileSystemEventAsync(filePath, ct),
                TaskContinuationOptions.OnlyOnRanToCompletion);
        return false;
    }

    // ── Shared finalization path ──────────────────────────────────

    private async Task FinalizeAsync(
        DownloadJob job,
        Series series,
        string sourcePath,
        AppDbContext db,
        CancellationToken ct,
        int attempt = 0)
    {
        // Guard: the folder-watcher can reach here with an unmatched file (no series).
        // Route it to the unmatched flow instead of NRE-ing on series.Title.
        if (series == null)
        {
            _logger.LogInformation("[Pipeline] Finalize called with no series for '{Path}' — leaving as unmatched.", sourcePath);
            return;
        }

        // Build destination: /Anime/{SeriesTitle}/Season {N}/{filename}
        var libraryPath = await LibraryPathAsync(db, ct);
        if (libraryPath == null)
        {
            _logger.LogWarning("[Pipeline] No anime folder to use — file stays at {Source}.", sourcePath);
            // Still mark the job complete — the file is downloaded, just not moved
            await CompleteJobAsync(job, series, sourcePath, db, ct);
            return;
        }

        // Prefer season detected from RSS title (most accurate for what was actually downloaded)
        // Fall back to the series' own season — stored, or in its title ("Oshi no Ko 2nd Season").
        int seasonNumber = SeasonSearch.EffectiveSeason(series.Title, series.SeasonNumber);
        if (!string.IsNullOrEmpty(job.RssTitle))
        {
            var rssDetected = SeasonDetector.DetectSeason(job.RssTitle);
            if (rssDetected > 1 || SeasonDetector.HasSeasonIndicator(job.RssTitle))
                seasonNumber = rssDetected;
        }

        // The naming template decides the folders and name — "Show (2023)/Season 02/Show S02E05.mkv"
        // by default — exactly as Tidy library would, so a later tidy has nothing to redo.
        var (relative, renamed) = Library.LibraryFiling.Destination(
            await LoadNamingAsync(db, ct), series, await ShowSeasonsAsync(db, ct),
            Path.GetFileName(sourcePath), seasonNumber, job.EpisodeNumber > 0 ? job.EpisodeNumber : null);
        var destPath = Path.Combine(libraryPath, Library.LibraryFiling.InExistingShowFolder(libraryPath, relative));
        var destDir  = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(destDir);

        var alreadyFiled = false;
        if (File.Exists(destPath) && destPath != sourcePath)
        {
            switch (ResolveCollision(sourcePath, destPath))
            {
                case Collision.ReplaceDamaged:
                    break;   // the damaged copy is gone; move the good one into its place
                case Collision.SameRelease:
                    alreadyFiled = true;
                    break;
                default:
                    if (await ReplacesOlderVersionAsync(sourcePath, destPath, db, ct)) break;
                    // Under the name it was released as, beside the one that's there.
                    destPath = FreeName(Path.Combine(destDir, Path.GetFileName(sourcePath)));
                    renamed = false;
                    break;
            }
        }

        try
        {
            if (alreadyFiled) { /* nothing to move — the library copy stands */ }
            else if (sourcePath != destPath)
            {
                await MoveAsync(sourcePath, destPath, ct);
                _logger.LogInformation(
                    "[Pipeline] Moved '{File}' → '{Dest}'",
                    Path.GetFileName(sourcePath), destPath);
                // Episode repair finds this file's torrent by the name it downloaded as.
                if (renamed) await Library.TidyRecords.MoveOriginAsync(db, sourcePath, destPath, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Pipeline] Move failed for '{Source}'", sourcePath);
            // Mark complete at the source location rather than failing entirely
            destPath = sourcePath;
            LookAgain(d => d.DownloadJobs.Where(j => j.Id == job.Id), [sourcePath], null, attempt);
        }

        await CompleteJobAsync(job, series, destPath, db, ct);
    }

    private async Task CompleteJobAsync(
        DownloadJob job,
        Series series,
        string finalPath,
        AppDbContext db,
        CancellationToken ct)
    {
        job.Status       = JobStatus.Completed;
        job.CompletedAt  = DateTime.UtcNow;
        job.FinalFilePath = finalPath;
        await db.SaveChangesAsync(ct);

        // ── Update LastEpisodeNumber if this episode advances the counter ─
        bool episodeUpdated = false;
        int previousEpisode = series.LastEpisodeNumber;

        if (job.EpisodeNumber > series.LastEpisodeNumber)
        {
            series.LastEpisodeNumber = job.EpisodeNumber;
            await db.SaveChangesAsync(ct);
            episodeUpdated = true;

            _logger.LogInformation(
                "[Pipeline] {Title} LastEpisodeNumber {Old} → {New}",
                series.Title, previousEpisode, job.EpisodeNumber);
        }

        // ── Publish completion event (triggers episode grid refresh) ─
        await _mediator.Publish(new NewFileArrivedEvent(
            SeriesId: series.Id,
            MalId: series.MalId,
            SeriesTitle: series.Title,
            EpisodeNumber: job.EpisodeNumber,
            FinalFilePath: finalPath,
            WasLastEpisodeUpdated: episodeUpdated), ct);
    }

    /// <summary>
    /// A file the resolver identified but that belongs to no library series:
    /// organize into Library/_Standalone/&lt;Canonical Title&gt; so it's findable
    /// without requiring the user to track the show.
    /// </summary>
    private async Task MoveToStandaloneAsync(
        string filePath,
        ResolvedAnime identified,
        int? episodeNum,
        AppDbContext db,
        CancellationToken ct)
    {
        var libraryPath = await LibraryPathAsync(db, ct);
        if (libraryPath == null)
        {
            await MoveToUnmatchedAsync(filePath, ct);
            return;
        }

        try
        {
            var folder  = SanitizeFolderName(identified.CanonicalTitle);
            var destDir = Path.Combine(libraryPath, "_Standalone", folder);
            Directory.CreateDirectory(destDir);

            var destPath = Path.Combine(destDir, Path.GetFileName(filePath));
            if (File.Exists(destPath) && destPath != filePath)
            {
                _logger.LogInformation(
                    "[Pipeline] Standalone: '{File}' already present, leaving source", filePath);
                return;
            }

            if (filePath != destPath) await MoveAsync(filePath, destPath, ct);

            _logger.LogInformation(
                "[Pipeline] Identified but not in library: '{File}' → _Standalone/{Folder}",
                Path.GetFileName(filePath), folder);

            await _mediator.Publish(new NewFileArrivedEvent(
                SeriesId: 0,
                MalId: identified.MalId,
                SeriesTitle: identified.CanonicalTitle,
                EpisodeNumber: episodeNum ?? 0,
                FinalFilePath: destPath,
                WasLastEpisodeUpdated: false), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Pipeline] Standalone move failed, falling back to _Unmatched");
            await MoveToUnmatchedAsync(filePath, ct);
        }
    }

    private async Task MoveToUnmatchedAsync(string filePath, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var libraryPath = await LibraryPathAsync(db, ct);
            if (libraryPath == null) return;

            var unmatchedDir = Path.Combine(libraryPath, "_Unmatched");
            Directory.CreateDirectory(unmatchedDir);
            // Never over another file: nothing is known about either, so nothing says they're the same.
            var dest = FreeName(Path.Combine(unmatchedDir, Path.GetFileName(filePath)));
            await MoveAsync(filePath, dest, ct);

            var fileName = Path.GetFileName(filePath);
            long fileSize = 0;
            try { fileSize = new FileInfo(dest).Length; } catch { }

            // Persist to DB for the resolver UI — skip if already recorded
            var alreadyTracked = await db.UnmatchedFiles
                .AnyAsync(u => u.FilePath == dest, ct);
            if (!alreadyTracked)
            {
                db.UnmatchedFiles.Add(new Models.UnmatchedFile
                {
                    FileName      = fileName,
                    FilePath      = dest,
                    FileSizeBytes = fileSize,
                    ArrivedAt     = DateTime.UtcNow,
                    IsResolved    = false
                });
                await db.SaveChangesAsync(ct);
            }

            _logger.LogInformation("[Pipeline] Moved unmatched file to _Unmatched: {File}", fileName);
            await _mediator.Publish(new Events.UnmatchedFileEvent(fileName, unmatchedDir), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Pipeline] Failed to move to _Unmatched: {Path}", filePath);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────

    private static bool IsTorrentInFlight(DownloadJob job) =>
        job.Backend is DownloadBackend.MonoTorrent or DownloadBackend.QBittorrent &&
        job.Status is JobStatus.Downloading or JobStatus.Pending;

    private static Task<bool> IsOwnedByUnfinishedTorrentAsync(AppDbContext db, string fileName, CancellationToken ct) =>
        db.DownloadJobs.AnyAsync(j =>
            j.ExpectedFileName == fileName &&
            (j.Backend == DownloadBackend.MonoTorrent || j.Backend == DownloadBackend.QBittorrent) &&
            (j.Status == JobStatus.Downloading || j.Status == JobStatus.Pending), ct);

    /// <summary>The path itself, or with a number behind the name when that's taken.</summary>
    internal static string FreeName(string path)
    {
        if (!File.Exists(path)) return path;
        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        for (var i = 2; ; i++)
            if ($"{stem} ({i}){Path.GetExtension(path)}" is var other && !File.Exists(other)) return other;
    }

    /// <summary>
    /// A corrected version ("- 03v2") of the very release that's in the library takes its place; the old one
    /// goes to the Recycle Bin. Only within one group, and only when both names say so.
    /// </summary>
    private async Task<bool> ReplacesOlderVersionAsync(string incoming, string existing, AppDbContext db, CancellationToken ct)
    {
        var before = await Library.TidyRecords.OriginalNameAsync(db, existing, ct);
        if (!ReleaseVersion.IsNewer(Path.GetFileName(incoming), before) || !RecycleBin.Send(existing)) return false;
        _logger.LogInformation("[Pipeline] '{File}' is a corrected version — it replaces '{Old}'", Path.GetFileName(incoming), before);
        return true;
    }

    private enum Collision { KeepBoth, ReplaceDamaged, SameRelease }

    /// <summary>
    /// A file with this name is already in the library. If that copy is damaged (an earlier
    /// half-finished download), it goes to the Recycle Bin and the new one takes its place.
    /// If it is intact and the same size, it is the same release: the new copy is recycled
    /// instead of being filed as "_dup". Anything else keeps both.
    /// </summary>
    private Collision ResolveCollision(string incoming, string existing)
    {
        try
        {
            if (VideoIntegrity.LooksIncomplete(existing))
            {
                if (!RecycleBin.Send(existing)) return Collision.KeepBoth;
                _logger.LogInformation("[Pipeline] Replaced damaged library copy '{File}'", Path.GetFileName(existing));
                return Collision.ReplaceDamaged;
            }

            if (new FileInfo(existing).Length == new FileInfo(incoming).Length && RecycleBin.Send(incoming))
            {
                _logger.LogInformation("[Pipeline] '{File}' is already in the library — dropped the duplicate",
                    Path.GetFileName(incoming));
                return Collision.SameRelease;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Pipeline] Couldn't compare '{File}' with the library copy", Path.GetFileName(incoming));
        }
        return Collision.KeepBoth;
    }

    private static bool IsFileComplete(string path)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;   // exclusive open succeeded → no writer holds the file
        }
        catch (IOException)
        {
            return false;  // file is still locked by FDM or another writer
        }
    }

    // Fansub/scene release naming: "[Group] Title - 04 (1080p) [hash].mkv". The leading
    // [Group] bracket (or a resolution + a bracketed hash) is the strongest cheap signal
    // that a file is an anime release rather than an arbitrary video the user downloaded.
    private static readonly System.Text.RegularExpressions.Regex GroupBracketAtStart =
        new(@"^\s*\[[^\]]+\]", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex ResolutionTag =
        new(@"\b(480p|720p|1080p|2160p|1920x1080|1280x720)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex CrcHashTag =
        new(@"\[[0-9A-Fa-f]{8}\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool LooksLikeAnimeRelease(string fileName)
    {
        if (GroupBracketAtStart.IsMatch(fileName)) return true;            // [Group] ...
        if (CrcHashTag.IsMatch(fileName)) return true;                      // ...[A1B2C3D4]
        // A resolution tag alone is weak; pair it with a bracketed token to be safe.
        return ResolutionTag.IsMatch(fileName) && fileName.Contains('[');
    }

    private static IEnumerable<string> GetAllTitles(Series series)
    {
        var titles = new List<string> { series.Title };
        if (!string.IsNullOrEmpty(series.OriginalTitle)) titles.Add(series.OriginalTitle);
        if (!string.IsNullOrEmpty(series.AlternativeTitlesJson))
        {
            var alts = System.Text.Json.JsonSerializer
                .Deserialize<List<string>>(series.AlternativeTitlesJson);
            if (alts != null) titles.AddRange(alts);
        }
        return titles;
    }

    private static async Task<Library.NamingTemplate> LoadNamingAsync(AppDbContext db, CancellationToken ct) =>
        Library.NamingTemplate.FromConfig(
            await GetConfigValueAsync(db, Library.NamingTemplate.PresetKey, ct),
            await GetConfigValueAsync(db, Library.NamingTemplate.TemplateKey, ct),
            await GetConfigValueAsync(db, Library.NamingTemplate.RenameKey, ct));

    /// <summary>
    /// Every tracked series — the filing rules need the siblings sharing a show folder. Fills in a
    /// missing year and type from the offline anime database first, so the folder gets its year.
    /// </summary>
    private async Task<List<Series>> ShowSeasonsAsync(AppDbContext db, CancellationToken ct)
    {
        var all = await db.Series.ToListAsync(ct);
        if (_titleResolver.IsReady && Library.LibraryMetadata.Backfill(all, _titleResolver) > 0)
            await db.SaveChangesAsync(ct);
        return all;
    }

    private static string SanitizeFolderName(string name) =>
        InvalidFolderCharsPattern.Replace(name, string.Empty).Trim();

    /// <summary>
    /// The anime folder to file into — created again if the user deleted it — or null (logged with
    /// the reason) when there's none to use, and the file stays where it is.
    /// </summary>
    private async Task<string?> LibraryPathAsync(AppDbContext db, CancellationToken ct)
    {
        var path = await GetConfigValueAsync(db, "LibraryPath", ct);
        if (Library.LibraryFolder.Ensure(path, out var problem, out var created))
        {
            if (created) _logger.LogWarning("[Pipeline] the anime folder {Path} was missing — created it again", path);
            return path;
        }
        _logger.LogWarning("[Pipeline] can't file into the anime folder: {Problem}", problem);
        return null;
    }

    private static async Task<string> GetConfigValueAsync(
        AppDbContext db, string key, CancellationToken ct)
    {
        var entry = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == key, ct);
        return entry?.Value ?? string.Empty;
    }
}
