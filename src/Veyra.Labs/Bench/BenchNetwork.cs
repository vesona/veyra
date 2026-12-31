using System.Net;
using Veyra.Labs.Simulated;

namespace Veyra.Labs.Bench;

/// <summary>How far something sent gets.</summary>
internal enum Way
{
    /// <summary>It arrives, and the answer can come back.</summary>
    Open,
    /// <summary>The sender has no address or no way towards that network.</summary>
    NoRoute,
    /// <summary>Nothing on the sender's own network has that address, or its router does not answer.</summary>
    NoHost,
    /// <summary>It is sent and nothing comes back: a rule, a wrong gateway at the far end, or nobody there.</summary>
    Lost,
}

/// <summary>Where it ends: a machine in the rack, the router itself or the internet, and the cables on the way.</summary>
/// <param name="Via">The router that carried it from one network to another, when one did.</param>
internal sealed record Route(Way Way, string? Node, SimMachine? Machine, string[] Cables, string From, string? Via = null);

/// <summary>
/// What reaches what. The switch and router rules are those of the network builder (web/src/site/wired.ts), so a
/// network that works there works here: access ports and trunks, a router with one network for each VLAN, and rules
/// between them.
/// </summary>
public sealed partial class SimBench
{
    public const string Internet = "internet";

    /// <summary>A cable's far end that is not a switch: the VLAN tag it arrives with (none when untagged) and the cables on the way.</summary>
    private sealed record Arrival(string Node, int Port, int? Tag, string[] Path);

    private BenchCable? CableAt(BenchEnd end) => _cables.Find(c => c.A == end || c.B == end);

    private static BenchEnd FarEnd(BenchCable cable, BenchEnd end) => cable.A == end ? cable.B : cable.A;

    // Everywhere a frame sent untagged out of one port gets to. Switches pass it on by their port settings.
    private List<Arrival> Flood(BenchEnd from)
    {
        var found = new List<Arrival>();
        var seen = new HashSet<(string, int)>();
        var queue = new Queue<(BenchEnd End, int? Tag, string[] Path)>();
        queue.Enqueue((from, null, []));
        while (queue.Count > 0)
        {
            var (end, tag, path) = queue.Dequeue();
            if (CableAt(end) is not { } cable) continue;
            var to = FarEnd(cable, end);
            string[] way = [.. path, cable.Id];
            if (!_switches.TryGetValue(to.Node, out var settings)) { found.Add(new(to.Node, to.Port, tag, way)); continue; }
            var config = settings.Running;
            var entry = config.Ports[to.Port - 1];
            if (!entry.Up || (entry.Mode == "access" && tag is not null)) continue;
            var vlan = entry.Mode == "access" ? entry.Vlan : tag ?? 1;
            if (!config.Vlans.ContainsKey(vlan) || !seen.Add((to.Node, vlan))) continue;
            for (var i = 0; i < config.Ports.Length; i++)
            {
                var port = config.Ports[i];
                if (i + 1 == to.Port || !port.Up || (port.Mode == "access" && port.Vlan != vlan)) continue;
                queue.Enqueue((new(to.Node, i + 1), port.Mode == "trunk" && vlan != 1 ? vlan : null, way));
            }
        }
        return found;
    }

    /// <summary>Whether a machine's cable is alive: plugged in, and the switch port at its far end is on.</summary>
    private bool Lit(string node)
    {
        var end = new BenchEnd(node, 1);
        if (CableAt(end) is not { } cable) return false;
        var far = FarEnd(cable, end);
        return !_switches.TryGetValue(far.Node, out var settings) || settings.Running.Ports[far.Port - 1].Up;
    }

    // The router network that a machine's own cable lands on, if it lands on one.
    private (string Router, RouterNet Net, string[] Path)? GatewayOf(string node)
    {
        foreach (var at in Flood(new(node, 1)))
            if (_routers.TryGetValue(at.Node, out var router) && router.Nets.FirstOrDefault(n => n.Vlan == (at.Tag ?? 1)) is { } net)
                return (at.Node, net, at.Path);
        return null;
    }

    /// <summary>The address a machine has now: the one it was given, one the router leases, or one it made up.</summary>
    private BenchAddress AddressOf(string node)
    {
        var nic = _machines[node].Machine.BenchNic();
        var cabled = nic.Up && Lit(node);
        if (!nic.Dhcp)
        {
            var parts = nic.Addresses.FirstOrDefault(a => !a.Contains(':'))?.Split('/');
            return new(node, cabled, parts?[0], parts is { Length: 2 } && int.TryParse(parts[1], out var bits) ? bits : 32,
                nic.Gateway, nic.Dns, false);
        }
        if (!cabled) return new(node, false, null, 0, null, [], true);
        var at = _nodes.Where(n => BenchKind.IsMachine(n.Kind)).TakeWhile(n => n.Id != node).Count();
        return GatewayOf(node) is { Net.Dhcp: true } way
            ? new(node, true, Host(way.Net.Ip, 101 + at), 24, way.Net.Ip, [way.Net.Ip], true)
            : new(node, true, $"169.254.{10 + at}.7", 16, null, [], true);
    }

    private static string Host(string routerIp, int last) => routerIp[..(routerIp.LastIndexOf('.') + 1)] + last;

    private static bool Within(string address, string other, int bits)
    {
        if (!IPAddress.TryParse(address, out var a) || !IPAddress.TryParse(other, out var b) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var (x, y) = (a.GetAddressBytes(), b.GetAddressBytes());
        for (var i = 0; i < 4 && bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : 0xFF << (8 - bits) & 0xFF;
            if ((x[i] & mask) != (y[i] & mask)) return false;
        }
        return true;
    }

    private static bool IsPrivate(string ip) => Within(ip, "10.0.0.0", 8) || Within(ip, "172.16.0.0", 12) || Within(ip, "192.168.0.0", 16)
        || Within(ip, "169.254.0.0", 16) || Within(ip, "127.0.0.0", 8);

    private static bool Allowed(RouterSettings router, string from, string to) =>
        router.Rules.FirstOrDefault(r => r.From == from && r.To == to)?.Action == "Allow";

    // A machine being set up is not in the rack yet, and has nothing from it.
    internal BenchAddress AddressNow(string node) => _machines.ContainsKey(node) ? AddressOf(node) : new(node, false, null, 0, null, [], false);

    /// <summary>The way from a machine to an address.</summary>
    internal Route RouteTo(string from, string address)
    {
        var mine = AddressOf(from);
        Route No(Way way) => new(way, null, null, [], mine.Address ?? "");
        if (mine.Address is null) return No(Way.NoRoute);
        if (address == mine.Address || address.StartsWith("127.", StringComparison.Ordinal))
            return new(Way.Open, from, _machines[from].Machine, [], mine.Address);
        var segment = mine.Cabled ? Flood(new(from, 1)) : [];
        Route Arrives(string node, IEnumerable<string> cables, SimMachine? machine = null) => new(Way.Open, node, machine, [.. cables.Distinct()], mine.Address);

        // On the sender's own network: whoever answers to the address, straight through cables and switches.
        if (Within(address, mine.Address, mine.Prefix))
        {
            foreach (var at in segment)
            {
                if (_routers.TryGetValue(at.Node, out var here))
                {
                    if (here.Nets.Any(n => n.Vlan == (at.Tag ?? 1) && n.Ip == address)) return Arrives(at.Node, at.Path);
                }
                else if (at.Tag is null && AddressOf(at.Node) is { Cabled: true } other && other.Address == address)
                    // The answer is only sent back if the far end can find the sender.
                    return Within(mine.Address, address, other.Prefix) || other.Gateway is not null
                        ? Arrives(at.Node, at.Path, _machines[at.Node].Machine) : No(Way.Lost);
            }
            return No(mine.Cabled ? Way.NoHost : Way.NoRoute);
        }

        // Elsewhere: through the gateway, which has to be a router address this machine can reach.
        if (mine.Gateway is null || !mine.Cabled) return No(Way.NoRoute);
        foreach (var at in segment)
        {
            if (!_routers.TryGetValue(at.Node, out var router)) continue;
            if (router.Nets.FirstOrDefault(n => n.Vlan == (at.Tag ?? 1) && n.Ip == mine.Gateway) is not { } near) continue;
            // The router only answers addresses of the network it looks after there.
            if (!Within(mine.Address, near.Ip, 24)) return No(Way.Lost);
            if (router.Nets.FirstOrDefault(n => Within(address, n.Ip, 24)) is not { } far)
            {
                if (IsPrivate(address) || !router.Internet || !Allowed(router, near.Name, "Internet")) return No(Way.Lost);
                return Arrives(Internet, at.Path);
            }
            if (far != near && !Allowed(router, near.Name, far.Name)) return No(Way.Lost);
            if (address == far.Ip) return Arrives(at.Node, at.Path);
            foreach (var node in _nodes.Where(n => BenchKind.IsMachine(n.Kind) && n.Id != from))
                if (AddressOf(node.Id) is { Cabled: true } other && other.Address == address && GatewayOf(node.Id) is { } back && back.Net.Vlan == far.Vlan && back.Router == at.Node)
                    return other.Gateway == far.Ip ? Arrives(node.Id, [.. at.Path, .. back.Path], _machines[node.Id].Machine) with { Via = far == near ? null : at.Node } : No(Way.Lost);
            return No(Way.Lost);
        }
        return No(Way.NoHost);
    }

    /// <summary>The address a name has on the router's name server, when this machine asks one it can reach.</summary>
    internal string? NameServerAnswer(string from, string name)
    {
        var mine = AddressOf(from);
        var server = mine.Dns.FirstOrDefault(d => _routers.Values.Any(r => r.Nets.Any(n => n.Ip == d)));
        if (server is null || RouteTo(from, server).Way != Way.Open) return null;
        var label = name.EndsWith(".lab", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        string? found = null;
        if (_machines.ContainsKey(label.ToLowerInvariant())) found = AddressOf(label.ToLowerInvariant()).Address;
        else if (_routers.ContainsKey(label.ToLowerInvariant())) found = server;
        Note(from, RouterName, $"name: {name}", found is null ? BenchResult.NotFound : BenchResult.Answered);
        return found;
    }

    private string RouterName => _routers.Keys.FirstOrDefault() ?? "router";
}
