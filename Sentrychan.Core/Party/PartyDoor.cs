using System.Net;
using Microsoft.Extensions.Logging;
using Mono.Nat;

namespace Sentrychan.Core.Party;

public enum DoorState
{
    Open,
    /// <summary>No router answered: it doesn't do this, or it's switched off in its settings (UPnP).</summary>
    NoAnswer,
    /// <summary>The router said no.</summary>
    Refused,
    /// <summary>The router's own address isn't on the internet: the provider shares one among many customers.</summary>
    SharedAddress,
}

/// <summary>
/// Asks the router to let friends in, for as long as a room is open: what a VPN between friends is
/// otherwise needed for. Torrents ask the same way, over the same library.
/// </summary>
public sealed class PartyDoor : IAsyncDisposable
{
    private static readonly List<INatDevice> Routers = [];
    private static TaskCompletionSource _found = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int _listening;

    /// <summary>
    /// Remembers routers from the start. Each is announced once, and usually it's the torrent engine's
    /// search that finds it, long before anyone opens a party.
    /// </summary>
    public static void Listen()
    {
        if (Interlocked.Exchange(ref _listening, 1) == 1) return;
        NatUtility.DeviceFound += (_, e) =>
        {
            lock (Routers) Routers.Add(e.Device);
            _found.TrySetResult();
        };
    }

    private INatDevice? _router;
    private Mapping? _mapping;

    public DoorState State { get; private init; }
    /// <summary>Where the internet finds this computer.</summary>
    public IPEndPoint? Address { get; private init; }

    public string Text => State switch
    {
        DoorState.Open => "Your router lets friends in while the room is open.",
        DoorState.SharedAddress => "Your internet provider shares one address among several customers, so friends can't reach this computer directly.",
        DoorState.Refused => "Your router refused to let friends in.",
        _ => "Your router didn't answer. The setting for it is usually called UPnP.",
    };

    public static async Task<PartyDoor> OpenAsync(int port, ILogger logger, CancellationToken ct = default)
    {
        Listen();
        List<INatDevice> routers;
        lock (Routers) routers = [.. Routers];
        if (routers.Count == 0)
        {
            // Never stopped again: the torrent engine shares this search and stops it itself.
            NatUtility.StartDiscovery();
            await Task.WhenAny(_found.Task, Task.Delay(TimeSpan.FromSeconds(6), ct));
            lock (Routers) routers = [.. Routers];
        }
        return await OpenOnAsync(routers, port, logger, ct);
    }

    internal static async Task<PartyDoor> OpenOnAsync(IReadOnlyList<INatDevice> routers, int port, ILogger logger, CancellationToken ct = default)
    {
        var state = DoorState.NoAnswer;
        // The one found last first: after moving to another network the earlier ones are gone.
        foreach (var router in routers.Reverse().Take(3))
        {
            try
            {
                var outside = await router.GetExternalIPAsync().WaitAsync(TimeSpan.FromSeconds(6), ct);
                if (!PartyReach.IsPublic(outside)) { state = DoorState.SharedAddress; continue; }
                if (await MapAsync(router, port, ct) is not { } mapping) { state = DoorState.Refused; continue; }
                logger.LogInformation("The router lets party guests in on port {Port}", mapping.PublicPort);
                return new PartyDoor { State = DoorState.Open, Address = new IPEndPoint(outside, mapping.PublicPort), _router = router, _mapping = mapping };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "A router didn't open the door");
            }
        }
        return new PartyDoor { State = state };
    }

    private static async Task<Mapping?> MapAsync(INatDevice router, int port, CancellationToken ct)
    {
        // Six hours, so a crash doesn't leave it open for good. Some routers only know "until told
        // otherwise", and the port can be taken by another computer in the house.
        foreach (var (outside, seconds) in new[] { (port, 6 * 3600), (port, 0), (Random.Shared.Next(20000, 60000), 0) })
        {
            try { return await router.CreatePortMapAsync(new Mapping(Protocol.Tcp, port, outside, seconds, "Sentrychan party")).WaitAsync(TimeSpan.FromSeconds(6), ct); }
            catch (Exception ex) when (ex is MappingException or TimeoutException) { }
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        var (router, mapping) = (_router, _mapping);
        (_router, _mapping) = (null, null);
        if (router == null || mapping == null) return;
        try { await router.DeletePortMapAsync(mapping).WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (Exception) { /* it ends by itself */ }
    }
}
