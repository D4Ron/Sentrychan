using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sentrychan.Core.Party;

/// <summary>
/// The host's side of a direct room: passes messages between the people in it and, if the host allows
/// it, plays them the host's file. It only knows the one room; any other path is a 404.
/// </summary>
public sealed class PartyRelay : IAsyncDisposable
{
    public const int PreferredPort = 7742;
    internal const int MaxMessage = 64 * 1024;
    private const int MaxGuests = 24;

    private sealed class Line(WebSocket socket) { public readonly WebSocket Socket = socket; public readonly SemaphoreSlim Sending = new(1, 1); }

    private readonly ConcurrentDictionary<Guid, Line> _lines = new();
    private readonly WebApplication _app;

    // What guests' players ask for at once is a few pieces each; this many are read from the disk together.
    private readonly SemaphoreSlim _reading = new(12, 12);
    private PartyShare? _share;

    /// <summary>The room's secret. Its address is a placeholder: use <see cref="CodeFor"/>.</summary>
    private PartyCode Code { get; }
    /// <summary>The file guests may play. Null turns sharing off, also for someone watching right now.</summary>
    public string? SharedFile
    {
        get => _share?.Path;
        set { if (value != _share?.Path) _share = value != null && File.Exists(value) ? new PartyShare(Code, value) : null; }
    }

    /// <summary>
    /// Also play the file plainly at /media, for guests with an older Sentrychan. Only at home or on a VPN,
    /// and off for a room the internet can reach.
    /// </summary>
    public bool ServesPlain { get; set; } = true;

    /// <summary>What guests are told about the file, if one is shared.</summary>
    public PartyOffer? OfferAt(IEnumerable<IPEndPoint> addresses) => _share is { } s
        ? new PartyOffer { At = [.. addresses.Select(a => a.ToString()).Distinct()], Size = s.Size, Salt = s.Salt }
        : null;

    private PartyRelay(WebApplication app, PartyCode code) { _app = app; Code = code; }

    /// <param name="room">For a room that lives elsewhere (an online one): only its file is played from here.</param>
    public static async Task<PartyRelay> StartAsync(ILogger logger, int port = PreferredPort, CancellationToken ct = default, PartyCode? room = null)
    {
        try { return await StartOnAsync(port, ct, room); }
        catch (Exception ex) when (port != 0 && ex is (IOException or SocketException))
        {
            logger.LogInformation("Port {Port} is taken; the party uses another one", port);
            return await StartOnAsync(0, ct, room);
        }
    }

    private static async Task<PartyRelay> StartOnAsync(int port, CancellationToken ct, PartyCode? room, bool ipv6 = true)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => { if (ipv6) k.ListenAnyIP(port); else k.Listen(IPAddress.Any, port); });
        // The app's own shutdown ends the party; Ctrl+C handling here would fight it.
        builder.Services.Add(new(typeof(IHostLifetime), typeof(QuietLifetime), Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton));
        var app = builder.Build();
        PartyRelay? relay = null;
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.Run(http => relay!.HandleAsync(http));
        relay = new PartyRelay(app, room ?? PartyCode.NewDirect(new IPEndPoint(IPAddress.Loopback, 1))) { ServesPlain = room == null, IsRoom = room == null };
        try { await app.StartAsync(ct); }
        catch (Exception ex)
        {
            await app.DisposeAsync();
            // IPv6 is switched off on some computers.
            if (ipv6 && ex is SocketException { SocketErrorCode: SocketError.AddressFamilyNotSupported or SocketError.AddressNotAvailable })
                return await StartOnAsync(port, ct, room, ipv6: false);
            throw;
        }
        relay.Port = new Uri(app.Urls.First().Replace("[::]", "localhost")).Port;
        return relay;
    }

    public int Port { get; private set; }
    /// <summary>People meet here. False when it only plays an online room's file.</summary>
    private bool IsRoom { get; init; }

    /// <summary>The room's code for someone who reaches this computer at that address.</summary>
    public PartyCode CodeFor(IPAddress address) => Code.At(new IPEndPoint(address, Port));

    private async Task HandleAsync(HttpContext http)
    {
        var path = http.Request.Path.Value ?? "";
        if (IsRoom && path == $"/party/{Code.RoomId}" && http.WebSockets.IsWebSocketRequest) { await CarryAsync(http); return; }
        if (_share is { } share && path.StartsWith($"/share/{Code.MediaToken}/{share.Salt}/", StringComparison.Ordinal)
            && long.TryParse(path[(path.LastIndexOf('/') + 1)..], System.Globalization.NumberStyles.None, null, out var index))
        {
            await PlayPieceAsync(http, share, index);
            return;
        }
        if (ServesPlain && path == $"/media/{Code.MediaToken}" && SharedFile is { } file && File.Exists(file))
        {
            await Results.File(file, "application/octet-stream", enableRangeProcessing: true).ExecuteAsync(http);
            return;
        }
        http.Response.StatusCode = 404;
    }

    private async Task PlayPieceAsync(HttpContext http, PartyShare share, long index)
    {
        byte[]? piece = null;
        await _reading.WaitAsync(http.RequestAborted);
        try { piece = await share.SealAsync(index, http.RequestAborted); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* moved or deleted meanwhile */ }
        finally { _reading.Release(); }
        if (piece == null) { http.Response.StatusCode = 404; return; }
        http.Response.ContentType = "application/octet-stream";
        http.Response.ContentLength = piece.Length;
        await http.Response.Body.WriteAsync(piece, http.RequestAborted);
    }

    private async Task CarryAsync(HttpContext http)
    {
        if (_lines.Count >= MaxGuests) { http.Response.StatusCode = 503; return; }
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        var id = Guid.NewGuid();
        _lines[id] = new Line(socket);
        var buffer = new byte[MaxMessage];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var length = 0;
                while (true)
                {
                    if (length == buffer.Length) return; // nothing of ours is this long
                    var part = await socket.ReceiveAsync(buffer.AsMemory(length), http.RequestAborted);
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    length += part.Count;
                    if (part.EndOfMessage) break;
                }
                var message = buffer.AsSpan(0, length).ToArray();
                await Task.WhenAll(_lines.Where(l => l.Key != id).Select(l => PassOnAsync(l.Value, message)));
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
        finally { _lines.TryRemove(id, out _); }
    }

    /// <summary>One guest on a bad line mustn't hold up the others' messages for long.</summary>
    private static async Task PassOnAsync(Line line, byte[] message)
    {
        if (!await line.Sending.WaitAsync(2000)) return;
        try
        {
            using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (line.Socket.State == WebSocketState.Open) await line.Socket.SendAsync(message, WebSocketMessageType.Text, true, brief.Token);
        }
        catch { /* its own loop notices */ }
        finally { line.Sending.Release(); }
    }

    /// <summary>This computer's addresses a friend could reach, the most likely first. VPN addresses come last.</summary>
    public static List<IPAddress> Addresses() => PartyReach.List().Select(a => a.Address).ToList();

    public async ValueTask DisposeAsync()
    {
        using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await _app.StopAsync(brief.Token); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
    }

    private sealed class QuietLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
