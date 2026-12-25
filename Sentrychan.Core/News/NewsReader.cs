using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Sentrychan.Core.News;

/// <summary>Turns what a source answers with into news. No network here, so it can be tested with written-out answers.</summary>
public static partial class NewsReader
{
    /// <summary>An RSS or Atom feed. Throws <see cref="XmlException"/> when it isn't one.</summary>
    public static List<NewsItem> ReadFeed(string xml, NewsSource source)
    {
        // A feed has no business defining entities, and one that does could expand without end.
        using var reader = XmlReader.Create(new StringReader(xml.TrimStart('\uFEFF', ' ', '\n', '\r')), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var root = XDocument.Load(reader).Root!;
        if (root.Name.LocalName is not ("rss" or "feed" or "RDF")) throw new XmlException("It isn't a feed.");

        var items = new List<NewsItem>();
        foreach (var e in root.Descendants().Where(e => e.Name.LocalName is "item" or "entry"))
        {
            string? Field(params string[] names) => names.Select(n => e.Elements().FirstOrDefault(x => x.Name.LocalName == n)?.Value.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
            var link = Field("link") ?? e.Elements().Where(x => x.Name.LocalName == "link" && (string?)x.Attribute("rel") is null or "alternate").Select(x => (string?)x.Attribute("href")).FirstOrDefault(h => !string.IsNullOrEmpty(h));
            var title = Plain(Field("title"));
            if (title.Length == 0 || !IsWeb(link)) continue;
            var body = Field("encoded", "content");
            var categories = e.Elements().Where(x => x.Name.LocalName == "category").Select(c => c.Value.Trim().Length > 0 ? c.Value.Trim() : (string?)c.Attribute("term") ?? "").ToList();
            items.Add(new NewsItem
            {
                Id = WithoutTracking(link!), SourceId = source.Id, Title = title, Link = WithoutTracking(link!),
                Text = Summary(Field("description", "summary") ?? body, title),
                At = When(Field("pubDate", "published", "updated", "date")) ?? DateTime.UtcNow,
                Topic = TopicOf(title, link!, categories, source.Topic),
                Image = Picture(e, body ?? Field("description")),
            });
        }
        return items;
    }

    /// <summary>A Bluesky account's posts, as <c>app.bsky.feed.getAuthorFeed</c> gives them. What it only passed on is left out.</summary>
    public static List<NewsItem> ReadPosts(string json, NewsSource source)
    {
        var items = new List<NewsItem>();
        foreach (var entry in JsonNode.Parse(json)?["feed"]?.AsArray() ?? [])
        {
            if (entry?["reason"] != null || entry?["post"] is not { } post) continue;
            var text = (post["record"]?["text"]?.GetValue<string>() ?? "").Trim();
            var handle = post["author"]?["handle"]?.GetValue<string>();
            var id = post["uri"]?.GetValue<string>()?.Split('/')[^1];
            if (text.Length == 0 || handle == null || id == null) continue;

            var embed = post["embed"];
            if (embed?["media"] is { } media) embed = media;
            var image = embed?["images"]?.AsArray().FirstOrDefault();
            var picture = image?["thumb"]?.GetValue<string>() ?? embed?["thumbnail"]?.GetValue<string>() ?? embed?["external"]?["thumb"]?.GetValue<string>();
            var shape = image?["aspectRatio"] ?? embed?["aspectRatio"];
            var link = $"https://bsky.app/profile/{handle}/post/{id}";
            items.Add(new NewsItem
            {
                Id = link, SourceId = source.Id, Link = link, Text = text,
                At = When(post["record"]?["createdAt"]?.GetValue<string>()) ?? DateTime.UtcNow,
                Topic = TopicOf(text, "", [], source.Topic),
                Image = IsWeb(picture) ? picture : null,
                ImageShape = shape?["width"]?.GetValue<double>() is > 0 and var w && shape["height"]?.GetValue<double>() is > 0 and var h ? w / h : null,
                ImageSought = true,
                Avatar = post["author"]?["avatar"]?.GetValue<string>() is { } face && IsWeb(face) ? face.Replace("/img/avatar/", "/img/avatar_thumbnail/") : null,
                Likes = post["likeCount"]?.GetValue<int>() ?? 0,
            });
        }
        return items;
    }

    /// <summary>The picture a page offers for links to it.</summary>
    public static string? PagePicture(string html) =>
        MetaImage().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : m.Groups[2].Value)).FirstOrDefault(IsWeb);

    /// <summary>The feed a web page says it has.</summary>
    public static Uri? PageFeed(string html, Uri page)
    {
        foreach (Match tag in LinkTag().Matches(html))
        {
            if (!tag.Value.Contains("alternate", StringComparison.OrdinalIgnoreCase) || !FeedType().IsMatch(tag.Value)) continue;
            var address = Href().Match(tag.Value) is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : "";
            // A blog lists its comments as a feed too, usually second.
            if (!address.Contains("comments", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(page, address, out var feed) && IsWeb(feed.AbsoluteUri)) return feed;
        }
        return null;
    }

    internal static bool IsWeb(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri!.Host.Length > 0;

    /// <summary>What it's about: what the source filed it under, else what the headline says.</summary>
    internal static NewsTopic TopicOf(string title, string link, IReadOnlyList<string> categories, NewsTopic otherwise)
    {
        bool Filed(string word) => categories.Any(c => c.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (ReadWord().IsMatch(title) || FeaturePath().IsMatch(link) || categories.Any(c => FeatureShelf().IsMatch(c))) return NewsTopic.Features;
        if (NovelWord().IsMatch(title) && !AnimeWord().IsMatch(title)) return NewsTopic.Novels;
        if (AnimeWord().IsMatch(title)) return NewsTopic.Anime;
        if (MangaWord().IsMatch(title)) return NewsTopic.Manga;
        if (GameWord().IsMatch(title)) return NewsTopic.Games;
        if (categories.Contains("Manga", StringComparer.OrdinalIgnoreCase) || Filed("Manga News")) return NewsTopic.Manga;
        if (categories.Contains("Novels", StringComparer.OrdinalIgnoreCase)) return NewsTopic.Novels;
        if (categories.Contains("Games", StringComparer.OrdinalIgnoreCase)) return NewsTopic.Games;
        return Filed("Anime") ? NewsTopic.Anime : otherwise;
    }

    private static string? Picture(XElement item, string? html)
    {
        foreach (var e in item.Descendants())
        {
            var name = e.Name.LocalName;
            if (name is "thumbnail" or "content" && e.Name.NamespaceName.Contains("mrss", StringComparison.OrdinalIgnoreCase) || name == "thumbnail")
            {
                // Some put the address in the element instead of its attribute.
                var address = (string?)e.Attribute("url") ?? e.Value.Trim();
                if (IsWeb(address) && (string?)e.Attribute("medium") is null or "image") return address;
            }
            else if (name == "enclosure" && ((string?)e.Attribute("type"))?.StartsWith("image", StringComparison.OrdinalIgnoreCase) == true && IsWeb((string?)e.Attribute("url")))
                return (string?)e.Attribute("url");
        }
        return html == null ? null : ImageTag().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).FirstOrDefault(a => IsWeb(a) && !a.Contains("pixel", StringComparison.OrdinalIgnoreCase));
    }

    internal static string Plain(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = Tag().Replace(html, " ");
        // Some feeds escape twice.
        text = WebUtility.HtmlDecode(WebUtility.HtmlDecode(text));
        return SpaceBeforeMark().Replace(Spaces().Replace(Tag().Replace(text, " "), " "), "$1").Trim();
    }

    private static string Summary(string? html, string title)
    {
        var text = AppearedFirst().Replace(Plain(html), "").Trim();
        if (string.Equals(text, title, StringComparison.OrdinalIgnoreCase)) return "";
        return text.Length <= 600 ? text : text[..text.LastIndexOf(' ', 600)] + "…";
    }

    private static DateTime? When(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        // "EST" and the like aren't understood; the offset they stand for is.
        text = NamedZone().Replace(text, m => m.Value switch { "EST" => "-0500", "EDT" => "-0400", "PST" => "-0800", "PDT" => "-0700", _ => "+0000" });
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            // One from the future would sit on top of the page until then.
            ? (at > DateTimeOffset.UtcNow ? DateTime.UtcNow : at.UtcDateTime) : null;
    }

    private static string WithoutTracking(string link)
    {
        var cut = Tracking().Replace(link, "");
        return cut.Contains('?') ? cut : cut.Contains('&') ? cut[..cut.IndexOf('&')] : cut;
    }

    [GeneratedRegex(@"<(script|style)\b.*?</\1>|<[^>]+>", RegexOptions.Singleline | RegexOptions.IgnoreCase)] private static partial Regex Tag();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\s+([,.;:!?)])")] private static partial Regex SpaceBeforeMark();
    [GeneratedRegex(@"\[…\].*$|\[\.\.\.\].*$|The post .{1,300} appeared first on .*$|Read (more|on) .{0,40}$", RegexOptions.Singleline | RegexOptions.IgnoreCase)] private static partial Regex AppearedFirst();
    [GeneratedRegex(@"\b(EST|EDT|PST|PDT|GMT|UTC|UT)\b")] private static partial Regex NamedZone();
    [GeneratedRegex(@"(?<=[?&])(utm_\w+|_location)=[^&]*&?|[?&]$", RegexOptions.IgnoreCase)] private static partial Regex Tracking();
    [GeneratedRegex(@"<img\b[^>]*?\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)] private static partial Regex ImageTag();
    [GeneratedRegex(@"<meta\b[^>]*?(?:(?:property|name)\s*=\s*[""'](?:og:image(?::secure_url)?|twitter:image)[""'][^>]*?\bcontent\s*=\s*[""']([^""']+)[""']|\bcontent\s*=\s*[""']([^""']+)[""'][^>]*?(?:property|name)\s*=\s*[""'](?:og:image|twitter:image)[""'])", RegexOptions.IgnoreCase)] private static partial Regex MetaImage();
    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex LinkTag();
    [GeneratedRegex(@"application/(rss|atom)\+xml", RegexOptions.IgnoreCase)] private static partial Regex FeedType();
    [GeneratedRegex(@"\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)] private static partial Regex Href();

    [GeneratedRegex(@"\b(reviews?|interview(ed|s)?|ranking|ranked|most anticipated|guide|quiz|poll|recap|top \d+)\b|^(why|how) ", RegexOptions.IgnoreCase)] private static partial Regex ReadWord();
    [GeneratedRegex(@"/(review|feature|column|interview|interest|seasonal|answerman|this-week-in)s?[/-]", RegexOptions.IgnoreCase)] private static partial Regex FeaturePath();
    [GeneratedRegex(@"^(reviews?|(anime|manga|film|light novel) review|features?|daily feature|interviews?.*|columns?|guides?|rankings|quizzes|blog)$", RegexOptions.IgnoreCase)] private static partial Regex FeatureShelf();
    [GeneratedRegex(@"\b((light |web )?novels?|audiobooks?)\b", RegexOptions.IgnoreCase)] private static partial Regex NovelWord();
    [GeneratedRegex(@"\b(anime|animated|episodes?|season \d|season|dub(bed)?|tv|film|movie|ova|crunchyroll|netflix)\b", RegexOptions.IgnoreCase)] private static partial Regex AnimeWord();
    [GeneratedRegex(@"\b(manga|manhwa|webtoon|mangaka|chapters?|serializ\w+|one-shot|volumes?)\b", RegexOptions.IgnoreCase)] private static partial Regex MangaWord();
    [GeneratedRegex(@"\b(games?|playstation|ps5|switch 2|steam|rpg)\b", RegexOptions.IgnoreCase)] private static partial Regex GameWord();
}
