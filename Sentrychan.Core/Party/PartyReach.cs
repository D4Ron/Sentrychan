using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Sentrychan.Core.Party;

public enum ReachKind
{
    /// <summary>The same home network.</summary>
    Home,
    /// <summary>A private network made by a program such as Tailscale, ZeroTier, Radmin or Hamachi.</summary>
    Vpn,
    /// <summary>From anywhere, through a port the router has opened, or over IPv6.</summary>
    Internet,
    /// <summary>Leads to nobody: a virtual machine's network, or a VPN that only hides where you are.</summary>
    Nowhere,
}

/// <summary>One way to reach this computer.</summary>
public sealed record ReachAddress(IPAddress Address, ReachKind Kind, string Name)
{
    public string Label => Kind switch
    {
        ReachKind.Home => $"This network ({Address})",
        ReachKind.Vpn => $"{Name} ({Address})",
        _ => $"The internet ({Address})",
    };
}

/// <summary>Which of this computer's addresses a friend could use, and what for.</summary>
public static class PartyReach
{
    private static readonly (string Word, string Name)[] FriendVpns =
    [
        ("tailscale", "Tailscale"), ("zerotier", "ZeroTier"), ("radmin", "Radmin VPN"), ("hamachi", "Hamachi"), ("netbird", "NetBird"),
    ];
    private static readonly string[] Virtual = ["hyper-v", "vethernet", "vmware", "virtualbox", "wsl", "docker", "bluetooth", "pseudo-interface"];
    private static readonly string[] Hiding = ["nordlynx", "nordvpn", "proton", "mullvad", "expressvpn", "surfshark", "windscribe", "cloudflare"];

    internal static (ReachKind Kind, string Name) Classify(string adapter, string description, IPAddress address, bool hasGateway)
    {
        var text = $"{adapter} {description}".ToLowerInvariant();
        foreach (var (word, name) in FriendVpns) if (text.Contains(word)) return (ReachKind.Vpn, name);
        if (Hiding.Any(text.Contains) || (Virtual.Any(text.Contains) && !hasGateway)) return (ReachKind.Nowhere, adapter);
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return (ReachKind.Internet, adapter);
        var b = address.GetAddressBytes();
        // By their ranges, where the adapter was given another name.
        if (b[0] == 100 && b[1] is >= 64 and < 128 && !hasGateway) return (ReachKind.Vpn, "Tailscale");
        if (b[0] == 25 && !hasGateway) return (ReachKind.Vpn, "Hamachi");
        if (b[0] == 26 && !hasGateway) return (ReachKind.Vpn, "Radmin VPN");
        if (text.Contains("wireguard") || text.Contains("openvpn") || text.Contains("tap-windows")) return (ReachKind.Vpn, adapter);
        return IsPublic(address) ? (ReachKind.Internet, adapter) : hasGateway ? (ReachKind.Home, adapter) : (ReachKind.Nowhere, adapter);
    }

    /// <summary>Whether the internet knows this address: not one of a home, a provider's shared ones, or this computer.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return !address.IsIPv4MappedToIPv6 && (address.GetAddressBytes()[0] & 0xE0) == 0x20; // 2000::/3
        return address.GetAddressBytes() switch
        {
            [10, ..] or [127, ..] or [0, ..] or [192, 168, ..] or [169, 254, ..] => false,
            [172, >= 16 and < 32, ..] or [100, >= 64 and < 128, ..] => false,
            [>= 224, ..] => false,
            _ => true,
        };
    }

    /// <summary>The addresses worth giving to somebody, the nearest first. IPv6 only when asked for: a code can't hold one.</summary>
    public static List<ReachAddress> List(bool ipv6 = false)
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n =>
                {
                    var ip = n.GetIPProperties();
                    var gateway = ip.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
                    return ip.UnicastAddresses
                        .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork
                            ? u.Address.GetAddressBytes() is not [169, 254, ..]
                            : ipv6 && IsPublic(u.Address))
                        .Select(u => (u.Address, Is: Classify(n.Name, n.Description, u.Address, gateway)));
                })
                .Where(a => a.Is.Kind != ReachKind.Nowhere)
                .Select(a => new ReachAddress(a.Address, a.Is.Kind, a.Is.Name))
                .DistinctBy(a => a.Address).OrderBy(a => a.Kind).ToList();
        }
        catch (NetworkInformationException) { return []; }
    }
}
