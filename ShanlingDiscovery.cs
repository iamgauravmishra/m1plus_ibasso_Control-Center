using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace DC07Pro.Wpf;

internal sealed record SyncLinkPlayer(string Name, string Host, int Port)
{
    /// <summary>"192.168.1.16", or "192.168.1.16:port" when the player uses another port.</summary>
    public string Endpoint => Port == ShanlingClient.DefaultPort ? Host : $"{Host}:{Port}";
}

/// <summary>
/// Finds a Shanling SyncLink player on the local network, the same way as the Omarchy panel:
/// a multicast and broadcast probe on UDP 1751, then a scan for TCP port 1751 in each directly
/// connected subnet if nothing answers.
/// </summary>
internal static class ShanlingDiscovery
{
    private static readonly IPAddress Group = IPAddress.Parse("239.250.255.225");
    private static readonly byte[] Probe = Encoding.ASCII.GetBytes("shanling_synclink");
    private const int Port = ShanlingClient.DefaultPort;

    private sealed record LocalInterface(string Name, IPAddress Address, IPAddress Mask)
    {
        public IPAddress Broadcast
        {
            get
            {
                byte[] address = Address.GetAddressBytes(), mask = Mask.GetAddressBytes();
                for (int i = 0; i < 4; i++) address[i] = (byte)(address[i] | ~mask[i]);
                return new IPAddress(address);
            }
        }
    }

    public static SyncLinkPlayer Discover(CancellationToken cancel = default)
    {
        var interfaces = LocalInterfaces();
        var found = ProbeUdp(interfaces, TimeSpan.FromSeconds(4.5), cancel);
        if (found.Count > 0)
        {
            var m1Plus = found.Where(IsM1Plus).ToList();
            if (m1Plus.Count >= 1) return m1Plus[0];
            if (found.Count == 1) return found[0];
            throw new InvalidOperationException(
                $"More than one SyncLink player was found: {string.Join(", ", found.Select(p => $"{p.Name} ({p.Host})"))}. Enter the M1 Plus's address.");
        }

        // Multicast got no answer (or the discovery port was busy): fall back to a TCP scan,
        // so a changed IP address never leaves the player unreachable.
        var hosts = ScanTcp(interfaces, cancel);
        if (hosts.Count > 0) return new SyncLinkPlayer("Shanling M1 Plus", hosts[0], Port);

        string searched = interfaces.Count > 0
            ? $" Networks checked: {string.Join(", ", interfaces.Select(i => $"{i.Name} ({i.Address})"))}."
            : " No active IPv4 network was found.";
        throw new InvalidOperationException(
            "No SyncLink player found. Check that the M1 Plus has SyncLink on and is on the same network." + searched);
    }

    private static bool IsM1Plus(SyncLinkPlayer player) =>
        player.Name.Replace(" ", "").Contains("m1plus", StringComparison.OrdinalIgnoreCase);

    private static List<LocalInterface> LocalInterfaces()
    {
        var result = new List<LocalInterface>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address)) continue;
                // 169.254.x.x means no DHCP answer on that adapter; nothing to find there.
                if (unicast.Address.GetAddressBytes() is [169, 254, ..]) continue;
                result.Add(new LocalInterface(nic.Name, unicast.Address, unicast.IPv4Mask));
            }
        }
        return result;
    }

    private static List<SyncLinkPlayer> ProbeUdp(List<LocalInterface> interfaces, TimeSpan duration, CancellationToken cancel)
    {
        var players = new Dictionary<(string, int), SyncLinkPlayer>();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.EnableBroadcast = true;
            // Replies may go to port 1751 rather than to the sender's port, so listen there.
            socket.Bind(new IPEndPoint(IPAddress.Any, Port));
        }
        catch (SocketException) { return []; }

        foreach (var nic in interfaces)
        {
            try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, nic.Address)); }
            catch (SocketException) { }
        }

        var deadline = DateTime.UtcNow + duration;
        var nextProbe = DateTime.MinValue;
        var buffer = new byte[2048];
        while (DateTime.UtcNow < deadline && !cancel.IsCancellationRequested)
        {
            if (DateTime.UtcNow >= nextProbe)
            {
                SendProbes(socket, interfaces);
                nextProbe = DateTime.UtcNow.AddMilliseconds(800);
            }
            if (!socket.Poll(250_000, SelectMode.SelectRead)) continue;
            EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
            int length;
            try { length = socket.ReceiveFrom(buffer, ref sender); }
            catch (SocketException) { continue; }
            if (length < 116) continue;

            // Reply layout: uint32 port, char[16] address, char[64] name, ...
            int port = BitConverter.ToInt32(buffer, 0);
            string host = CString(buffer, 4, 16);
            if (!IPAddress.TryParse(host, out _)) host = ((IPEndPoint)sender).Address.ToString();
            string name = CString(buffer, 20, 64);
            if (name.Length == 0) name = "Shanling player";
            if (port is < 1 or > 65535) continue;
            var player = new SyncLinkPlayer(name, host, port);
            players[(host, port)] = player;
            if (IsM1Plus(player)) return [player];
        }
        return players.Values.ToList();
    }

    private static void SendProbes(Socket socket, List<LocalInterface> interfaces)
    {
        if (interfaces.Count == 0)
        {
            TrySend(socket, new IPEndPoint(Group, Port));
            TrySend(socket, new IPEndPoint(IPAddress.Broadcast, Port));
            return;
        }
        foreach (var nic in interfaces)
        {
            try
            {
                // Send the multicast probe out of this adapter (option value: address in network order).
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                    BitConverter.ToInt32(nic.Address.GetAddressBytes(), 0));
            }
            catch (SocketException) { }
            TrySend(socket, new IPEndPoint(Group, Port));
            TrySend(socket, new IPEndPoint(nic.Broadcast, Port));
        }
    }

    private static void TrySend(Socket socket, IPEndPoint target)
    {
        try { socket.SendTo(Probe, target); }
        catch (SocketException) { }
    }

    private static string CString(byte[] data, int offset, int length)
    {
        int end = Array.IndexOf(data, (byte)0, offset, length);
        return Encoding.UTF8.GetString(data, offset, (end < 0 ? offset + length : end) - offset).Trim();
    }

    private static List<string> ScanTcp(List<LocalInterface> interfaces, CancellationToken cancel)
    {
        var targets = new List<(IPAddress Host, IPAddress Source)>();
        foreach (var nic in interfaces)
        {
            uint address = ToUInt(nic.Address), mask = ToUInt(nic.Mask);
            uint network = address & mask, broadcast = network | ~mask;
            long count = (long)broadcast - network - 1;
            // Skip very large networks; a /20 (4,094 hosts) is the most that is scanned.
            if (count is <= 0 or > 4094) continue;
            for (uint host = network + 1; host < broadcast; host++)
                if (host != address) targets.Add((FromUInt(host), nic.Address));
        }
        if (targets.Count == 0) return [];

        var open = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = cancel }, target =>
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                probe.Bind(new IPEndPoint(target.Source, 0));
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
                probe.ConnectAsync(new IPEndPoint(target.Host, Port), timeout.Token).AsTask().GetAwaiter().GetResult();
                open.Add(target.Host.ToString());
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
        });
        return open.OrderBy(h => ToUInt(IPAddress.Parse(h))).ToList();
    }

    private static uint ToUInt(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static IPAddress FromUInt(uint value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
}
