namespace Sentrychan.Core.News;

public enum NewsKind
{
    /// <summary>A news site's RSS or Atom feed.</summary>
    Feed,
    /// <summary>A public Bluesky account: short posts, usually with a picture.</summary>
    Account,
}

public enum NewsTopic { Anime, Manga, Novels, Games, Features }

/// <summary>Somewhere news comes from.</summary>
/// <param name="Address">The feed's address, or the account's handle.</param>
/// <param name="Topic">What it's about when a story doesn't say.</param>
public sealed record NewsSource(string Id, string Name, NewsKind Kind, string Address, NewsTopic Topic = NewsTopic.Anime,
    string About = "", bool StartsOff = false, bool IsOwn = false);

/// <summary>One article or post, as its source gave it.</summary>
public sealed record NewsItem
{
    public required string Id { get; init; }
    public required string SourceId { get; init; }
    /// <summary>Empty for a post: it has only a text.</summary>
    public string Title { get; init; } = "";
    public string Text { get; init; } = "";
    public required string Link { get; init; }
    public DateTime At { get; init; }
    public NewsTopic Topic { get; init; }
    public string? Image { get; init; }
    /// <summary>Width over height, when the source says.</summary>
    public double? ImageShape { get; init; }
    /// <summary>The article's own page was asked for a picture; without one it isn't asked again.</summary>
    public bool ImageSought { get; init; }
    public string? Avatar { get; init; }
    public int Likes { get; init; }
    public bool IsPost => Title.Length == 0;
    public string Headline => IsPost ? Text : Title;
}

/// <summary>A piece of news and everyone who reported it.</summary>
/// <param name="Lead">The one shown: the first with a picture, else the first.</param>
public sealed record NewsStory(NewsItem Lead, IReadOnlyList<NewsItem> Others)
{
    public IEnumerable<NewsItem> All => Others.Prepend(Lead);
    /// <summary>When it first came up.</summary>
    public DateTime At => All.Min(i => i.At);
    public int Sources => All.Select(i => i.SourceId).Distinct().Count();
}

/// <summary>A set of news with its own sources, settings and saved items. The page is the same for each.</summary>
/// <param name="Prefix">Starts the names of its settings.</param>
/// <param name="IsPrivate">For secret mode: whatever is kept of it on disk is encrypted.</param>
public sealed record NewsEdition(string Prefix, string File, IReadOnlyList<NewsSource> Known, bool IsPrivate = false)
{
    public static readonly NewsEdition Everyone = new("News", "news.json", NewsSources.Known);
    public static readonly NewsEdition Private = new("News2", "news2.dat", NewsSources.Private, IsPrivate: true);
}

public static class NewsSources
{
    /// <summary>
    /// Secret mode's own: publishers of adult manga and visual novels, and people who write about them.
    /// Still news only.
    /// </summary>
    public static readonly IReadOnlyList<NewsSource> Private =
    [
        new("jlist", "J-List Blog", NewsKind.Feed, "https://blog.jlist.com/feed/", About: "Adult anime, games and Japan, written daily"),
        new("vnnews", "Visual Novel News", NewsKind.Account, "visualnovelnews.bsky.social", NewsTopic.Games, "Visual novel releases and translations"),
        new("nook", "NookGaming", NewsKind.Feed, "https://www.nookgaming.com/feed/", NewsTopic.Games, "Visual novel news and reviews"),
        new("mangagamer", "MangaGamer", NewsKind.Feed, "https://blog.mangagamer.org/feed/", NewsTopic.Games, "The publisher's blog"),
        new("jast", "JAST", NewsKind.Account, "jastusa.bsky.social", NewsTopic.Games, "The publisher's own posts"),
        new("shiravune", "Shiravune", NewsKind.Feed, "https://shiravune.com/feed/", NewsTopic.Games, "New visual novels in English"),
        new("fakku", "FAKKU", NewsKind.Account, "fakku.net", NewsTopic.Manga, "The publisher's own posts"),
        new("irodori", "Irodori Comics", NewsKind.Account, "irodoricomics.com", NewsTopic.Manga, "Doujin officially in English"),
        new("j18", "J18 Publishing", NewsKind.Account, "j18publishing.bsky.social", NewsTopic.Manga, "Jokes as much as news", StartsOff: true),
        new("nutaku", "Nutaku", NewsKind.Account, "nutaku.net", NewsTopic.Games, "Browser and phone games", StartsOff: true),
    ];

    /// <summary>
    /// The sources the app knows. News sites and publishers' own accounts only: nothing here offers
    /// anything to watch, read or download.
    /// </summary>
    public static readonly IReadOnlyList<NewsSource> Known =
    [
        new("ann", "Anime News Network", NewsKind.Feed, "https://www.animenewsnetwork.com/all/rss.xml", About: "The widest coverage, with reviews and columns"),
        new("mal", "MyAnimeList News", NewsKind.Feed, "https://myanimelist.net/rss/news.xml", About: "Announcements, and manga that start or end"),
        new("crunchyroll", "Crunchyroll News", NewsKind.Feed, "https://cr-news-api-service.prd.crunchyrollsvc.com/v1/en-US/rss", About: "Trailers, visuals and release dates"),
        new("corner", "Anime Corner", NewsKind.Feed, "https://animecorner.me/feed/", About: "Quick news, and weekly rankings"),
        new("anitrendz", "AniTrendz", NewsKind.Feed, "https://anitrendz.net/news/feed/", About: "News, and what people vote for"),
        new("mogura", "Manga Mogura", NewsKind.Account, "mangamogura.bsky.social", NewsTopic.Manga, "Manga news, in posts. Quieter here than on X"),
        new("viz", "VIZ Media", NewsKind.Account, "viz.com", NewsTopic.Manga, "The publisher's own posts"),
        new("yen", "Yen Press", NewsKind.Account, "yenpress.com", NewsTopic.Novels, "Manga and light novels coming out in English"),
        new("sevenseas", "Seven Seas", NewsKind.Account, "sevenseasentertainment.com", NewsTopic.Novels, "Manga, light novels and audiobooks", StartsOff: true),
        new("animeuk", "Anime UK News", NewsKind.Feed, "https://animeuknews.net/feed/", NewsTopic.Features, "Reviews of anime and manga"),
        new("herald", "Anime Herald", NewsKind.Feed, "https://www.animeherald.com/feed/", NewsTopic.Features, "Long reads and interviews"),
        new("crposts", "Crunchyroll on Bluesky", NewsKind.Account, "crunchyroll.com", About: "Clips and jokes more than news", StartsOff: true),
    ];
}
