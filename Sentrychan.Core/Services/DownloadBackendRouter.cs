using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Services.Backends;

namespace Sentrychan.Core.Services;

public class DownloadBackendRouter : IDownloadBackendRouter
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<DownloadBackendRouter> _logger;
    private readonly List<IDownloadBackend> _all;
    private IDownloadBackend _active;

    public IDownloadBackend Active => _active;
    public string ActiveBackendType => Active.BackendType;
    public IReadOnlyList<IDownloadBackend> All => _all.AsReadOnly();

    public DownloadBackendRouter(
        FdmBackend fdm,
        QBittorrentBackend qbit,
        MonoTorrentBackend mono,
        IDbContextFactory<AppDbContext> dbFactory,
        ILogger<DownloadBackendRouter> logger)
    {
        _dbFactory = dbFactory;
        _logger    = logger;
        _all       = [mono, qbit, fdm]; // the order they're offered in: the built-in one first
        _active    = mono;  // built-in client is the default until InitializeAsync runs
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            // Load qBittorrent configuration and apply it before selecting backend
            var qbit = (QBittorrentBackend)_all.First(b => b is QBittorrentBackend);
            var qbitUrl  = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "QBitUrl", ct))?.Value
                           ?? "http://localhost:8080";
            var qbitUser = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "QBitUsername", ct))?.Value
                           ?? "admin";
            // Stored sealed by the system's secret store; Unprotect passes legacy plaintext through unchanged.
            var stored = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "QBitPassword", ct))?.Value;
            string qbitPass;
            try { qbitPass = SecretProtector.Unprotect(stored); }
            catch (Sentrychan.Core.Secrets.SecretStoreUnavailableException ex)
            {
                _logger.LogWarning("[BackendRouter] qBittorrent password can't be opened: {Message}", ex.Message);
                qbitPass = string.Empty;
            }
            if (string.IsNullOrEmpty(qbitPass)) qbitPass = "adminadmin";
            qbit.Configure(qbitUrl, qbitUser, qbitPass);

            var backendName = (await db.AppConfigs
                .FirstOrDefaultAsync(c => c.Key == "SelectedDownloadBackend", ct))?.Value
                ?? "MonoTorrent";

            var match = _all.FirstOrDefault(b => b.BackendType == backendName);
            if (match != null) _active = match;

            _logger.LogInformation("[BackendRouter] Active backend: {Name}", _active.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BackendRouter] InitializeAsync failed, using the built-in downloader");
        }
    }

    public const string ReturnedKey = "ReturnedToBuiltInDownloader";

    /// <summary>
    /// Once per library: whoever hands downloads to the system's torrent program gets the built-in downloader back.
    /// Up to 1.0.6 the settings page began from that choice, so saving anything there made it without being asked, and it can't be
    /// told from a deliberate one. Choosing it again afterwards sticks. qBittorrent was never set that way and stays.
    /// </summary>
    public static async Task<bool> ReturnToBuiltInOnceAsync(AppDbContext db, CancellationToken ct = default)
    {
        if (await db.AppConfigs.AnyAsync(c => c.Key == ReturnedKey, ct)) return false;
        // The "remember this" of the download question counts too: it had the same choice ticked beforehand.
        var handed = await db.AppConfigs.Where(c => (c.Key == "SelectedDownloadBackend" || c.Key.StartsWith("RememberedBackend_")) && c.Value == "SystemDefault").ToListAsync(ct);
        foreach (var row in handed) row.Value = "MonoTorrent";
        db.AppConfigs.Add(new Models.AppConfig { Key = ReturnedKey, Value = "true" });
        await db.SaveChangesAsync(ct);
        return handed.Count > 0;
    }

    public async Task SetActiveAsync(string backend, CancellationToken ct = default)
    {
        var match = _all.FirstOrDefault(b => b.BackendType == backend);
        if (match == null)
        {
            _logger.LogWarning("[BackendRouter] Unknown backend: {Backend}", backend);
            return;
        }
        _active = match;

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var entry = await db.AppConfigs
                .FirstOrDefaultAsync(c => c.Key == "SelectedDownloadBackend", ct);
            if (entry != null) entry.Value = backend;
            else db.AppConfigs.Add(new Models.AppConfig
                { Key = "SelectedDownloadBackend", Value = backend });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BackendRouter] Failed to persist backend selection");
        }
    }
}
