using System.Globalization;
using System.Text.RegularExpressions;

namespace Sentrychan.Core.MangaLibrary;

/// <summary>
/// What the name of a chapter's folder, archive or listing says: which series, volume and chapter.
///
/// Everything that numbers chapters asks here (local folders, vault imports, sources that send only
/// a name). Each used to take the first number in the name, which made "Vol. 2 Ch. 15" chapter 2,
/// "Show 2 - 05" chapter 2 as well, and sorted a series by its volumes.
/// </summary>
public sealed partial record ChapterName
{
    /// <summary>The series, when the name starts with it ("Some Title v02 c015").</summary>
    public string? Series { get; init; }
    public double? Volume { get; init; }
    public double? Chapter { get; init; }

    /// <summary>The last chapter of a file that holds several ("Ch. 1-5").</summary>
    public double? ChapterEnd { get; init; }

    /// <summary>The chapter's own title, when the name has one after the number.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// The name says outright that this is a chapter ("Ch. 5", "c005", "第5話") rather than
    /// ending in a number that's most likely one.
    /// </summary>
    public bool IsMarked { get; init; }

    /// <summary>The chapter as the app writes it: "15", "10.5", or "" when there is none.</summary>
    public string Number => Chapter is { } c ? Format(c) : string.Empty;

    /// <summary>"Volume 2, Chapter 15", or null when the name has neither.</summary>
    public string? Label
    {
        get
        {
            var chapter = Chapter == null ? null
                : ChapterEnd is { } end ? $"Chapters {Format(Chapter.Value)}–{Format(end)}" : $"Chapter {Format(Chapter.Value)}";
            var volume = Volume is { } v ? $"Volume {Format(v)}" : null;
            return volume != null && chapter != null ? $"{volume}, {chapter}" : volume ?? chapter;
        }
    }

    public static string Format(double n) => n.ToString("0.###", CultureInfo.InvariantCulture);

    // ── Reading a name ──────────────────────────────────────────────

    private const string Num = @"(\d+(?:\.\d+)?)";

    [GeneratedRegex(@"[\[\(\{【]([^\[\]\(\)\{\}【】]*)[\]\)\}】]")]
    private static partial Regex Bracketed();

    // Brackets that hold the number itself: "(v02)", "[Ch. 5]", "(c012)".
    [GeneratedRegex(@"^\s*(?:v|vol|volume|c|ch|chap|chapter|ep|episode|#)\s*\.?\s*\d+(?:\.\d+)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberInBrackets();

    [GeneratedRegex(@"(?<![\p{L}\d])(?:(?:volume|vol|tome|tomo|band)\s*[.\-:#]?\s*|v)" + Num + @"(?![\p{L}\d])|第?\s*" + Num + @"\s*[巻卷권]", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeMark();

    // A web comic's season restarts its numbering the way a volume can, so it counts as one.
    [GeneratedRegex(@"(?<![\p{L}\d])(?:season\s*[.\-:]?\s*|s)(\d{1,2})(?![\p{L}\d.])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonMark();

    [GeneratedRegex(@"(?<![\p{L}\d])(?:(?:chapters?|chapitre|cap[ií]tulo|kapitel|chap|ch|cap|episode|ep|issue)\s*[.\-:#]?\s*|c|#\s*)"
        + Num + @"(?:([a-e])(?![\p{L}\d])|\s*[-–~]\s*(?:(?:chapters?|ch|c)\s*\.?\s*)?" + Num + @"(?![\p{L}\d]))?(?![\d])"
        + @"|第\s*" + Num + @"\s*[話话回章]|(?<![\d.])" + Num + @"\s*[화話话]", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterMark();

    [GeneratedRegex(@"(?<![\p{L}\d.])" + Num + @"(?![\p{L}\d.])")]
    private static partial Regex PlainNumber();

    [GeneratedRegex(@"(?<=\d)\s*v\d(?!\d)|(?<![\p{L}\d])v\d\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Revision(); // "12v2", "Chapter 12 v2": a corrected upload, not volume 2

    private static readonly char[] Separators = [' ', '-', '–', '—', '_', '.', ',', ':', '~', '|', '・'];

    /// <summary>
    /// Reads the name of a folder or file (without its extension). Never fails: a name with no
    /// chapter in it comes back with <see cref="Chapter"/> null.
    /// </summary>
    public static ChapterName Parse(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new ChapterName();

        // "Some_Title_c001" and "Some.Title.c001" use the separator as a space. Dots only when
        // there are no spaces: "Ch. 10.5" needs its dots.
        var text = name.Replace('_', ' ').Trim();
        if (!text.Contains(' ')) text = Regex.Replace(text, @"\.(?!\d)|(?<!\d)\.", " ");

        // Group names, years and "(Digital)" go; brackets around the number itself only open up.
        var volumeInBrackets = false;
        for (var i = 0; i < 3 && Bracketed().IsMatch(text); i++)
            text = Bracketed().Replace(text, m =>
            {
                if (!NumberInBrackets().IsMatch(m.Groups[1].Value)) return " ";
                volumeInBrackets |= m.Groups[1].Value.TrimStart().StartsWith("v", StringComparison.OrdinalIgnoreCase);
                return $" {m.Groups[1].Value} ";
            });
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (text.Length == 0) return new ChapterName();

        var chapter = ChapterMark().Match(text);
        var volume = VolumeMark().Match(text);
        // A lone "v2" after the chapter is its second upload. A padded or bracketed one is the volume.
        while (volume.Success && !volumeInBrackets && Regex.IsMatch(volume.Value, @"^v[1-9]$", RegexOptions.IgnoreCase)
               && (chapter.Success ? volume.Index > chapter.Index : Regex.IsMatch(text[..volume.Index], @"\d\s*$")))
            volume = volume.NextMatch();
        if (!volume.Success) volume = SeasonMark().Match(text);

        double? vol = volume.Success ? Value(volume) : null;

        if (chapter.Success)
        {
            var (number, end) = Chapters(chapter);
            var first = volume.Success ? Math.Min(volume.Index, chapter.Index) : chapter.Index;
            var last = chapter.Index + chapter.Length;
            if (volume.Success) last = Math.Max(last, volume.Index + volume.Length);
            return new ChapterName
            {
                Series = Clean(text[..first]), Volume = vol, Chapter = number, ChapterEnd = end,
                Title = Clean(Revision().Replace(text[last..], "")), IsMarked = true,
            };
        }

        // No word for it: a number, if there's one that stands where a chapter number would.
        var rest = Revision().Replace(volume.Success ? text.Remove(volume.Index, volume.Length).Insert(volume.Index, " ") : text, "").Trim();
        var plain = Likely(rest);
        if (plain != null)
        {
            var before = Clean(rest[..plain.Index]);
            return new ChapterName
            {
                Series = before, Volume = vol, Chapter = Value(plain),
                Title = Clean(rest[(plain.Index + plain.Length)..]),
            };
        }
        return new ChapterName
        {
            Series = volume.Success ? Clean(text[..volume.Index]) : null, Volume = vol,
            Title = volume.Success ? Clean(text[(volume.Index + volume.Length)..]) : Clean(text),
        };
    }

    /// <summary>The number most likely to be the chapter in a name that doesn't say "chapter".</summary>
    private static Match? Likely(string text)
    {
        // Gallery ids and years aren't chapters.
        var numbers = PlainNumber().Matches(text)
            .Where(m => m.Value.Split('.')[0].Length <= 4 && Value(m) is not (>= 1950 and < 2100))
            .ToList();
        if (numbers.Count == 0) return null;
        bool EndsAt(Match m) => m.Index + m.Length == text.Length;
        bool Separated(Match m) => Regex.IsMatch(text[(m.Index + m.Length)..], @"^\s*[-–—:]\s*\S|^\.\s");
        bool Padded(Match m) => m.Value.Length > 1 && m.Value[0] == '0' && m.Value[1] != '.';

        if (numbers.Count == 1 && numbers[0].Length == text.Length) return numbers[0];
        // "05 - The Three Kings", "012 Homecoming"
        if (numbers[0].Index == 0 && (Separated(numbers[0]) || Padded(numbers[0]))) return numbers[0];
        // "Some Title 2 - 05"
        if (EndsAt(numbers[^1])) return numbers[^1];
        // "Some Title 05 - The Three Kings"
        return numbers.LastOrDefault(Separated) ?? numbers.LastOrDefault(Padded);
    }

    private static double Value(Match m) =>
        double.Parse(m.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value, CultureInfo.InvariantCulture);

    private static (double Number, double? End) Chapters(Match m)
    {
        var number = Value(m);
        // "12a", "12b": parts of one chapter, kept in order right after it.
        if (m.Groups[2].Success) return (Math.Round(number + (char.ToLowerInvariant(m.Groups[2].Value[0]) - 'a' + 1) / 10.0, 3), null);
        if (!m.Groups[3].Success) return (number, null);
        var other = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        if (other > number) return (number, other);
        // "Chapter 10-5" is how some sites write 10.5.
        return other is > 0 and < 10 && number == Math.Floor(number) && other == Math.Floor(other)
            ? (Math.Round(number + other / 10, 3), null) : (number, null);
    }

    private static string? Clean(string text)
    {
        var t = text.Trim(Separators);
        return t.Length == 0 ? null : t;
    }
}
