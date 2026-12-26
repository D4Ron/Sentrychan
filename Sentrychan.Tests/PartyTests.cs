using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sentrychan.Core.Party;
using Xunit;

namespace Sentrychan.Tests;

public class PartyTests
{
    // ── A room in memory, with a clock the test turns ──────────────

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 24, 20, 0, 0, TimeSpan.Zero);
        private readonly List<(TimerCallback Call, TimeSpan Every, DateTimeOffset[] Next)> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            var entry = (callback, period, new[] { _now + due });
            _timers.Add(entry);
            return new Handle(() => _timers.Remove(entry));
        }
        public void Go(double seconds)
        {
            var end = _now + TimeSpan.FromSeconds(seconds);
            while (_now < end)
            {
                _now = new[] { end, _now + TimeSpan.FromSeconds(0.5) }.Min();
                foreach (var t in _timers.ToList()) if (_now >= t.Next[0]) { t.Next[0] = _now + t.Every; t.Call(null); }
            }
        }
        private sealed class Handle(Action stop) : ITimer
        {
            public bool Change(TimeSpan a, TimeSpan b) => true;
            public void Dispose() => stop();
            public ValueTask DisposeAsync() { stop(); return default; }
        }
    }

    private sealed class Room { public readonly List<Line> Lines = []; public readonly List<string> Traffic = []; }

    private sealed class Line(Room room) : IPartyTransport
    {
        public bool Dead;
        public event Action<string>? Received;
        public event Action<bool>? ConnectionChanged;
        public Task ConnectAsync(CancellationToken ct = default) { room.Lines.Add(this); return Task.CompletedTask; }
        public Task SendAsync(string text, CancellationToken ct = default)
        {
            if (Dead) return Task.CompletedTask;
            room.Traffic.Add(text);
            foreach (var l in room.Lines.ToList()) if (l != this && !l.Dead) l.Received?.Invoke(text);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { room.Lines.Remove(this); return default; }
        public void Flip(bool up) { Dead = !up; ConnectionChanged?.Invoke(up); }
    }

    private readonly Clock _clock = new();
    private readonly Room _room = new();
    private readonly PartyCode _code = PartyCode.NewOnline();
    private static readonly PartyMedia Show = new() { Title = "Nine Lantern Street", MalId = 7, Episode = 3 };

    private async Task<(PartySession S, Line L)> Join(string name, bool host = false, PartyCode? code = null)
    {
        var line = new Line(_room);
        var s = new PartySession(line, code ?? _code, name, host, host ? Show : null, _clock);
        await s.OpenAsync();
        return (s, line);
    }

    [Fact]
    public async Task Everyone_sees_everyone_and_what_is_on()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        var (yui, _) = await Join("Yui");
        foreach (var s in new[] { host, mio, yui }) Assert.Equal(["Mio", "Ron", "Yui"], s.Members.Select(m => m.Name).Order());
        Assert.Equal(Show, yui.Media);
        Assert.Equal("Ron", yui.HostName);
    }

    [Fact]
    public async Task Guests_follow_the_hosts_clock()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await host.StartAsync();
        Assert.Equal(PartyPhase.Countdown, mio.Phase);
        Assert.False(mio.Correct(0).Play);
        _clock.Go(PartySession.CountdownSeconds + 10);
        Assert.True(mio.Correct(10).Play);
        Assert.Equal(host.Position, mio.Position, 1);
        Assert.InRange(mio.Position, 9.4, 10.6);

        await host.SeekAsync(600);
        var c = mio.Correct(11);
        Assert.Equal(600, c.SeekTo!.Value, 1);
        await host.PauseAsync();
        Assert.False(mio.Correct(600).Play);
        _clock.Go(60);
        Assert.Equal(600, mio.Position, 1);
    }

    [Fact]
    public async Task A_small_gap_is_closed_by_speed_and_a_big_one_by_one_jump()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 60);
        Assert.Equal(new PartyCorrection(true, null, 1), mio.Correct(mio.Position + 0.1));
        Assert.Equal(new PartyCorrection(true, null, 0.95f), mio.Correct(mio.Position + 0.8));
        Assert.Equal(new PartyCorrection(true, null, 1.05f), mio.Correct(mio.Position - 0.8));
        Assert.NotNull(mio.Correct(mio.Position - 20).SeekTo);
        Assert.Null(mio.Correct(mio.Position - 20).SeekTo); // still loading: don't jump again
        _clock.Go(6);
        Assert.NotNull(mio.Correct(mio.Position - 20).SeekTo);
    }

    [Fact]
    public async Task Someone_who_joins_late_lands_at_the_right_spot()
    {
        var (host, _) = await Join("Ron", true);
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 300);
        var (late, _) = await Join("Yui");
        Assert.Equal(PartyPhase.Watching, late.Phase);
        Assert.Equal(host.Position, late.Position, 1);
    }

    [Fact]
    public async Task The_room_waits_for_a_player_that_ran_dry_but_not_for_ever()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await mio.ReportAsync(hasVideo: true);
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 20);
        await mio.ReportAsync(stalled: true);
        Assert.True(host.IsWaiting);
        var at = host.Position;
        _clock.Go(10);
        Assert.Equal(at, host.Position, 1);
        await mio.ReportAsync(stalled: false);
        Assert.False(host.IsWaiting);
        _clock.Go(5);
        Assert.Equal(at + 5, host.Position, 0);

        await mio.ReportAsync(stalled: true);
        _clock.Go(40);
        Assert.False(host.IsWaiting);
    }

    [Fact]
    public async Task Only_the_host_drives_unless_they_hand_out_the_remote()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 5);
        await mio.PauseAsync();
        Assert.True(host.IsPlaying);
        await host.SetAnyoneControlsAsync(true);
        await mio.PauseAsync();
        Assert.False(host.IsPlaying);
        Assert.False(mio.IsPlaying);
    }

    [Fact]
    public async Task Leaving_going_quiet_and_being_kicked_all_empty_the_seat()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        var (_, yuiLine) = await Join("Yui");
        var (kai, _) = await Join("Kai");
        string? why = null;
        kai.Ended += w => why = w;
        await mio.DisposeAsync();
        yuiLine.Dead = true;
        _clock.Go(25);
        await host.KickAsync(host.Members.Single(m => m.Name == "Kai").Id);
        Assert.Equal("Ron", Assert.Single(host.Members).Name);
        Assert.Equal(PartyPhase.Closed, kai.Phase);
        Assert.NotNull(why);
    }

    [Fact]
    public async Task The_party_ends_with_the_host_and_survives_a_dropped_line()
    {
        var (host, hostLine) = await Join("Ron", true);
        var (mio, mioLine) = await Join("Mio");
        await host.StartAsync();
        mioLine.Flip(false);
        _clock.Go(30);
        mioLine.Flip(true);
        Assert.Equal(PartyPhase.Watching, mio.Phase == PartyPhase.Countdown ? PartyPhase.Watching : mio.Phase);
        Assert.Equal(host.Position, mio.Position, 1);
        host.OutlivesHost = false;
        await host.DisposeAsync();
        Assert.Equal(PartyPhase.Closed, mio.Phase);
    }

    [Fact]
    public async Task The_host_can_leave_and_the_party_goes_on_where_it_was()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        var (yui, _) = await Join("Yui");
        await yui.ReportAsync(hasVideo: true);
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 60);
        var at = host.Position;
        await host.DisposeAsync();

        Assert.True(yui.IsHost); // she has the episode, Mio doesn't
        Assert.False(mio.IsHost);
        Assert.Equal("Yui", mio.HostName);
        Assert.Equal(2, mio.Members.Count);
        _clock.Go(60); // well past the point where a silent host would have ended it
        Assert.Equal(PartyPhase.Watching, mio.Phase);
        Assert.InRange(mio.Position, at + 59, at + 61);
        await yui.PauseAsync();
        Assert.False(mio.IsPlaying);
        var (late, _) = await Join("Kai");
        Assert.Equal("Yui", late.HostName);
    }

    [Fact]
    public async Task Only_the_host_hands_the_room_over()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await mio.HandOverAsync(mio.Me.Id);
        Assert.True(host.IsHost);
        await host.HandOverAsync("nobody");
        Assert.True(host.IsHost);
        await host.HandOverAsync(mio.Me.Id);
        Assert.False(host.IsHost);
        Assert.True(mio.IsHost);
        Assert.False(host.CanControl);
    }

    [Fact]
    public async Task After_an_episode_the_next_one_starts_by_itself_once_everyone_has_it()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await mio.ReportAsync(hasVideo: true);
        await host.ReportAsync(hasVideo: true);
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 1400);
        await host.FinishAsync(1400);
        Assert.True(mio.IsOver);
        _clock.Go(30);
        Assert.Equal(1400, mio.Position, 0);

        await host.ChangeMediaAsync(Show with { Episode = 4 }, startsIn: 30);
        Assert.Equal(PartyPhase.Lobby, mio.Phase);
        Assert.False(mio.IsOver);
        Assert.Equal(30, mio.StartsIn!.Value, 0);
        _clock.Go(40);
        host.Correct(0);
        Assert.Equal(PartyPhase.Lobby, host.Phase); // Mio is still getting it
        await mio.ReportAsync(hasVideo: true);
        host.Correct(0);
        Assert.Equal(PartyPhase.Countdown, host.Phase);
        Assert.Equal(PartyPhase.Countdown, mio.Phase);
    }

    [Fact]
    public async Task The_break_can_be_stopped_and_doesnt_wait_for_ever()
    {
        var (host, _) = await Join("Ron", true);
        await Join("Mio"); // never gets it
        await host.ReportAsync(hasVideo: true);
        await host.ChangeMediaAsync(Show with { Episode = 4 }, startsIn: 30);
        await host.HoldStartAsync();
        Assert.Null(host.StartsIn);
        _clock.Go(300);
        host.Correct(0);
        Assert.Equal(PartyPhase.Lobby, host.Phase);
        await host.ChangeMediaAsync(Show with { Episode = 5 }, startsIn: 30);
        _clock.Go(160);
        host.Correct(0);
        Assert.NotEqual(PartyPhase.Lobby, host.Phase);
    }

    [Fact]
    public async Task Once_more_after_the_end()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 100);
        await host.FinishAsync(100);
        await host.SeekAsync(80); // that part again
        Assert.False(mio.IsOver);
        Assert.True(mio.IsPlaying);
        Assert.Equal(80, mio.Position, 0);
        await host.FinishAsync(100);
        await host.PlayAsync();
        Assert.Equal(0, mio.Position, 0);
        Assert.True(mio.IsPlaying);
    }

    [Fact]
    public async Task A_copy_with_a_longer_opening_card_is_shifted()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 60);
        var room = mio.Position;
        Assert.Equal(new PartyCorrection(true, null, 1), mio.Correct(room + 12, 12));
        Assert.Equal(room + 12, mio.Correct(room, 12).SeekTo!.Value, 1);
        await host.SeekAsync(3);
        Assert.False(mio.Correct(0, -10).Play); // this copy has no such card: it waits for the room
        _clock.Go(9);
        Assert.True(mio.Correct(2, -10).Play);
    }

    [Fact]
    public async Task The_room_says_who_used_the_remote_when_anyone_may()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        var notes = new List<string>();
        mio.Noted += notes.Add;
        await host.StartAsync();
        _clock.Go(PartySession.CountdownSeconds + 65);
        await host.PauseAsync();
        Assert.Empty(notes);
        await host.SetAnyoneControlsAsync(true);
        await mio.SeekAsync(725);
        Assert.Equal("Mio went to 12:05", Assert.Single(notes));
    }

    [Fact]
    public void The_loudest_spots_come_first_and_one_shout_isnt_one()
    {
        (double, string)[] shouts = [(10, "a"), (700, "!?"), (703, "!?"), (704, "b"), (60, "c"), (66, "c"), (708, "!?"), (1200, "d")];
        Assert.Equal([new PartyMoment(60, 2, "c"), new PartyMoment(700, 4, "!?")], PartyMoments.Loudest(shouts));
        Assert.Empty(PartyMoments.Loudest([]));
    }

    [Fact]
    public async Task A_guest_cannot_pose_as_the_host()
    {
        var (_, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        var (fake, _) = await Join("Ron", true);
        await fake.ChangeMediaAsync(new PartyMedia { Title = "Something else" });
        Assert.Equal(Show, mio.Media);
    }

    [Fact]
    public async Task Nobody_without_the_code_reads_or_writes_in_the_room()
    {
        var (host, _) = await Join("Ron", true);
        var (stranger, _) = await Join("Stranger", code: PartyCode.NewOnline());
        await host.SayAsync("the culprit is the butler");
        Assert.Single(host.Members);
        Assert.Single(stranger.Members);
        Assert.DoesNotContain(_room.Traffic, t => t.Contains("butler") || Encoding.UTF8.GetString(Convert.FromBase64String(t)).Contains("butler"));
    }

    // ── Codes ──────────────────────────────────────────────────────

    [Fact]
    public void Codes_survive_a_chat_app()
    {
        var online = PartyCode.NewOnline();
        var direct = PartyCode.NewDirect(new IPEndPoint(IPAddress.Parse("192.168.1.23"), 7742));
        foreach (var c in new[] { online, direct })
            foreach (var typed in new[] { c.ToString(), c.ToString().ToLowerInvariant(), $"  {c} ", $"join me: {c} (ep 3)", c.ToString()[7..].Replace("-", " ") })
            {
                var back = PartyCode.Parse(typed);
                Assert.NotNull(back);
                Assert.Equal(c.RoomId, back.RoomId);
                Assert.Equal(c.Address, back.Address);
            }
        Assert.NotEqual(online.RoomId, online.MediaToken);
        foreach (var bad in new[] { null, "", "hello", "SENTRY-", "SENTRY-7KQ2M", "https://example.test/watch" }) Assert.Null(PartyCode.Parse(bad));
    }

    // ── Over real sockets ──────────────────────────────────────────

    [Fact]
    public async Task A_planned_room_waits_for_its_host_and_starts_at_its_time_once_someone_came()
    {
        var early = new PartySession(new Line(_room), _code, "Mio", false, null, _clock) { WaitsForHost = true };
        await early.OpenAsync();
        _clock.Go(600);
        Assert.Equal((PartyPhase.Lobby, false), (early.Phase, early.HasHost));
        await early.DisposeAsync();

        var (host, _) = await Join("Ron", true);
        await host.ReportAsync(hasVideo: true);
        await host.ChangeMediaAsync(Show, startsIn: 60, needsCompany: true);
        _clock.Go(300);
        Assert.Equal(PartyPhase.Lobby, host.Phase); // not for the host alone
        var (yui, _) = await Join("Yui");
        await yui.ReportAsync(hasVideo: true);
        _clock.Go(10);
        Assert.Equal(PartyPhase.Lobby, host.Phase);
        _clock.Go(30);
        Assert.Equal(PartyPhase.Watching, yui.Phase);
    }

    [Fact]
    public async Task The_hosts_copy_is_offered_to_everyone_and_goes_with_its_host()
    {
        var (host, _) = await Join("Ron", true);
        var (mio, _) = await Join("Mio");
        await mio.ReportAsync(hasVideo: true);
        await host.SetOfferAsync(new PartyOffer { At = ["192.168.1.5:7742"], Size = 10, Salt = "ab" });
        Assert.Equal("192.168.1.5:7742", Assert.Single(mio.Offer!.At));
        Assert.True(mio.Me.HasVideo); // an address that's added later doesn't send anyone looking again
        await host.HandOverAsync(mio.Me.Id);
        Assert.Null(mio.Offer);
        Assert.Null(host.Offer);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(25);
        Assert.True(done());
    }

    [Fact]
    public async Task A_direct_room_carries_messages_and_plays_the_hosts_file()
    {
        await using var relay = await PartyRelay.StartAsync(NullLogger.Instance, 0);
        var code = relay.CodeFor(IPAddress.Loopback);
        await using var host = new PartySession(new DirectPartyTransport(code, NullLogger.Instance), code, "Ron", true, Show);
        await using var mio = new PartySession(new DirectPartyTransport(PartyCode.Parse(code.ToString())!, NullLogger.Instance), code, "Mio", false);
        var heard = new ConcurrentQueue<string>();
        host.Said += (m, t) => { if (!m.IsMe) heard.Enqueue($"{m.Name}: {t}"); };
        await host.OpenAsync();
        await mio.OpenAsync();
        await Until(() => mio.Media == Show && host.Members.Count == 2);
        await mio.SayAsync("popcorn");
        await Until(() => heard.Contains("Mio: popcorn"));

        using var http = new HttpClient();
        var url = $"http://{code.Address}/media/{code.MediaToken}";
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url)).StatusCode);
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "0123456789");
            relay.SharedFile = file;
            var part = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new(4, 6) } };
            var answer = await http.SendAsync(part);
            Assert.Equal(HttpStatusCode.PartialContent, answer.StatusCode);
            Assert.Equal("456", await answer.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://{code.Address}/media/{code.RoomId}")).StatusCode);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task An_online_room_speaks_the_relays_protocol()
    {
        // A stand-in for the realtime server: answers joins, passes broadcasts to the topic's other sockets.
        var sockets = new ConcurrentDictionary<WebSocket, string>();
        var paths = new ConcurrentBag<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseWebSockets();
        app.Run(async http =>
        {
            paths.Add(http.Request.Path + http.Request.QueryString);
            using var ws = await http.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[65536];
            while (await ws.ReceiveAsync(buffer, default) is { MessageType: WebSocketMessageType.Text } r)
            {
                var frame = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, r.Count))!;
                var topic = (string)frame["topic"]!;
                if ((string?)frame["event"] == "phx_join")
                {
                    Assert.False((bool)frame["payload"]!["config"]!["broadcast"]!["self"]!);
                    sockets[ws] = topic;
                    var ok = new JsonObject { ["topic"] = topic, ["event"] = "phx_reply", ["ref"] = (string)frame["ref"]!, ["payload"] = new JsonObject { ["status"] = "ok", ["response"] = new JsonObject() } };
                    await ws.SendAsync(Encoding.UTF8.GetBytes(ok.ToJsonString()), WebSocketMessageType.Text, true, default);
                }
                else if ((string?)frame["event"] == "broadcast")
                    foreach (var other in sockets.Where(s => s.Key != ws && s.Value == topic))
                        await other.Key.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { ["topic"] = topic, ["event"] = "broadcast", ["payload"] = frame["payload"]!.DeepClone(), ["ref"] = null }.ToJsonString()), WebSocketMessageType.Text, true, default);
            }
        });
        await app.StartAsync();
        var realtime = new Uri(app.Urls.First().Replace("http", "ws") + "/realtime/v1");

        var code = PartyCode.NewOnline();
        await using var host = new PartySession(new OnlinePartyTransport(code, realtime, "public-key", NullLogger.Instance), code, "Ron", true, Show);
        await using var mio = new PartySession(new OnlinePartyTransport(code, realtime, "public-key", NullLogger.Instance), code, "Mio", false);
        await host.OpenAsync();
        await mio.OpenAsync();
        await Until(() => mio.Media == Show && host.Members.Count == 2);
        Assert.All(paths, p => Assert.Equal("/realtime/v1/websocket?apikey=public-key&vsn=1.0.0", p));
        Assert.DoesNotContain(sockets.Values, t => t.Contains(code.ToString()));
    }
}
