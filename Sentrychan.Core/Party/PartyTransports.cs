using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Sentrychan.Core.Party;

/// <summary>Carries sealed text between the people in one room. Nobody hears their own messages.</summary>
public interface IPartyTransport : IAsyncDisposable
{
    event Action<string>? Received;
    /// <summary>false while the line is down and being redialled, true once it's back.</summary>
    event Action<bool>? ConnectionChanged;
    Task ConnectAsync(CancellationToken ct = default);
    Task SendAsync(string text, CancellationToken ct = default);
}

/// <summary>A WebSocket that redials until it's disposed: a party survives a Wi-Fi hiccup.</summary>
public abstract class WebSocketPartyTransport(Uri url, ILogger logger) : IPartyTransport
{
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private ClientWebSocket? _socket;
    private Task? _loop;
    private volatile bool _leaving;

    public event Action<string>? Received;
    public event Action<bool>? ConnectionChanged;

    /// <summary>Says what the server needs to hear first. Throws if it refuses.</summary>
    protected virtual Task OnOpenedAsync(ClientWebSocket socket, CancellationToken ct) => Task.CompletedTask;
    protected virtual string Wrap(string text) => text;
    protected virtual string? Unwrap(string frame) => frame;
    protected virtual string? KeepAlive => null;
    protected static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(25);

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await OpenAsync(ct);
        _loop = Task.Run(RunAsync, CancellationToken.None);
    }

    private async Task OpenAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(url, timeout.Token);
            await OnOpenedAsync(socket, timeout.Token);
            _socket = socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private async Task RunAsync()
    {
        using var beat = KeepAlive == null ? null : new Timer(_ => _ = BeatAsync(), null, KeepAliveEvery, KeepAliveEvery);
        var wait = 1;
        while (!_closed.IsCancellationRequested)
        {
            try
            {
                while (await ReadAsync(_socket!, _closed.Token) is { } frame)
                {
                    wait = 1;
                    if (Unwrap(frame) is { } text) Received?.Invoke(text);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex) { logger.LogWarning(ex, "A party message couldn't be handled"); continue; }

            if (_leaving || _closed.IsCancellationRequested) return;
            ConnectionChanged?.Invoke(false);
            while (!_closed.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(wait), _closed.Token);
                    wait = Math.Min(wait * 2, 15);
                    _socket?.Dispose();
                    await OpenAsync(_closed.Token);
                    ConnectionChanged?.Invoke(true);
                    break;
                }
                catch (Exception ex) { if (!_closed.IsCancellationRequested) logger.LogDebug(ex, "Party line still down"); }
            }
        }
    }

    protected static async Task<string?> ReadAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var text = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, ct);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            text.Write(buffer, 0, part.Count);
            if (text.Length > PartyRelay.MaxMessage) return null;
            if (part.EndOfMessage) return Encoding.UTF8.GetString(text.ToArray());
        }
    }

    protected static Task WriteAsync(WebSocket socket, string text, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    public Task SendAsync(string text, CancellationToken ct = default) => SendFrameAsync(Wrap(text), ct);
    private Task BeatAsync() => SendFrameAsync(KeepAlive!, CancellationToken.None);

    private async Task SendFrameAsync(string frame, CancellationToken ct)
    {
        try { await _sending.WaitAsync(ct); } catch (ObjectDisposedException) { return; }
        try { if (_socket is { State: WebSocketState.Open } s) await WriteAsync(s, frame, ct); }
        // The read loop notices a dead line and redials; the next heartbeat tells the room where we are.
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { _sending.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_leaving) return;
        _leaving = true;
        try
        {
            using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (_socket is { State: WebSocketState.Open } s)
            {
                await s.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, brief.Token);
                // The other end hangs up once it has passed on what came before. Cutting the line any
                // earlier could lose our goodbye, and leave the others sitting in an empty room.
                if (_loop != null) await Task.WhenAny(_loop, Task.Delay(1500));
            }
        }
        catch { /* already gone */ }
        await _closed.CancelAsync();
        _socket?.Dispose();
        if (_loop != null) await Task.WhenAny(_loop, Task.Delay(2000));
        GC.SuppressFinalize(this);
    }
}

/// <summary>A room on the host's own computer: same network, or a VPN between friends.</summary>
public sealed class DirectPartyTransport(PartyCode code, ILogger logger)
    : WebSocketPartyTransport(new Uri($"ws://{code.Address}/party/{code.RoomId}"), logger);

/// <summary>
/// An online room: a broadcast channel on the account service's realtime server, which only passes
/// messages on and keeps none. Speaks its Phoenix protocol directly, because all that's needed is
/// join, broadcast and a heartbeat.
/// </summary>
public sealed class OnlinePartyTransport(PartyCode code, Uri realtime, string apiKey, ILogger logger)
    : WebSocketPartyTransport(new Uri($"{realtime.ToString().TrimEnd('/')}/websocket?apikey={Uri.EscapeDataString(apiKey)}&vsn=1.0.0"), logger)
{
    private readonly string _topic = "realtime:party-" + code.RoomId;
    private int _ref = 1;

    protected override string KeepAlive => Frame("phoenix", "heartbeat", new JsonObject(), join: false);

    protected override async Task OnOpenedAsync(ClientWebSocket socket, CancellationToken ct)
    {
        await WriteAsync(socket, Frame(_topic, "phx_join", new JsonObject
        {
            ["config"] = new JsonObject
            {
                ["broadcast"] = new JsonObject { ["ack"] = false, ["self"] = false },
                ["presence"] = new JsonObject { ["key"] = "" },
                ["postgres_changes"] = new JsonArray(),
                ["private"] = false,
            },
        }), ct);
        while (await ReadAsync(socket, ct) is { } reply)
        {
            using var doc = JsonDocument.Parse(reply);
            var root = doc.RootElement;
            if (root.GetProperty("topic").GetString() != _topic || root.GetProperty("event").GetString() != "phx_reply") continue;
            if (root.GetProperty("payload").GetProperty("status").GetString() == "ok") return;
            throw new IOException("The party server didn't let the room open.");
        }
        throw new IOException("The party server hung up.");
    }

    protected override string Wrap(string text) => Frame(_topic, "broadcast", new JsonObject
    {
        ["type"] = "broadcast", ["event"] = "party", ["payload"] = new JsonObject { ["m"] = text },
    });

    protected override string? Unwrap(string frame)
    {
        try
        {
            var node = JsonNode.Parse(frame);
            if ((string?)node?["topic"] != _topic || (string?)node["event"] != "broadcast") return null;
            return (string?)node["payload"]?["payload"]?["m"];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private string Frame(string topic, string @event, JsonObject payload, bool join = true)
    {
        var frame = new JsonObject { ["topic"] = topic, ["event"] = @event, ["payload"] = payload, ["ref"] = Interlocked.Increment(ref _ref).ToString() };
        if (join) frame["join_ref"] = "1";
        return frame.ToJsonString();
    }
}
