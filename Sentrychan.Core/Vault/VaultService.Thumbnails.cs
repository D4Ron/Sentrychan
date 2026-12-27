using System.Security.Cryptography;

namespace Sentrychan.Core.Vault;

// Stills of the vault's videos and small copies of its pictures. A cache: made again when lost, so
// they're not in the index or the check. They show what the vault hides, so they're encrypted like
// everything else in it.
public sealed partial class VaultService
{
    /// <summary>How an image's name says it's the small one: a video's still, or a picture made small.</summary>
    public const string ThumbnailPrefix = "thumb-";

    private string ThumbnailPath(string id) => Path.Combine(_root, "thumbs", id);

    public bool HasThumbnail(string id) => File.Exists(ThumbnailPath(id));

    /// <summary>
    /// Makes a picture small (its bytes in, a small one's out, null when it can't be read). The app
    /// sets it: drawing isn't this project's business. Without it a picture is shown from its full size.
    /// </summary>
    public Func<byte[], byte[]?>? Shrink { get; set; }

    // A card and the viewer's strip can ask for the same one at once.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<byte[]?>>> _shrinking = new();

    /// <summary>The small copy of a picture, made and kept the first time it's asked for.</summary>
    private async Task<byte[]?> SmallPictureAsync(string id)
    {
        var made = _shrinking.GetOrAdd(id, _ => new Lazy<Task<byte[]?>>(() => Task.Run(async () =>
        {
            if (await ReadAllAsync(id) is not { } full) return null;
            if (Shrink?.Invoke(full) is not { } small) return full;
            // Not being able to keep it (a full drive) is no reason not to show it.
            try { await SaveThumbnailAsync(id, small); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultUnavailableException) { }
            return small;
        })));
        try { return await made.Value; }
        finally { _shrinking.TryRemove(id, out _); }
    }

    /// <summary>Makes the small copy of a picture ahead of its being shown, if there's none.</summary>
    public async Task PrepareSmallPictureAsync(string id)
    {
        if (Shrink != null && !HasThumbnail(id)) await SmallPictureAsync(id);
    }

    public async Task SetFavouriteAsync(string id, bool favourite, CancellationToken ct = default)
    {
        if (Get(id) is not { } entry || entry.Favourite == favourite) return;
        entry.Favourite = favourite;
        await SaveIndexAsync(ct);
    }

    public async Task SetCollectionFavouriteAsync(string collection, bool favourite, CancellationToken ct = default)
    {
        if (GetCollectionInfo(collection) is not { } info || info.Favourite == favourite) return;
        info.Favourite = favourite;
        await SaveIndexAsync(ct);
    }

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

    /// <summary>The bytes behind an image name: a page's id, or <see cref="ThumbnailPrefix"/> and a page's or video's.</summary>
    public async Task<byte[]?> ReadImageAsync(string name, CancellationToken ct = default)
    {
        if (!name.StartsWith(ThumbnailPrefix, StringComparison.Ordinal)) return await ReadAllAsync(name, ct);
        await EnsureReadyAsync(ct);
        var id = name[ThumbnailPrefix.Length..];
        var picture = Get(id) is { Kind: not VaultKind.Video };
        if (picture && !HasThumbnail(id)) return await SmallPictureAsync(id);
        try { return VaultFormat.Decrypt(await File.ReadAllBytesAsync(ThumbnailPath(id), ct), Key); }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
        {
            DeleteThumbnail(id); // damaged, or from before another key was restored: made again
            return picture ? await SmallPictureAsync(id) : null;
        }
        catch (IOException) { return null; }
    }

    private void DeleteThumbnail(string id)
    {
        try { if (HasThumbnail(id)) File.Delete(ThumbnailPath(id)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* being shown */ }
    }
}
