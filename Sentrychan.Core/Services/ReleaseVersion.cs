using System.Text.RegularExpressions;

namespace Sentrychan.Core.Services;

/// <summary>
/// Groups correct a release by putting it out again as "- 03v2" (or marking it REPACK or PROPER): wrong
/// subtitles, a broken picture. It's the same episode, so it used to count as already there.
/// </summary>
public static class ReleaseVersion
{
    private static readonly Regex Number = new(@"(?<=\d)\s?v(\d)(?![\w.]*x)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Marked = new(@"\b(REPACK|PROPER)(\d?)\b", RegexOptions.Compiled);

    /// <summary>1 unless the name says otherwise.</summary>
    public static int Of(string name)
    {
        if (Number.Match(name) is { Success: true } m) return Math.Max(1, int.Parse(m.Groups[1].Value));
        if (Marked.Match(name) is { Success: true } r) return r.Groups[2].Value is { Length: > 0 } n ? int.Parse(n) + 1 : 2;
        return 1;
    }

    /// <summary>The same group's later version of the same thing.</summary>
    public static bool IsNewer(string name, string than)
    {
        var group = EpisodeFinder.GroupOf(name);
        if (group == "Unknown" || !group.Equals(EpisodeFinder.GroupOf(than), StringComparison.OrdinalIgnoreCase)) return false;
        return Of(name) > Of(than);
    }
}
