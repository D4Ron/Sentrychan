using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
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

    /// <summary>The room's secret. Its address is a placeholder: use <see cref="CodeFor"/>.</summary>
    private PartyCode Code { get; }
    /// <summary>The file guests may play. Null turns sharing off, also for someone watching right now.</summary>
    public string? SharedFile { get; set; }

    private PartyRelay(WebApplication app, PartyCode code) { _app = app; Code = code; }

    public static async Task<PartyRelay> StartAsync(ILogger logger, int port = PreferredPort, CancellationToken ct = default)
    {
        try { return await StartOnAsync(port, ct); }
        catch (Exception ex) when (port != 0 && ex is (IOException or SocketException))
        {
            logger.LogInformation("Port {Port} is taken; the party uses another one", port);
            return await StartOnAsync(0, ct);
        }
    }

    private static async Task<PartyRelay> StartOnAsync(int port, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Any, port));
        // The app's own shutdown ends the party; Ctrl+C handling here would fight it.
        builder.Services.Add(new(typeof(IHostLifetime), typeof(QuietLifetime), Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton));
        var app = builder.Build();
        PartyRelay? relay = null;
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.Run(http => relay!.HandleAsync(http));
        relay = new PartyRelay(app, PartyCode.NewDirect(new IPEndPoint(IPAddress.Loopback, 1)));
        try { await app.StartAsync(ct); } catch { await app.DisposeAsync(); throw; }
        relay.Port = new Uri(app.Urls.First()).Port;
        return relay;
    }

    public int Port { get; private set; }

    /// <summary>The room's code for someone who reaches this computer at that address.</summary>
    public PartyCode CodeFor(IPAddress address) => Code.At(new IPEndPoint(address, Port));

    private async Task HandleAsync(HttpContext http)
    {
        var path = http.Request.Path.Value ?? "";
        if (path == $"/party/{Code.RoomId}" && http.WebSockets.IsWebSocketRequest) { await CarryAsync(http); return; }
        if (path == $"/media/{Code.MediaToken}" && SharedFile is { } file && File.Exists(file))
        {
            await Results.File(file, "application/octet-stream", enableRangeProcessing: true).ExecuteAsync(http);
            return;
        }
        http.Response.StatusCode = 404;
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
    public static List<IPAddress> Addresses()
    {
        static bool Vpn(IPAddress a) { var b = a.GetAddressBytes(); return b[0] == 100 && b[1] is >= 64 and < 128; }
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => (HasGateway: n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)), Ips: n.GetIPProperties().UnicastAddresses))
                .OrderByDescending(n => n.HasGateway)
                .SelectMany(n => n.Ips.Select(u => u.Address))
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && a.GetAddressBytes() is not [169, 254, ..])
                .Distinct().OrderBy(Vpn).ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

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
