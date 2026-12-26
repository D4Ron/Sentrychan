using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MonoTorrent;
using MonoTorrent.Client;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Services.Backends;

/// <summary>
/// Built-in torrent backend powered by the MonoTorrent library.
/// No external application required — downloads run in-process.
/// Supports both magnet links and .torrent file URLs.
/// </summary>
public class MonoTorrentBackend : IDownloadBackend, IAsyncDisposable
{
    private readonly ILogger<MonoTorrentBackend> _logger;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IActiveTorrentFiles _activeFiles;
    private readonly HttpClient _httpClient;

    // Engine is created lazily; semaphore prevents double-creation under concurrency
    private ClientEngine? _engine;
    private readonly SemaphoreSlim _engineLock = new(1, 1);

    // Poll loop management
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private readonly object _pollLock = new();

    // Active managers: hash (lowercase hex) → manager
    // ConcurrentDictionary allows safe reads from poll loop while AddAsync writes
    private readonly ConcurrentDictionary<string, TorrentManager> _managers =
        new(StringComparer.OrdinalIgnoreCase);

    // Managers that completed seeding — held until the engine removes them
    private readonly ConcurrentBag<TorrentManager> _completedManagers = new();

    // Torrents already sent back for a re-check after claiming completion with holes.
    private readonly ConcurrentDictionary<string, byte> _rechecked = new(StringComparer.OrdinalIgnoreCase);

    // ── Networking ────────────────────────────────────────────────
    // Fixed ports so the UPnP mapping survives restarts and can be opened
    // manually in the firewall if the router has UPnP turned off.
    private const int DefaultListenPort = 55123;
    private const int DefaultDhtPort    = 55124;

    // ── Stall detection ───────────────────────────────────────────
    // A torrent that makes no progress for this long is reported as stalled
    // instead of silently sitting in the download folder forever.
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Per-handle progress watermark: last progress % and when it last moved.</summary>
    private readonly ConcurrentDictionary<string, (double Progress, DateTime At)> _progressWatermark =
        new(StringComparer.OrdinalIgnoreCase);

    // ── Recovery ──────────────────────────────────────────────────
    // After a sleep, a network change, or a day or two of running, the engine could stop
    // making connections at all: every torrent sat still with a frozen peer count, and only
    // restarting the app brought it back (three times in one Mac tester's logs; each time the
    // stuck downloads finished within minutes of the restart). So a stalled torrent is first
    // restarted on its own, and when nothing at all moves, the engine is rebuilt — new
    // sockets, a fresh port mapping, fresh announces — and every download resumes from its
    // fast-resume data.
    private static readonly TimeSpan EngineRestartGap = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SleepGap = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan NetworkSettle = TimeSpan.FromSeconds(60);
    private const int MaxRestartsWithoutProgress = 3;

    private DateTime _lastEngineRestart = DateTime.MinValue;
    private DateTime? _engineStartedAt;
    private DateTime _lastTick = DateTime.UtcNow;
    private DateTime _lastProgressAnywhere = DateTime.UtcNow;
    private DateTime? _networkChangedAt;
    private int _restartsWithoutProgress;
    /// <summary>Handles whose torrent was already restarted on its own during the current stall.</summary>
    private readonly ConcurrentDictionary<string, byte> _kicked = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Torrents stopped to wait (their slot went to another, or the user paused them). Nothing in
    /// here may be started by anything but <see cref="ReviveAsync"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _held = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>When a torrent that isn't getting anywhere last did.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _stalledSince = new(StringComparer.OrdinalIgnoreCase);

    public string Name => "MonoTorrent (Built-in)";
    public string BackendType => "MonoTorrent";

    public event Action<BackendCompletionEvent>? DownloadCompleted;

    /// <summary>
    /// Raised when a torrent makes no progress for <see cref="StallTimeout"/>.
    /// Carries the handle, the human title and how far it got, so the UI can
    /// surface it rather than leaving the user guessing.
    /// </summary>
    public event Action<BackendStallEvent>? DownloadStalled;

    /// <summary>
    /// Raised with the handle and the reason when the engine gives a torrent up (a full or missing
    /// disk, mostly). The job used to stay "Downloading" for good, with nothing behind it.
    /// </summary>
    public event Action<string, string>? DownloadFailed;

    public MonoTorrentBackend(
        ILogger<MonoTorrentBackend> logger,
        IDbContextFactory<AppDbContext> dbFactory,
        IActiveTorrentFiles activeFiles)
    {
        _logger      = logger;
        _dbFactory   = dbFactory;
        _activeFiles = activeFiles;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _httpClient.DefaultRequestHeaders.UserAgent
            .ParseAdd("Sentrychan/2.0 (MonoTorrent)");

        try { System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => _networkChangedAt = DateTime.UtcNow; }
        catch (Exception ex) { _logger.LogDebug(ex, "[MonoTorrent] Network change notifications unavailable"); }
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => Task.FromResult(true);

    public async Task<string?> AddAsync(
        string magnetOrUrl,
        string savePath,
        string? expectedFileName,
        CancellationToken ct = default)
    {
        try
        {
            await EnsureEngineAsync(savePath, ct);
            Directory.CreateDirectory(savePath);

            TorrentManager manager;

            if (MagnetLink.TryParse(magnetOrUrl, out var magnet))
            {
                // ── Magnet link path ──────────────────────────────────
                var infoHash = magnet.InfoHashes.V1?.ToHex()
                            ?? magnet.InfoHashes.V2?.ToHex();

                if (infoHash != null && _managers.ContainsKey(infoHash))
                {
                    _logger.LogInformation("[MonoTorrent] Already tracking {Hash}", infoHash);
                    return infoHash;
                }

                manager = await _engine!.AddAsync(magnet, savePath);
            }
            else if (magnetOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                // ── .torrent URL path — download bytes and load ───────
                _logger.LogInformation("[MonoTorrent] Downloading .torrent from {Url}",
                    Vault.Privacy.Name(magnetOrUrl[..Math.Min(120, magnetOrUrl.Length)], magnetOrUrl, expectedFileName));

                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.GetAsync(magnetOrUrl, ct);
                }
                catch (HttpRequestException ex)
                {
                    _logger.LogError(ex, "[MonoTorrent] HTTP error fetching .torrent: {Url}",
                        magnetOrUrl[..Math.Min(120, magnetOrUrl.Length)]);
                    return null;
                }

                if (ReleaseLink.MeansGone(response.StatusCode))
                {
                    _logger.LogWarning("[MonoTorrent] The release was taken down ({Status}): {Url}", (int)response.StatusCode,
                        Vault.Privacy.Name(magnetOrUrl[..Math.Min(120, magnetOrUrl.Length)], magnetOrUrl, expectedFileName));
                    throw new ReleaseGoneException();
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError(
                        "[MonoTorrent] .torrent fetch returned {Status} for {Url}. " +
                        "If this was a hash-based .torrent URL, prefer magnet links.",
                        (int)response.StatusCode,
                        magnetOrUrl[..Math.Min(120, magnetOrUrl.Length)]);
                    return null;
                }

                var torrentBytes = await response.Content.ReadAsByteArrayAsync(ct);

                Torrent torrent;
                try
                {
                    torrent = await Torrent.LoadAsync(torrentBytes);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[MonoTorrent] Failed to parse .torrent bytes from {Url}",
                        magnetOrUrl[..Math.Min(120, magnetOrUrl.Length)]);
                    return null;
                }

                var infoHash = torrent.InfoHashes.V1?.ToHex()
                            ?? torrent.InfoHashes.V2?.ToHex();

                if (infoHash != null && _managers.ContainsKey(infoHash))
                {
                    _logger.LogInformation("[MonoTorrent] Already tracking {Hash}", infoHash);
                    return infoHash;
                }

                manager = await _engine!.AddAsync(torrent, savePath);
            }
            else if (File.Exists(magnetOrUrl))
            {
                // A .torrent file the user picked (kept in the app's own folder).
                return await AddTorrentFileAsync(magnetOrUrl, savePath, expectedFileName, forceRecheck: false, ct);
            }
            else
            {
                _logger.LogWarning("[MonoTorrent] Cannot parse as magnet or URL: {Input}",
                    magnetOrUrl[..Math.Min(80, magnetOrUrl.Length)]);
                return null;
            }

            return await StartManagerAsync(manager,
                expectedFileName ?? magnetOrUrl[..Math.Min(60, magnetOrUrl.Length)], forceRecheck: false);
        }
        catch (ReleaseGoneException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MonoTorrent] AddAsync failed for {Url}",
                magnetOrUrl[..Math.Min(80, magnetOrUrl.Length)]);
            return null;
        }
    }

    /// <summary>
    /// Adds a torrent from a local .torrent file — the engine's own metadata cache. With
    /// <paramref name="forceRecheck"/>, whatever is already on disk is hashed first and only
    /// the pieces that fail are downloaded again, which is how a damaged episode is repaired
    /// without re-fetching the parts it already has.
    /// </summary>
    public async Task<string?> AddTorrentFileAsync(
        string torrentPath, string savePath, string? expectedFileName, bool forceRecheck,
        CancellationToken ct = default)
    {
        try
        {
            await EnsureEngineAsync(savePath, ct);
            Directory.CreateDirectory(savePath);

            var torrent  = await Torrent.LoadAsync(torrentPath);
            var infoHash = torrent.InfoHashes.V1?.ToHex() ?? torrent.InfoHashes.V2?.ToHex();
            if (infoHash != null && _managers.ContainsKey(infoHash)) return infoHash;

            var manager = await _engine!.AddAsync(torrent, savePath);
            return await StartManagerAsync(manager, expectedFileName ?? torrent.Name, forceRecheck);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MonoTorrent] Adding {Path} failed", torrentPath);
            return null;
        }
    }

    /// <summary>
    /// Re-adds every download that was still running when the app last closed.
    ///
    /// Torrents used to live only in memory: closing the app mid-batch abandoned them, and the
    /// half-written files were then filed into the library as if finished. Each one resumes
    /// from its fast-resume data; a job whose data can no longer be found is marked Failed
    /// so it stops claiming its file name.
    /// </summary>
    public async Task<int> RestoreAsync(CancellationToken ct = default)
    {
        List<DownloadJob> jobs, waiting;
        string savePath;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var open = await db.DownloadJobs
                .Where(j => j.Backend == DownloadBackend.MonoTorrent && j.TorrentHash != null
                         && (j.Status == JobStatus.Downloading || j.Status == JobStatus.Pending))
                .ToListAsync(ct);
            jobs = open.Where(j => j.Status == JobStatus.Downloading).ToList();
            waiting = open.Except(jobs).ToList();
            savePath = await DownloadPathAsync(db, ct);
        }

        // Held and paused downloads aren't in the engine, but their half-written files are still
        // theirs: the folder watcher must leave them alone.
        foreach (var job in waiting)
            if (await CachedTorrentAsync(savePath, job.TorrentHash!) is { } torrent)
                foreach (var root in Roots(torrent, savePath)) _activeFiles.Register(root);

        if (jobs.Count == 0) return 0;

        await EnsureEngineAsync(savePath, ct);

        var restored = 0;
        var lost = new List<int>();
        foreach (var job in jobs)
        {
            if (ct.IsCancellationRequested) break;
            if (_managers.ContainsKey(job.TorrentHash!)) { restored++; continue; }

            string? handle = null;
            try { handle = await AddFromJobAsync(job, savePath, ct); }
            catch (ReleaseGoneException) { } // logged where it was found out; the rest still has to be picked up

            if (handle != null) restored++;
            else lost.Add(job.Id);
        }

        if (lost.Count > 0)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.DownloadJobs.Where(j => lost.Contains(j.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Failed)
                                          .SetProperty(j => j.FailureReason, "It couldn't be picked up again after a restart."), ct);
        }

        _logger.LogInformation("[MonoTorrent] Resumed {Restored} unfinished download(s){Lost}",
            restored, lost.Count > 0 ? $", {lost.Count} could not be restored" : "");
        return restored;
    }

    /// <summary>From the engine's saved copy of the torrent when there is one, else from the link again.</summary>
    private async Task<string?> AddFromJobAsync(DownloadJob job, string savePath, CancellationToken ct)
    {
        var cached = job.TorrentHash is { Length: > 0 } hash ? CachedTorrentPath(savePath, hash) : null;
        return cached != null && File.Exists(cached)
            ? await AddTorrentFileAsync(cached, savePath, job.ExpectedFileName, forceRecheck: false, ct)
            : await AddAsync(job.DownloadLink, savePath, job.ExpectedFileName, ct);
    }

    private static async Task<string> DownloadPathAsync(AppDbContext db, CancellationToken ct)
    {
        var path = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "DownloadPath", ct))?.Value;
        return string.IsNullOrWhiteSpace(path) ? Path.Combine(Path.GetTempPath(), "Sentrychan") : path;
    }

    private static string CachedTorrentPath(string savePath, string hash) =>
        Path.Combine(savePath, ".mt_cache", "metadata", hash.ToUpperInvariant() + ".torrent");

    private static async Task<Torrent?> CachedTorrentAsync(string savePath, string hash)
    {
        var path = CachedTorrentPath(savePath, hash);
        if (!File.Exists(path)) return null;
        try { return await Torrent.LoadAsync(path); }
        catch { return null; }
    }

    /// <summary>What the torrent puts in the download folder: its one file, or its folder. Never anything outside it.</summary>
    internal static IEnumerable<string> Roots(Torrent torrent, string savePath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(savePath));
        var path = Path.GetFullPath(Path.Combine(root, torrent.Files.Count == 1 ? torrent.Files[0].Path.ToString() : torrent.Name));
        if (path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) yield return path;
    }

    private async Task<string> StartManagerAsync(TorrentManager manager, string displayName, bool forceRecheck)
    {
        // Fast-resume data describes the file where it was. If the file is gone (moved,
        // deleted) or the caller distrusts it, hash what's really there before downloading.
        if (forceRecheck || manager.Files.Any(f => !File.Exists(f.FullPath)))
            await manager.SetNeedsHashCheckAsync();

        await manager.StartAsync();

        var handle = manager.InfoHashes.V1?.ToHex()
                  ?? manager.InfoHashes.V2?.ToHex()
                  ?? Guid.NewGuid().ToString("N");

        _managers[handle] = manager;
        _held.TryRemove(handle, out _);
        _progressWatermark.TryRemove(handle, out _);

        // Claim the output path(s) so the download-folder watcher leaves them
        // alone until we raise a completion event — otherwise it fights us for
        // an exclusive lock on a file we're still writing.
        RegisterActivePaths(manager);

        EnsurePollingStarted();

        _logger.LogInformation("[MonoTorrent] Added {Handle}: {Name}",
            handle[..Math.Min(12, handle.Length)], Vault.Privacy.Name(displayName, handle));

        return handle;
    }

    public Task<BackendStatus?> GetStatusAsync(string handle, CancellationToken ct = default)
    {
        if (_managers.TryGetValue(handle, out var manager))
            return Task.FromResult<BackendStatus?>(MapToBackendStatus(handle, manager));
        return Task.FromResult<BackendStatus?>(null);
    }

    public Task<List<BackendStatus>> GetAllStatusAsync(CancellationToken ct = default)
    {
        var result = _managers
            .Select(kv => MapToBackendStatus(kv.Key, kv.Value))
            .ToList();
        return Task.FromResult(result);
    }

    public Task PauseAsync(string handle, CancellationToken ct = default) => HoldAsync(handle, ct);

    /// <summary>
    /// Stopped rather than paused: a paused torrent keeps its connections, and those are what the
    /// downloads whose turn it is are short of. Stopping saves its fast-resume data.
    /// </summary>
    public async Task HoldAsync(string handle, CancellationToken ct = default)
    {
        if (!_managers.TryGetValue(handle, out var manager)) return;
        _held[handle] = 0;
        _progressWatermark.TryRemove(handle, out _);
        try { await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(20), ct); }
        catch (TimeoutException) { /* it is stopping; a tracker is slow to say goodbye */ }
    }

    public async Task ResumeAsync(string handle, CancellationToken ct = default)
    {
        _held.TryRemove(handle, out _);
        _progressWatermark.TryRemove(handle, out _);
        if (!_managers.TryGetValue(handle, out var manager)) return;
        for (var i = 0; i < 40 && manager.State == TorrentState.Stopping; i++) await Task.Delay(500, ct);
        if (manager.State is TorrentState.Stopped or TorrentState.Paused or TorrentState.HashingPaused)
            await manager.StartAsync();
        EnsurePollingStarted();
    }

    public async Task<string?> ReviveAsync(DownloadJob job, string savePath, CancellationToken ct = default)
    {
        if (job.TorrentHash is not { Length: > 0 } handle || !_managers.ContainsKey(handle))
            return await AddFromJobAsync(job, savePath, ct);
        await ResumeAsync(handle, ct);
        return handle;
    }

    public async Task RemoveAsync(string handle, bool deleteData, CancellationToken ct = default)
    {
        _held.TryRemove(handle, out _);
        _stalledSince.TryRemove(handle, out _);
        _progressWatermark.TryRemove(handle, out _);
        _kicked.TryRemove(handle, out _);

        string savePath;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct)) savePath = await DownloadPathAsync(db, ct);
        // Read first: removing the torrent removes this copy too.
        var torrent = deleteData ? await CachedTorrentAsync(savePath, handle) : null;

        if (_managers.TryRemove(handle, out var manager))
        {
            try { await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(20), ct); } catch (TimeoutException) { }
            if (_engine != null)
                await _engine.RemoveAsync(manager,
                    deleteData ? RemoveMode.CacheDataAndDownloadedData : RemoveMode.CacheDataOnly);
            ReleaseActivePaths(manager);
            torrent ??= manager.Torrent as Torrent;
        }
        if (torrent == null) return;

        // One held since before a restart isn't in the engine at all, and the engine leaves empty
        // folders behind: what's left of the unfinished download goes here.
        foreach (var root in Roots(torrent, savePath))
        {
            _activeFiles.Unregister(root);
            if (!deleteData) continue;
            try
            {
                if (File.Exists(root)) File.Delete(root);
                else if (Directory.Exists(root))
                {
                    foreach (var file in torrent.Files)
                    {
                        var path = Path.GetFullPath(Path.Combine(root, file.Path.ToString()));
                        if (path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(path)) File.Delete(path);
                    }
                    // Only folders this left empty; anything the user put there stays.
                    foreach (var dir in Directory.GetDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(root))
                        if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                }
            }
            catch (Exception ex) { _logger.LogWarning("[MonoTorrent] Couldn't delete an unfinished download: {Message}", ex.Message); }
        }
        if (deleteData) try { File.Delete(CachedTorrentPath(savePath, handle)); } catch { /* the engine's own copy; harmless */ }
    }

    // ── Speed limits ───────────────────────────────────────────────
    // Stored in AppConfigs as KB/s; MonoTorrent wants bytes/sec, where 0 = unlimited.
    // Unlimited is the default, so an untouched install behaves exactly as before.
    public const string MaxDownloadKey = "MaxDownloadRateKbps";
    public const string MaxUploadKey   = "MaxUploadRateKbps";

    private readonly record struct RateLimits(int DownBytesPerSec = 0, int UpBytesPerSec = 0);

    private static async Task<RateLimits> ReadRateLimitsAsync(AppDbContext db, CancellationToken ct)
    {
        var down = await ReadKbpsAsync(db, MaxDownloadKey, ct);
        var up   = await ReadKbpsAsync(db, MaxUploadKey, ct);
        return new RateLimits(down, up);
    }

    private static async Task<int> ReadKbpsAsync(AppDbContext db, string key, CancellationToken ct)
    {
        var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row == null || !int.TryParse(row.Value, out var kbps) || kbps <= 0) return 0; // unlimited
        return kbps * 1024;
    }

    private static string DescribeRate(int bytesPerSec) =>
        bytesPerSec <= 0 ? "unlimited" : $"{bytesPerSec / 1024} KB/s";

    /// <summary>
    /// Re-reads the configured speed limits and applies them to the live engine.
    /// Safe to call while downloads are running — MonoTorrent applies the new caps
    /// in place rather than restarting transfers.
    /// </summary>
    public async Task ApplyRateLimitsAsync(CancellationToken ct = default)
    {
        if (_engine == null) return;

        RateLimits limits;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            limits = await ReadRateLimitsAsync(db, ct);
        }
        catch { return; }

        var updated = new EngineSettingsBuilder(_engine.Settings)
        {
            MaximumDownloadRate = limits.DownBytesPerSec,
            MaximumUploadRate   = limits.UpBytesPerSec,
        }.ToSettings();

        await _engine.UpdateSettingsAsync(updated);
        _logger.LogInformation("[MonoTorrent] Speed limits applied — down {Down}, up {Up}",
            DescribeRate(limits.DownBytesPerSec), DescribeRate(limits.UpBytesPerSec));
    }

    // ── Private ────────────────────────────────────────────────────

    private async Task EnsureEngineAsync(string savePath, CancellationToken ct)
    {
        if (_engine != null) return;

        await _engineLock.WaitAsync(ct);
        try
        {
            if (_engine != null) return; // double-checked after acquiring lock

            // Prefer LibraryPath from DB; fall back to the download save path
            string resolvedSave = savePath;
            var limits = new RateLimits();
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var entry = await db.AppConfigs
                    .FirstOrDefaultAsync(c => c.Key == "DownloadPath", ct);
                if (!string.IsNullOrEmpty(entry?.Value))
                    resolvedSave = entry.Value;

                limits = await ReadRateLimitsAsync(db, ct);
            }
            catch { /* use savePath + unlimited */ }

            Directory.CreateDirectory(resolvedSave);

            var settings = new EngineSettingsBuilder
            {
                CacheDirectory       = Path.Combine(resolvedSave, ".mt_cache"),

                // Ask the router (UPnP / NAT-PMP) to map our listen port. Without this
                // the NAT drops every INBOUND peer connection, so we can only reach peers
                // we dial out to — which roughly quarters the usable swarm and is what
                // made downloads crawl and then stall near the end.
                AllowPortForwarding  = true,

                // Pin the listen port instead of taking a random ephemeral one, so the
                // forwarded mapping stays valid across restarts (and can be opened in the
                // firewall manually if UPnP is disabled on the router).
                ListenEndPoints = new Dictionary<string, System.Net.IPEndPoint>
                {
                    { "ipv4", new System.Net.IPEndPoint(System.Net.IPAddress.Any,     DefaultListenPort) },
                    { "ipv6", new System.Net.IPEndPoint(System.Net.IPAddress.IPv6Any, DefaultListenPort) },
                },
                DhtEndPoint = new System.Net.IPEndPoint(System.Net.IPAddress.Any, DefaultDhtPort),

                // Default is 8, which throttles how quickly we can probe a swarm for
                // peers that actually answer. Raising it dramatically shortens the ramp.
                MaximumHalfOpenConnections = 32,
                MaximumConnections         = 250,

                AutoSaveLoadDhtCache    = true,
                AutoSaveLoadFastResume  = true,
                MaximumDownloadRate  = limits.DownBytesPerSec,
                MaximumUploadRate    = limits.UpBytesPerSec,
            }.ToSettings();

            _engine = new ClientEngine(settings);
            _engineStartedAt = DateTime.UtcNow;
            _logger.LogInformation(
                "[MonoTorrent] Engine initialized, cache: {Cache} (down {Down}, up {Up}, " +
                "port {Port}, forwarding on)",
                settings.CacheDirectory, DescribeRate(limits.DownBytesPerSec),
                DescribeRate(limits.UpBytesPerSec), DefaultListenPort);
        }
        finally
        {
            _engineLock.Release();
        }
    }

    private void EnsurePollingStarted()
    {
        lock (_pollLock)
        {
            if (_pollTask is { IsCompleted: false }) return;

            _pollCts?.Cancel();
            _pollCts?.Dispose();
            _pollCts  = new CancellationTokenSource();
            _pollTask = Task.Run(() => PollLoopAsync(_pollCts.Token));
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        _logger.LogDebug("[MonoTorrent] Poll loop started ({Count} active)", _managers.Count);
        _lastTick = _lastProgressAnywhere = DateTime.UtcNow;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2_000, ct);

                // A tick that comes far later than 2 s means the computer slept: the engine's
                // sockets, port mapping and peer list are from before it.
                var now = DateTime.UtcNow;
                var gap = now - _lastTick;
                _lastTick = now;
                if (gap > SleepGap && await RestartEngineAsync($"the computer was asleep for {gap.TotalMinutes:F0} min"))
                    continue;
                if (_networkChangedAt is { } changed && now - changed > NetworkSettle)
                {
                    _networkChangedAt = null;
                    if (now - _lastProgressAnywhere > NetworkSettle && await RestartEngineAsync("the network changed and nothing has moved since"))
                        continue;
                }

                // Drain completed managers from the engine to free resources
                while (_completedManagers.TryTake(out var completed))
                {
                    try
                    {
                        await completed.StopAsync();
                        if (_engine != null)
                            await _engine.RemoveAsync(completed, RemoveMode.CacheDataOnly);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "[MonoTorrent] Cleanup of completed manager failed");
                    }
                }

                // Snapshot to avoid modifying while iterating
                var stalled = new List<(string Handle, TorrentManager Manager)>();
                foreach (var (handle, manager) in _managers.ToArray())
                {
                    switch (manager.State)
                    {
                        case TorrentState.Seeding:
                            _progressWatermark.TryRemove(handle, out _);
                            await OnTorrentSeedingAsync(handle, manager);
                            break;

                        case TorrentState.Error:
                            _logger.LogWarning(
                                "[MonoTorrent] Torrent in error state {Handle}: {Reason}",
                                handle[..Math.Min(12, handle.Length)],
                                manager.Error?.Reason);
                            _progressWatermark.TryRemove(handle, out _);
                            _managers.TryRemove(handle, out _);
                            ReleaseActivePaths(manager);
                            _completedManagers.Add(manager);
                            DownloadFailed?.Invoke(handle, Describe(manager.Error));
                            break;

                        case TorrentState.Downloading or TorrentState.Metadata:
                            // Metadata for a bare magnet resolves after the add, so the
                            // first registration attempt may have had no file list yet.
                            RegisterActivePaths(manager);
                            if (CheckForStall(handle, manager)) stalled.Add((handle, manager));
                            break;
                    }
                }

                // A stalled torrent is first restarted on its own (a fresh announce and fresh
                // connections). Stalled again with nothing else moving either: the engine itself.
                foreach (var (handle, manager) in stalled)
                {
                    var still = DateTime.UtcNow - _lastProgressAnywhere;
                    if (_kicked.TryAdd(handle, 0) && still < 2 * StallTimeout) await RestartTorrentAsync(handle, manager);
                    else if (still >= StallTimeout &&
                             await RestartEngineAsync($"no download has moved for {(DateTime.UtcNow - _lastProgressAnywhere).TotalMinutes:F0} min"))
                        break;
                }

                // Stop poll loop when nothing is active
                if (_managers.IsEmpty)
                {
                    _logger.LogDebug("[MonoTorrent] No active torrents, poll loop exiting");
                    return;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MonoTorrent] Poll loop error, continuing");
            }
        }

        _logger.LogDebug("[MonoTorrent] Poll loop stopped");
    }

    /// <summary>
    /// Claims every path this torrent will write, so the download-folder watcher
    /// skips them while the download is in flight.
    /// </summary>
    private void RegisterActivePaths(TorrentManager manager)
    {
        try
        {
            if (manager.Files.Count == 1)
                _activeFiles.Register(manager.Files[0].FullPath);
            else if (!string.IsNullOrEmpty(manager.ContainingDirectory))
                _activeFiles.Register(manager.ContainingDirectory);
        }
        catch (Exception ex)
        {
            // Metadata may not be resolved yet for a bare magnet — the poll loop
            // re-registers once files are known.
            _logger.LogDebug(ex, "[MonoTorrent] Could not register active paths yet");
        }
    }

    private void ReleaseActivePaths(TorrentManager manager)
    {
        try
        {
            if (manager.Files.Count == 1)
                _activeFiles.Unregister(manager.Files[0].FullPath);
            else if (!string.IsNullOrEmpty(manager.ContainingDirectory))
                _activeFiles.Unregister(manager.ContainingDirectory);
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// Compares the torrent's progress against the last watermark. If it hasn't
    /// moved in <see cref="StallTimeout"/>, raise <see cref="DownloadStalled"/> once
    /// so the UI can show it as stuck instead of the download silently rotting in
    /// the download folder with no completion event ever firing.
    /// </summary>
    /// <returns>True when the torrent has just been found stalled.</returns>
    private bool CheckForStall(string handle, TorrentManager manager)
    {
        var now      = DateTime.UtcNow;
        var progress = manager.Progress;

        if (!_progressWatermark.TryGetValue(handle, out var mark))
        {
            _progressWatermark[handle] = (progress, now);
            return false;
        }

        // Any forward movement resets the clock.
        if (progress > mark.Progress)
        {
            _progressWatermark[handle] = (progress, now);
            _lastProgressAnywhere = now;
            _restartsWithoutProgress = 0;
            _kicked.TryRemove(handle, out _);
            _stalledSince.TryRemove(handle, out _);
            return false;
        }

        if (now - mark.At < StallTimeout) return false;

        int peers = 0, open = 0, seeds = 0, leechers = 0;
        try
        {
            peers = manager.Peers.Available;
            open = manager.OpenConnections;
            seeds = manager.Peers.Seeds;
            leechers = manager.Peers.Leechs;
        }
        catch { /* best effort */ }
        string dht;
        try { dht = _engine is { } e ? $"{e.Dht.State}, {e.Dht.NodeCount} nodes" : "no engine"; }
        catch { dht = "unknown"; }

        // Connected vs. merely known peers is what tells a dead engine or a blocked network
        // (0 open with a hundred known) from a swarm with nobody seeding (connected, no seeds).
        _logger.LogWarning(
            "[MonoTorrent] STALLED {Handle} at {Progress:F1}% for {Mins:F0} min " +
            "({Peers} peers available, {Open} connected: {Seeds} seeds, {Leechers} leechers; DHT {Dht}; engine up {Uptime}): {Name}",
            handle[..Math.Min(12, handle.Length)], progress,
            (now - mark.At).TotalMinutes, peers, open, seeds, leechers, dht,
            _engineStartedAt is { } started ? $"{(now - started).TotalHours:F1} h" : "?",
            Vault.Privacy.Name(manager.Torrent?.Name, handle));

        var since = _stalledSince.GetOrAdd(handle, mark.At);
        DownloadStalled?.Invoke(new BackendStallEvent
        {
            Handle          = handle,
            OriginalTitle   = manager.Torrent?.Name ?? handle,
            ProgressPercent = progress,
            PeersAvailable  = peers,
            StalledFor      = now - since,
            Backend         = BackendType,
        });

        // Re-arm so we warn again only after another full StallTimeout, rather
        // than spamming every poll tick.
        _progressWatermark[handle] = (progress, now);
        return true;
    }

    /// <summary>Stops and starts one torrent: it announces again and dials peers afresh.</summary>
    private async Task RestartTorrentAsync(string handle, TorrentManager manager)
    {
        _logger.LogInformation("[MonoTorrent] Restarting stalled torrent {Handle}", handle[..Math.Min(12, handle.Length)]);
        try
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));
            // Its slot may have gone to another download while it was stopping.
            if (!_held.ContainsKey(handle)) await manager.StartAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[MonoTorrent] Restarting {Handle} failed: {Message}", handle[..Math.Min(12, handle.Length)], ex.Message);
        }
    }

    /// <summary>
    /// Rebuilds the engine and resumes every unfinished download from its saved state. At most
    /// once per <see cref="EngineRestartGap"/>, and not over and over when restarting changes
    /// nothing (a swarm nobody seeds stays stalled whatever the engine does).
    /// </summary>
    /// <returns>True when the engine was rebuilt.</returns>
    private async Task<bool> RestartEngineAsync(string why)
    {
        if (_managers.IsEmpty || _engine == null) return false;
        var now = DateTime.UtcNow;
        if (now - _lastEngineRestart < EngineRestartGap || _restartsWithoutProgress >= MaxRestartsWithoutProgress) return false;
        _lastEngineRestart = now;
        _restartsWithoutProgress++;

        _logger.LogWarning("[MonoTorrent] Restarting the engine: {Why}. {Count} download(s) will resume where they were",
            why, _managers.Count);

        await _engineLock.WaitAsync();
        try
        {
            var managers = _managers.ToArray();
            _managers.Clear();
            while (_completedManagers.TryTake(out _)) { }
            foreach (var (handle, manager) in managers)
            {
                ReleaseActivePaths(manager);
                _progressWatermark.TryRemove(handle, out _);
                _kicked.TryRemove(handle, out _);
            }
            if (_engine != null)
            {
                // Stopping saves each torrent's fast-resume data, so nothing is downloaded twice.
                try { await Task.WhenAll(managers.Select(m => m.Value.StopAsync())).WaitAsync(TimeSpan.FromSeconds(30)); }
                catch (Exception ex) { _logger.LogDebug(ex, "[MonoTorrent] Stopping torrents for the restart"); }
                try { await _engine.StopAllAsync(); } catch { /* disposed below either way */ }
                try { _engine.Dispose(); } catch { /* the sockets go with the process at worst */ }
                _engine = null;
            }
        }
        finally { _engineLock.Release(); }

        try
        {
            // Only the ones whose turn it is; held and paused ones come back when they're revived.
            await RestoreAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MonoTorrent] Resuming downloads after the engine restart failed");
            return true;
        }
    }

    private async Task OnTorrentSeedingAsync(string handle, TorrentManager manager)
    {
        // "Seeding" means the engine BELIEVES every piece is on disk. With stale resume data
        // it can be wrong, so look before announcing: unwritten regions mean re-hash what is
        // really there and keep downloading. Once per torrent, so a bad release can't loop — and a
        // file that still looks that way after a full check is simply made like that. Batches used to
        // skip this, so their holes were found while filing, with nobody left to fill them.
        if (!_rechecked.ContainsKey(handle) &&
            await Task.Run(() => manager.Files.Any(f => IsVideo(f.FullPath) && VideoIntegrity.LooksIncomplete(f.FullPath))))
        {
            _rechecked[handle] = 0;
            _logger.LogWarning(
                "[MonoTorrent] {Handle} claims complete but the file has unwritten regions — re-checking",
                handle[..Math.Min(12, handle.Length)]);
            try
            {
                await manager.StopAsync();
                await manager.SetNeedsHashCheckAsync();
                await manager.StartAsync();
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MonoTorrent] Re-check of {Handle} failed", handle);
            }
        }

        // Remove from active tracking first to prevent duplicate events
        if (!_managers.TryRemove(handle, out _)) return;
        var verified = _rechecked.TryRemove(handle, out _);
        _held.TryRemove(handle, out _);
        _stalledSince.TryRemove(handle, out _);

        string? filePath = manager.Files.Count == 1
            ? manager.Files[0].FullPath
            : manager.ContainingDirectory;

        // CRITICAL ordering: stop the torrent BEFORE announcing completion.
        // While seeding, MonoTorrent keeps the file open, so the pipeline's
        // exclusive-lock check would fail and it would give up on a file that
        // is actually finished — the download would silently never be filed.
        try
        {
            await manager.StopAsync();
            if (_engine != null)
                await _engine.RemoveAsync(manager, RemoveMode.CacheDataOnly);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[MonoTorrent] Stop before completion handoff failed");
        }

        // Hand the file back to the watcher/pipeline now that we've let go of it.
        ReleaseActivePaths(manager);

        _logger.LogInformation(
            "[MonoTorrent] Download complete: {Handle} → {Path}",
            handle[..Math.Min(12, handle.Length)], Vault.Privacy.Name(filePath, handle));

        DownloadCompleted?.Invoke(new BackendCompletionEvent
        {
            Handle        = handle,
            FilePath      = filePath ?? string.Empty,
            OriginalTitle = manager.Torrent?.Name ?? handle,
            Backend       = BackendType,
            Verified      = verified,
        });
    }

    private static bool IsVideo(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mkv" or ".mp4" or ".avi" or ".webm" or ".m4v" or ".mov" or ".wmv";

    private static string Describe(MonoTorrent.Client.Error? error) => error?.Reason switch
    {
        Reason.WriteFailure => "The download folder couldn't be written to. Is the disk full or disconnected?",
        Reason.ReadFailure  => "The download folder couldn't be read. Is the drive still connected?",
        _ => "The torrent engine gave up on it.",
    };

    private BackendStatus MapToBackendStatus(string handle, TorrentManager manager)
    {
        var state = manager.State switch
        {
            TorrentState.Downloading or TorrentState.Metadata => BackendState.Downloading,
            TorrentState.Paused                               => BackendState.Paused,
            TorrentState.Seeding                              => BackendState.Seeding,
            TorrentState.Stopped or TorrentState.Stopping     => BackendState.Queued,
            TorrentState.Error                                => BackendState.Error,
            TorrentState.Hashing or TorrentState.HashingPaused => BackendState.Checking,
            _                                                  => BackendState.Downloading
        };

        string? filePath = null;
        if (state is BackendState.Seeding or BackendState.Downloading)
        {
            filePath = manager.Files.Count == 1
                ? manager.Files[0].FullPath
                : manager.ContainingDirectory;
        }

        // ETA: use long arithmetic to avoid int overflow on large torrents
        long etaSeconds = 0;
        if (manager.Monitor.DownloadRate > 0 && manager.Torrent != null)
        {
            var remaining = manager.Torrent.Size * (1.0 - manager.Progress / 100.0);
            var etaRaw    = (long)(remaining / manager.Monitor.DownloadRate);
            etaSeconds    = Math.Clamp(etaRaw, 0, int.MaxValue);
        }

        int? seeds = null, peers = null;
        if (manager.State is TorrentState.Downloading or TorrentState.Metadata)
        {
            try { seeds = manager.Peers.Seeds; peers = manager.OpenConnections; }
            catch { /* best effort */ }
        }

        return new BackendStatus
        {
            Seeds           = seeds,
            Peers           = peers,
            StalledSince    = _stalledSince.TryGetValue(handle, out var stalledSince) ? stalledSince : null,
            Handle          = handle,
            Name            = manager.Torrent?.Name ?? handle,
            ProgressPercent = manager.Progress,
            SpeedBps        = (long)manager.Monitor.DownloadRate,
            EtaSeconds      = (int)etaSeconds,
            State           = state,
            TotalSizeBytes  = manager.Torrent?.Size ?? 0,
            FilePath        = filePath
        };
    }

    public async ValueTask DisposeAsync()
    {
        // Signal poll loop to exit
        lock (_pollLock)
        {
            _pollCts?.Cancel();
        }

        if (_pollTask != null)
        {
            try { await _pollTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* best effort */ }
        }

        _pollCts?.Dispose();

        if (_engine != null)
        {
            // Stop all active managers gracefully
            var allManagers = _managers.Values
                .Concat(_completedManagers)
                .Distinct()
                .ToArray();

            var stopTasks = allManagers.Select(m => m.StopAsync()).ToArray();
            try { await Task.WhenAll(stopTasks).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { /* best effort */ }

            await _engine.StopAllAsync();
            _engine.Dispose();
        }

        _engineLock.Dispose();
        _httpClient.Dispose();
    }
}
