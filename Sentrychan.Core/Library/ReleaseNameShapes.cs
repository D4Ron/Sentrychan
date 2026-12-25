using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sentrychan.Core.Library;

/// <summary>
/// Ways of writing a season and episode that Anitomy doesn't know, rewritten into ones it does before
/// it reads a name. Everything that reads release names goes through here, so a feed, a file and a
/// folder can't disagree about what the same name says.
/// </summary>
public static partial class ReleaseNameShapes
{
    /// <param name="Name">The name to parse.</param>
    /// <param name="Range">The episodes it says it covers, when it's more than one.</param>
    /// <param name="Part">"Part 2", "Cour 2": the part of a season it says it is.</param>
    public readonly record struct Shaped(string Name, (int First, int Last)? Range, int? Part);

    public static Shaped Prepare(string name)
    {
        var s = AsciiDigits(name);

        // 第2期 第05話 and the Chinese forms of the same.
        s = AsianSeason().Replace(s, m => $" S{int.Parse(m.Groups[1].Value)} ");
        s = AsianEpisode().Replace(s, m => $" - {m.Groups[1].Value} ");
        // "S02EP05" → "S02E05", "S02SP02" → "SP02": a season's special is a special first.
        s = SeasonEp().Replace(s, "S$1E$2");
        s = SeasonSpecial().Replace(s, "SP$1");
        // "S02E05-The Long Watch": the title swallowed the whole thing.
        s = GluedTitle().Replace(s, "$1 - ");

        (int, int)? range = null;
        if ((SeasonRange().Match(s) is { Success: true } r || (r = TildeRange().Match(s)).Success)
            && int.Parse(r.Groups["a"].Value) is var a && int.Parse(r.Groups["b"].Value) is var b && b > a && a < 1900)
        {
            range = (a, b);
            // Anitomy reads one number out of these; which one doesn't matter once the range is known.
            if (r.Groups["s"].Success) s = s[..r.Index] + $"S{r.Groups["s"].Value}E{r.Groups["a"].Value}" + s[(r.Index + r.Length)..];
        }

        return new Shaped(s, range, PartOf(s));
    }

    public static int? PartOf(string name) => PartNumber().Match(name) is { Success: true } m
        ? m.Groups[1].Value.ToUpperInvariant() switch { "I" => 1, "II" => 2, "III" => 3, "IV" => 4, var n => int.Parse(n) }
        : null;

    /// <summary>"Night Patrol 2024 [1080p]" isn't episode 2024. No show has that many and also names files without a dash.</summary>
    public static bool IsYear(string name, int episode) =>
        episode is >= 1950 and <= 2099 && !Regex.IsMatch(name, $@"(?:-\s*|E|EP\.?\s*|Episode\s*|#){episode}(?!\d)", RegexOptions.IgnoreCase);

    private static string AsciiDigits(string s)
    {
        if (!s.Any(c => c > 127 && char.IsDigit(c))) return s;
        var b = new StringBuilder(s.Length);
        foreach (var c in s) b.Append(c > 127 && char.IsDigit(c) ? CharUnicodeInfo.GetDecimalDigitValue(c).ToString(CultureInfo.InvariantCulture) : c);
        return b.ToString();
    }

    [GeneratedRegex(@"\s*第\s*(\d{1,2})\s*[期季]\s*")] private static partial Regex AsianSeason();
    [GeneratedRegex(@"\s*第\s*(\d{1,4})\s*[話话集回]\s*")] private static partial Regex AsianEpisode();
    [GeneratedRegex(@"(?<![A-Za-z0-9])S(\d{1,2})[ .]?EP[ .]?(\d{1,4})(?!\d)", RegexOptions.IgnoreCase)] private static partial Regex SeasonEp();
    [GeneratedRegex(@"(?<![A-Za-z0-9])S\d{1,2}[ .]?SP(\d{1,3})(?!\d)", RegexOptions.IgnoreCase)] private static partial Regex SeasonSpecial();
    [GeneratedRegex(@"((?<![A-Za-z0-9])S\d{1,2}E\d{1,4}(?:v\d)?)-(?=[^\W\d]{2})(?!E\d)", RegexOptions.IgnoreCase)] private static partial Regex GluedTitle();
    [GeneratedRegex(@"(?<![A-Za-z0-9])S(?<s>\d{1,2})E(?<a>\d{1,4})(?:[-~]E?|E)(?<b>\d{1,4})(?![A-Za-z0-9])", RegexOptions.IgnoreCase)] private static partial Regex SeasonRange();
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<a>\d{1,4})\s*~\s*(?<b>\d{1,4})(?![A-Za-z0-9])")] private static partial Regex TildeRange();
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:Part|Cour)[ .]+(\d{1,2}|I{1,3}|IV)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)] private static partial Regex PartNumber();
}
