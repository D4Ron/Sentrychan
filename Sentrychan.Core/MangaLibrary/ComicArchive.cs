using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Sentrychan.Core.Vault;

namespace Sentrychan.Core.MangaLibrary;

/// <summary>The pages of a .cbz or .zip comic, in reading order.</summary>
public static class ComicArchive
{
    public static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif"];
    public static readonly string[] Extensions = [".cbz", ".zip"];

    /// <summary>Comic archives in formats the app can't open. Worth saying so rather than passing over.</summary>
    public static readonly string[] UnreadableExtensions = [".cbr", ".rar", ".cb7", ".7z", ".cbt", ".pdf"];

    public static bool IsArchive(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>An image that is a page: not one of the shadow files a Mac leaves beside every real one.</summary>
    public static bool IsPage(string path)
    {
        var parts = path.Split('/', '\\');
        return ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
               && !parts[^1].StartsWith("._", StringComparison.Ordinal)
               && !parts.Contains("__MACOSX", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>One chapter inside an archive: its folder there ("" for the archive itself) and its pages.</summary>
    public sealed record Part(string Folder, IReadOnlyList<string> Pages, IReadOnlyList<long> Sizes)
    {
        public string Name => Folder.TrimEnd('/').Split('/')[^1];
    }

    /// <summary>
    /// The chapters in an archive. Usually one; an archive of a whole volume or series has a folder
    /// for each, which used to become a single chapter of a thousand pages.
    /// </summary>
    public static IReadOnlyList<Part> Parts(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var pages = zip.Entries.Where(e => e.Length > 0 && IsPage(e.FullName)).ToList();
        if (pages.Count == 0) return [];

        var folders = pages.GroupBy(e => Folder(e.FullName), StringComparer.OrdinalIgnoreCase).ToList();
        var numbered = folders.Where(f => ChapterName.Parse(f.Key.TrimEnd('/').Split('/')[^1]) is { Chapter: not null } or { Volume: not null }).ToList();
        // Only folders that are numbered are chapters: "scans" beside "extras" is one comic.
        if (numbered.Count >= 2)
            return folders.OrderBy(f => f.Key, NaturalComparer.Instance).Select(f => ToPart(f.Key, f)).ToList();
        return [ToPart("", pages)];

        static Part ToPart(string folder, IEnumerable<ZipArchiveEntry> entries)
        {
            var ordered = entries.OrderBy(e => e.FullName, NaturalComparer.Instance).ToList();
            return new Part(folder, ordered.Select(e => e.FullName).ToList(), ordered.Select(e => e.Length).ToList());
        }
    }

    private static string Folder(string entry)
    {
        var cut = entry.Replace('\\', '/').LastIndexOf('/');
        return cut < 0 ? "" : entry[..(cut + 1)];
    }

    /// <summary>Unpacks one chapter's pages for reading and returns them; a chapter unpacked before is reused.</summary>
    public static List<string> Unpack(string path, string folder, string cacheDir)
    {
        var target = Path.Combine(cacheDir, Key(path, folder));
        var done = Path.Combine(target, ".done");
        if (!File.Exists(done))
        {
            var part = Parts(path).FirstOrDefault(p => string.Equals(p.Folder, folder, StringComparison.OrdinalIgnoreCase));
            if (part == null) return [];
            Directory.CreateDirectory(target);
            using (var zip = ZipFile.OpenRead(path))
                // Named by position, never by the name inside the archive, which could point anywhere.
                for (var i = 0; i < part.Pages.Count; i++)
                    zip.GetEntry(part.Pages[i])!.ExtractToFile(
                        Path.Combine(target, $"{i + 1:D4}{Path.GetExtension(part.Pages[i]).ToLowerInvariant()}"), overwrite: true);
            File.WriteAllText(done, "");
            KeepNewest(cacheDir, 12);
        }
        else try { File.SetLastWriteTimeUtc(done, DateTime.UtcNow); } catch { /* only decides what's dropped first */ }

        return Directory.EnumerateFiles(target).Where(IsPage).OrderBy(Path.GetFileName, NaturalComparer.Instance).ToList();
    }

    /// <summary>The first page, for a cover, unpacked on its own.</summary>
    public static string? Cover(string path, string cacheDir)
    {
        try
        {
            var target = Path.Combine(cacheDir, "covers", Key(path, ""));
            foreach (var ext in ImageExtensions)
                if (File.Exists(target + ext)) return target + ext;
            var first = Parts(path).FirstOrDefault()?.Pages.FirstOrDefault();
            if (first == null) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            target += Path.GetExtension(first).ToLowerInvariant();
            using var zip = ZipFile.OpenRead(path);
            zip.GetEntry(first)!.ExtractToFile(target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    // The size and date are in the key, so a replaced archive is unpacked anew.
    private static string Key(string path, string folder)
    {
        var file = new FileInfo(path);
        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{folder}")));
    }

    private static void KeepNewest(string cacheDir, int count)
    {
        try
        {
            foreach (var old in new DirectoryInfo(cacheDir).GetDirectories().Where(d => d.Name != "covers")
                         .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d.FullName, ".done"))).Skip(count))
                old.Delete(recursive: true);
        }
        catch { /* still being read: next time */ }
    }
}
