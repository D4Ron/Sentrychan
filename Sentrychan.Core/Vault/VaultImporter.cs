using System.IO.Compression;
using Sentrychan.Core.MangaLibrary;

namespace Sentrychan.Core.Vault;

/// <summary>
/// An album to import: the images of one folder, or one chapter of a .cbz/.zip archive, whose
/// <see cref="Images"/> are then the names of its pages inside it.
/// </summary>
public sealed record VaultAlbumPlan(string Title, string? Group, IReadOnlyList<string> Images, string? Archive = null)
{
    public int PageCount => Images.Count;
    public double? Volume { get; init; }
    public double? Chapter { get; init; }
    public long Bytes { get; init; }
}

/// <summary>What an import would do, shown to the user before anything is touched.</summary>
public sealed class VaultImportPlan
{
    public string? Root { get; init; }
    public List<string> Videos { get; } = [];
    public List<VaultAlbumPlan> Albums { get; } = [];
    public long TotalBytes { get; set; }

    /// <summary>What's in the vault already, found by its content. Left where it is.</summary>
    public List<string> AlreadyStored { get; } = [];

    /// <summary>Comics in a format the app can't open (.cbr, .7z, .pdf): not imported, so not hidden either.</summary>
    public List<string> Unreadable { get; } = [];

    public int PageCount => Albums.Sum(a => a.PageCount);
    public bool IsEmpty => Videos.Count == 0 && Albums.Count == 0;

    public string Describe()
    {
        var parts = new List<string>();
        if (Videos.Count > 0) parts.Add($"{Videos.Count} video{(Videos.Count == 1 ? "" : "s")}");
        if (Albums.Count > 0) parts.Add($"{Albums.Count} album{(Albums.Count == 1 ? "" : "s")} ({PageCount} images)");
        return parts.Count == 0 ? "nothing to import" : $"{string.Join(" and ", parts)}, {VaultService.FormatSize(TotalBytes)}";
    }
}

public sealed record VaultImportResult(int Videos, int Albums, int Pages, IReadOnlyList<string> Errors);

/// <summary>
/// Brings media already on disk into the vault: videos become playable entries, every folder
/// of images (and every .cbz/.zip) becomes an album the reader can open. Plan first, then
/// import, so the user sees what will be encrypted — and removed — before it happens.
/// </summary>
public sealed class VaultImporter
{
    public static readonly string[] VideoExtensions = [".mkv", ".mp4", ".avi", ".webm", ".m4v", ".mov", ".wmv"];
    public static readonly string[] ImageExtensions = ComicArchive.ImageExtensions;
    public static readonly string[] ArchiveExtensions = ComicArchive.Extensions;

    private readonly VaultService _vault;

    public VaultImporter(VaultService vault) => _vault = vault;

    private static bool Has(string[] exts, string path) => exts.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // ── Planning ──────────────────────────────────────────────────────

    /// <summary>Plans importing everything under a folder, subfolders included.</summary>
    public VaultImportPlan PlanFolder(string root)
    {
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var files = new List<string>();
        Walk(root, files);
        return Plan(files, root);
    }

    /// <summary>Plans importing hand-picked files. Loose images become one album per folder.</summary>
    public VaultImportPlan PlanFiles(IEnumerable<string> files) => Plan(files.ToList(), root: null);

    /// <summary>Plans importing whatever was dropped or picked: folders, files, or both.</summary>
    public VaultImportPlan PlanPaths(IReadOnlyList<string> paths)
    {
        if (paths.Count == 1 && Directory.Exists(paths[0])) return PlanFolder(paths[0]);
        var plan = new VaultImportPlan();
        foreach (var part in paths.Where(Directory.Exists).Select(PlanFolder)
                     .Append(PlanFiles(paths.Where(File.Exists))))
        {
            plan.Videos.AddRange(part.Videos);
            plan.Albums.AddRange(part.Albums);
            plan.AlreadyStored.AddRange(part.AlreadyStored);
            plan.Unreadable.AddRange(part.Unreadable);
            plan.TotalBytes += part.TotalBytes;
        }
        return plan;
    }

    private void Walk(string dir, List<string> files)
    {
        // Never walk into the vault itself — it sits inside the library, which a user may pick.
        if (IsInsideVault(dir)) return;
        try { files.AddRange(Directory.EnumerateFiles(dir)); } catch (UnauthorizedAccessException) { return; }
        foreach (var sub in SafeDirs(dir))
        {
            var name = Path.GetFileName(sub);
            if (name.StartsWith('.')) continue; // .cache, .mt_cache, .git …
            try { if (new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.System)) continue; } catch { continue; }
            Walk(sub, files);
        }
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.EnumerateDirectories(dir).ToList(); } catch { return []; }
    }

    private bool IsInsideVault(string path) =>
        !string.IsNullOrEmpty(_vault.RootPath) &&
        (path + Path.DirectorySeparatorChar).StartsWith(_vault.RootPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private VaultImportPlan Plan(List<string> files, string? root)
    {
        var plan = new VaultImportPlan { Root = root };
        // An album and the folder it was found in, which usually names what it belongs to.
        var found = new List<(VaultAlbumPlan Album, string Container, ChapterName Read)>();

        foreach (var f in files.Where(f => !IsInsideVault(f)))
        {
            if (Path.GetFileName(f).StartsWith("._", StringComparison.Ordinal)) continue; // a Mac's shadow of the real file
            if (Has(VideoExtensions, f))
            {
                var size = SafeLength(f);
                if (_vault.FindVideo(size, () => File.OpenRead(f)) != null) { plan.AlreadyStored.Add(Path.GetFileName(f)); continue; }
                plan.Videos.Add(f);
                plan.TotalBytes += size;
            }
            else if (Has(ComicArchive.UnreadableExtensions, f)) plan.Unreadable.Add(Path.GetFileName(f));
            else if (Has(ArchiveExtensions, f)) AddArchive(f);
        }

        var folders = files.Where(f => ComicArchive.IsPage(f) && !IsInsideVault(f))
            .GroupBy(f => Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var folder in folders)
        {
            var images = folder.OrderBy(Path.GetFileName, NaturalComparer.Instance).ToList();
            var sizes = images.Select(SafeLength).ToList();
            var name = Path.GetFileName(folder.Key);
            // An image or two above the chapters is the title's cover, not a chapter of its own.
            var inside = folder.Key + Path.DirectorySeparatorChar;
            var isCover = images.Count <= 3 && (folders.Any(o => o.Key.StartsWith(inside, StringComparison.OrdinalIgnoreCase))
                || found.Any(a => a.Album.Archive?.StartsWith(inside, StringComparison.OrdinalIgnoreCase) == true));
            var isRoot = root != null && string.Equals(folder.Key, root, StringComparison.OrdinalIgnoreCase);
            Add(isCover ? "Cover" : name, isCover || isRoot ? folder.Key : Path.GetDirectoryName(folder.Key) ?? folder.Key,
                images, sizes, null, () => File.OpenRead(images[0]), null, isCover ? new ChapterName { Chapter = -1 } : null);
        }

        foreach (var container in found.GroupBy(a => a.Container, StringComparer.OrdinalIgnoreCase))
        {
            var folder = TitleFolder(container.Key, root);
            // A folder of downloads holds chapters of several titles: go by the names there. One
            // that holds a single title is named after it, better than its files usually are.
            var titles = container.Select(a => a.Read.Series).OfType<string>()
                .GroupBy(Plain).ToDictionary(g => g.Key, g => g.First());
            var mixed = titles.Count > 1 || root == null;
            foreach (var (album, _, read) in container)
                plan.Albums.Add(album with
                {
                    Group = mixed && read.Series != null && !Plain(read.Series).StartsWith(Plain(folder), StringComparison.Ordinal)
                        ? titles[Plain(read.Series)] : folder,
                });
        }

        plan.Videos.Sort((a, b) => NaturalComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        return plan;

        void Add(string title, string container, IReadOnlyList<string> pages, IReadOnlyList<long> sizes, string? archive,
            Func<Stream> openFirst, double? volume, ChapterName? known = null)
        {
            var read = known ?? ChapterName.Parse(title);
            if (_vault.FindAlbum(sizes, openFirst) != null) { plan.AlreadyStored.Add(title); return; }
            // Vol 2/Ch 5: the folder above says the volume.
            volume ??= read.Volume ?? (known == null ? ChapterName.Parse(Path.GetFileName(container)) is { Series: null } above ? above.Volume : null : null);
            found.Add((new VaultAlbumPlan(title, null, pages, archive) { Volume = volume, Chapter = read.Chapter, Bytes = sizes.Sum() }, container, read));
            plan.TotalBytes += sizes.Sum();
        }

        void AddArchive(string f)
        {
            IReadOnlyList<ComicArchive.Part> parts;
            try { parts = ComicArchive.Parts(f); }
            catch { plan.Unreadable.Add(Path.GetFileName(f)); return; } // damaged, or a zip in name only — leave it where it is
            var name = Path.GetFileNameWithoutExtension(f);
            var whole = ChapterName.Parse(name);
            foreach (var part in parts)
                Add(part.Folder.Length == 0 ? parts.Count > 1 ? "Cover" : name : part.Name,
                    // The chapters of a whole series in one file belong to that series.
                    parts.Count == 1 ? Path.GetDirectoryName(f)! : Path.Combine(Path.GetDirectoryName(f)!, whole.Series ?? name),
                    part.Pages, part.Sizes, f, () => OpenEntry(f, part.Pages[0]), parts.Count > 1 ? ChapterName.Parse(part.Name).Volume ?? whole.Volume : null);
        }
    }

    /// <summary>The nearest folder that names a title: "Vol 2" and "Chapter 5" say which part, not of what.</summary>
    private static string TitleFolder(string folder, string? root)
    {
        for (var dir = folder; ; dir = Path.GetDirectoryName(dir)!)
        {
            var name = Path.GetFileName(dir);
            var read = ChapterName.Parse(name);
            var isPart = read.Series == null && (read.Volume != null || read.IsMarked);
            if (!isPart || string.Equals(dir, root, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(Path.GetFileName(Path.GetDirectoryName(dir))))
                return name.Length > 0 ? name : folder;
        }
    }

    private static string Plain(string title) => string.Concat(title.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static Stream OpenEntry(string archive, string entry)
    {
        using var zip = ZipFile.OpenRead(archive);
        using var s = zip.GetEntry(entry)!.Open();
        var copy = new MemoryStream();
        s.CopyTo(copy);
        copy.Position = 0;
        return copy;
    }

    private static long SafeLength(string f) { try { return new FileInfo(f).Length; } catch { return 0; } }

    // ── Importing ─────────────────────────────────────────────────────

    /// <summary>
    /// Encrypts everything in the plan. With <paramref name="deleteSource"/> each original is
    /// removed once its encrypted copy is written, and folders left empty are removed too.
    /// A file that fails is left untouched and reported; the rest carry on.
    /// </summary>
    public async Task<VaultImportResult> ImportAsync(
        VaultImportPlan plan, bool deleteSource, IProgress<string>? progress = null, CancellationToken ct = default,
        IProgress<double>? overall = null)
    {
        await _vault.EnsureReadyAsync(ct);
        // An open vault keeps working from memory after its drive drops; don't start into a dead one.
        _vault.CheckReachable();
        var errors = new List<string>();
        int videos = 0, albums = 0, pages = 0;
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // An archive goes only when every chapter in it is stored.
        var archiveParts = plan.Albums.Where(a => a.Archive != null).GroupBy(a => a.Archive!).ToDictionary(g => g.Key, g => g.Count());
        long done = 0;
        void Overall(long more) => overall?.Report(Math.Min(1, (done + more) / (double)Math.Max(1, plan.TotalBytes)));

        for (int i = 0; i < plan.Videos.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var path = plan.Videos[i];
            var n = i + 1;
            var size = SafeLength(path);
            try
            {
                await _vault.AddFileAsync(path, Path.GetFileNameWithoutExtension(path), VaultKind.Video,
                    deleteSource: deleteSource, ct: ct,
                    progress: new Progress<double>(p =>
                    {
                        progress?.Report($"Video {n} of {plan.Videos.Count} — {p:P0}");
                        Overall((long)(p * size));
                    }));
                videos++;
                touchedDirs.Add(Path.GetDirectoryName(path)!);
            }
            catch (OperationCanceledException) { throw; }
            catch (VaultUnavailableException ex) { return Stopped(ex); }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(path)}: {ex.Message}"); }
            done += size;
            Overall(0);
        }

        for (int a = 0; a < plan.Albums.Count; a++)
        {
            ct.ThrowIfCancellationRequested();
            var album = plan.Albums[a];
            var key = "album-" + Guid.NewGuid().ToString("N");
            var label = $"Album {a + 1} of {plan.Albums.Count}";
            try
            {
                await _vault.DescribeCollectionAsync(key, album.Title, album.Group, album.Chapter, save: false, ct: ct, volume: album.Volume);
                pages += album.Archive != null
                    ? await ImportArchiveAsync(album.Archive, album.Images, key, label, progress, ct)
                    : await ImportImagesAsync(album.Images, key, label, progress, ct);
                // Originals go only once the index that lists their encrypted copies is on disk.
                await _vault.FlushAsync(ct);
                albums++;

                if (album.Archive != null)
                {
                    if (--archiveParts[album.Archive] == 0 && deleteSource) TryDelete(album.Archive);
                    touchedDirs.Add(Path.GetDirectoryName(album.Archive)!);
                }
                else if (album.Images.Count > 0)
                {
                    if (deleteSource) foreach (var f in album.Images) TryDelete(f);
                    touchedDirs.Add(Path.GetDirectoryName(album.Images[0])!);
                }
            }
            catch (OperationCanceledException) { await _vault.FlushAsync(CancellationToken.None); throw; }
            catch (Exception ex)
            {
                // Half an album is worse than none: drop what was added and keep the originals.
                try { await _vault.RemoveCollectionAsync(key, CancellationToken.None); } catch { }
                if (ex is VaultUnavailableException gone) return Stopped(gone);
                errors.Add($"{album.Title}: {ex.Message}");
            }
            done += album.Bytes;
            Overall(0);
        }

        if (deleteSource) RemoveEmptyFolders(touchedDirs, plan.Root);
        return new VaultImportResult(videos, albums, pages, errors);

        // The drive went away part-way: everything not yet in the vault stays where it was.
        VaultImportResult Stopped(VaultUnavailableException ex) =>
            new(videos, albums, pages, [.. errors, $"Stopped — {ex.Message} Everything not imported yet was left where it was."]);
    }

    private async Task<int> ImportImagesAsync(
        IReadOnlyList<string> images, string key, string label, IProgress<string>? progress, CancellationToken ct)
    {
        // Every page is encrypted before any original is removed (by the caller, after the
        // index is saved), so a failure part-way through leaves the folder whole.
        for (int i = 0; i < images.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await _vault.AddFileAsync(images[i], $"Page {i + 1}", VaultKind.Page, key, i, deleteSource: false, ct: ct, save: false);
            progress?.Report($"{label} — page {i + 1} of {images.Count}");
        }
        return images.Count;
    }

    private async Task<int> ImportArchiveAsync(string path, IReadOnlyList<string> pages, string key, string label, IProgress<string>? progress, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(path);
        var entries = pages.Select(p => zip.GetEntry(p) ?? throw new FileNotFoundException("The archive changed since it was looked at.")).ToList();
        for (int i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var ms = new MemoryStream((int)Math.Min(entries[i].Length, int.MaxValue));
            await using (var s = entries[i].Open()) await s.CopyToAsync(ms, ct);
            await _vault.AddBytesAsync(ms.ToArray(), $"Page {i + 1}", VaultKind.Page, key, i,
                Path.GetExtension(entries[i].FullName), ct, save: false);
            progress?.Report($"{label} — page {i + 1} of {entries.Count}");
        }
        return entries.Count;
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch { /* reported by the folder staying */ } }

    /// <summary>Removes folders the import emptied, deepest first, up to and including the picked folder.</summary>
    private static void RemoveEmptyFolders(IEnumerable<string> dirs, string? root)
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in dirs)
        {
            // Walk up to the picked folder; without one, only the files' own folders.
            for (var cur = d; cur != null; cur = Path.GetDirectoryName(cur))
            {
                all.Add(cur);
                if (root == null || string.Equals(cur, root, StringComparison.OrdinalIgnoreCase)) break;
                if (!cur.StartsWith(root, StringComparison.OrdinalIgnoreCase)) break;
            }
        }
        foreach (var d in all.OrderByDescending(d => d.Length))
            try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
    }
}

/// <summary>"Page 2" before "Page 10" — digits compare as numbers.</summary>
public sealed class NaturalComparer : IComparer<string?>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x == null) return -1;
        if (y == null) return 1;
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                var a = x[si..i].TrimStart('0');
                var b = y[sj..j].TrimStart('0');
                if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                var c = string.CompareOrdinal(a, b);
                if (c != 0) return c;
            }
            else
            {
                var c = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
