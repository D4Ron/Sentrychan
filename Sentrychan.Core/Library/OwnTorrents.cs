using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MonoTorrent;
using Sentrychan.Core.Data;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.Library;

/// <summary>A torrent or magnet the user brought, and what its name says it is.</summary>
/// <param name="Link">What the download queue is given: the magnet, or the path of the app's copy of the file.</param>
/// <param name="Videos">How many videos are in it; 0 when that isn't known yet (a magnet).</param>
public sealed record OwnTorrent(string Link, string Name, long Size, int Videos, string Title, int? Season, int? Episode)
{
    /// <summary>Several episodes, or one whose number the name doesn't give: filed file by file.</summary>
    public bool IsPack => Videos > 1 || Episode == null;
    public bool LooksLikeAFilm { get; init; }
}

/// <summary>
/// The user's own torrents and magnets: reads them, keeps a copy of the files (the download may start
/// days later, when the original has long been cleaned up), and makes library entries for things the
/// anime database doesn't know.
/// </summary>
public static partial class OwnTorrents
{
    private const long LargestFile = 20 * 1024 * 1024;
    private static readonly string[] VideoExtensions = [".mkv", ".mp4", ".avi", ".webm", ".mov", ".m4v", ".ts", ".wmv", ".ogm"];

    public static string Folder => AppPaths.Combine("own-torrents");

    [GeneratedRegex(@"magnet:\?[^\s""'<>]+|https?://[^\s""'<>]+|(?<![0-9A-Za-z])(?:[0-9A-Fa-f]{40}|[A-Z2-7]{32})(?![0-9A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex Links();

    /// <summary>Every magnet, address or bare info hash in a pasted text.</summary>
    public static IReadOnlyList<string> FindLinks(string? text) => Links().Matches(text ?? "")
        .Select(m => m.Value.Contains(':') ? m.Value : "magnet:?xt=urn:btih:" + m.Value)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static OwnTorrent? FromMagnet(string link)
    {
        if (!MagnetLink.TryParse(link, out var magnet)) return null;
        return Describe(link, string.IsNullOrWhiteSpace(magnet.Name) ? "" : magnet.Name.Trim(), magnet.Size ?? 0, []);
    }

    /// <exception cref="InvalidDataException">It isn't a torrent, in words for the user.</exception>
    public static async Task<OwnTorrent> FromFileAsync(string path, string? keepIn = null, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length > LargestFile) throw new InvalidDataException("That file is too big to be a torrent.");
        return await FromBytesAsync(await File.ReadAllBytesAsync(path, ct), keepIn, ct);
    }

    /// <summary>A link to a .torrent the user pasted. Fetched now, so a dead one says so here and not in the queue.</summary>
    public static async Task<OwnTorrent> FromUrlAsync(string url, HttpClient http, string? keepIn = null, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > LargestFile) throw new InvalidDataException("That link leads to something too big to be a torrent.");
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        var buffer = new byte[81920];
        for (int n; (n = await body.ReadAsync(buffer, ct)) > 0;)
        {
            bytes.Write(buffer, 0, n);
            if (bytes.Length > LargestFile) throw new InvalidDataException("That link leads to something too big to be a torrent.");
        }
        return await FromBytesAsync(bytes.ToArray(), keepIn, ct);
    }

    private static async Task<OwnTorrent> FromBytesAsync(byte[] bytes, string? keepIn, CancellationToken ct)
    {
        Torrent torrent;
        try { torrent = await Torrent.LoadAsync(bytes); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new InvalidDataException("That isn't a torrent.", ex); }

        var folder = keepIn ?? Folder;
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(folder, (torrent.InfoHashes.V1 ?? torrent.InfoHashes.V2!).ToHex() + ".torrent");
        await File.WriteAllBytesAsync(copy, bytes, ct);
        return Describe(copy, torrent.Name, torrent.Size, torrent.Files.Select(f => f.Path).ToList());
    }

    private static OwnTorrent Describe(string link, string name, long size, IReadOnlyList<string> files)
    {
        var videos = files.Where(f => VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
        // One video in a folder: the file usually says more than the folder ("Show [1080p]/Show - 05.mkv").
        var parsed = ReleaseNameParser.Parse(videos.Count == 1 ? Path.GetFileName(videos[0].Replace('\\', '/')) : name);
        var folderName = FolderNameCleaner.Clean(Path.GetFileNameWithoutExtension(name) is { Length: > 0 } bare && VideoExtensions.Contains(Path.GetExtension(name).ToLowerInvariant()) ? bare : name);
        var oneEpisode = videos.Count <= 1 && parsed.Episode != null && !parsed.IsEpisodeRange;
        var title = oneEpisode || (videos.Count == 1 && !string.IsNullOrWhiteSpace(parsed.Title)) ? parsed.Title : folderName.Title;
        if (string.IsNullOrWhiteSpace(title)) title = parsed.Title;
        var single = videos.Count == 1 || (videos.Count == 0 && !parsed.IsEpisodeRange);
        return new OwnTorrent(link, name, size, videos.Count, title.Trim(), parsed.Season, single && !parsed.IsEpisodeRange ? parsed.Episode : null)
        {
            LooksLikeAFilm = parsed.IsMovie || (videos.Count == 1 && parsed.Episode == null && !parsed.IsSpecial),
        };
    }

    /// <summary>
    /// A library entry for something of the user's own. It has a number of its own below zero, so nothing
    /// ever looks it up online, and it isn't watched for new episodes: no feed carries it.
    /// </summary>
    public static async Task<Series> CreateEntryAsync(AppDbContext db, string title, bool isFilm, bool isPrivate, CancellationToken ct = default)
    {
        title = title.Trim();
        var same = (await db.Series.Where(s => s.MalId < 0).ToListAsync(ct))
            .FirstOrDefault(s => s.IsCensored == isPrivate && string.Equals(s.Title, title, StringComparison.CurrentCultureIgnoreCase));
        if (same != null) return same;

        var lowest = await db.Series.Select(s => (int?)s.MalId).MinAsync(ct) ?? 0;
        var parsed = FolderNameCleaner.Clean(title);
        var entry = new Series
        {
            MalId = Math.Min(lowest, 0) - 1,
            Title = title,
            Year = parsed.Year,
            MediaType = isFilm ? "Movie" : "TV",
            IsCensored = isPrivate,
            MonitoringState = MonitoringState.Paused,
            AutoCompleteEnabled = false,
        };
        db.Series.Add(entry);
        await db.SaveChangesAsync(ct);
        return entry;
    }

    /// <summary>The copies no download needs any more.</summary>
    public static async Task TidyCopiesAsync(AppDbContext db, string? folder = null, CancellationToken ct = default)
    {
        folder ??= Folder;
        if (!Directory.Exists(folder)) return;
        var needed = (await db.DownloadJobs.Where(j => j.Status != JobStatus.Completed).Select(j => j.DownloadLink).ToListAsync(ct))
            .Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(folder, "*.torrent"))
            if (!needed.Contains(Path.GetFileName(file)) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(30))
                try { File.Delete(file); } catch (IOException) { }
    }
}
