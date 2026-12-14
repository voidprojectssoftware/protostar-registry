using System.Net;
using System.Net.Sockets;

namespace Protostar.Registry.Api.Identity;

/// <summary>Which IP addresses are on the public internet, and so may be fetched from on a client's say-so.</summary>
/// <remarks>
/// A client's metadata document URL is chosen by whoever starts a sign-in, so fetching it must not reach the registry
/// itself, its network, or a cloud metadata service (server-side request forgery, draft-ietf-oauth-client-id-metadata-document
/// section 6). Everything below is refused: this host, private and shared networks, link-local (169.254.169.254 is a cloud
/// metadata address), multicast, documentation, benchmarking and reserved ranges, and the IPv6 forms that carry an IPv4
/// address (mapped, NAT64, 6to4, Teredo) when the address they carry is refused.
/// </remarks>
public static class PublicAddress
{
    private static readonly (IPAddress Network, int Prefix)[] RefusedV4 =
    [
        (IPAddress.Parse("0.0.0.0"), 8),        // "this network"
        (IPAddress.Parse("10.0.0.0"), 8),       // private
        (IPAddress.Parse("100.64.0.0"), 10),    // shared address space (carrier NAT)
        (IPAddress.Parse("127.0.0.0"), 8),      // loopback
        (IPAddress.Parse("169.254.0.0"), 16),   // link-local, cloud metadata
        (IPAddress.Parse("172.16.0.0"), 12),    // private
        (IPAddress.Parse("192.0.0.0"), 24),     // IETF protocol assignments
        (IPAddress.Parse("192.0.2.0"), 24),     // documentation
        (IPAddress.Parse("192.88.99.0"), 24),   // 6to4 relay anycast
        (IPAddress.Parse("192.168.0.0"), 16),   // private
        (IPAddress.Parse("198.18.0.0"), 15),    // benchmarking
        (IPAddress.Parse("198.51.100.0"), 24),  // documentation
        (IPAddress.Parse("203.0.113.0"), 24),   // documentation
        (IPAddress.Parse("224.0.0.0"), 4),      // multicast
        (IPAddress.Parse("240.0.0.0"), 4),      // reserved, and broadcast
    ];

    private static readonly (IPAddress Network, int Prefix)[] RefusedV6 =
    [
        (IPAddress.Parse("::"), 128),           // unspecified
        (IPAddress.Parse("::1"), 128),          // loopback
        (IPAddress.Parse("100::"), 64),         // discard
        (IPAddress.Parse("2001:db8::"), 32),    // documentation
        (IPAddress.Parse("fc00::"), 7),         // unique local
        (IPAddress.Parse("fe80::"), 10),        // link-local
        (IPAddress.Parse("fec0::"), 10),        // site-local (deprecated)
        (IPAddress.Parse("ff00::"), 8),         // multicast
    ];

    /// <summary>Whether <paramref name="address"/> is a public internet address.</summary>
    public static bool Is(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !RefusedV4.Any(range => InRange(address, range.Network, range.Prefix));
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        if (address.IsIPv4MappedToIPv6)
            return Is(address.MapToIPv4());
        if (Embedded(address) is { } carried)
            return Is(carried);
        return !RefusedV6.Any(range => InRange(address, range.Network, range.Prefix));
    }

    // The IPv4 address an IPv6 transition form carries: NAT64 (64:ff9b::/96), 6to4 (2002::/16) and Teredo (2001::/32, the client
    // address inverted). An IPv4-compatible address (::a.b.c.d, deprecated) counts too.
    private static IPAddress? Embedded(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (InRange(address, IPAddress.Parse("64:ff9b::"), 96) || InRange(address, IPAddress.Parse("::"), 96))
            return new IPAddress(bytes[12..16]);
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
            return new IPAddress(bytes[2..6]);
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0 && bytes[3] == 0)
            return new IPAddress(bytes[12..16].Select(b => (byte)~b).ToArray());
        return null;
    }

    private static bool InRange(IPAddress address, IPAddress network, int prefix)
    {
        var a = address.GetAddressBytes();
        var n = network.GetAddressBytes();
        if (a.Length != n.Length)
            return false;
        for (var bit = 0; bit < prefix; bit++)
        {
            var mask = 0x80 >> (bit % 8);
            if ((a[bit / 8] & mask) != (n[bit / 8] & mask))
                return false;
        }

        return true;
    }
}
