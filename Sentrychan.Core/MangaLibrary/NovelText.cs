using System.Text.RegularExpressions;

namespace Sentrychan.Core.MangaLibrary;

/// <summary>A novel chapter as text: how it's laid out, how long it takes, and where in it the reader is.</summary>
public static partial class NovelText
{
    /// <summary>
    /// A novel has no pages, so its place in a chapter is kept in thousandths of the text. That stays
    /// right when the letters or the window change size, which a scroll position wouldn't.
    /// </summary>
    public const int WholeChapter = 1000;

    /// <summary>Unhurried reading in English.</summary>
    private const double WordsPerMinute = 230;

    public static int ToMark(double place) => (int)Math.Round(Math.Clamp(place, 0, 1) * WholeChapter);
    public static double FromMark(int mark) => Math.Clamp(mark / (double)WholeChapter, 0, 1);

    /// <summary>One blank line between paragraphs, no stray spaces, and no first line that only repeats the chapter's name.</summary>
    public static string Tidy(string text, string? heading = null)
    {
        var paragraphs = Paragraph().Split(text.Replace("\r\n", "\n").Replace('\u00A0', ' '))
            .Select(p => string.Join('\n', p.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)))
            .Where(p => p.Length > 0).ToList();
        if (paragraphs.Count > 1 && !string.IsNullOrWhiteSpace(heading) && Same(paragraphs[0], heading)) paragraphs.RemoveAt(0);
        return string.Join("\n\n", paragraphs);
    }

    private static bool Same(string a, string b) => Letters(a) is { Length: > 0 } x && x == Letters(b);
    private static string Letters(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>Words; in scripts written without spaces, two characters count as one.</summary>
    public static int Words(string text)
    {
        int words = 0, unspaced = 0;
        var inWord = false;
        foreach (var c in text)
        {
            if (c is >= '\u3040' and <= '\u9FFF') { unspaced++; inWord = false; }
            else if (char.IsLetterOrDigit(c)) { if (!inWord) words++; inWord = true; }
            else if (char.IsWhiteSpace(c)) inWord = false;
        }
        return words + unspaced / 2;
    }

    public static int MinutesLeft(int words, double place) => (int)Math.Ceiling(words * (1 - Math.Clamp(place, 0, 1)) / WordsPerMinute);

    [GeneratedRegex(@"\n[ \t\u00A0]*\n\s*")]
    private static partial Regex Paragraph();
}
