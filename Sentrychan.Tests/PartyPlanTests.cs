using System.Collections.Concurrent;
using System.Net;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Nat;
using Sentrychan.Core.Data;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.Core.Party;
using Sentrychan.Core.Services;
using Sentrychan.Tests.UiSmoke;

namespace Sentrychan.Tests;

/// <summary>Parties arranged ahead of time, and getting a friend's copy without a VPN.</summary>
public sealed class PartyPlanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-plan-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    // ── The invitation ─────────────────────────────────────────────

    private static PartyPlan Plan(int first = 5, int last = 6) => new()
    {
        PlanId = "0123456789abcdef", Code = PartyCode.NewOnline().ToString(), HostName = "Ron", Title = "Nine Lantern Street", MalId = 7,
        FirstEpisode = first, LastEpisode = last, StartsAt = new DateTime(2026, 12, 27, 20, 0, 0, DateTimeKind.Utc), Release = "[Grp] Nine Lantern Street - 05 (1080p).mkv",
    };

    [Fact]
    public void An_invitation_survives_the_chat_and_says_when_in_plain_words()
    {
        var invite = PartyInvite.From(Plan());
        var text = invite.ToMessage(TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(1), "t", "t"));
        Assert.Contains("episodes 5 to 6", text);
        Assert.Contains("21:00 (UTC+1)", text);
        Assert.Equal(invite, PartyInvite.Parse("Mio wrote:\n> " + text + "\n\nsee you there!"));
        Assert.Null(PartyCode.Parse(invite.ToBlob())); // an earlier version sees no code in it, and leaves it alone
    }

    [Fact]
    public void Nonsense_and_greed_are_not_invitations()
    {
        Assert.Null(PartyInvite.Parse("SENTRY-7KQ2M-9XWPD"));
        Assert.Null(PartyInvite.Parse("SENTRYPLAN.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
        Assert.Null(PartyInvite.Parse((PartyInvite.From(Plan()) with { Last = 400 }).ToBlob()));
        Assert.Null(PartyInvite.Parse((PartyInvite.From(Plan()) with { Code = "hello" }).ToBlob()));
        Assert.Null(PartyInvite.Parse((PartyInvite.From(Plan()) with { Title = new string('a', 60_000) }).ToBlob())); // packs small, unpacks big
    }

    // ── Getting ready ──────────────────────────────────────────────

    private sealed class Factory(string path) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }

    private sealed class Shelf(Func<IEnumerable<string>> releases) : IReleaseProvider
    {
        public int Asked;
        public string ProviderName => "Shelf";
        public bool SupportsSearch => true;
        public Task<List<ReleaseResult>> SearchAsync(string query, string? quality, bool secretMode, CancellationToken ct)
        {
            Asked++;
            return Task.FromResult(releases().Select(t => new ReleaseResult { Title = t, TorrentUrl = "magnet:?xt=urn:btih:" + t.GetHashCode().ToString("x"), Seeders = 9 }).ToList());
        }
    }

    private sealed class Files : IVideoFileLocator
    {
        public readonly HashSet<int> Have = [];
        public Task<string?> FindVideoFileAsync(string title, int episode, CancellationToken ct) => Task.FromResult(Have.Contains(episode) ? $"{title} {episode}.mkv" : null);
    }

    private sealed class Engine : IDownloadBackend, IDownloadBackendRouter
    {
        private readonly ConcurrentDictionary<string, bool> _all = new();
        public string Name => "Engine";
        public string BackendType => "MonoTorrent";
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> AddAsync(string url, string savePath, string? name, CancellationToken ct = default) { var h = url.Split("btih:")[^1]; _all[h] = true; return Task.FromResult<string?>(h); }
        public Task<BackendStatus?> GetStatusAsync(string h, CancellationToken ct = default) => Task.FromResult(_all.ContainsKey(h) ? new BackendStatus { Handle = h, State = BackendState.Downloading } : null);
        public Task<List<BackendStatus>> GetAllStatusAsync(CancellationToken ct = default) => Task.FromResult(_all.Keys.Select(h => new BackendStatus { Handle = h, State = BackendState.Downloading }).ToList());
        public Task PauseAsync(string h, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(string h, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(string h, bool deleteData, CancellationToken ct = default) => Task.CompletedTask;
#pragma warning disable CS0067
        public event Action<BackendCompletionEvent>? DownloadCompleted;
#pragma warning restore CS0067
        public IDownloadBackend Active => this;
        public string ActiveBackendType => BackendType;
        public IReadOnlyList<IDownloadBackend> All => [this];
        public Task SetActiveAsync(string backend, CancellationToken ct = default) => Task.CompletedTask;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private DateTime _now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
    private readonly Files _files = new();
    private readonly List<PlanNotice> _told = [];
    private List<string> _out = [];
    private Shelf _shelf = null!;
    private Factory _factory = null!;

    private PartyPlanner Planner(bool withSource = true)
    {
        _factory = new Factory(Path.Combine(_root, "p.db"));
        using (var db = _factory.CreateDbContext())
        {
            db.Database.Migrate();
            db.AppConfigs.Add(new AppConfig { Key = "DownloadPath", Value = Path.Combine(_root, "dl") });
            db.AppConfigs.Add(new AppConfig { Key = ReleaseGroupPolicy.GroupsKey, Value = "Best" });
            db.Series.Add(new Series { MalId = 7, Title = "Nine Lantern Street", LastEpisodeNumber = 4, TotalEpisodes = 12, AiringStatus = "Currently Airing", NextEpisode = 6, NextEpisodeAt = _now.AddHours(3) });
            db.SaveChanges();
        }
        var releases = new ReleaseProviders(NullLogger<ReleaseProviders>.Instance);
        _shelf = new Shelf(() => _out);
        if (withSource) releases.Add(_shelf);
        var titles = SeriesDetailSmokeTests.Stub<ITitleResolverService>.Create();
        var queue = new DownloadQueueManager(new Engine(), _factory, SeriesDetailSmokeTests.Stub<IMediator>.Create(), NullLogger<DownloadQueueManager>.Instance);
        var planner = new PartyPlanner(_factory, _files, queue, new EpisodeFinder(releases, titles, new EpisodeNormalizer()),
            SeriesDetailSmokeTests.Stub<ISeriesService>.Create(), titles, NullLogger<PartyPlanner>.Instance) { Now = () => _now };
        planner.Notice += (_, n) => { lock (_told) _told.Add(n); };
        return planner;
    }

    private async Task<string> Look(PartyPlanner planner)
    {
        await planner.CheckAsync();
        var plan = Assert.Single(await planner.ListAsync(false));
        return string.Join(" ", planner.EpisodesOf(plan).Select(e => $"{e.Number}:{e.State}"));
    }

    [Fact]
    public async Task Everything_is_fetched_ahead_of_time_and_the_hosts_release_comes_first()
    {
        var planner = Planner();
        _out = ["[Best] Nine Lantern Street - 05 (1080p).mkv", "[Grp] Nine Lantern Street - 05 (1080p).mkv", "[Grp] Nine Lantern Street - 05 (720p).mkv"];
        await planner.AcceptAsync(PartyInvite.From(Plan()), fetch: true, isPrivate: false);
        Assert.Equal("5:Coming 6:NotOut", await Look(planner));
        using (var db = _factory.CreateDbContext()) Assert.Equal("[Grp] Nine Lantern Street - 05 (1080p).mkv", Assert.Single(db.DownloadJobs).RssTitle);

        // Six has been shown; nobody has released it yet, then somebody has. Not the host's group: better than nothing.
        _now = _now.AddHours(4);
        Assert.Equal("5:Coming 6:NotFound", await Look(planner));
        var asked = _shelf.Asked;
        await Look(planner);
        Assert.Equal(asked, _shelf.Asked); // not again within the hour
        _now = _now.AddHours(2);
        _out.Add("[Best] Nine Lantern Street - 06 (1080p).mkv");
        Assert.Equal("5:Coming 6:Coming", await Look(planner));
        Assert.Empty(_told);

        using (var db = _factory.CreateDbContext()) { foreach (var j in db.DownloadJobs) j.Status = JobStatus.Completed; db.SaveChanges(); }
        _files.Have.UnionWith([5, 6]);
        Assert.Equal("5:Here 6:Here", await Look(planner));
        await Look(planner);
        Assert.Equal([PlanNotice.Ready], _told);
    }

    [Fact]
    public async Task What_will_not_be_there_is_said_in_time_and_the_start_is_announced()
    {
        var planner = Planner();
        await planner.AcceptAsync(PartyInvite.From(Plan(5, 5)), fetch: true, isPrivate: false);
        await planner.CheckAsync();
        _now = new DateTime(2026, 12, 27, 17, 30, 0, DateTimeKind.Utc);
        await planner.CheckAsync();
        _now = _now.AddMinutes(140);
        await planner.CheckAsync();
        await planner.CheckAsync();
        _now = _now.AddMinutes(11);
        await planner.CheckAsync();
        Assert.Equal([PlanNotice.Missing, PlanNotice.Soon, PlanNotice.Starting], _told);
        _now = _now.AddHours(9);
        await planner.CheckAsync();
        Assert.Empty(await planner.ListAsync(false));
    }

    [Fact]
    public async Task Without_a_source_or_when_told_not_to_nothing_is_fetched()
    {
        var planner = Planner(withSource: false);
        await planner.AcceptAsync(PartyInvite.From(Plan(5, 5)), fetch: true, isPrivate: false);
        Assert.Equal("5:Missing", await Look(planner));
    }

    [Fact]
    public async Task The_same_invitation_again_moves_the_party_and_can_call_it_off()
    {
        var planner = Planner();
        var plan = Plan(5, 5);
        await planner.AcceptAsync(PartyInvite.From(plan), fetch: false, isPrivate: false);
        plan.StartsAt = plan.StartsAt.AddDays(1);
        await planner.AcceptAsync(PartyInvite.From(plan), fetch: false, isPrivate: false);
        Assert.Equal(plan.StartsAt, Assert.Single(await planner.ListAsync(false)).StartsAt);
        Assert.Empty(await planner.ListAsync(true));
        plan.State = PartyPlanState.Cancelled;
        Assert.Null(await planner.AcceptAsync(PartyInvite.From(plan), fetch: false, isPrivate: false));
        Assert.Empty(await planner.ListAsync(false));
    }

    // ── The host's copy, without a VPN ─────────────────────────────

    [Fact]
    public async Task A_guest_plays_the_hosts_file_sealed_by_whichever_way_answers()
    {
        var room = PartyCode.NewOnline();
        var data = new byte[PartyShare.Piece * 3 + 12345];
        new Random(1).NextBytes(data);
        var file = Path.Combine(_root, "ep.mkv");
        await File.WriteAllBytesAsync(file, data);
        await using var relay = await PartyRelay.StartAsync(NullLogger.Instance, 0, room: room);
        relay.SharedFile = file;
        // The first way leads nowhere, as another house's address would.
        var offer = relay.OfferAt([new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, relay.Port)])!;

        await using var copy = (await PartyShareStream.ConnectAsync(offer, room, NullLogger.Instance))!;
        Assert.Equal(relay.Port, copy.Way.Port);
        Assert.Equal(data.Length, copy.Length);
        var all = new byte[data.Length];
        await Task.Run(() => copy.ReadExactly(all));
        Assert.Equal(data, all);
        copy.Seek(-100, SeekOrigin.End);
        var end = new byte[200];
        Assert.Equal(100, copy.Read(end));
        Assert.Equal(data[^100..], end[..100]);

        // What crosses the wire isn't the file, another room's secret doesn't open it, and nothing else is served.
        using var http = new HttpClient();
        var at = $"http://127.0.0.1:{relay.Port}";
        var raw = await http.GetByteArrayAsync($"{at}/share/{room.MediaToken}/{offer.Salt}/0");
        Assert.NotEqual(data[..64], raw[..64]);
        Assert.Null(await PartyShareStream.ConnectAsync(offer, PartyCode.NewOnline(), NullLogger.Instance));
        foreach (var path in new[] { $"/media/{room.MediaToken}", $"/share/{room.MediaToken}/{offer.Salt}/99", $"/share/{room.RoomId}/{offer.Salt}/0", $"/party/{room.RoomId}" })
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(at + path)).StatusCode);

        relay.SharedFile = null;
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{at}/share/{room.MediaToken}/{offer.Salt}/0")).StatusCode);
    }

    private sealed class Router(string outside, bool timed = true, bool says = true) : INatDevice
    {
        public readonly List<Mapping> Open = [];
        public IPEndPoint DeviceEndpoint => new(IPAddress.Parse("192.168.1.1"), 1900);
        public DateTime LastSeen => DateTime.UtcNow;
        public NatProtocol NatProtocol => NatProtocol.Upnp;
        public Task<Mapping> CreatePortMapAsync(Mapping m)
        {
            if (!says || (!timed && m.Lifetime > 0)) throw new MappingException(ErrorCode.NotAuthorizedOrRefused, "no");
            Open.Add(m);
            return Task.FromResult(m);
        }
        public Task<Mapping> DeletePortMapAsync(Mapping m) { Open.Remove(m); return Task.FromResult(m); }
        public Task<Mapping[]> GetAllMappingsAsync() => Task.FromResult(Open.ToArray());
        public Task<IPAddress> GetExternalIPAsync() => Task.FromResult(IPAddress.Parse(outside));
        public Task<Mapping> GetSpecificMappingAsync(Protocol p, int port) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_router_lets_friends_in_only_while_the_room_is_open()
    {
        var router = new Router("81.2.69.142", timed: false);
        await using (var door = await PartyDoor.OpenOnAsync([router], 7742, NullLogger.Instance))
        {
            Assert.Equal((DoorState.Open, "81.2.69.142:7742"), (door.State, door.Address!.ToString()));
            Assert.Single(router.Open);
        }
        Assert.Empty(router.Open);
        // A provider's shared address, a router behind another one, and one that says no.
        Assert.Equal(DoorState.SharedAddress, (await PartyDoor.OpenOnAsync([new Router("100.72.3.4")], 7742, NullLogger.Instance)).State);
        Assert.Equal(DoorState.SharedAddress, (await PartyDoor.OpenOnAsync([new Router("192.168.0.12")], 7742, NullLogger.Instance)).State);
        Assert.Equal(DoorState.Refused, (await PartyDoor.OpenOnAsync([new Router("81.2.69.142", says: false)], 7742, NullLogger.Instance)).State);
        Assert.Equal(DoorState.NoAnswer, (await PartyDoor.OpenOnAsync([], 7742, NullLogger.Instance)).State);
    }

    [Theory]
    [InlineData("Ethernet", "Realtek Gaming GbE", "192.168.1.20", true, ReachKind.Home)]
    [InlineData("Tailscale", "Tailscale Tunnel", "100.90.1.2", false, ReachKind.Vpn)]
    [InlineData("ZeroTier One [a]", "ZeroTier Virtual Port", "10.147.17.5", false, ReachKind.Vpn)]
    [InlineData("Radmin VPN", "Famatech Radmin VPN Ethernet Adapter", "26.1.2.3", true, ReachKind.Vpn)]
    [InlineData("NordLynx", "NordLynx Tunnel", "10.5.0.2", false, ReachKind.Nowhere)]
    [InlineData("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", "172.28.0.1", false, ReachKind.Nowhere)]
    [InlineData("Ethernet 2", "Intel I225", "100.70.1.2", true, ReachKind.Home)] // straight on a provider's shared network
    public void Addresses_are_told_apart_by_what_they_are_good_for(string name, string description, string address, bool gateway, ReachKind kind) =>
        Assert.Equal(kind, PartyReach.Classify(name, description, IPAddress.Parse(address), gateway).Kind);
}
