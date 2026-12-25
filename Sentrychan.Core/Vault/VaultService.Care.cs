using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.MangaLibrary;

namespace Sentrychan.Core.Vault;

/// <summary>What a look through the vault found.</summary>
public sealed class VaultCheck
{
    /// <summary>Listed, but the encrypted file is gone, cut short or doesn't decrypt.</summary>
    public List<VaultEntry> Broken { get; } = [];

    /// <summary>Encrypted files the list doesn't name, that this vault's key opens: their content is intact.</summary>
    public List<string> Unlisted { get; } = [];

    /// <summary>Files that are no use to anyone: unfinished writes, and ones this key doesn't open.</summary>
    public List<string> Leftovers { get; } = [];
    public long LeftoverBytes { get; set; }

    /// <summary>Videos and albums stored more than once; the copy to keep isn't in the list.</summary>
    public List<string> DuplicateVideos { get; } = [];
    public List<string> DuplicateAlbums { get; } = [];
    public long DuplicateBytes { get; set; }

    public int Checked { get; set; }
    public bool ReadEverything { get; set; }
    public int Duplicates => DuplicateVideos.Count + DuplicateAlbums.Count;
    public bool IsClean => Broken.Count == 0 && Unlisted.Count == 0 && Leftovers.Count == 0 && Duplicates == 0;
}

// Looking after what's stored: checking it, bringing back what the list lost, taking copies out.
public sealed partial class VaultService
{
    /// <summary>Room left on the vault's drive, or null when it can't be told.</summary>
    public long? FreeBytes()
    {
        try { return Path.GetPathRoot(Path.GetFullPath(_root)) is { Length: > 0 } drive ? new DriveInfo(drive).AvailableFreeSpace : null; }
        catch { return null; }
    }

    // ── Finding copies ────────────────────────────────────────────────

    /// <summary>The video already stored with this content, going by its size, its start and spots all through it.</summary>
    public string? FindVideo(long size, Func<Stream> open)
    {
        foreach (var e in Entries.Where(e => e.Kind == VaultKind.Video && e.Size == size))
            try { if (Head(() => OpenRead(e.Id)).SequenceEqual(Head(open)) && Spots(() => OpenRead(e.Id)).SequenceEqual(Spots(open))) return e.Id; } catch { /* unreadable: the check reports it */ }
        return null;
    }

    /// <summary>The album already stored with these pages: the same sizes in the same order, and the same first page.</summary>
    public string? FindAlbum(IReadOnlyList<long> sizes, Func<Stream> openFirst)
    {
        if (sizes.Count == 0) return null;
        foreach (var album in Entries.Where(e => e.Kind == VaultKind.Page && e.Collection != null).GroupBy(e => e.Collection!))
        {
            var pages = album.OrderBy(e => e.Order).ToList();
            if (pages.Count != sizes.Count || !pages.Select(p => p.Size).SequenceEqual(sizes)) continue;
            try { if (Head(() => OpenRead(pages[0].Id)).SequenceEqual(Head(openFirst))) return album.Key; } catch { }
        }
        return null;
    }

    private static byte[] Head(Func<Stream> open)
    {
        using var s = open();
        var buffer = new byte[1 << 20];
        return buffer[..s.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
    }

    // A cut-off file has the size and start of the whole one, and holes further in. 64 looks through it
    // find those without reading gigabytes.
    private static byte[] Spots(Func<Stream> open)
    {
        const int count = 64, length = 4096;
        using var s = open();
        if (!s.CanSeek) return [];
        var buffer = new byte[count * length];
        var at = 0;
        for (var i = 1; i <= count; i++)
        {
            s.Position = Math.Max(0, s.Length - length) * i / count;
            at += s.ReadAtLeast(buffer.AsSpan(at, length), length, throwOnEndOfStream: false);
        }
        return buffer[..at];
    }

    // ── Checking ──────────────────────────────────────────────────────

    // Something being written this minute isn't in the list yet.
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Compares the list with what's on the drive. Changes nothing. With
    /// <paramref name="readEverything"/> each file is decrypted from start to end too, which is the
    /// only way to find one the drive has damaged.
    /// </summary>
    public async Task<VaultCheck> CheckAsync(bool readEverything, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        CheckReachable();
        return await Task.Run(() =>
        {
            var check = new VaultCheck { ReadEverything = readEverything };
            var entries = Entries;
            var total = Math.Max(1, entries.Sum(e => e.Size));
            long done = 0;
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsWhole(e, readEverything, ct)) check.Broken.Add(e);
                check.Checked++;
                progress?.Report((done += e.Size) / (double)total);
            }
            // A drive that went away part-way makes everything after it look broken.
            CheckReachable();

            FindUnlisted(check, entries, ct);
            FindDuplicates(check, entries, ct);
            return check;
        }, ct);
    }

    private bool IsWhole(VaultEntry e, bool readEverything, CancellationToken ct)
    {
        try
        {
            var file = new FileInfo(BlobPath(e.Id));
            if (!file.Exists || file.Length != VaultFormat.SizeOnDisk(e.Size)) return false;
            if (!readEverything) return true;
            using var s = OpenRead(e.Id);
            var buffer = new byte[1 << 20];
            while (s.Read(buffer) > 0) ct.ThrowIfCancellationRequested();
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException) { return false; }
    }

    private void FindUnlisted(VaultCheck check, IReadOnlyList<VaultEntry> entries, CancellationToken ct)
    {
        var listed = entries.Select(e => e.Id).ToHashSet();
        foreach (var dir in Directory.EnumerateDirectories(_root).Where(d => Path.GetFileName(d) is { Length: 2 } n && n.All(Uri.IsHexDigit)))
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (listed.Contains(name) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < Settled) continue;
                if (name.Length == 32 && name.All(Uri.IsHexDigit) && Get(name) == null)
                {
                    try
                    {
                        using var s = OpenRead(name);
                        s.ReadByte();
                        if (new FileInfo(path).Length == VaultFormat.SizeOnDisk(s.Length)) { check.Unlisted.Add(name); continue; }
                    }
                    catch (CryptographicException) { }
                    catch (EndOfStreamException) { }
                    catch (IOException) { continue; } // can't tell, so say nothing about it
                }
                else if (!name.EndsWith(".tmp", StringComparison.Ordinal)) continue; // not something the vault made
                check.Leftovers.Add(path);
                try { check.LeftoverBytes += new FileInfo(path).Length; } catch { }
            }
    }

    private void FindDuplicates(VaultCheck check, IReadOnlyList<VaultEntry> entries, CancellationToken ct)
    {
        // Copies are deleted for good, so every byte counts: a file that was cut off can have the
        // size and the start of the whole one. Only look-alikes are read through.
        string Whole(IEnumerable<string> ids)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            try
            {
                foreach (var id in ids)
                {
                    using var s = OpenRead(id);
                    for (int n; (n = s.Read(buffer)) > 0;) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, n); }
                }
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Guid.NewGuid().ToString(); } // unreadable: a copy of nothing
        }
        var broken = check.Broken.Select(e => e.Id).ToHashSet();
        byte[] HeadOf(string id) { try { return SHA256.HashData(Head(() => OpenRead(id))); } catch { return Guid.NewGuid().ToByteArray(); } }

        foreach (var same in entries.Where(e => e.Kind == VaultKind.Video && e.Size > 0 && !broken.Contains(e.Id)).GroupBy(e => e.Size).Where(g => g.Count() > 1))
            foreach (var copies in same.GroupBy(e => Convert.ToHexString(HeadOf(e.Id))).Where(g => g.Count() > 1)
                         .SelectMany(g => g.GroupBy(e => Whole([e.Id]))).Where(g => g.Count() > 1))
                // The one that's been watched stays, else the first added.
                foreach (var extra in copies.OrderByDescending(e => e.PositionSeconds > 0).ThenBy(e => e.AddedAt).Skip(1))
                {
                    check.DuplicateVideos.Add(extra.Id);
                    check.DuplicateBytes += extra.Size;
                }

        var albums = entries.Where(e => e.Kind == VaultKind.Page && e.Collection != null).GroupBy(e => e.Collection!)
            .Select(g => (Key: g.Key, Pages: g.OrderBy(e => e.Order).ToList()))
            .Where(a => a.Pages.All(p => !broken.Contains(p.Id))).ToList();
        foreach (var same in albums.GroupBy(a => string.Join(',', a.Pages.Select(p => p.Size))).Where(g => g.Count() > 1))
            foreach (var copies in same.GroupBy(a => Convert.ToHexString(HeadOf(a.Pages[0].Id))).Where(g => g.Count() > 1)
                         .SelectMany(g => g.GroupBy(a => Whole(a.Pages.Select(p => p.Id)))).Where(g => g.Count() > 1))
                // A chapter the library knows stays before an import, then the one that's been read.
                // Chapters are never removed as duplicates: the library says they're downloaded.
                foreach (var extra in copies
                             .OrderByDescending(a => a.Key.StartsWith("manga-chapter-", StringComparison.Ordinal))
                             .ThenByDescending(a => GetCollectionInfo(a.Key)?.LastPage ?? 0).ThenBy(a => a.Pages[0].AddedAt).Skip(1)
                             .Where(a => !a.Key.StartsWith("manga-chapter-", StringComparison.Ordinal)))
                {
                    check.DuplicateAlbums.Add(extra.Key);
                    check.DuplicateBytes += extra.Pages.Sum(p => p.Size);
                }
    }

    /// <summary>
    /// Puts files the list lost back in it, under "Recovered": they turn up when the vault had to
    /// open an older copy of its list. Their names are gone, but what they are can be read from them.
    /// </summary>
    public async Task<int> RecoverAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var found = new List<(string Id, string Extension, bool IsVideo, long Size, DateTime Written)>();
        foreach (var id in ids.Where(i => Get(i) == null))
        {
            try
            {
                using var s = OpenRead(id);
                var head = new byte[16];
                var (ext, video) = Kind(head.AsSpan(0, s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)));
                found.Add((id, ext, video, s.Length, File.GetLastWriteTimeUtc(BlobPath(id))));
            }
            catch (Exception ex) { _logger.LogWarning("[Vault] An unlisted file couldn't be read: {Error}", ex.GetType().Name); }
        }

        // Pages were written one after the other: a pause between two is where an album ended.
        string? album = null;
        var last = DateTime.MinValue;
        int albums = Entries.Count(e => e.Collection?.StartsWith("album-recovered", StringComparison.Ordinal) == true && e.Order == 0), videos = 0, order = 0;
        foreach (var f in found.OrderBy(f => f.Written))
        {
            var entry = new VaultEntry { Id = f.Id, Extension = f.Extension, Size = f.Size, AddedAt = f.Written };
            if (f.IsVideo) { entry.Kind = VaultKind.Video; entry.Title = $"Recovered video {++videos} ({f.Written.ToLocalTime():d MMM yyyy})"; }
            else
            {
                if (album == null || f.Written - last > TimeSpan.FromSeconds(20))
                {
                    album = "album-recovered-" + Guid.NewGuid().ToString("N");
                    order = 0;
                    await DescribeCollectionAsync(album, $"Recovered {++albums}", "Recovered", albums, save: false, ct: ct);
                }
                last = f.Written;
                entry.Kind = VaultKind.Page;
                entry.Collection = album;
                entry.Order = order++;
                entry.Title = $"Page {order}";
            }
            await CommitAsync(entry, save: false, ct);
        }
        if (found.Count > 0) await SaveIndexAsync(ct);
        return found.Count;
    }

    private static (string Extension, bool IsVideo) Kind(ReadOnlySpan<byte> b)
    {
        if (b.Length < 12) return (".jpg", false);
        if (b[0] == 0xFF && b[1] == 0xD8) return (".jpg", false);
        if (b[0] == 0x89 && b[1] == 0x50) return (".png", false);
        if (b[..3].SequenceEqual("GIF"u8)) return (".gif", false);
        if (b[..4].SequenceEqual("RIFF"u8)) return b.Slice(8, 4).SequenceEqual("WEBP"u8) ? (".webp", false) : (".avi", true);
        if (b[0] == 0x1A && b[1] == 0x45) return (".mkv", true);
        if (b.Slice(4, 4).SequenceEqual("ftyp"u8)) return b.Slice(8, 3).SequenceEqual("avi"u8) ? (".avif", false) : (".mp4", true);
        if (b[0] == 0x30 && b[1] == 0x26) return (".wmv", true);
        return b[0] == 'B' && b[1] == 'M' ? (".bmp", false) : (".mkv", true);
    }

    /// <summary>Deletes the useless files a check listed. Never one the list names by now.</summary>
    public int DeleteLeftovers(IEnumerable<string> paths)
    {
        CheckReachable();
        var removed = 0;
        foreach (var path in paths.Where(p => IsUnder(p, _root) && Get(Path.GetFileName(p)) == null))
            try { File.Delete(path); removed++; } catch { /* in use */ }
        return removed;
    }

    /// <summary>Remembers that an album was opened just now, for "last opened" and going on with it.</summary>
    public async Task TouchAsync(string collection)
    {
        lock (_indexLock)
        {
            if (!_index.Collections.TryGetValue(collection, out var info)) return;
            info.OpenedAt = DateTime.UtcNow;
        }
        try { await SaveIndexAsync(); } catch (Exception ex) { _logger.LogDebug(ex, "[Vault] opened time not saved"); }
    }

    /// <summary>The user has a backup of the key from before this was kept track of.</summary>
    public async Task NoteKeyBackupAsync(CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        lock (_indexLock) _index.KeyBackedUpAt = DateTime.UtcNow;
        await SaveIndexAsync(ct);
    }

    // ── Naming ────────────────────────────────────────────────────────

    /// <summary>Renames an album, or moves it to another title. Its number follows its new name.</summary>
    public async Task RenameCollectionAsync(string collection, string title, string group, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        lock (_indexLock)
        {
            if (!_index.Collections.TryGetValue(collection, out var info))
                _index.Collections[collection] = info = new VaultCollectionInfo { AddedAt = DateTime.UtcNow };
            if (info.Title != title)
            {
                var read = ChapterName.Parse(title);
                (info.Sort, info.Volume) = (read.Chapter, read.Volume);
            }
            info.Title = title;
            info.Group = group;
        }
        await SaveIndexAsync(ct);
    }

    /// <summary>Renames every imported album of a title at once.</summary>
    public async Task RenameGroupAsync(IEnumerable<string> collections, string group, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        lock (_indexLock)
            foreach (var key in collections)
                if (_index.Collections.TryGetValue(key, out var info)) info.Group = group;
        await SaveIndexAsync(ct);
    }

    /// <summary>Marks a video as watched to the end, or as not started.</summary>
    public async Task MarkWatchedAsync(string id, bool watched, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        if (Get(id) is not { } e) return;
        if (e.DurationSeconds <= 0 && watched) e.DurationSeconds = 1; // never played, so its length isn't known
        e.PositionSeconds = watched ? e.DurationSeconds : 0;
        await SaveIndexAsync(ct);
    }

    /// <summary>Marks albums as read to the end, or as not started.</summary>
    public async Task MarkReadAsync(IEnumerable<string> collections, bool read, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        lock (_indexLock)
            foreach (var key in collections)
                if (_index.Collections.TryGetValue(key, out var info))
                    info.LastPage = read ? Math.Max(0, _index.Entries.Count(e => e.Collection == key) - 1) : 0;
        await SaveIndexAsync(ct);
    }

    // ── Taking copies out ─────────────────────────────────────────────

    /// <summary>Saves a decrypted copy of a video to a folder. The one in the vault stays.</summary>
    public async Task<string> ExportVideoAsync(string id, string folder, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var entry = Get(id) ?? throw new FileNotFoundException("That video isn't in the vault any more.");
        return await WriteCopyAsync(folder, entry.Title, entry.Extension.Length > 0 ? entry.Extension : ".mkv", async output =>
        {
            await using var input = OpenRead(id);
            var buffer = new byte[1 << 20];
            long done = 0;
            for (int n; (n = await input.ReadAsync(buffer, ct)) > 0; progress?.Report((done += n) / (double)Math.Max(1, input.Length)))
                await output.WriteAsync(buffer.AsMemory(0, n), ct);
        });
    }

    /// <summary>Saves a decrypted copy of an album as a .cbz, which any comic reader opens and the vault takes back.</summary>
    public async Task<string> ExportAlbumAsync(string collection, string folder, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var pages = Collection(collection);
        if (pages.Count == 0) throw new FileNotFoundException("That album isn't in the vault any more.");
        var title = GetCollectionInfo(collection)?.Title ?? "Album";
        return await WriteCopyAsync(folder, title, ".cbz", async output =>
        {
            // Written page by page: an album of large scans doesn't have to fit in memory.
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                await using var entry = zip.CreateEntry($"{i + 1:D4}{pages[i].Extension}", CompressionLevel.NoCompression).Open();
                await using var input = OpenRead(pages[i].Id);
                await input.CopyToAsync(entry, ct);
                progress?.Report((i + 1) / (double)pages.Count);
            }
        });
    }

    // Under a temporary name until it's whole, and never over a file that's already there.
    private static async Task<string> WriteCopyAsync(string folder, string title, string extension, Func<Stream, Task> write)
    {
        Directory.CreateDirectory(folder);
        var name = SafeName(title);
        var path = Path.Combine(folder, name + extension);
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{name} ({n}){extension}");
        var part = path + ".part";
        try
        {
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20)) await write(output);
            File.Move(part, path);
        }
        catch { try { File.Delete(part); } catch { } throw; }
        return path;
    }

    /// <summary>A title as a file name that every system accepts.</summary>
    public static string SafeName(string title)
    {
        var name = string.Concat(title.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? ' ' : c)).Trim().TrimEnd('.');
        name = System.Text.RegularExpressions.Regex.Replace(name, @"\s+", " ");
        if (name.Length > 120) name = name[..120].TrimEnd();
        return name.Length == 0 ? "Untitled" : name;
    }
}
