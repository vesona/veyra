using Veyra.Labs.Simulated;

namespace Veyra.Labs.Bench;

/// <summary>What can stand in the rack.</summary>
public static class BenchKind
{
    public const string Ubuntu = "ubuntu", Rocky = "rocky", Computer = "computer", Switch = "switch", Router = "router";
    public static bool IsMachine(string kind) => kind is Ubuntu or Rocky or Computer;
}

public sealed record BenchNode(string Id, string Kind);

/// <summary>One end of a cable. A machine and the router have port 1; a switch has ports 1 to 12.</summary>
public sealed record BenchEnd(string Node, int Port);

public sealed record BenchCable(string Id, BenchEnd A, BenchEnd B);

/// <summary>A switch port as the switch console keeps it. Mode is "access" or "trunk".</summary>
public sealed record SwitchPort(int Vlan = 1, string Mode = "access", bool Up = true, bool Secure = false, string? Name = null);

public sealed record SwitchConfig(Dictionary<int, string> Vlans, SwitchPort[] Ports, bool Stp = true, string? Hostname = null);

public sealed record SwitchSettings(SwitchConfig Running, SwitchConfig Startup);

/// <summary>One network the router looks after. VLAN 1 travels untagged.</summary>
public sealed record RouterNet(string Name, int Vlan, string Ip, bool Dhcp);

/// <summary>"To" is a network's name or "Internet". The first rule that fits decides, and what no rule fits is blocked.</summary>
public sealed record RouterRule(string From, string To, string Action);

public sealed record RouterSettings(RouterNet[] Nets, RouterRule[] Rules, bool Internet = true);

/// <summary>
/// Everything in the rack, to save a setup or to go back to a mark. Hosts is the last number of the address that the
/// router keeps for each machine. A setup saved without it gives them out again in the order of the rack.
/// </summary>
public sealed record BenchState(int Version, BenchNode[] Nodes, BenchCable[] Cables,
    Dictionary<string, SwitchSettings> Switches, Dictionary<string, RouterSettings> Routers, Dictionary<string, SimState> Machines, Dictionary<string, int>? Hosts = null);

/// <summary>One line of "On the wire". Result is one of the words in <see cref="BenchResult"/>.</summary>
public sealed record BenchExchange(long Number, DateTime At, string From, string To, string What, string Result);

public static class BenchResult
{
    public const string Answered = "answered", Refused = "refused", NoReply = "no reply", Given = "given", NotFound = "not found";
}

/// <summary>How a machine's network card stands: what it was told, and what it has.</summary>
public sealed record BenchAddress(string Node, bool Cabled, string? Address, int Prefix, string? Gateway, string[] Dns, bool Dhcp);
