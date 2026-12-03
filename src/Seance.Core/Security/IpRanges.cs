using System.Net;
using System.Net.Sockets;

namespace Seance.Core.Security;

/// <summary>Decides whether an IP address is off-limits for outbound requests.</summary>
public static class IpRanges
{
    private static readonly (IPAddress Net, int Bits)[] Blocked =
    [
        (IPAddress.Parse("0.0.0.0"), 8),        // "this" network
        (IPAddress.Parse("10.0.0.0"), 8),       // RFC1918
        (IPAddress.Parse("100.64.0.0"), 10),    // CGNAT
        (IPAddress.Parse("127.0.0.0"), 8),      // loopback
        (IPAddress.Parse("169.254.0.0"), 16),   // link-local, AWS IMDS
        (IPAddress.Parse("172.16.0.0"), 12),    // RFC1918
        (IPAddress.Parse("192.0.0.0"), 24),     // IETF protocol assignments
        (IPAddress.Parse("192.0.2.0"), 24),     // TEST-NET-1
        (IPAddress.Parse("192.168.0.0"), 16),   // RFC1918
        (IPAddress.Parse("198.18.0.0"), 15),    // benchmarking
        (IPAddress.Parse("198.51.100.0"), 24),  // TEST-NET-2
        (IPAddress.Parse("203.0.113.0"), 24),   // TEST-NET-3
        (IPAddress.Parse("224.0.0.0"), 4),      // multicast
        (IPAddress.Parse("240.0.0.0"), 4),      // reserved + broadcast
        (IPAddress.Parse("::"), 128),           // unspecified
        (IPAddress.Parse("::1"), 128),          // loopback
        (IPAddress.Parse("fe80::"), 10),        // link-local
        (IPAddress.Parse("fc00::"), 7),         // unique local
        (IPAddress.Parse("ff00::"), 8),         // multicast
        (IPAddress.Parse("2001:db8::"), 32),    // documentation
        (IPAddress.Parse("64:ff9b::"), 96),     // NAT64 (can embed private IPv4)
    ];

    public static bool IsBlocked(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            else if (IsIPv4Compatible(address)) return true;
        }

        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            return true;

        var bytes = address.GetAddressBytes();
        foreach (var (net, bits) in Blocked)
        {
            if (net.AddressFamily != address.AddressFamily) continue;
            if (Matches(bytes, net.GetAddressBytes(), bits)) return true;
        }
        return false;
    }

    // Deprecated ::a.b.c.d form (first 96 bits zero). Treat all of it as blocked.
    private static bool IsIPv4Compatible(IPAddress a)
    {
        var b = a.GetAddressBytes();
        for (var i = 0; i < 12; i++) if (b[i] != 0) return false;
        return true;
    }

    private static bool Matches(byte[] addr, byte[] net, int bits)
    {
        var full = bits / 8;
        for (var i = 0; i < full; i++) if (addr[i] != net[i]) return false;
        var rem = bits % 8;
        if (rem == 0) return true;
        var mask = (byte)(0xFF << (8 - rem));
        return (addr[full] & mask) == (net[full] & mask);
    }
}
