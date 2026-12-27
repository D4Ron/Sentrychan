using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Vault;

public enum VaultKind { Video, Page, File }

public sealed class VaultEntry
{
    public string Id { get; set; } = string.Empty;
    public VaultKind Kind { get; set; }
    public string Title { get; set; } = string.Empty;

    /// <summary>Groups entries that belong together, e.g. the pages of one chapter.</summary>
    public string? Collection { get; set; }
    public int Order { get; set; }
    public string Extension { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime AddedAt { get; set; }
    public double PositionSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public DateTime? OpenedAt { get; set; }
    public bool Favourite { get; set; }
}

/// <summary>
/// What a collection of pages is — a downloaded chapter or an imported album. Kept in the
/// encrypted index, so it may name the title freely.
/// </summary>
public sealed class VaultCollectionInfo
{
    public string Title { get; set; } = string.Empty;

    /// <summary>What the collection belongs to — the manga title, or the imported folder.</summary>
    public string? Group { get; set; }

    /// <summary>Chapter number when known; imported albums sort by title instead.</summary>
    public double? Sort { get; set; }
    public double? Volume { get; set; }
    public DateTime? OpenedAt { get; set; }

    public int LastPage { get; set; }
    public DateTime AddedAt { get; set; }

    /// <summary>How many pages a downloaded chapter should have; more than are stored means it's incomplete.</summary>
    public int? ExpectedPages { get; set; }
    public bool Favourite { get; set; }
}

/// <summary>
/// Encrypted storage for Sentrykun content.
///
/// Files live under a hidden folder as random, extensionless names: Explorer shows no
/// thumbnails, Windows Search can't index them and no other app can open them. What each
/// file is — its title, which chapter it belongs to, where playback stopped — lives only in
/// an index encrypted with the same key, never in the database or the logs.
///
/// The key is 256 random bits, kept on disk protected by Windows (DPAPI) for the current
/// user, so opening the vault inside the app needs no password. That also means it opens
/// only for this Windows account on this machine — hence the passphrase-protected key
/// backup. This guards against someone browsing the PC; it is not forensic-grade security.
/// </summary>
public sealed partial class VaultService
{
    /// <summary>The AppConfigs key that pins the vault's location once it has been created.</summary>
    public const string RootConfigKey = "VaultRoot";
    // Named for DPAPI, which it has always been passed to on Windows; the other secret stores bind
    // it in the same way, so the key file can't be opened as anything else.
    internal static readonly byte[] KeyEntropy = "Sentrychan.vault.v1"u8.ToArray();

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<VaultService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly object _indexLock = new();

    private readonly string _keyPath = AppPaths.VaultKey;

    private byte[]? _key;
    private string _root = string.Empty;
    private Index _index = new();
    // Read from logging on any thread while downloads add to it — must be concurrent.
    private System.Collections.Concurrent.ConcurrentDictionary<string, byte> _private = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public VaultService(IDbContextFactory<AppDbContext> dbFactory, ILogger<VaultService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        Privacy.IsPrivate = key => !string.IsNullOrEmpty(key) && _private.ContainsKey(key);
    }

    // Most entries are pages that never have a position or a length: leaving those out makes the
    // index a third smaller, and it's written whole at every change.
    private static readonly JsonSerializerOptions IndexJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault,
    };

    private sealed class Index
    {
        public List<VaultEntry> Entries { get; set; } = [];
        public List<string> PrivateDownloads { get; set; } = [];
        public Dictionary<string, VaultCollectionInfo> Collections { get; set; } = new();
        public DateTime? KeyBackedUpAt { get; set; }
    }

    private static System.Collections.Concurrent.ConcurrentDictionary<string, byte> NewPrivateSet(IEnumerable<string> keys) =>
        new(keys.Select(k => KeyValuePair.Create(k, (byte)0)), StringComparer.OrdinalIgnoreCase);

    public bool IsReady => _key != null;
    public string RootPath => _root;

    public IReadOnlyList<VaultEntry> Entries
    {
        get { lock (_indexLock) return _index.Entries.ToList(); }
    }

    public IReadOnlyList<VaultEntry> Collection(string collection)
    {
        lock (_indexLock)
            return _index.Entries.Where(e => e.Collection == collection).OrderBy(e => e.Order).ToList();
    }

    public VaultEntry? Get(string id)
    {
        lock (_indexLock) return _index.Entries.FirstOrDefault(e => e.Id == id);
    }

    public VaultCollectionInfo? GetCollectionInfo(string collection)
    {
        lock (_indexLock) return _index.Collections.GetValueOrDefault(collection);
    }

    /// <summary>Names a collection (a chapter or an album). Creates or replaces its description.</summary>
    public async Task DescribeCollectionAsync(
        string collection, string title, string? group, double? sort, bool save = true, CancellationToken ct = default,
        int? expectedPages = null, double? volume = null)
    {
        await EnsureReadyAsync(ct);
        lock (_indexLock)
        {
            var info = _index.Collections.GetValueOrDefault(collection);
            if (info == null) _index.Collections[collection] = info = new VaultCollectionInfo { AddedAt = DateTime.UtcNow };
            info.Title = title;
            info.Group = group;
            info.Sort = sort;
            if (expectedPages != null) info.ExpectedPages = expectedPages;
            if (volume != null) info.Volume = volume;
        }
        if (save) await SaveIndexAsync(ct);
    }

    private int _pageSaveWaiting;

    /// <summary>
    /// Remembers the page a reader stopped on. Turning pages quickly doesn't queue a write of the
    /// whole index for each: one that hasn't started yet will take the newest place with it.
    /// </summary>
    public async Task SaveCollectionPageAsync(string collection, int page)
    {
        lock (_indexLock)
        {
            if (!_index.Collections.TryGetValue(collection, out var info) || info.LastPage == page) return;
            info.LastPage = page;
            info.OpenedAt = DateTime.UtcNow;
        }
        if (Interlocked.Exchange(ref _pageSaveWaiting, 1) == 1) return;
        try { await SaveIndexAsync(); } catch (Exception ex) { _logger.LogDebug(ex, "[Vault] page save failed"); }
    }

    /// <summary>Writes the index now — after a run of additions made with <c>save: false</c>.</summary>
    public Task FlushAsync(CancellationToken ct = default) => IsReady ? SaveIndexAsync(ct) : Task.CompletedTask;

    // ── Loading ───────────────────────────────────────────────────────

    /// <summary>Opens (or creates) the vault. Safe to call repeatedly.</summary>
    public async Task EnsureReadyAsync(CancellationToken ct = default)
    {
        if (_key != null) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_key != null) return;

            var root = await ResolveRootAsync(ct);
            CheckReachable(root, creating: true);
            Directory.CreateDirectory(root);
            try
            {
                var dir = new DirectoryInfo(root);
                dir.Attributes |= FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;
            }
            catch { /* attributes are cosmetic */ }

            var key = LoadOrCreateKey();
            var index = await LoadIndexAsync(root, key, ct);

            _root = root;
            _index = index;
            _private = NewPrivateSet(_index.PrivateDownloads);
            _key = key;
            _logger.LogInformation("[Vault] Ready ({Count} item(s))", _index.Entries.Count);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Throws <see cref="VaultUnavailableException"/> when the vault's folder can't be reached —
    /// its drive is disconnected or has stopped answering. Anything that writes to the vault
    /// checks first: an open vault keeps its index in memory after the drive goes away.
    /// </summary>
    public void CheckReachable() => CheckReachable(_root, creating: false);

    private static void CheckReachable(string root, bool creating)
    {
        if (string.IsNullOrEmpty(root)) return;
        var drive = Path.GetPathRoot(root);
        try
        {
            if (!string.IsNullOrEmpty(drive) && !drive.StartsWith(@"\\") && !new DriveInfo(drive).IsReady)
                throw new VaultUnavailableException(root);
            if (Directory.Exists(root)) return;
            // A missing vault folder is only created where its parent is there too: a library on a
            // drive that came back under another letter must not get a fresh, empty vault.
            var parent = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar));
            if (!creating || (parent != null && !Directory.Exists(parent) && !IsUnder(root, AppPaths.DataDir)))
                throw new VaultUnavailableException(root);
        }
        catch (VaultUnavailableException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new VaultUnavailableException(root, ex);
        }
    }

    private static bool IsUnder(string path, string dir) =>
        (path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .StartsWith(dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the index, telling "there is none yet" apart from "it can't be read". The old code
    /// asked <c>File.Exists</c>, which says false on a read error too: a drive that stopped
    /// answering gave an empty vault, and the next save would have written that over the real index.
    /// </summary>
    private async Task<Index> LoadIndexAsync(string root, byte[] key, CancellationToken ct)
    {
        var path = Path.Combine(root, "index");
        var backup = Path.Combine(root, "index.bak");

        var (index, error) = await TryReadIndexAsync(path, key, ct);
        if (index != null) return index;
        if (error is not FileNotFoundException)
        {
            // Unreadable rather than absent: an I/O failure means the drive, not the vault.
            if (error is IOException or UnauthorizedAccessException) throw new VaultUnavailableException(root, error);
            _logger.LogWarning(error, "[Vault] The index is damaged; trying the previous copy");
        }

        var (previous, backupError) = await TryReadIndexAsync(backup, key, ct);
        if (previous != null)
        {
            _logger.LogWarning("[Vault] Opened the previous copy of the index ({Count} item(s))", previous.Entries.Count);
            return previous;
        }
        if (backupError is IOException and not FileNotFoundException or UnauthorizedAccessException)
            throw new VaultUnavailableException(root, backupError);

        if (error is not FileNotFoundException)
            throw new InvalidDataException("The vault's index is damaged and has no usable previous copy. Nothing was changed.", error);

        // No index at all: a new vault — unless encrypted files are already there, whose names
        // would be lost for good if a fresh index were saved over them.
        if (HasBlobs(root))
            throw new InvalidDataException(
                "The vault's index is missing but its encrypted files are there. Nothing was changed, so they stay recoverable.");
        return new Index();
    }

    private static async Task<(Index? Index, Exception? Error)> TryReadIndexAsync(string path, byte[] key, CancellationToken ct)
    {
        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(path, ct); }
        catch (OperationCanceledException) { throw; }
        catch (DirectoryNotFoundException ex) { return (null, new FileNotFoundException(ex.Message, path, ex)); }
        catch (Exception ex) { return (null, ex); }

        // Kept apart from the read: a truncated file ends in EndOfStreamException, an IOException,
        // which must count as damage, not as a missing drive.
        try { return (JsonSerializer.Deserialize<Index>(VaultFormat.Decrypt(bytes, key)) ?? new Index(), null); }
        catch (Exception ex) { return (null, new InvalidDataException("The index can't be decrypted.", ex)); }
    }

    // Blobs sit in folders named after the first two hex digits of their id.
    private static bool HasBlobs(string root) =>
        Directory.EnumerateDirectories(root)
            .Where(d => Path.GetFileName(d) is { Length: 2 } n && n.All(Uri.IsHexDigit))
            .Any(d => Directory.EnumerateFiles(d).Any());

    private byte[] LoadOrCreateKey()
    {
        if (File.Exists(_keyPath))
            return Secrets.SecretStores.Current.Unprotect(File.ReadAllBytes(_keyPath), KeyEntropy);

        var key = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Path.GetDirectoryName(_keyPath)!);
        File.WriteAllBytes(_keyPath, Secrets.SecretStores.Current.Protect(key, KeyEntropy));
        return key;
    }

    /// <summary>
    /// Where the vault lives, fixed the first time it's created so a later Library Path
    /// change doesn't strand it. Next to the library by default: that's the drive with room
    /// for video.
    /// </summary>
    private async Task<string> ResolveRootAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var stored = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == RootConfigKey, ct);
        if (!string.IsNullOrWhiteSpace(stored?.Value)) return stored.Value;

        var library = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "LibraryPath", ct))?.Value;
        var root = DefaultRoot(library, AppPaths.DataDir);

        db.AppConfigs.Add(new AppConfig { Key = RootConfigKey, Value = root });
        await db.SaveChangesAsync(ct);
        return root;
    }

    /// <summary>
    /// Where a new vault goes: a hidden folder in the library, else inside the data directory.
    /// </summary>
    public static string DefaultRoot(string? libraryPath, string dataDir) =>
        !string.IsNullOrWhiteSpace(libraryPath) && Directory.Exists(libraryPath)
            ? Path.Combine(libraryPath, ".cache")
            : Path.Combine(dataDir, "cache", "store");

    private byte[] Key => _key ?? throw new InvalidOperationException("Vault not opened.");

    private string BlobPath(string id) => Path.Combine(_root, id[..2], id);

    // Away from the caller's thread: putting thousands of entries into text and encrypting them
    // takes long enough to be felt when it's the UI's.
    private async Task SaveIndexAsync(CancellationToken ct = default)
    {
        await Task.Run(() => WriteIndexAsync(ct), ct);
        Changed?.Invoke();
    }

    private async Task WriteIndexAsync(CancellationToken ct)
    {
        var path = Path.Combine(_root, "index");
        var tmp = path + ".tmp";
        await _saveGate.WaitAsync(ct);
        try
        {
            Interlocked.Exchange(ref _pageSaveWaiting, 0); // a page turned from here on needs a save of its own
            CheckReachable();
            // Taken once it's this save's turn. Taken before, two saves close together (a page
            // downloaded while a video plays) could reach the disk in the wrong order, and the
            // older one, without the newest page, was the one that stayed.
            byte[] json;
            lock (_indexLock)
            {
                _index.PrivateDownloads = _private.Keys.ToList();
                json = JsonSerializer.SerializeToUtf8Bytes(_index, IndexJson);
            }
            await WriteDurablyAsync(tmp, s => s.WriteAsync(VaultFormat.Encrypt(json, Key), ct).AsTask());
            // The index before this save stays as index.bak — the way back if this one is ever damaged.
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
        finally { _saveGate.Release(); }
    }

    /// <summary>
    /// Writes a file and makes sure it reached the disk before returning. Windows otherwise
    /// accepts the write into its cache and reports success; if the drive drops before the cache
    /// is written out the data is lost ("Delayed Write Failed") — after the importer has already
    /// deleted the original. Flushing to disk turns that into an error while the original still exists.
    /// </summary>
    private static async Task WriteDurablyAsync(string path, Func<Stream, Task> write)
    {
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        await write(output);
        await output.FlushAsync();
        output.Flush(flushToDisk: true);
    }

    // ── Adding ────────────────────────────────────────────────────────

    /// <summary>
    /// Encrypts a file into the vault. With <paramref name="deleteSource"/> the plaintext is
    /// removed once the encrypted copy is safely written.
    /// </summary>
    public async Task<VaultEntry> AddFileAsync(
        string path, string title, VaultKind kind, string? collection = null, int order = 0,
        bool deleteSource = true, IProgress<double>? progress = null, CancellationToken ct = default,
        bool save = true)
    {
        await EnsureReadyAsync(ct);
        var entry = NewEntry(title, kind, collection, order, Path.GetExtension(path));

        await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
        {
            entry.Size = input.Length;
            await WriteBlobAsync(entry.Id, output => VaultFormat.EncryptAsync(input, input.Length, output, Key, progress, ct));
        }

        await CommitAsync(entry, save, ct);
        if (deleteSource)
        {
            try { File.Delete(path); }
            catch (Exception ex) { _logger.LogWarning(ex, "[Vault] Encrypted, but couldn't remove the original"); }
        }
        return entry;
    }

    public async Task<VaultEntry> AddBytesAsync(
        byte[] data, string title, VaultKind kind, string? collection, int order, string extension,
        CancellationToken ct = default, bool save = true)
    {
        await EnsureReadyAsync(ct);
        var entry = NewEntry(title, kind, collection, order, extension);
        entry.Size = data.Length;
        await WriteBlobAsync(entry.Id, output => output.WriteAsync(VaultFormat.Encrypt(data, Key), ct).AsTask());
        await CommitAsync(entry, save, ct);
        return entry;
    }

    private static VaultEntry NewEntry(string title, VaultKind kind, string? collection, int order, string extension) => new()
    {
        Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
        Kind = kind,
        Title = title,
        Collection = collection,
        Order = order,
        Extension = extension,
        AddedAt = DateTime.UtcNow,
    };

    private async Task WriteBlobAsync(string id, Func<Stream, Task> write)
    {
        CheckReachable();
        var path = BlobPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        try
        {
            await WriteDurablyAsync(tmp, write);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Stopped, or the drive is full: half a film left behind would keep it full.
            try { File.Delete(tmp); } catch { /* the drive is gone; the vault check finds it */ }
            throw;
        }
    }

    // Rewriting the whole encrypted index per page made a 500-page chapter write it 500
    // times; bulk callers pass save: false and flush once per chapter or album.
    private async Task CommitAsync(VaultEntry entry, bool save, CancellationToken ct)
    {
        lock (_indexLock) _index.Entries.Add(entry);
        if (save) await SaveIndexAsync(ct);
    }

    // ── Reading ───────────────────────────────────────────────────────

    /// <summary>Seekable plaintext of an entry — hand it straight to a player.</summary>
    public Stream OpenRead(string id) =>
        new VaultReadStream(new FileStream(BlobPath(id), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), Key);

    public async Task<byte[]?> ReadAllAsync(string id, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var path = BlobPath(id);
        if (!File.Exists(path)) return null;
        return await Task.Run(() => VaultFormat.Decrypt(File.ReadAllBytes(path), Key), ct);
    }

    // ── Changing ──────────────────────────────────────────────────────

    public async Task RemoveAsync(string id, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        await RemoveManyAsync([id], [], ct);
    }

    /// <summary>
    /// Removes entries and whole collections, writing the index once. The index goes first: if it
    /// can't be saved everything is still there, where the files used to be gone while the list
    /// still named them. A file that can't be deleted now is found by the vault check.
    /// </summary>
    public async Task RemoveManyAsync(IReadOnlyCollection<string> ids, IReadOnlyCollection<string> collections, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        List<VaultEntry> gone;
        var infos = new Dictionary<string, VaultCollectionInfo>();
        lock (_indexLock)
        {
            var idSet = ids.ToHashSet();
            var keySet = collections.ToHashSet();
            gone = _index.Entries.Where(e => idSet.Contains(e.Id) || (e.Collection != null && keySet.Contains(e.Collection))).ToList();
            var goneSet = gone.ToHashSet();
            _index.Entries.RemoveAll(goneSet.Contains);
            foreach (var key in keySet)
                if (_index.Collections.Remove(key, out var info)) infos[key] = info;
        }
        try { await SaveIndexAsync(ct); }
        catch
        {
            lock (_indexLock)
            {
                _index.Entries.AddRange(gone);
                foreach (var (key, info) in infos) _index.Collections.TryAdd(key, info);
            }
            throw;
        }
        foreach (var e in gone)
        {
            try { File.Delete(BlobPath(e.Id)); } catch { /* being read: the vault check finds it */ }
            DeleteThumbnail(e.Id);
        }
    }

    public async Task RemoveCollectionAsync(string collection, CancellationToken ct = default)
    {
        await RemoveManyAsync([], [collection], ct);
    }

    /// <summary>Keys of collections described with this group and title.</summary>
    public IReadOnlyList<string> FindCollections(string group, string title)
    {
        lock (_indexLock)
            return _index.Collections.Where(kv => kv.Value.Group == group && kv.Value.Title == title).Select(kv => kv.Key).ToList();
    }

    /// <summary>Moves a collection's pages and description to a new key. The blobs don't move.</summary>
    public async Task RekeyCollectionAsync(string from, string to, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        lock (_indexLock)
        {
            foreach (var e in _index.Entries.Where(e => e.Collection == from)) e.Collection = to;
            if (_index.Collections.Remove(from, out var info)) _index.Collections[to] = info;
        }
        await SaveIndexAsync(ct);
    }

    public async Task RenameAsync(string id, string title, CancellationToken ct = default)
    {
        var e = Get(id);
        if (e == null) return;
        e.Title = title;
        await SaveIndexAsync(ct);
    }

    public async Task SavePositionAsync(string id, double position, double duration)
    {
        var e = Get(id);
        if (e == null) return;
        e.PositionSeconds = position;
        e.DurationSeconds = duration;
        e.OpenedAt = DateTime.UtcNow;
        try { await SaveIndexAsync(); } catch (Exception ex) { _logger.LogDebug(ex, "[Vault] position save failed"); }
    }

    // ── Private downloads ─────────────────────────────────────────────
    // A download started in secret mode is recorded here (encrypted), not in the database,
    // so the pipeline knows to encrypt it on arrival instead of filing it in the library.

    public async Task MarkPrivateAsync(IEnumerable<string?> keys, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var changed = false;
        foreach (var k in keys)
            if (!string.IsNullOrWhiteSpace(k)) changed |= _private.TryAdd(k, 0);
        if (changed) await SaveIndexAsync(ct);
    }

    public bool IsPrivateDownload(string? key) => !string.IsNullOrEmpty(key) && _private.ContainsKey(key);

    public async Task ForgetPrivateAsync(IEnumerable<string?> keys, CancellationToken ct = default)
    {
        var changed = false;
        foreach (var k in keys)
            if (!string.IsNullOrWhiteSpace(k)) changed |= _private.TryRemove(k, out _);
        if (changed) await SaveIndexAsync(ct);
    }

    // ── Key backup ────────────────────────────────────────────────────
    // The DPAPI-protected key only opens for this Windows user on this machine. A backup
    // wrapped with the user's own passphrase is what survives a reinstall or a new PC.

    public async Task ExportKeyAsync(string path, string passphrase, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var salt = RandomNumberGenerator.GetBytes(16);
        var wrap = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, 300_000, HashAlgorithmName.SHA256, 32);
        var sealedKey = VaultFormat.Encrypt(Key, wrap);
        var payload = new byte[4 + salt.Length + sealedKey.Length];
        "SCK1"u8.CopyTo(payload);
        salt.CopyTo(payload, 4);
        sealedKey.CopyTo(payload, 4 + salt.Length);
        await File.WriteAllBytesAsync(path, payload, ct);
        lock (_indexLock) _index.KeyBackedUpAt = DateTime.UtcNow;
        await SaveIndexAsync(ct);
    }

    /// <summary>When the key was last backed up; null means a Windows reinstall would lose the vault.</summary>
    public DateTime? KeyBackedUpAt { get { lock (_indexLock) return _index.KeyBackedUpAt; } }

    /// <summary>
    /// Restores a key backup. Accepted only if it actually opens this vault's index (or the
    /// vault is still empty), so a wrong backup can't lock the user out of what's there.
    /// </summary>
    public async Task<bool> ImportKeyAsync(string path, string passphrase, CancellationToken ct = default)
    {
        var payload = await File.ReadAllBytesAsync(path, ct);
        if (payload.Length < 20 || !payload.AsSpan(0, 4).SequenceEqual("SCK1"u8)) return false;

        byte[] key;
        try
        {
            var wrap = Rfc2898DeriveBytes.Pbkdf2(passphrase, payload.AsSpan(4, 16), 300_000, HashAlgorithmName.SHA256, 32);
            key = VaultFormat.Decrypt(payload[20..], wrap);
        }
        catch (CryptographicException) { return false; }

        await _gate.WaitAsync(ct);
        try
        {
            var root = string.IsNullOrEmpty(_root) ? await ResolveRootAsync(ct) : _root;
            CheckReachable(root, creating: true);
            Directory.CreateDirectory(root);

            // Read the way opening does. This only looked for the index file, so with the index
            // unreadable or missing any backup was accepted, and an empty index saved over the vault.
            Index index;
            try { index = await LoadIndexAsync(root, key, ct); }
            catch (InvalidDataException) { return false; }

            Directory.CreateDirectory(Path.GetDirectoryName(_keyPath)!);
            // The key being replaced may be the only one for another vault: set it aside.
            if (File.Exists(_keyPath) && _key?.AsSpan().SequenceEqual(key) != true)
                File.Copy(_keyPath, $"{_keyPath}.before-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
            await File.WriteAllBytesAsync(_keyPath, Secrets.SecretStores.Current.Protect(key, KeyEntropy), ct);
            index.KeyBackedUpAt ??= DateTime.UtcNow; // it was just read from its backup
            _root = root;
            _index = index;
            _private = NewPrivateSet(index.PrivateDownloads);
            _key = key;
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return true;
    }

    /// <summary>A human-readable total for the vault page.</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F1} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F0} MB",
        0           => "0 KB",
        _           => $"{Math.Max(1, bytes / 1024)} KB",
    };
}
