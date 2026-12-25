using System.Globalization;
using System.Text;
using System.Text.Json;
using Sentrychan.Core.Library;
using Sentrychan.Core.Models;

namespace Sentrychan.Core.News;

/// <summary>
/// One entry per piece of news. An announcement is on every site within the hour; listed one by one they
/// were half the page, while how many report it is the best sign that it matters.
/// </summary>
public static class NewsStories
{
    private static readonly TimeSpan Apart = TimeSpan.FromHours(40);

    public static List<NewsStory> Group(IEnumerable<NewsItem> items)
    {
        var groups = new List<(List<NewsItem> Items, List<Gist> Gists)>();
        foreach (var item in items.OrderBy(i => i.At))
        {
            var gist = Gist.Of(item.Headline);
            var home = groups.LastOrDefault(g => item.At - g.Items[0].At < Apart
                                                 && g.Items.All(i => i.SourceId != item.SourceId) && g.Gists.Any(o => o.IsSame(gist)));
            if (home.Items == null) groups.Add(([item], [gist]));
            else { home.Items.Add(item); home.Gists.Add(gist); }
        }
        return groups.Select(g =>
        {
            // An article says more than a post, and one with a picture is nicer to look at.
            var lead = g.Items.OrderBy(i => i.IsPost).ThenBy(i => i.Image == null).ThenBy(i => i.At).First();
            return new NewsStory(lead, g.Items.Where(i => i != lead).ToList());
        }).OrderByDescending(s => s.At).ToList();
    }

    /// <summary>What a headline is about (the names in it) and what happened (trailer, cast, ending…).</summary>
    internal sealed record Gist(HashSet<string> Names, HashSet<string> Events)
    {
        public static Gist Of(string headline)
        {
            var (names, events) = (new HashSet<string>(), new HashSet<string>());
            foreach (var word in Words(headline))
            {
                if (Happening.TryGetValue(word, out var what)) { if (what.Length > 0) events.Add(what); }
                else if (word.Length > 1 || char.IsDigit(word[0])) names.Add(word);
            }
            return new(names, events);
        }

        public bool IsSame(Gist other)
        {
            if (Events.Count > 0 && other.Events.Count > 0 && !Events.Overlaps(other.Events)) return false;
            var shared = Names.Count(other.Names.Contains);
            if (shared < 2) return false;
            return shared >= 0.7 * Math.Min(Names.Count, other.Names.Count) && shared >= 0.4 * Names.Union(other.Names).Count();
        }
    }

    // Words every headline is made of. Those that say what happened are kept apart, so a show's trailer and
    // its ending on the same day stay two stories.
    private static readonly Dictionary<string, string> Happening = Build();

    private static Dictionary<string, string> Build()
    {
        var words = new Dictionary<string, string>();
        void Add(string what, string list) { foreach (var w in list.Split(' ')) words[w] = what; }
        Add("", "the a an and or of to in on for with by at from as is are its it his her their this that new more after before during into about over under up out will be has have " +
                "anime manga tv series light novel original official officially latest first next year day date dates reveals revealed reveal unveils unveiled shares shared gets get " +
                "confirms confirmed launches launched posts posted s us english japanese japan");
        Add("promo", "trailer trailers teaser visual visuals video videos pv promo previews preview streams streaming key art illustration poster clip");
        Add("cast", "cast casts voice actor actors actress seiyuu staff joins stars");
        Add("song", "song songs theme opening ending single performs music");
        Add("end", "ends ended ending concludes concluded final finale finishes cancelled");
        Add("announce", "announces announced announcement adaptation greenlit sequel season returns inspires premiere premieres debuts debut release releases");
        Add("review", "review reviews");
        return words;
    }

    internal static IEnumerable<string> Words(string text) => Plain(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Lower case, no accents, anything that isn't a letter or digit a space.</summary>
    internal static string Plain(string text)
    {
        var line = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’') continue;
            line.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return line.ToString();
    }
}

/// <summary>A show or a title of the user's, to notice in the news.</summary>
public sealed record NewsInterest(string Name, Series? Show, Manga? Title);

/// <summary>Finds the library's shows and titles in headlines.</summary>
public sealed class NewsInterests
{
    private readonly List<(string Name, NewsInterest Of)> _names = [];

    public NewsInterests(IEnumerable<Series> shows, IEnumerable<Manga> titles, bool includePrivate = false)
    {
        foreach (var show in ShowLibrary.Group(shows.Where(s => includePrivate || !s.IsCensored)))
        {
            var interest = new NewsInterest(show.Title, show.Lead(), null);
            foreach (var row in show.Seasons)
                foreach (var name in new[] { row.Title, row.OriginalTitle }.Concat(Others(row.AlternativeTitlesJson)))
                    Add(LibraryShows.ShowTitle(name), interest);
        }
        foreach (var title in titles.Where(t => includePrivate || !t.IsCensored)) Add(title.Title, new NewsInterest(title.Title, null, title));
        // "Show: The Movie" before "Show", so the closest one is named.
        _names.Sort((a, b) => b.Name.Length.CompareTo(a.Name.Length));
    }

    private static readonly HashSet<string> Everyday = ["another", "monster", "orange", "working", "hunter", "gamers", "colorful", "memories", "trigger", "summer", "winter", "restaurant", "gallery"];

    private void Add(string name, NewsInterest interest)
    {
        name = string.Join(' ', NewsStories.Words(name));
        // A short single word ("Given") or an everyday one is in too many headlines that mean something else.
        if (name.Length < (name.Contains(' ') ? 5 : 6) || Everyday.Contains(name) || _names.Any(n => n.Name == name)) return;
        _names.Add((name, interest));
    }

    private static List<string> Others(string json)
    {
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    public NewsInterest? In(NewsStory story)
    {
        foreach (var item in story.All)
        {
            var text = $" {string.Join(' ', NewsStories.Words(item.Headline))} ";
            foreach (var (name, of) in _names)
                if (text.Contains($" {name} ")) return of;
        }
        return null;
    }
}
