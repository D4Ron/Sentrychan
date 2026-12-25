namespace Sentrychan.Core.MangaLibrary;

/// <summary>Reading order, and what's missing from it.</summary>
public static class ChapterOrder
{
    /// <summary>
    /// Puts chapters in reading order: by number, except where the numbers start again in each
    /// volume, which go volume by volume. Those without a number come last, by name.
    /// </summary>
    public static List<T> Sort<T>(IEnumerable<T> items, Func<T, double?> volume, Func<T, double?> chapter, Func<T, string> name)
    {
        var list = items.ToList();
        var byVolume = StartsAgain(list, volume, chapter);
        return list
            .OrderBy(i => byVolume ? volume(i) ?? double.MaxValue : 0)
            .ThenBy(i => chapter(i) ?? double.MaxValue)
            .ThenBy(i => volume(i) ?? double.MaxValue)
            .ThenBy(name, Vault.NaturalComparer.Instance)
            .ToList();
    }

    /// <summary>The same chapter number turns up in more than one volume.</summary>
    private static bool StartsAgain<T>(List<T> list, Func<T, double?> volume, Func<T, double?> chapter) =>
        list.Where(i => volume(i) != null && chapter(i) != null)
            .GroupBy(chapter).Any(g => g.Select(volume).Distinct().Count() > 1);

    /// <summary>
    /// The whole chapters between the first and the last that aren't there, as "4–6, 9"; null when
    /// none are, or when so many are that the numbers clearly don't count chapters.
    /// </summary>
    public static string? Missing(IEnumerable<(double? Volume, double? From, double? To)> chapters)
    {
        var list = chapters.Where(c => c.From != null).ToList();
        if (list.Count < 2 || StartsAgain(list, c => c.Volume, c => c.From)) return null;

        var have = new HashSet<int>();
        foreach (var (_, from, to) in list)
            for (var n = (int)Math.Floor(from!.Value); n <= (int)Math.Floor(to ?? from.Value) && have.Count < 20_000; n++) have.Add(n);

        var gaps = new List<(int From, int To)>();
        for (int n = have.Min(), last = have.Max(); n <= last; n++)
        {
            if (have.Contains(n)) continue;
            if (gaps.Count > 0 && gaps[^1].To == n - 1) gaps[^1] = (gaps[^1].From, n);
            else gaps.Add((n, n));
        }
        if (gaps.Count == 0 || gaps.Sum(g => g.To - g.From + 1) > have.Count) return null;

        var text = string.Join(", ", gaps.Take(6).Select(g => g.From == g.To ? $"{g.From}" : $"{g.From}–{g.To}"));
        return gaps.Count > 6 ? $"{text} and more" : text;
    }

    /// <summary>
    /// The chapter to read after (or before) one: a source can list the same chapter once per
    /// translation group, and going on should mean the next number, by the same group if it did it.
    /// Returns -1 at either end.
    /// </summary>
    public static int Step(IReadOnlyList<Models.MangaChapter> chapters, int index, int direction)
    {
        if (index < 0 || index >= chapters.Count) return -1;
        var current = chapters[index];
        var next = index + direction;
        while (InRange(next) && SameChapter(chapters[next], current)) next += direction;
        if (!InRange(next)) return -1;
        for (var i = next; InRange(i) && (i == next || SameChapter(chapters[i], chapters[next])); i += direction)
            if (chapters[i].ScanlationGroup == current.ScanlationGroup) return i;
        return next;

        bool InRange(int i) => i >= 0 && i < chapters.Count;
    }

    private static bool SameChapter(Models.MangaChapter a, Models.MangaChapter b) =>
        a.ChapterSort != null && a.ChapterSort == b.ChapterSort && a.Language == b.Language
        && (string.IsNullOrEmpty(a.Volume) || string.IsNullOrEmpty(b.Volume) || a.Volume == b.Volume);
}
