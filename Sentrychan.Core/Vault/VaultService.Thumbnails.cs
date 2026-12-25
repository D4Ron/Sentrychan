using System.Security.Cryptography;

namespace Sentrychan.Core.Vault;

// Stills of the vault's videos. A cache: made again when lost, so they're not in the index or the
// check. They show what the vault hides, so they're encrypted like everything else in it.
public sealed partial class VaultService
{
    /// <summary>How an image's name says it's a video's still, where page images go by their id.</summary>
    public const string ThumbnailPrefix = "thumb-";

    private string ThumbnailPath(string id) => Path.Combine(_root, "thumbs", id);

    public bool HasThumbnail(string id) => File.Exists(ThumbnailPath(id));

    /// <summary>Keeps a still for a video, and its length when that wasn't known yet.</summary>
    public async Task SaveThumbnailAsync(string id, byte[] image, double durationSeconds = 0, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        if (Get(id) is not { } entry) return; // deleted while its still was being made
        CheckReachable();
        var path = ThumbnailPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path + ".tmp", VaultFormat.Encrypt(image, Key), ct);
        File.Move(path + ".tmp", path, overwrite: true);
        if (Get(id) == null) DeleteThumbnail(id);
        else if (entry.DurationSeconds <= 0 && durationSeconds > 0) entry.DurationSeconds = durationSeconds; // saved with the next change
    }

    /// <summary>The bytes behind an image name: a page's id, or <see cref="ThumbnailPrefix"/> and a video's.</summary>
    public async Task<byte[]?> ReadImageAsync(string name, CancellationToken ct = default)
    {
        if (!name.StartsWith(ThumbnailPrefix, StringComparison.Ordinal)) return await ReadAllAsync(name, ct);
        await EnsureReadyAsync(ct);
        var id = name[ThumbnailPrefix.Length..];
        try { return VaultFormat.Decrypt(await File.ReadAllBytesAsync(ThumbnailPath(id), ct), Key); }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
        {
            DeleteThumbnail(id); // damaged, or from before another key was restored: made again next time
            return null;
        }
        catch (IOException) { return null; }
    }

    private void DeleteThumbnail(string id)
    {
        try { File.Delete(ThumbnailPath(id)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* being shown */ }
    }
}
