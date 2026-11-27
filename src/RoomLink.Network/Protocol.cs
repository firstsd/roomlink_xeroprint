using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RoomLink.Network;

public sealed record PeerHello(int Protocol, Guid DeviceId, int Room, int Port, string? ActiveGroup,
    int HostRoom, string[] Groups, PeerEndpoint[]? KnownPeers = null, string? RoomName = null);
public sealed record PeerEndpoint(Guid DeviceId, string Address, int Port);
public sealed record PeerView(PeerHello Hello, string Address, bool Connected);
public sealed record BuzzPacket(Guid Id, int FromRoom, int ToRoom, string GroupId);
public sealed record NodeOptions(int Port = 45871, bool Discovery = true, bool LoopbackOnly = false,
    TimeSpan? Heartbeat = null, TimeSpan? PeerTimeout = null, string? RoomName = null);

public static class LanAddresses
{
    public static IEnumerable<(IPAddress Address, IPAddress Mask)> Interfaces() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
        .Select(a => (a.Address, a.IPv4Mask));

    public static bool IsLocal(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var target = address.GetAddressBytes();
        return Interfaces().Any(i =>
        {
            var own = i.Address.GetAddressBytes();
            var mask = i.Mask.GetAddressBytes();
            return Enumerable.Range(0, 4).All(n => (own[n] & mask[n]) == (target[n] & mask[n]));
        });
    }

    public static IEnumerable<IPAddress> Broadcasts() => Interfaces().Select(i =>
    {
        var address = i.Address.GetAddressBytes();
        var mask = i.Mask.GetAddressBytes();
        return new IPAddress(Enumerable.Range(0, 4).Select(n => (byte)(address[n] | ~mask[n])).ToArray());
    }).Append(IPAddress.Broadcast).Distinct();
}
