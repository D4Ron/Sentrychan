namespace Sentrychan.Core.Interfaces;

public interface IFileMovementPipeline
{
    /// <summary>
    /// Entry point for qBittorrent / MonoTorrent completions.
    /// The exact file path is known — no filename parsing required.
    /// </summary>
    /// <param name="verified">The backend has just hashed the files, so they're filed whatever they look like.</param>
    Task OnBackendCompletedAsync(
        string torrentHash,
        string filePath,
        string originalTitle,
        CancellationToken ct = default,
        bool verified = false);

    /// <summary>
    /// Entry point for filesystem events (FDM / manual file drops).
    /// File lock check is performed here before proceeding.
    /// </summary>
    Task OnFileSystemEventAsync(string filePath, CancellationToken ct = default);
}
