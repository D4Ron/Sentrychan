using Avalonia;
using Avalonia.Media.Imaging;
using Sentrychan.UI.Controls;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sentrychan.UI.Services;

/// <summary>
/// The "Your own" look: a character made of the user's pictures, one animation per pose. What drawing tools
/// and AI services hand out differs, so animated GIFs and WebPs, strips, whole sheets, single frames in folders and the
/// zips of all that are taken in; each pose is kept as one strip beside a small list of sizes.
/// </summary>
public static class OwnCharacter
{
    public const int MaxFrames = 32, MaxSide = 256;
    private const long MaxFileBytes = 64L << 20;
    private const int DefaultPace = 130;

    public static string Folder => FolderForTests ?? Sentrychan.Core.AppPaths.Combine("character");
    internal static string? FolderForTests { get; set; }
    private static string ListFile => Path.Combine(Folder, "character.json");

    /// <summary>One pose, ready to draw: where its frames are in the strip, and how much of each frame is used.</summary>
    public sealed record Strip(Bitmap Sheet, int FrameWidth, int FrameHeight, int Frames, int Pace, Rect Used);

    private sealed record Entry(int Width, int Height, int Frames, int Pace, int Left, int Top, int Right, int Bottom);

    private static Dictionary<SentryPose, Strip>? _strips;
    private static Dictionary<SentryPose, Strip> Strips => _strips ??= Load();

    public static bool Exists => Strips.Count > 0;
    public static bool Has(SentryPose pose) => Strips.ContainsKey(pose);

    /// <summary>The pose, or what stands in for one that has no picture yet: idling, else whatever there is.</summary>
    public static Strip? For(SentryPose pose) =>
        Strips.GetValueOrDefault(pose) ?? Strips.GetValueOrDefault(SentryPose.Idle) ?? Strips.OrderBy(s => s.Key).Select(s => s.Value).FirstOrDefault();

    // ── Bringing pictures in ─────────────────────────────────────────────

    public sealed record Added(IReadOnlyList<SentryPose> Poses, IReadOnlyList<string> Skipped);

    /// <summary>Takes in files and folders. With <paramref name="pose"/> the pictures are for that one, whatever they're called.</summary>
    public static Added Add(IEnumerable<string> paths, SentryPose? pose = null)
    {
        var skipped = new List<string>();
        var pictures = new List<(string Name, byte[] Bytes)>();
        foreach (var path in paths) Collect(path, pictures, skipped);

        var found = new Dictionary<SentryPose, (List<SKBitmap> Frames, int Pace)>();
        try
        {
            // A folder of numbered frames is one animation; so are single frames that share a name up to the number.
            foreach (var set in pictures.GroupBy(p => pose != null ? "" : SetName(p.Name)).OrderBy(g => FacesUs(g.Key) ? 0 : 1).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var files = set.OrderBy(p => p.Name, Natural).ToList();
                try
                {
                    if (files.Count == 1 && pose == null && Sheet(files[0].Bytes) is { } sheet)
                    {
                        foreach (var (p, frames) in sheet) Keep(p, frames, DefaultPace);
                        continue;
                    }
                    if ((pose ?? PoseOf(set.Key)) is not { } target) { skipped.Add($"{Path.GetFileName(files[0].Name)}: its name doesn't say which animation it is"); continue; }
                    var all = new List<SKBitmap>();
                    var pace = DefaultPace;
                    foreach (var file in files)
                    {
                        if (all.Count >= MaxFrames) break;
                        var (frames, own) = Read(file.Bytes, file.Name);
                        all.AddRange(frames);
                        if (own > 0) pace = own;
                    }
                    if (all.Count == 0) skipped.Add($"{Path.GetFileName(files[0].Name)}: not a picture that can be read");
                    else Keep(target, all, pace);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { skipped.Add($"{Path.GetFileName(files[0].Name)}: {e.Message}"); }
            }

            var list = ReadList();
            foreach (var (p, (frames, pace)) in found) if (Save(p, frames, pace) is { } entry) list[p] = entry;
                else skipped.Add($"{p}: the pictures are empty");
            var added = found.Keys.Where(list.ContainsKey).Order().ToList();
            if (added.Count > 0)
            {
                File.WriteAllText(ListFile, JsonSerializer.Serialize(list.ToDictionary(e => e.Key.ToString(), e => e.Value)));
                Forget();
            }
            return new(added, skipped);
        }
        finally { foreach (var frame in found.Values.SelectMany(f => f.Frames)) frame.Dispose(); }

        // The first set wins: a service that draws eight directions has the one facing us sorted to the front.
        void Keep(SentryPose p, List<SKBitmap> frames, int pace) { if (!found.TryAdd(p, (frames, pace))) frames.ForEach(f => f.Dispose()); }
    }

    /// <summary>Lets go of the pictures. They're the user's work, so the folder is moved aside, not deleted.</summary>
    public static void Remove()
    {
        if (Directory.Exists(Folder)) Directory.Move(Folder, $"{Folder}-{DateTime.Now:yyyyMMdd-HHmmss}");
        Forget();
    }

    /// <summary>Read again at the next look. The bitmaps on screen are left to the garbage collector: a frame may be being drawn.</summary>
    internal static void Forget() => _strips = null;

    private static void Collect(string path, List<(string, byte[])> into, List<string> skipped)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path;
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Where(IsPicture).Take(2000))
                    if (new FileInfo(file).Length <= MaxFileBytes) into.Add((Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllBytes(file)));
            }
            else if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(path);
                foreach (var entry in zip.Entries.Where(e => IsPicture(e.FullName) && !e.FullName.StartsWith("__MACOSX", StringComparison.Ordinal)).Take(2000))
                {
                    // Its own word for the size is not to be trusted: read no further than the limit.
                    using var from = entry.Open();
                    using var to = new MemoryStream();
                    var buffer = new byte[81920];
                    int n;
                    while ((n = from.Read(buffer)) > 0 && to.Length <= MaxFileBytes) to.Write(buffer, 0, n);
                    if (to.Length <= MaxFileBytes) into.Add((entry.FullName.Replace('\\', '/'), to.ToArray()));
                }
            }
            else if (!IsPicture(path)) skipped.Add($"{Path.GetFileName(path)}: not a picture");
            else if (new FileInfo(path).Length > MaxFileBytes) skipped.Add($"{Path.GetFileName(path)}: too big");
            else into.Add((Path.GetFileName(path), File.ReadAllBytes(path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { skipped.Add($"{Path.GetFileName(path)}: {e.Message}"); }
    }

    private static bool IsPicture(string path) => !Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal)
        && Path.GetExtension(path).ToLowerInvariant() is ".png" or ".gif" or ".webp";

    private static readonly (SentryPose Pose, string[] Words)[] Names =
    [
        (SentryPose.Patrol, ["patrol", "walk", "walking", "run", "running", "loading"]),
        (SentryPose.Search, ["search", "searching", "look", "looking", "inspect"]),
        (SentryPose.Catch, ["catch", "catching", "download", "downloading", "grab", "pickup"]),
        (SentryPose.Sleep, ["sleep", "sleeping", "asleep", "nap", "paused"]),
        (SentryPose.Error, ["error", "hurt", "fall", "falling", "dizzy", "sad", "death"]),
        (SentryPose.Cheer, ["cheer", "cheering", "happy", "victory", "win", "jump", "jumping", "celebrate", "dance"]),
        (SentryPose.Read, ["read", "reading", "book"]),
        (SentryPose.Watch, ["watch", "watching", "popcorn", "sit", "sitting"]),
        (SentryPose.Idle, ["idle", "stand", "standing", "breathing", "breath"]),
    ];

    /// <summary>The animation a name speaks of; the part nearest the file counts first ("walk/south/frame_01").</summary>
    internal static SentryPose? PoseOf(string name)
    {
        foreach (var part in name.Split('/').Reverse())
        {
            var words = Regex.Split(Regex.Replace(part, "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant(), "[^a-z]+");
            foreach (var (pose, known) in Names) if (words.Any(known.Contains)) return pose;
        }
        return null;
    }

    /// <summary>Services that draw a character from eight sides call this one south, front or down.</summary>
    internal static bool FacesUs(string name) => Regex.IsMatch(name, "(?<![a-z])(south|front|down)(?![a-z]|[ _-]?(east|west))", RegexOptions.IgnoreCase);

    /// <summary>What the frames of one animation have in common: the path without the extension and the running number.</summary>
    internal static string SetName(string name)
    {
        var plain = Path.ChangeExtension(name, null);
        return Path.GetExtension(name).ToLowerInvariant() == ".png" ? Regex.Replace(plain, @"[ _\-.(]*(frame)?[ _\-.(]*\d+\)?$", "", RegexOptions.IgnoreCase) : plain;
    }

    private static readonly IComparer<string> Natural = Comparer<string>.Create((a, b) =>
        string.Compare(Pad(a), Pad(b), StringComparison.OrdinalIgnoreCase));
    private static string Pad(string s) => Regex.Replace(s, @"\d{1,9}", m => m.Value.PadLeft(9, '0'));

    // ── Pictures to frames ───────────────────────────────────────────────

    private static (List<SKBitmap> Frames, int Pace) Read(byte[] bytes, string name)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null) return ([], 0);
        if ((long)codec.Info.Width * codec.Info.Height > 64_000_000) throw new InvalidDataException("the picture is too large");
        if (codec.FrameCount > 1) return Animated(codec);

        using var whole = Decode(codec);
        ClearBackground(whole);
        var n = StripFrames(whole.Width, whole.Height, name);
        return (Enumerable.Range(0, n).Select(i => Cut(whole, i * (whole.Width / n), 0, whole.Width / n, whole.Height)).ToList(), 0);
    }

    /// <summary>How many frames lie side by side: said in the name ("walk_8frames", "walk@6"), the app's own measure, or squares.</summary>
    internal static int StripFrames(int width, int height, string name)
    {
        var said = Regex.Match(Path.GetFileNameWithoutExtension(name), @"(?:@(\d{1,2})$|(\d{1,2})[ _-]?frames)", RegexOptions.IgnoreCase);
        if (said.Success && int.Parse(said.Groups[1].Success ? said.Groups[1].Value : said.Groups[2].Value) is var n and > 0 and <= MaxFrames && width % n == 0) return n;
        if (height % PixelSprite.FrameHeight == 0 && width % (PixelSprite.FrameWidth * (height / PixelSprite.FrameHeight)) == 0)
            return Math.Clamp(width / (PixelSprite.FrameWidth * (height / PixelSprite.FrameHeight)), 1, MaxFrames);
        return width > height && width % height == 0 && width / height <= MaxFrames ? width / height : 1;
    }

    private static (List<SKBitmap>, int) Animated(SKCodec codec)
    {
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var about = codec.FrameInfo;
        var frames = new List<SKBitmap>();
        // Long ones are thinned out evenly rather than cut off.
        var step = Math.Max(1, (int)Math.Ceiling(about.Length / (double)MaxFrames));
        for (var i = 0; i < about.Length; i += step)
        {
            var frame = new SKBitmap(info);
            frame.Erase(SKColors.Transparent);
            if (codec.GetPixels(info, frame.GetPixels(), new SKCodecOptions(i)) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) { frame.Dispose(); break; }
            ClearBackground(frame);
            frames.Add(Shrunk(frame));
        }
        var pace = about.Average(f => f.Duration) * step;
        return (frames, pace <= 10 ? 100 : (int)Math.Clamp(pace, 40, 600)); // 0 and 10 ms mean "as you like", as browsers take it
    }

    /// <summary>Every animation in one picture: a row each in the app's order, eight frames across.</summary>
    private static Dictionary<SentryPose, List<SKBitmap>>? Sheet(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        var rows = PixelSprite.FrameCounts.Count;
        var across = PixelSprite.FrameCounts.Max();
        if (codec is not { FrameCount: <= 1 } || codec.Info.Width % across != 0 || codec.Info.Height % rows != 0) return null;
        var (w, h) = (codec.Info.Width / across, codec.Info.Height / rows);
        if (w * PixelSprite.FrameHeight != h * PixelSprite.FrameWidth && w != h) return null;
        if ((long)codec.Info.Width * codec.Info.Height > 64_000_000) return null;

        using var whole = Decode(codec);
        ClearBackground(whole);
        var poses = new Dictionary<SentryPose, List<SKBitmap>>();
        for (var row = 0; row < rows; row++)
        {
            var frames = Enumerable.Range(0, across).Select(i => Cut(whole, i * w, row * h, w, h)).ToList();
            while (frames.Count > 0 && Used(frames[^1]) == null) { frames[^1].Dispose(); frames.RemoveAt(frames.Count - 1); }
            if (frames.Count > 0) poses[(SentryPose)row] = frames;
        }
        return poses.Count > 0 ? poses : null;
    }

    private static SKBitmap Decode(SKCodec codec)
    {
        var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) is SKCodecResult.Success or SKCodecResult.IncompleteInput) return bitmap;
        bitmap.Dispose();
        throw new InvalidDataException("the picture is damaged");
    }

    private static SKBitmap Cut(SKBitmap from, int x, int y, int w, int h)
    {
        var cut = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        from.ExtractSubset(cut, new SKRectI(x, y, x + w, y + h));
        var own = cut.Copy();
        cut.Dispose();
        return Shrunk(own);
    }

    private static SKBitmap Shrunk(SKBitmap frame)
    {
        var k = MaxSide / (double)Math.Max(frame.Width, frame.Height);
        if (k >= 1) return frame;
        var small = frame.Resize(new SKImageInfo(Math.Max(1, (int)(frame.Width * k)), Math.Max(1, (int)(frame.Height * k)), SKColorType.Bgra8888, SKAlphaType.Unpremul), SKFilterQuality.Medium);
        frame.Dispose();
        return small;
    }

    /// <summary>
    /// Takes away a plain background: services often draw one although asked not to. Only when all four corners are
    /// the same solid colour, and only what can be reached from the edge, so white eyes stay white.
    /// </summary>
    internal static unsafe void ClearBackground(SKBitmap bitmap)
    {
        int w = bitmap.Width, h = bitmap.Height;
        if (w < 3 || h < 3) return;
        var pixels = (uint*)bitmap.GetPixels();
        var stride = bitmap.RowBytes / 4;
        var back = pixels[0];
        if (back >> 24 < 250 || !Near(pixels[w - 1]) || !Near(pixels[(h - 1) * stride]) || !Near(pixels[(h - 1) * stride + w - 1])) return;

        var open = new Stack<int>();
        for (var x = 0; x < w; x++) { open.Push(x); open.Push((h - 1) * w + x); }
        for (var y = 0; y < h; y++) { open.Push(y * w); open.Push(y * w + w - 1); }
        while (open.TryPop(out var at))
        {
            int x = at % w, y = at / w;
            ref var p = ref pixels[y * stride + x];
            if (p >> 24 == 0 || !Near(p)) continue;
            p = 0;
            if (x > 0) open.Push(at - 1);
            if (x < w - 1) open.Push(at + 1);
            if (y > 0) open.Push(at - w);
            if (y < h - 1) open.Push(at + w);
        }

        bool Near(uint c)
        {
            for (var shift = 0; shift < 32; shift += 8) if (Math.Abs((int)(c >> shift & 255) - (int)(back >> shift & 255)) > 14) return false;
            return true;
        }
    }

    private static unsafe SKRectI? Used(SKBitmap bitmap)
    {
        int left = int.MaxValue, top = int.MaxValue, right = 0, bottom = 0;
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = (uint*)((byte*)bitmap.GetPixels() + y * bitmap.RowBytes);
            for (var x = 0; x < bitmap.Width; x++)
                if (row[x] >> 24 > 8) (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x + 1), y + 1);
        }
        return right > 0 ? new SKRectI(left, top, right, bottom) : null;
    }

    // ── Keeping them ─────────────────────────────────────────────────────

    private static Entry? Save(SentryPose pose, List<SKBitmap> frames, int pace)
    {
        frames = frames.Take(MaxFrames).ToList();
        int w = frames.Max(f => f.Width), h = frames.Max(f => f.Height);
        using var strip = new SKBitmap(new SKImageInfo(w * frames.Count, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        strip.Erase(SKColors.Transparent);
        SKRectI? used = null;
        using (var canvas = new SKCanvas(strip))
            for (var i = 0; i < frames.Count; i++)
            {
                // Feet on the same line, whatever the size of the single frames.
                int x = (w - frames[i].Width) / 2, y = h - frames[i].Height;
                canvas.DrawBitmap(frames[i], i * w + x, y);
                if (Used(frames[i]) is not { } own) continue;
                own.Offset(x, y);
                used = used is { } u ? SKRectI.Union(u, own) : own;
            }
        if (used is not { } area) return null;
        Directory.CreateDirectory(Folder);
        using var png = strip.Encode(SKEncodedImageFormat.Png, 100);
        using (var file = File.Create(Path.Combine(Folder, pose + ".png"))) png.SaveTo(file);
        return new(w, h, frames.Count, pace, area.Left, area.Top, area.Right, area.Bottom);
    }

    private static Dictionary<SentryPose, Entry> ReadList()
    {
        try
        {
            if (!File.Exists(ListFile)) return [];
            return (JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(ListFile)) ?? [])
                .Where(e => Enum.TryParse<SentryPose>(e.Key, out _)).ToDictionary(e => Enum.Parse<SentryPose>(e.Key), e => e.Value);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private static Dictionary<SentryPose, Strip> Load()
    {
        var strips = new Dictionary<SentryPose, Strip>();
        var list = ReadList();
        // Pictures of one size come from one place: they share their empty margin, or she'd grow and shrink from pose to pose.
        foreach (var group in list.GroupBy(e => (e.Value.Width, e.Value.Height)))
        {
            var used = new PixelRect(new PixelPoint(group.Min(e => e.Value.Left), group.Min(e => e.Value.Top)), new PixelPoint(group.Max(e => e.Value.Right), group.Max(e => e.Value.Bottom)));
            foreach (var (pose, e) in group)
                try { strips[pose] = new(new Bitmap(Path.Combine(Folder, pose + ".png")), e.Width, e.Height, e.Frames, e.Pace, used.ToRect(1)); }
                catch (Exception) { /* gone or damaged: idling stands in for it */ }
        }
        return strips;
    }

    // ── A place to start ─────────────────────────────────────────────────

    /// <summary>Writes a look's animations as strips, with a note on what each shows: to redraw, or to give to a service as an example.</summary>
    public static string SaveStartingSet(string folder, AppLook look)
    {
        var target = Path.Combine(folder, "Sentrychan character");
        for (var i = 2; Directory.Exists(target); i++) target = Path.Combine(folder, $"Sentrychan character {i}");
        Directory.CreateDirectory(target);
        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri($"avares://Sentrychan.UI/Assets/Sprites/sentrychan{AppLooks.SheetSuffix(look)}.png"));
        using var sheet = SKBitmap.Decode(stream);
        const int w = PixelSprite.FrameWidth, h = PixelSprite.FrameHeight;
        foreach (var pose in Enum.GetValues<SentryPose>())
            Write($"{pose.ToString().ToLowerInvariant()}.png", 0, (int)pose * h, w * PixelSprite.FrameCounts[(int)pose]);
        Write("example, one frame.png", 0, 0, w);
        File.WriteAllText(Path.Combine(target, "read me.txt"), Note.ReplaceLineEndings());
        return target;

        void Write(string name, int x, int y, int width)
        {
            using var part = new SKBitmap();
            sheet.ExtractSubset(part, new SKRectI(x, y, x + width, y + h));
            using var png = part.Encode(SKEncodedImageFormat.Png, 100);
            using var file = File.Create(Path.Combine(target, name));
            png.SaveTo(file);
        }
    }

    private const string Note = """
        Your own character for Sentrychan
        =================================

        Settings, Appearance, Look, "Your own" takes these animations. Start with idle: it stands in for all that are missing.

          idle     standing about, breathing, blinking
          patrol   walking with a flashlight, while something loads
          search   looking around with a magnifying glass
          catch    arms up, catching something that falls: downloads
          sleep    asleep at a low table, when nothing is going on
          error    sitting on the floor, dizzy, after something went wrong
          cheer    jumping for joy, when something worked
          read     reading a book
          watch    headphones and popcorn, for the watch party

        What works
          - an animated GIF or WebP for each, or a PNG with the frames side by side
          - numbered PNG frames, in a folder or a zip, named after the animation ("walk/frame_01.png")
          - one PNG with everything: 9 rows in the order above, 8 frames across
          - frames that aren't square: say how many there are in the name, as in "patrol_6frames.png"

        Good to know
          - 4 to 8 frames that loop are plenty. Up to 32 are used.
          - 64 x 56 or 64 x 64 pixels a frame is the size of the drawings in this folder. Anything over 256 is made smaller.
          - A transparent background is best. A plain one in a single colour is taken away.
          - Facing the viewer works best, always the same size, feet on the same line.
          - Give the service "example, one frame.png" as the size and style to go by.
        """;
}
