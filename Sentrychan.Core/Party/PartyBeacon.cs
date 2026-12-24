using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Sentrychan.Core.Party;

/// <summary>A room someone on this network opened to everyone here.</summary>
public sealed record NearbyParty(string Code, string Host, string Title, DateTime Seen);

/// <summary>
/// Tells the local network about an open room, and finds the ones others opened. Only while a room is
/// announced or the party page is on screen; nothing is sent or listened for otherwise.
/// </summary>
public sealed class PartyBeacon(ILogger<PartyBeacon> logger) : IDisposable
{
    private const int Port = 17742;
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(2), Stale = TimeSpan.FromSeconds(7);

    private sealed record Shout(int V, string Code, string Host, string Title);

    private readonly object _gate = new();
    private readonly Dictionary<string, NearbyParty> _found = [];
    private CancellationTokenSource? _announcing, _listening;

    public event Action? Changed;
    public List<NearbyParty> Found { get { lock (_gate) return [.. _found.Values.OrderBy(p => p.Host)]; } }

    public void Announce(PartyCode code, string host, string title)
    {
        StopAnnouncing();
        var stop = _announcing = new CancellationTokenSource();
        var data = JsonSerializer.SerializeToUtf8Bytes(new Shout(PartyMessage.CurrentVersion, code.ToString(), host, title));
        _ = Task.Run(async () =>
        {
            try
            {
                using var udp = new UdpClient { EnableBroadcast = true };
                while (true)
                {
                    try { await udp.SendAsync(data, new IPEndPoint(IPAddress.Broadcast, Port), stop.Token); }
                    catch (SocketException ex) { logger.LogDebug(ex, "Couldn't announce the party on this network"); }
                    await Task.Delay(Every, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    public void StopAnnouncing() { _announcing?.Cancel(); _announcing = null; }

    public void Listen()
    {
        if (_listening != null) return;
        var stop = _listening = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                using var udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
                while (true)
                {
                    using var round = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    round.CancelAfter(Every);
                    try { Take((await udp.ReceiveAsync(round.Token)).Buffer); }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
                    Forget();
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException ex) { logger.LogInformation(ex, "Can't look for parties on this network"); }
        });
    }

    public void StopListening()
    {
        _listening?.Cancel();
        _listening = null;
        lock (_gate) _found.Clear();
        Changed?.Invoke();
    }

    private void Take(byte[] data)
    {
        Shout? s;
        try { s = JsonSerializer.Deserialize<Shout>(data); } catch (JsonException) { return; }
        if (s == null || PartyCode.Parse(s.Code) is not { IsDirect: true }) return;
        bool isNew;
        lock (_gate)
        {
            isNew = !_found.ContainsKey(s.Code);
            _found[s.Code] = new NearbyParty(s.Code, Short(s.Host), Short(s.Title), DateTime.UtcNow);
        }
        if (isNew) Changed?.Invoke();
        static string Short(string t) => t.Length > 60 ? t[..60] : t;
    }

    private void Forget()
    {
        bool any;
        lock (_gate)
        {
            var gone = _found.Values.Where(p => DateTime.UtcNow - p.Seen > Stale).Select(p => p.Code).ToList();
            foreach (var c in gone) _found.Remove(c);
            any = gone.Count > 0;
        }
        if (any) Changed?.Invoke();
    }

    public void Dispose() { _announcing?.Cancel(); _listening?.Cancel(); }
}
