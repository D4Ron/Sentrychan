using Microsoft.Extensions.Logging;
using Sentrychan.Core;
using Sentrychan.UI.Interfaces;
using Velopack;
using Velopack.Sources;

namespace Sentrychan.App;

/// <summary>
/// Velopack-backed updater pointed at the GitHub Releases feed. Only does anything for
/// an installed build — a dev/portable run reports IsSupported=false so the UI can say
/// "updates only apply to the installed version" instead of erroring.
///
/// WARNING: this URL is compiled into every shipped build, so an installed client can only
/// ever look where the binary it was installed from was told to look. Changing it does NOT
/// redirect clients already in the wild — they keep querying the old address forever. It
/// pointed at the pre-rename "SentryDotNet" repo, which was deleted on 2026-09-17, stranding
/// every build released before 1.0.3. Never repoint or delete a repo that shipped builds
/// still query.
/// </summary>
public class VelopackUpdateService : IUpdateService
{
    private const string RepoUrl = "https://github.com/D4Ron/Sentrychan";

    private const string PreviewAppId = "SentrychanPreview";

    private readonly ILogger<VelopackUpdateService> _logger;
    private UpdateManager _manager;
    private UpdateInfo? _pending;

    public VelopackUpdateService(ILogger<VelopackUpdateService> logger)
    {
        _logger = logger;
        _manager = CreateManager(early: false);
        // Installed as Sentrychan Preview, back when that was an app of its own. Its updates are only
        // ever published as pre-releases, on the channel it was installed from.
        if (_manager.IsInstalled && _manager.AppId == PreviewAppId) EarlyVersions = true;
    }

    private bool _early;
    public bool EarlyVersions
    {
        get => _early;
        set
        {
            if (_early == value || !value && _manager.AppId == PreviewAppId) return;
            _early = value;
            _pending = null;
            _manager = CreateManager(value);
        }
    }

    // The channel is left to Velopack: it's the one the installed package was built for.
    private static UpdateManager CreateManager(bool early) => new(new GithubSource(RepoUrl, null, prerelease: early));

    public bool IsSupported => _manager.IsInstalled;

    public async Task<string?> CheckForUpdateAsync()
    {
        if (!_manager.IsInstalled) return null;
        try
        {
            _pending = await _manager.CheckForUpdatesAsync();
            return _pending?.TargetFullRelease?.Version?.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Update] Check failed");
            return null;
        }
    }

    public async Task<bool> DownloadAndRestartAsync()
    {
        if (_pending == null) return false;
        try
        {
            await _manager.DownloadUpdatesAsync(_pending);
            _manager.ApplyUpdatesAndRestart(_pending); // exits the process
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Update] Download/apply failed");
            return false;
        }
    }
}
