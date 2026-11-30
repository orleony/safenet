using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace SafeNet;

internal sealed record NetworkResolver(string Address, string AdapterName, bool IsTunnel);

internal sealed record NetworkFacts(
    bool Online, string? AdapterId, string? AdapterName, string? Gateway, string? Subnet,
    string? GatewayMac, bool HasTunnel, bool HasGlobalIpv6, bool HasProxy,
    IReadOnlyList<NetworkResolver> DnsServers);

internal static class DiagnosticsNetwork
{
    private sealed record Adapter(NetworkInterface Device, IPInterfaceProperties Properties, int? Index, bool Tunnel);

    internal static NetworkFacts Read(IReadOnlyList<TrustedNetwork>? trusted = null)
    {
        Adapter[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces()
                .Where(device => device.OperationalStatus == OperationalStatus.Up
                    && device.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(ReadAdapter).OfType<Adapter>().ToArray();
        }
        catch (NetworkInformationException)
        {
            adapters = [];
        }

        var hasTunnel = adapters.Any(adapter => adapter.Tunnel);
        var globalIpv6 = adapters.Any(adapter => adapter.Properties.UnicastAddresses
            .Any(entry => IsGlobalIpv6(entry.Address)));
        var online = adapters.Any(adapter => adapter.Properties.UnicastAddresses.Any(entry => IsUsable(entry.Address)));
        var dns = adapters.SelectMany(adapter => adapter.Properties.DnsAddresses
                .Select(server => new NetworkResolver(server.ToString(), adapter.Device.Name, adapter.Tunnel)))
            .Distinct().ToArray();
        var routeIndex = BestInterface(IPAddress.Parse("1.1.1.1"));
        var active = routeIndex is int index ? adapters.FirstOrDefault(adapter => adapter.Index == index) : null;
        var gateway = active?.Properties.GatewayAddresses
            .Select(entry => entry.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && IsUsable(address));
        var local = active?.Properties.UnicastAddresses.FirstOrDefault(entry =>
            gateway is not null && entry.Address.AddressFamily == AddressFamily.InterNetwork
            && entry.PrefixLength is > 0 and <= 32 && IPv4Network(entry.Address, entry.PrefixLength).Contains(gateway));
        var subnet = local is null ? null : IPv4Network(local.Address, local.PrefixLength).ToString();
        var stable = active is { Tunnel: false } && gateway is not null && local is not null;
        string? mac = null;
        if (stable && active!.Index is int activeIndex)
        {
            // A known-looking network must confirm its gateway on this link, rather than reusing
            // the cached ARP entry of a prior Wi-Fi with the same gateway address and subnet.
            var candidate = trusted?.Any(rule =>
                string.Equals(rule.AdapterId, active.Device.Id, StringComparison.OrdinalIgnoreCase)
                && rule.Gateway == gateway!.ToString() && rule.Subnet == subnet) == true;
            mac = candidate ? ResolveFreshGatewayMac(gateway!, local!.Address, activeIndex)
                : ReadGatewayMac(gateway!, local!.Address);
        }

        return new NetworkFacts(online, active?.Device.Id, active?.Device.Name, gateway?.ToString(),
            subnet, mac, hasTunnel, globalIpv6, HasProxy(), dns);
    }

    internal static bool IsTrusted(NetworkFacts facts, IEnumerable<TrustedNetwork> trusted)
    {
        if (!facts.Online || facts.AdapterId is null || !IPAddress.TryParse(facts.Gateway, out var gateway)
            || facts.GatewayMac is not { } mac || !IsMac(mac)
            || !IPNetwork.TryParse(facts.Subnet, out var subnet) || subnet.PrefixLength == 0 || !subnet.Contains(gateway))
        {
            return false;
        }

        return trusted.Any(rule => string.Equals(rule.AdapterId, facts.AdapterId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(rule.Gateway, facts.Gateway, StringComparison.Ordinal)
            && string.Equals(rule.GatewayMac, mac, StringComparison.OrdinalIgnoreCase)
            && IPNetwork.TryParse(rule.Subnet, out var storedSubnet) && storedSubnet.Equals(subnet));
    }

    internal static TrustedNetwork? CreateTrustedNetwork(string name, NetworkFacts facts)
    {
        if (string.IsNullOrWhiteSpace(name) || facts.AdapterId is null || facts.Gateway is null
            || facts.Subnet is null || facts.GatewayMac is null)
        {
            return null;
        }

        var trusted = new TrustedNetwork(name.Trim(), facts.AdapterId, facts.Gateway, facts.Subnet, facts.GatewayMac);
        return IsTrusted(facts, [trusted]) ? trusted : null;
    }

    internal static bool DetectDnsLeak(NetworkFacts facts)
    {
        if (!facts.HasTunnel)
            return false;

        // Windows can query other interfaces when the preferred resolver does not reply.
        var tunnelServers = facts.DnsServers.Where(server => server.IsTunnel)
            .Select(server => server.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return facts.DnsServers.Any(server => !server.IsTunnel && !tunnelServers.Contains(server.Address)
            && IPAddress.TryParse(server.Address, out var address) && IsUsable(address) && !IsFakeIpDns(address));
    }

    private static bool IsFakeIpDns(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 198 && bytes[1] is 18 or 19;
    }

    private static Adapter? ReadAdapter(NetworkInterface device)
    {
        try
        {
            var properties = device.GetIPProperties();
            var ip4 = device.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties() : null;
            var name = $"{device.Name} {device.Description}";
            var tunnel = device.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
                || new[] { "WireGuard", "Wintun", "TAP-Windows", "OpenVPN", "Tailscale", "TUN Adapter" }
                    .Any(label => name.Contains(label, StringComparison.OrdinalIgnoreCase));
            return new Adapter(device, properties, ip4?.Index, tunnel);
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static bool IsUsable(IPAddress address) =>
        !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Any)
        && !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6LinkLocal
        && !(address.AddressFamily == AddressFamily.InterNetwork
            && address.GetAddressBytes() is [169, 254, _, _]);

    private static bool IsGlobalIpv6(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 && (address.GetAddressBytes()[0] & 0xe0) == 0x20;

    private static IPNetwork IPv4Network(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var index = 0; index < bytes.Length; index++)
        {
            var bits = Math.Clamp(prefix - index * 8, 0, 8);
            bytes[index] &= (byte)(0xff << (8 - bits));
        }

        return new IPNetwork(new IPAddress(bytes), prefix);
    }

    private static bool HasProxy()
    {
        try
        {
            var service = new Uri("https://www.cloudflare.com/");
            return !HttpClient.DefaultProxy.IsBypassed(service);
        }
        catch (Exception error) when (error is PlatformNotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    private static int? BestInterface(IPAddress address)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        return GetBestInterface(BitConverter.ToUInt32(address.GetAddressBytes()), out var index) == 0
            && index <= int.MaxValue ? (int)index : null;
    }

    private static string? ReadGatewayMac(IPAddress gateway, IPAddress source)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        byte[] bytes = new byte[8];
        uint length = (uint)bytes.Length;
        if (SendARP(BitConverter.ToUInt32(gateway.GetAddressBytes()),
                    BitConverter.ToUInt32(source.GetAddressBytes()), bytes, ref length) != 0 || length != 6)
        {
            return null;
        }

        return FormatMac(bytes);
    }

    private static string? ResolveFreshGatewayMac(IPAddress gateway, IPAddress source, int index)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        const ushort afInet = 2;
        var neighbor = new NeighborRow
        {
            Address = new SocketAddress { Family = afInet, Ipv4 = BitConverter.ToUInt32(gateway.GetAddressBytes()) },
            InterfaceIndex = (uint)index,
            PhysicalAddress = new byte[32]
        };
        var local = new SocketAddress { Family = afInet, Ipv4 = BitConverter.ToUInt32(source.GetAddressBytes()) };
        if (ResolveIpNetEntry2(ref neighbor, ref local) != 0 || neighbor.PhysicalAddressLength != 6)
            return null;

        return FormatMac(neighbor.PhysicalAddress);
    }

    private static string? FormatMac(byte[] bytes)
    {
        var address = string.Join(":", bytes.Take(6).Select(value => value.ToString("x2")));
        return IsMac(address) ? address : null;
    }

    private static bool IsMac(string address)
    {
        var parts = address.Split(':');
        return parts.Length == 6 && parts.All(part => part.Length == 2 && part.All(Uri.IsHexDigit))
            && parts.Any(part => part != "00")
            && parts.Any(part => !part.Equals("ff", StringComparison.OrdinalIgnoreCase))
            && int.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out var firstByte)
            && (firstByte & 1) == 0;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterface(uint destination, out uint index);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SendARP(uint destination, uint source, [Out] byte[] mac, ref uint macLength);

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct SocketAddress
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public uint Ipv4;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NeighborRow
    {
        public SocketAddress Address;
        public uint InterfaceIndex;
        public ulong InterfaceLuid;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] PhysicalAddress;
        public uint PhysicalAddressLength;
        public uint State;
        public byte Flags;
        public uint ReachabilityTime;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ResolveIpNetEntry2(ref NeighborRow row, ref SocketAddress source);
}
