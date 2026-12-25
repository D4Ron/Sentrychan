using System.Net;
using System.Xml;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.News;
using Sentrychan.Tests.UiSmoke;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;
using Sentrychan.UI.Views.Dialogs;

namespace Sentrychan.Tests;

public sealed class NewsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sentrychan-news-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static readonly NewsSource Site = new("site", "The Site", NewsKind.Feed, "https://news.example.test/feed");
    private static readonly NewsSource Account = new("acc", "The Account", NewsKind.Account, "acc.example.test", NewsTopic.Manga);

    // ── Reading ────────────────────────────────────────────────────

    [Fact]
    public void A_feed_is_read_whatever_shape_its_pictures_and_dates_have()
    {
        var items = NewsReader.ReadFeed("""
            <?xml version="1.0"?><!DOCTYPE rss><rss xmlns:media="http://search.yahoo.com/mrss/" xmlns:content="http://purl.org/rss/1.0/modules/content/"><channel><title>x</title>
            <item><title>Lantern Harbor Anime Reveals &amp;amp; Trailer</title><link>https://news.example.test/a?utm_source=rss&amp;id=4</link><pubDate>Thu, 24 Dec 2020 05:01:01 EST</pubDate>
              <description>&lt;p&gt;It opens &lt;b&gt;in January&lt;/b&gt; .&lt;/p&gt; The post Lantern appeared first on The Site.</description><media:thumbnail>https://img.example.test/a.jpg</media:thumbnail></item>
            <item><title>The Paper Comet Manga Ends</title><link>https://news.example.test/b</link><media:thumbnail url="https://img.example.test/b.jpg"/></item>
            <item><title>Third</title><link>https://news.example.test/c</link><content:encoded><![CDATA[<img class="x" src="https://img.example.test/c.jpg"><script>bad()</script>Words]]></content:encoded></item>
            <item><title>Not a link</title><link>file:///C:/Windows/calc.exe</link></item></channel></rss>
            """, Site);
        Assert.Equal(3, items.Count);
        Assert.Equal(("Lantern Harbor Anime Reveals & Trailer", "https://news.example.test/a?id=4", "It opens in January."), (items[0].Title, items[0].Link, items[0].Text));
        Assert.Equal(new DateTime(2020, 12, 24, 10, 1, 1, DateTimeKind.Utc), items[0].At);
        Assert.Equal(["a", "b", "c"], items.Select(i => Path.GetFileNameWithoutExtension(i.Image)));
        Assert.Equal([NewsTopic.Anime, NewsTopic.Manga], items.Take(2).Select(i => i.Topic));
        Assert.Equal("Words", items[2].Text);
        Assert.Throws<XmlException>(() => NewsReader.ReadFeed("<html><body>Just a moment</body></html>", Site));
    }

    [Fact]
    public void Posts_come_with_their_picture_and_without_what_was_only_passed_on()
    {
        var post = Assert.Single(NewsReader.ReadPosts(Posts, Account));
        Assert.True(post.IsPost);
        Assert.Equal(("https://bsky.app/profile/acc.example.test/post/abc", "https://img.example.test/t.jpg", 2.0, 7, NewsTopic.Manga), (post.Link, post.Image, post.ImageShape!.Value, post.Likes, post.Topic));
    }

    private const string Posts = """
        {"feed":[{"post":{"uri":"at://did/app.bsky.feed.post/abc","author":{"handle":"acc.example.test","displayName":"The Account"},"record":{"text":"The Paper Comet ends in 3 chapters","createdAt":"2026-12-20T10:00:00Z"},"likeCount":7,
          "embed":{"images":[{"thumb":"https://img.example.test/t.jpg","aspectRatio":{"width":200,"height":100}}]}}},
         {"reason":{"by":{}},"post":{"uri":"at://did/app.bsky.feed.post/def","author":{"handle":"other.example.test"},"record":{"text":"Someone else's","createdAt":"2026-12-20T10:00:00Z"}}}]}
        """;

    [Theory]
    [InlineData("Lantern Harbor Season 2 Review", NewsTopic.Features)]
    [InlineData("Lantern Harbor Light Novel Gets TV Anime", NewsTopic.Anime)]
    [InlineData("New Light Novel by the Lantern Harbor Author", NewsTopic.Novels)]
    [InlineData("Lantern Harbor RPG Comes to Switch 2", NewsTopic.Games)]
    public void The_topic_is_what_the_headline_says(string title, NewsTopic topic) => Assert.Equal(topic, NewsReader.TopicOf(title, "", [], NewsTopic.Manga));

    [Fact]
    public void A_page_says_where_its_picture_and_feed_are()
    {
        Assert.Equal("https://img.example.test/p.jpg?a=1&b=2", NewsReader.PagePicture("""<meta content="https://img.example.test/p.jpg?a=1&amp;b=2" property="og:image">"""));
        Assert.Equal("https://blog.example.test/rss", NewsReader.PageFeed("""<link rel="alternate" type="application/rss+xml" href="/comments/feed"><link rel="alternate" type="application/rss+xml" href="/rss">""", new Uri("https://blog.example.test/x"))!.AbsoluteUri);
    }

    // ── Stories ────────────────────────────────────────────────────

    private static NewsItem Item(string source, string title, double hoursAgo = 1, string? image = null, NewsTopic topic = NewsTopic.Anime) => new()
    { Id = source + title, SourceId = source, Title = title, Link = "https://news.example.test/" + title.GetHashCode(), At = DateTime.UtcNow.AddHours(-hoursAgo), Image = image, ImageSought = true, Topic = topic, Text = "A few words about it, enough for the page to have something to show under the headline." };

    [Fact]
    public void The_same_news_from_several_sites_is_one_story()
    {
        var stories = NewsStories.Group(
        [
            Item("ann", "Lantern Harbor Anime Reveals 2nd Promo Video, January 9 Premiere", 5), Item("corner", "Lantern Harbor Season 1 Trailer Reveals January 9 Release Date", 4, "https://img.example.test/x.jpg"),
            Item("mal", "Lantern Harbor Casts Mina Sato", 3), Item("ann", "The Paper Comet Manga Ends in January", 2), Item("corner", "Harbor Tales Anime Casts Ken Ito", 2),
        ]);
        Assert.Equal(4, stories.Count);
        var trailer = Assert.Single(stories, s => s.Sources == 2);
        Assert.Equal("corner", trailer.Lead.SourceId); // the one with a picture
    }

    [Fact]
    public void Stories_about_the_library_are_noticed_but_never_private_ones()
    {
        var shows = new List<Series>
        {
            new() { Id = 1, MalId = 1, Title = "Kaijou no Tourou", AlternativeTitlesJson = "[\"Lantern Harbor\"]" }, new() { Id = 2, MalId = 2, Title = "Another" },
            new() { Id = 3, MalId = 3, Title = "Quiet Hours", IsCensored = true },
        };
        NewsStory Story(string title) => new(Item("ann", title), []);
        var everyone = new NewsInterests(shows, [new Manga { Title = "The Paper Comet" }]);
        Assert.Equal("Kaijou no Tourou", everyone.In(Story("Lantern Harbor Season 2 Announced"))?.Show?.Title);
        Assert.Equal("The Paper Comet", everyone.In(Story("“The Paper Comet” Ends"))?.Title?.Title);
        Assert.Null(everyone.In(Story("Another Trailer Is Out")));
        Assert.Null(everyone.In(Story("Quiet Hours Gets a Sequel")));
        Assert.NotNull(new NewsInterests(shows, [], includePrivate: true).In(Story("Quiet Hours Gets a Sequel")));
    }

    // ── The desk ───────────────────────────────────────────────────

    private sealed class Memory : IConfigService
    {
        public readonly Dictionary<string, string> Kept = [];
        public Task<T> GetValueAsync<T>(string key, T other, CancellationToken ct = default) => Task.FromResult(Kept.TryGetValue(key, out var v) ? (T)(object)v : other);
        public Task SetValueAsync<T>(string key, T value, CancellationToken ct = default) { Kept[key] = value!.ToString()!; return Task.CompletedTask; }
    }

    private sealed class Web(Func<string, string?> answer) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Asked) Asked.Add(url);
            return Task.FromResult(answer(url) is { } body ? new HttpResponseMessage { Content = new StringContent(body) } : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string Feed(params string[] titles) => "<rss><channel><title>Harbor Blog</title>" + string.Concat(titles.Select(t => $"<item><title>{t}</title><link>https://blog.example.test/{t.Replace(' ', '-')}</link></item>")) + "</channel></rss>";

    private NewsDesk Desk(Memory memory, Web web, NewsEdition? edition = null) => new(memory, NullLogger<NewsDesk>.Instance, edition, web, Path.Combine(_dir, (edition ?? NewsEdition.Everyone).File));

    [Fact]
    public async Task One_source_failing_doesnt_take_the_others_with_it_and_news_is_kept()
    {
        var memory = new Memory();
        var web = new Web(u => u.Contains("animecorner") ? Feed("Lantern Harbor Trailer") : u.Contains("bsky") ? Posts : null);
        var desk = Desk(memory, web);
        await desk.LoadAsync();
        await desk.RefreshAsync();
        Assert.Contains(desk.Items, i => i.Title == "Lantern Harbor Trailer");
        Assert.NotNull(desk.States.Single(s => s.Source.Id == "ann").Problem);
        Assert.Null(desk.States.Single(s => s.Source.Id == "corner").Problem);
        // One that starts off isn't asked.
        Assert.DoesNotContain(web.Asked, u => u.Contains("actor=crunchyroll.com"));

        await desk.SetOnAsync(desk.Source("corner")!, false);
        await desk.SetOnAsync(desk.Source("crposts")!, true);
        await desk.SetSavedAsync(desk.Items[0], true);
        var again = Desk(memory, new Web(_ => null));
        await again.LoadAsync();
        Assert.NotEmpty(again.Items);
        Assert.DoesNotContain(again.Items, i => i.SourceId == "corner");
        Assert.True(again.IsOn(again.Source("crposts")!));
        Assert.Single(again.Saved);
    }

    [Fact]
    public async Task Your_own_source_can_be_a_site_a_feed_or_an_account()
    {
        var memory = new Memory();
        var desk = Desk(memory, new Web(u => u switch
        {
            "https://blog.example.test/" => """<html><link rel="alternate" type="application/rss+xml" href="/rss"></html>""",
            "https://blog.example.test/rss" => Feed("Hello there"),
            "https://empty.example.test/" => "<html></html>",
            _ => u.Contains("actor=acc.example.test") ? Posts : null,
        }));
        await desk.LoadAsync();
        Assert.Equal("Harbor Blog", (await desk.AddAsync("blog.example.test")).Source?.Name);
        Assert.Contains("already", (await desk.AddAsync("https://blog.example.test/rss")).Message);
        Assert.Equal("The Account", (await desk.AddAsync("https://bsky.app/profile/acc.example.test")).Source?.Name);
        Assert.Null((await desk.AddAsync("https://empty.example.test")).Source);
        Assert.Contains("X doesn't", (await desk.AddAsync("https://x.com/someone")).Message);
        Assert.Contains("no Bluesky account", (await desk.AddAsync("@nobody")).Message);
        Assert.Equal(2, desk.Sources.Count(s => s.IsOwn));

        await desk.RemoveAsync(desk.Sources.First(s => s.IsOwn));
        Assert.DoesNotContain(desk.Items, i => i.Title == "Hello there");
    }

    [Fact]
    public async Task The_private_edition_has_its_own_sources_and_leaves_nothing_readable()
    {
        Assert.Empty(NewsSources.Known.Select(s => s.Address).Intersect(NewsSources.Private.Select(s => s.Address)));
        var memory = new Memory();
        var desk = Desk(memory, new Web(u => u.Contains("mangagamer") ? Feed("A quiet release", "A loli thing") : null), NewsEdition.Private);
        await desk.LoadAsync();
        await desk.RefreshAsync();
        Assert.Equal("A quiet release", Assert.Single(desk.Items).Title);
        await desk.SetSavedAsync(desk.Items[0], true);
        Assert.All(memory.Kept, k => Assert.StartsWith("enc:", k.Value));
        Assert.DoesNotContain("quiet", await File.ReadAllTextAsync(Path.Combine(_dir, NewsEdition.Private.File)));

        var again = Desk(memory, new Web(_ => null), NewsEdition.Private);
        await again.LoadAsync();
        Assert.Single(again.Items);
        Assert.Single(again.Saved);
    }

    // ── The page ───────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task The_page_ranks_filters_and_doesnt_move_under_a_reader()
    {
        var titles = new List<string> { "Lantern Harbor Season 2 Announced for April", "Clockwork Orchard Manga Ends After Nine Years", "Midnight Ferry Club Light Novel Gets English Release" };
        var web = new Web(u => u.Contains("animecorner") ? Feed([.. titles]) : u.Contains("herald") ? Feed("Lantern Harbor Season 2 Announced for April 2027", "Why the Paper Comet Still Matters") : u.Contains("mogura") ? Posts.Replace("2026-12-20T10:00:00Z", DateTime.UtcNow.AddHours(-3).ToString("O")) : null);
        var desk = Desk(new Memory(), web);
        var page = new NewsViewModel(desk, () => Task.FromResult(new NewsInterests([new Series { MalId = 1, Title = "Clockwork Orchard" }], [])));
        var window = new Window { Width = 1240, Height = 900, Content = new NewsView { DataContext = page } };
        window.Show();
        await page.OpenAsync();
        Settle();

        Assert.Equal(5, page.Cards.Count);
        Assert.True(page.Cards[0].IsLead);
        Assert.Equal("Clockwork Orchard", page.Yours.Single().Interest?.Name);
        Assert.Equal(2, page.Talked.Single().Story.Sources);
        Capture(window, "news");

        page.Tab = page.Tabs.Single(t => t.Name == "Posts");
        Assert.True(Assert.Single(page.Cards).IsPost);
        page.Tab = page.Tabs.Single(t => t.Name == "Manga and novels");
        Assert.Equal(3, page.Cards.Count);
        await page.SetSavedAsync(page.Cards[0].Item, true);
        page.Tab = page.Tabs.Single(t => t.Name == "Saved");
        Assert.Single(page.Cards);
        page.Tab = page.Tabs[0];
        page.Find = "ferry english";
        Assert.Single(page.Cards);
        page.Find = "nothing at all";
        Assert.True(page.IsEmpty);
        page.Find = "";

        // News that comes in while someone reads further down waits for them.
        page.IsAtTop = false;
        titles.Add("Something Entirely Different Happens");
        await page.RefreshAsync();
        Assert.Equal((5, "1 new story"), (page.Cards.Count, page.Waiting));
        page.ShowNewCommand.Execute().Subscribe();
        Assert.Equal(6, page.Cards.Count);

        var dialog = new NewsSourcesDialog(page);
        dialog.Show();
        Assert.Equal(NewsSources.Known.Count, page.Sources.Count);
        Capture(dialog.Host(), "news-sources");
        dialog.Close();
        window.Close();
    }

    private static void Settle() { for (var i = 0; i < 8; i++) Dispatcher.UIThread.RunJobs(); }

    private static void Capture(TopLevel window, string name)
    {
        Settle();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, name + ".png"));
    }
}
