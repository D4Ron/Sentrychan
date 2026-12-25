using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Extensions.Logging;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Services;

namespace Sentrychan.Core.News;

/// <summary>How a source did the last time it was asked.</summary>
public sealed record NewsSourceState(NewsSource Source, bool IsOn, string? Problem);

/// <summary>Everyone's news and secret mode's, each with a desk of its own.</summary>
public sealed class NewsDesks(IConfigService config, ILogger<NewsDesk> log)
{
    private readonly Lazy<NewsDesk> _everyone = new(() => new NewsDesk(config, log)), _private = new(() => new NewsDesk(config, log, NewsEdition.Private));
    public NewsDesk For(bool secretMode) => (secretMode ? _private : _everyone).Value;
}

/// <summary>
/// Collects the news. Only when the News page asks: nothing is fetched in the background. What came is
/// kept, so the page opens on it at once and a source that lists only its last twenty builds up a past.
/// </summary>
public sealed partial class NewsDesk
{
    private string OffKey => Edition.Prefix + ".Off";
    private string OnKey => Edition.Prefix + ".On";
    private string OwnKey => Edition.Prefix + ".Own";
    private string SavedKey => Edition.Prefix + ".Saved";
    private string SeenKey => Edition.Prefix + ".SeenAt";
    private const string Posts = "https://public.api.bsky.app/xrpc/app.bsky.feed.getAuthorFeed?filter=posts_no_replies&limit=30&actor=";
    private const int KeptPerSource = 60, MaxBytes = 4 * 1024 * 1024, PageHead = 300 * 1024;
    private static readonly TimeSpan Kept = TimeSpan.FromDays(21);

    private readonly IConfigService _config;
    private readonly ILogger<NewsDesk> _log;
    private readonly HttpClient _http;
    private readonly string _file;
    private readonly SemaphoreSlim _pages = new(4, 4);
    private readonly object _gate = new();
    private Dictionary<string, NewsItem> _items = [];
    private readonly Dictionary<string, string> _problems = [];
    private List<NewsSource> _own = [];
    private HashSet<string> _off = [];
    private Dictionary<string, NewsItem> _saved = [];
    private bool _loaded;

    public NewsEdition Edition { get; }

    public NewsDesk(IConfigService config, ILogger<NewsDesk> log, NewsEdition? edition = null, HttpMessageHandler? handler = null, string? file = null)
    {
        Edition = edition ?? NewsEdition.Everyone;
        (_config, _log, _file) = (config, log, file ?? AppPaths.Combine(Edition.File));
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Sentrychan/1.0");
    }

    public DateTime FetchedAt { get; private set; }
    /// <summary>When the page was last looked at, for "new since then".</summary>
    public DateTime SeenAt { get; private set; }

    public async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        _own = Read<List<NewsSource>>(await RecallAsync(OwnKey)) ?? [];
        // What was switched by hand; a source added to the app later follows its own default.
        var (off, on) = (Read<HashSet<string>>(await RecallAsync(OffKey)) ?? [], Read<HashSet<string>>(await RecallAsync(OnKey)) ?? []);
        _off = [.. off, .. Edition.Known.Where(s => s.StartsOff && !on.Contains(s.Id)).Select(s => s.Id)];
        _saved = (Read<List<NewsItem>>(await RecallAsync(SavedKey)) ?? []).ToDictionary(i => i.Id);
        SeenAt = DateTime.TryParse(await RecallAsync(SeenKey), null, System.Globalization.DateTimeStyles.RoundtripKind, out var seen) ? seen : DateTime.MinValue;
        try
        {
            if (File.Exists(_file) && Read<List<NewsItem>>(Open(await File.ReadAllTextAsync(_file))) is { } items)
            {
                lock (_gate) _items = items.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
                FetchedAt = File.GetLastWriteTimeUtc(_file);
            }
        }
        catch (IOException ex) { _log.LogWarning("[News] couldn't read what was kept: {Message}", ex.Message); }
    }

    private async Task<string> RecallAsync(string key) => Open(await _config.GetValueAsync(key, ""));

    private async Task KeepAsync(string key, string value)
    {
        if (Close(value) is { } kept) await _config.SetValueAsync(key, kept);
    }

    private string Open(string kept)
    {
        if (!Edition.IsPrivate) return kept;
        try { return SecretProtector.IsProtected(kept) ? SecretProtector.Unprotect(kept) : ""; }
        catch (Exception ex) { _log.LogWarning("[News] couldn't open what was kept: {Message}", ex.Message); return ""; }
    }

    /// <summary>What may be written to disk: nothing at all when it's private and can't be encrypted here.</summary>
    private string? Close(string value)
    {
        if (!Edition.IsPrivate) return value;
        try { return SecretProtector.Protect(value) is var kept && SecretProtector.IsProtected(kept) ? kept : null; }
        catch (Exception ex) { _log.LogWarning("[News] can't be kept: {Message}", ex.Message); return null; }
    }

    private static T? Read<T>(string json) where T : class
    {
        try { return json.Length == 0 ? null : JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }

    // ── Sources ────────────────────────────────────────────────────

    public IReadOnlyList<NewsSource> Sources => [.. Edition.Known, .. _own];
    public NewsSource? Source(string id) => Sources.FirstOrDefault(s => s.Id == id);
    public bool IsOn(NewsSource source) => !_off.Contains(source.Id);
    public List<NewsSourceState> States { get { lock (_gate) return Sources.Select(s => new NewsSourceState(s, IsOn(s), _problems.GetValueOrDefault(s.Id))).ToList(); } }

    public async Task SetOnAsync(NewsSource source, bool on)
    {
        if (on) _off.Remove(source.Id); else _off.Add(source.Id);
        await KeepAsync(OffKey, JsonSerializer.Serialize(_off.Where(id => Source(id) is { StartsOff: false })));
        await KeepAsync(OnKey, JsonSerializer.Serialize(Edition.Known.Where(s => s.StartsOff && IsOn(s)).Select(s => s.Id)));
    }

    public async Task RemoveAsync(NewsSource source)
    {
        if (!_own.RemoveAll(s => s.Id == source.Id).Equals(1)) return;
        lock (_gate) foreach (var id in _items.Values.Where(i => i.SourceId == source.Id).Select(i => i.Id).ToList()) _items.Remove(id);
        await KeepAsync(OwnKey, JsonSerializer.Serialize(_own));
        await SaveAsync();
    }

    /// <summary>
    /// Adds what someone pasted: a feed, a site that has one, or a Bluesky account. The answer says what
    /// was added, or what's wrong with it.
    /// </summary>
    public async Task<(NewsSource? Source, string Message)> AddAsync(string text, CancellationToken ct = default)
    {
        text = text.Trim().Trim('<', '>', '"');
        if (text.Length == 0) return (null, "Paste a site's address, a feed, or a Bluesky name.");
        if (OnX().IsMatch(text))
            return (null, "X doesn't let other apps read its posts for free. Many accounts post on Bluesky too: try the name there.");

        NewsSource source;
        List<NewsItem> items;
        try
        {
            if (Handle(text) is { } handle) (source, items) = await AccountAsync(handle, ct);
            else (source, items) = await SiteAsync(text.Contains("://") ? text : "https://" + text, ct);
        }
        catch (NewsProblem ex) { return (null, ex.Message); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException or UriFormatException)
        {
            return (null, "It isn't answering. Check the address, or try again later.");
        }

        if (Sources.FirstOrDefault(s => s.Kind == source.Kind && string.Equals(s.Address.TrimEnd('/'), source.Address.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) is { } have)
        {
            await SetOnAsync(have, true);
            Take(have, items.Select(i => i with { SourceId = have.Id }));
            return (have, $"{have.Name} was in the list already. It's on.");
        }
        _own.Add(source);
        await KeepAsync(OwnKey, JsonSerializer.Serialize(_own));
        Take(source, items);
        await SaveAsync();
        return (source, items.Count > 0 ? $"{source.Name} is added." : $"{source.Name} is added. It has nothing to show yet.");
    }

    private static string? Handle(string text)
    {
        if (ProfileLink().Match(text) is { Success: true } link) return link.Groups[1].Value;
        if (text.StartsWith('@')) return text[1..] is var name && name.Contains('.') ? name : name + ".bsky.social";
        return text.EndsWith(".bsky.social", StringComparison.OrdinalIgnoreCase) && !text.Contains('/') ? text : null;
    }

    private async Task<(NewsSource, List<NewsItem>)> AccountAsync(string handle, CancellationToken ct)
    {
        var json = await _http.GetAsync(Posts + Uri.EscapeDataString(handle), ct) is { IsSuccessStatusCode: true } answer
            ? await answer.Content.ReadAsStringAsync(ct) : throw new NewsProblem($"There's no Bluesky account called {handle}.");
        var source = new NewsSource("own:" + handle.ToLowerInvariant(), handle, NewsKind.Account, handle, About: "Added by you", IsOwn: true);
        var name = System.Text.Json.Nodes.JsonNode.Parse(json)?["feed"]?.AsArray().Select(e => e?["post"]?["author"])
            .FirstOrDefault(a => string.Equals(a?["handle"]?.GetValue<string>(), handle, StringComparison.OrdinalIgnoreCase))?["displayName"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(name)) source = source with { Name = name.Trim() };
        return (source, NewsReader.ReadPosts(json, source));
    }

    private async Task<(NewsSource, List<NewsItem>)> SiteAsync(string address, CancellationToken ct)
    {
        if (!NewsReader.IsWeb(address)) throw new NewsProblem("That isn't a web address.");
        var page = new Uri(address);
        var body = await GetAsync(page.AbsoluteUri, ct);
        if (Feed(page, body) is { } direct) return direct;
        // A web page: it usually says where its feed is, and most blogs have it at /feed.
        foreach (var feed in new[] { NewsReader.PageFeed(body, page), new Uri(page, "/feed/"), new Uri(page, "/rss.xml") })
        {
            if (feed == null) continue;
            try { if (Feed(feed, await GetAsync(feed.AbsoluteUri, ct)) is { } found) return found; }
            catch (HttpRequestException) { /* the next guess */ }
        }
        throw new NewsProblem("I can't find a feed on that site. If it has an RSS link, paste that one.");
    }

    private static (NewsSource, List<NewsItem>)? Feed(Uri address, string body)
    {
        try
        {
            var source = new NewsSource("own:" + address.AbsoluteUri, Regex.Replace(address.Host, "^www\\.", ""), NewsKind.Feed, address.AbsoluteUri, About: "Added by you", IsOwn: true);
            var items = NewsReader.ReadFeed(body, source);
            var title = FeedTitle().Match(body) is { Success: true } m ? NewsReader.Plain(m.Groups[1].Value.Replace("<![CDATA[", "").Replace("]]>", "")) : "";
            if (title.Length is > 0 and <= 40) source = source with { Name = title };
            return (source, items);
        }
        catch (XmlException) { return null; }
    }

    // ── Fetching ───────────────────────────────────────────────────

    /// <summary>Asks every source that's on, at the same time. <paramref name="onSome"/> is called as each one answers.</summary>
    public async Task RefreshAsync(Action? onSome = null, CancellationToken ct = default)
    {
        // Off the caller's thread: that's the window's, and reading ten feeds there would stop it.
        await Task.WhenAll(Sources.Where(IsOn).Select(source => Task.Run(async () =>
        {
            string? problem = null;
            try
            {
                Take(source, source.Kind == NewsKind.Account
                    ? NewsReader.ReadPosts(await GetAsync(Posts + Uri.EscapeDataString(source.Address), ct), source)
                    : NewsReader.ReadFeed(await GetAsync(source.Address, ct), source));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                problem = ex is XmlException or JsonException ? "It answered with something that isn't news." : "It isn't answering.";
                _log.LogInformation("[News] {Source}: {Message}", Edition.IsPrivate ? "a private source" : source.Name, ex.Message);
            }
            lock (_gate) if (problem == null) _problems.Remove(source.Id); else _problems[source.Id] = problem;
            onSome?.Invoke();
        }, ct)));
        FetchedAt = DateTime.UtcNow;
        await SaveAsync();
    }

    private void Take(NewsSource source, IEnumerable<NewsItem> items)
    {
        lock (_gate)
            foreach (var item in items.Where(i => !Edition.IsPrivate || !Unwanted().IsMatch(i.Title + " " + i.Text)))
                // Asked for its picture before: keep the answer.
                _items[item.Id] = _items.TryGetValue(item.Id, out var old) && item.Image == null ? item with { Image = old.Image, ImageSought = old.ImageSought, At = Min(old.At, item.At) } : item;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private async Task<string> GetAsync(string address, CancellationToken ct, int most = MaxBytes)
    {
        using var response = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var kept = new MemoryStream();
        var buffer = new byte[32 * 1024];
        for (int n; kept.Length < most && (n = await stream.ReadAsync(buffer, ct)) > 0;) kept.Write(buffer, 0, n);
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
        var encoding = System.Text.Encoding.UTF8;
        try { if (!string.IsNullOrEmpty(charset)) encoding = System.Text.Encoding.GetEncoding(charset); } catch (ArgumentException) { }
        return encoding.GetString(kept.ToArray());
    }

    /// <summary>
    /// The picture of an article whose feed gave none, from the article's page. Asked once per article,
    /// and only for those on screen.
    /// </summary>
    public Task<string?> FindImageAsync(NewsItem item, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_items.TryGetValue(item.Id, out var now) && (now.Image != null || now.ImageSought)) return Task.FromResult(now.Image);
            // The list is rebuilt while sources come in; the same article isn't asked for twice.
            if (_looking.TryGetValue(item.Id, out var underway) && !underway.IsCanceled) return underway;
            return _looking[item.Id] = Task.Run(() => LookForImageAsync(item, ct), ct);
        }
    }

    private readonly Dictionary<string, Task<string?>> _looking = [];

    private async Task<string?> LookForImageAsync(NewsItem item, CancellationToken ct)
    {
        await _pages.WaitAsync(ct);
        try
        {
            var image = NewsReader.PagePicture(await GetAsync(item.Link, ct, PageHead));
            lock (_gate) if (_items.TryGetValue(item.Id, out var known)) _items[item.Id] = known with { Image = image, ImageSought = true };
            return image;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogDebug("[News] no picture for {Link}: {Message}", Edition.IsPrivate ? "a private item" : item.Link, ex.Message);
            return null;
        }
        finally { _pages.Release(); }
    }

    /// <summary>Everything from the sources that are on, latest first.</summary>
    public List<NewsItem> Items
    {
        get { lock (_gate) return _items.Values.Where(i => !_off.Contains(i.SourceId) && Source(i.SourceId) != null).OrderByDescending(i => i.At).ToList(); }
    }

    public async Task SaveAsync()
    {
        try
        {
            string? json;
            lock (_gate)
            {
                // A quiet account's last posts stay however old they are; of a busy site only the recent ones.
                _items = _items.Values.GroupBy(i => i.SourceId)
                    .SelectMany(g => g.OrderByDescending(i => i.At).Where((i, n) => n < 20 || (n < KeptPerSource * 3 && DateTime.UtcNow - i.At < Kept)))
                    .ToDictionary(i => i.Id);
                json = Close(JsonSerializer.Serialize(_items.Values));
            }
            if (json == null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            await File.WriteAllTextAsync(_file + ".tmp", json);
            File.Move(_file + ".tmp", _file, overwrite: true);
        }
        catch (IOException ex) { _log.LogWarning("[News] couldn't keep the news: {Message}", ex.Message); }
    }

    // ── Yours ──────────────────────────────────────────────────────

    public bool IsSaved(NewsItem item) => _saved.ContainsKey(item.Id);
    public List<NewsItem> Saved => _saved.Values.OrderByDescending(i => i.At).ToList();

    public Task SetSavedAsync(NewsItem item, bool on)
    {
        if (on) _saved[item.Id] = item; else _saved.Remove(item.Id);
        return KeepAsync(SavedKey, JsonSerializer.Serialize(_saved.Values));
    }

    public Task SeenNowAsync() => KeepAsync(SeenKey, DateTime.UtcNow.ToString("O"));

    private sealed class NewsProblem(string message) : Exception(message);

    [GeneratedRegex(@"^(https?://)?(www\.|mobile\.)?(x|twitter)\.com(/|$)", RegexOptions.IgnoreCase)] private static partial Regex OnX();
    /// <summary>Never shown, whoever posts it: adult material about children.</summary>
    [GeneratedRegex(@"\b(loli|shota)(s|con|kon)?\b|\bunder-?aged?\b|ロリ|ショタ", RegexOptions.IgnoreCase)] private static partial Regex Unwanted();
    [GeneratedRegex(@"bsky\.app/profile/([\w.:-]+)", RegexOptions.IgnoreCase)] private static partial Regex ProfileLink();
    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex FeedTitle();
}
