using System.Net;
using System.Net.Sockets;

namespace Flock.Fleet;

/// <summary>
/// Wake-on-LAN for a machine that sleeps (the evening desktop): the magic packet (6 × 0xFF, then the MAC 16 times) as a
/// UDP broadcast, to the machine's own network broadcast address and to 255.255.255.255. No root needed. The MAC and
/// network come from <c>add-machine</c> (machines.json). Whether the machine wakes is up to its firmware and its NIC's
/// wake setting (<c>ethtool -s &lt;nic&gt; wol g</c>, root).
/// </summary>
public static class WakeOnLan
{
    public const int DefaultPort = 9;

    /// <summary>The 6 bytes of a MAC written as <c>aa:bb:cc:dd:ee:ff</c> or <c>aa-bb-…</c>, or null.</summary>
    public static byte[]? ParseMac(string? mac)
    {
        var parts = mac?.Split(':', '-');
        if (parts is not { Length: 6 })
            return null;
        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
            if (parts[i].Length != 2 || !byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber, null, out bytes[i]))
                return null;
        return bytes.All(b => b == 0) ? null : bytes;
    }

    public static byte[] Packet(byte[] mac)
    {
        var packet = new byte[6 + 16 * 6];
        Array.Fill(packet, (byte)0xFF, 0, 6);
        for (var i = 0; i < 16; i++)
            mac.CopyTo(packet, 6 + i * 6);
        return packet;
    }

    /// <summary>The broadcast address of an IPv4 network in CIDR form (<c>192.168.178.71/24</c> → 192.168.178.255), or null.</summary>
    public static string? Broadcast(string? cidr)
    {
        var parts = cidr?.Split('/');
        if (parts is not { Length: 2 } || !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork
            || !int.TryParse(parts[1], out var prefix) || prefix is < 0 or > 32)
            return null;
        var bytes = ip.GetAddressBytes();
        var host = prefix == 32 ? 0u : uint.MaxValue >> prefix;
        var value = ((uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8 | bytes[3]) | host;
        return new IPAddress([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]).ToString();
    }

    /// <summary>Sends the magic packet three times to each target and 255.255.255.255; returns how many sends worked.</summary>
    public static async Task<int> SendAsync(string mac, IEnumerable<string?> targets, int port, CancellationToken ct)
    {
        var sent = 0;
        var bytes = ParseMac(mac) ?? throw new ArgumentException($"not a MAC address: {mac}", nameof(mac));
        var packet = Packet(bytes);
        using var udp = new UdpClient { EnableBroadcast = true };
        var addresses = targets.Append("255.255.255.255").OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        for (var round = 0; round < 3; round++)
        {
            foreach (var a in addresses)
            {
                if (!IPAddress.TryParse(a, out var ip))
                    continue; // a hand-edited machines.json; 255.255.255.255 still goes
                try { await udp.SendAsync(packet, new IPEndPoint(ip, port), ct); sent++; }
                catch (SocketException) { /* an address this machine cannot send to; the others may do */ }
            }
            await Task.Delay(100, ct);
        }
        return sent;
    }

    /// <summary>
    /// <c>flock fleet wake</c>: wakes the named machines (all registered ones with a MAC when none is named).
    /// </summary>
    public static async Task<int> CommandAsync(string? fleetFile, IReadOnlyList<string> names, int port, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        IReadOnlyList<RegisteredMachine> registry;
        try { registry = MachineRegistry.Load(fleetFile); }
        catch (FleetConfigException ex) { log.WriteLine($"flock: {ex.Message}"); return ExitCodes.Usage; }
        if (port is < 1 or > 65535)
        {
            log.WriteLine($"flock: --port {port} is not a port");
            return ExitCodes.Usage;
        }
        var chosen = names.Count == 0 ? registry.Where(m => m.Mac is not null).ToList() : registry.Where(m => names.Contains(m.Name)).ToList();
        var unknown = names.Except(registry.Select(m => m.Name)).ToList();
        foreach (var u in unknown)
            log.WriteLine($"flock: {u} is not in {MachineRegistry.PathFor(fleetFile)} (flock fleet add-machine records machines there)");
        if (chosen.Count == 0)
        {
            if (unknown.Count == 0)
                log.WriteLine("flock: no machine to wake (add-machine records each machine's MAC address; for older entries: flock fleet update --force, while they are on)");
            return ExitCodes.Usage;
        }
        var code = unknown.Count > 0 ? ExitCodes.Usage : ExitCodes.Passed;
        foreach (var m in chosen)
        {
            if (m.Mac is null)
            {
                log.WriteLine($"flock: {m.Name}: no MAC address recorded; flock fleet update {m.Name} --force records it, while the machine is on");
                code = ExitCodes.Usage;
                continue;
            }
            if (ParseMac(m.Mac) is null || await SendAsync(m.Mac, [m.Broadcast], port, ct) == 0)
            {
                log.WriteLine($"flock: {m.Name}: no wake packet went out ({(ParseMac(m.Mac) is null ? $"'{m.Mac}' is not a MAC address" : "this machine has no network to send it on")})");
                code = ExitCodes.Failed;
                continue;
            }
            stdout.WriteLine($"{m.Name}: wake packet sent to {m.Mac} ({m.Broadcast ?? "255.255.255.255"}:{port})");
        }
        return code;
    }
}
