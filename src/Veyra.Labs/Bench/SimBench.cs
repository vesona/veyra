using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;

namespace Veyra.Labs.Bench;

/// <summary>
/// The open bench: simulated machines, a switch and a router, and the cables between them. It is the one place that
/// says what reaches what. The screen reads it and every terminal asks it, so the two cannot disagree.
/// </summary>
public sealed partial class SimBench
{
    public const int Version = 1;
    public const int MostMachines = 4, SwitchPorts = 12, MostLines = 500;
    private const int FirstHost = 101;
    public const string Password = "redhat-lab";

    private readonly Lock _gate = new();
    private readonly TimeProvider? _clock;
    private readonly List<BenchNode> _nodes = [];
    private readonly List<BenchCable> _cables = [];
    private readonly Dictionary<string, SwitchSettings> _switches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RouterSettings> _routers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SimulatedLab> _machines = new(StringComparer.Ordinal);
    private readonly List<BenchExchange> _lines = [];
    private readonly Dictionary<string, string> _leases = new(StringComparer.Ordinal);
    // The last number of the address the router keeps for each machine, so that it gets the same one again.
    private readonly Dictionary<string, int> _hosts = new(StringComparer.Ordinal);
    private long _number;

    public SimBench(TimeProvider? clock = null) => _clock = clock;

    /// <summary>Called after anything that may have changed the bench or one of its machines.</summary>
    public Action? Changed { get; set; }

    public BenchNode[] Nodes { get { lock (_gate) return [.. _nodes]; } }
    public BenchCable[] Cables { get { lock (_gate) return [.. _cables]; } }
    public SwitchSettings? Switch(string id) { lock (_gate) return _switches.GetValueOrDefault(id); }
    public RouterSettings? Router(string id) { lock (_gate) return _routers.GetValueOrDefault(id); }

    /// <summary>A machine of the rack, for its terminal.</summary>
    public SimulatedLab? Machine(string id) { lock (_gate) return _machines.GetValueOrDefault(id); }

    /// <summary>How each machine's network card stands.</summary>
    public BenchAddress[] Addresses()
    {
        lock (_gate) return [.. _nodes.Where(n => BenchKind.IsMachine(n.Kind)).Select(n => AddressOf(n.Id))];
    }

    /// <summary>What was sent after line <paramref name="after"/>, oldest first.</summary>
    public BenchExchange[] Lines(long after = 0) { lock (_gate) return [.. _lines.Where(l => l.Number > after)]; }

    internal void Note(string from, string to, string what, string result)
    {
        // One command may look a name up several times; it is one question on the wire.
        if (_lines.TakeLast(4).Any(l => l.From == from && l.To == to && l.What == what && l.Result == result && (Now - l.At).TotalMilliseconds < 500)) return;
        _lines.Add(new(++_number, Now, from, to, what, result));
        if (_lines.Count > MostLines) _lines.RemoveRange(0, _lines.Count - MostLines);
    }

    // UTC, like the machines' own clocks, so that a line here can be found in their logs.
    private DateTime Now => (_clock ?? TimeProvider.System).GetUtcNow().DateTime;

    /// <summary>Puts one more thing in the rack. Null when there is no room for another of its kind.</summary>
    public BenchNode? Add(string kind)
    {
        lock (_gate)
        {
            if (BenchKind.IsMachine(kind) ? _machines.Count >= MostMachines
                : kind is not (BenchKind.Switch or BenchKind.Router) || _nodes.Any(n => n.Kind == kind)) return null;
            var id = FreeName(kind);
            _nodes.Add(new(id, kind));
            if (kind == BenchKind.Switch) _switches[id] = new(NewSwitch(), NewSwitch());
            else if (kind == BenchKind.Router) _routers[id] = new([new("office", 1, "10.0.0.1", true)], [new("office", "Internet", "Allow")]);
            else
            {
                _machines[id] = NewMachine(id, kind);
                ReserveHost(id);
            }
            Settle();
            return new(id, kind);
        }
    }

    private void ReserveHost(string id) =>
        _hosts[id] = Enumerable.Range(FirstHost, MostMachines).First(n => !_hosts.ContainsValue(n));

    private string FreeName(string kind)
    {
        var stem = kind switch { BenchKind.Ubuntu => "web", BenchKind.Rocky => "files", BenchKind.Computer => "laptop", _ => kind };
        var name = kind == BenchKind.Computer ? stem : stem + (BenchKind.IsMachine(kind) ? "01" : "1");
        for (var n = 2; _nodes.Any(x => x.Id == name); n++) name = stem + (BenchKind.IsMachine(kind) && kind != BenchKind.Computer ? $"0{n}" : $"{n}");
        return name;
    }

    private static SwitchConfig NewSwitch() => new(new() { [1] = "default" }, [.. Enumerable.Range(0, SwitchPorts).Select(_ => new SwitchPort())]);

    // A server gets a fixed address, so that it has one before there is a router. A computer asks for one.
    private SimulatedLab NewMachine(string id, string kind)
    {
        var lab = new SimulatedLab(_clock);
        var machine = lab.Machine;
        var address = Enumerable.Range(2, 8).Select(n => $"10.0.0.{n}0")
            .First(a => _machines.Values.All(m => !m.Machine.BenchNic().Addresses.Any(x => x.StartsWith(a + "/", StringComparison.Ordinal))));
        Attach(lab, id);
        if (kind == BenchKind.Rocky) machine.SetUpBenchRocky(id, address);
        else machine.SetUpBenchUbuntu(id, kind == BenchKind.Computer ? null : address);
        return lab;
    }

    private void Attach(SimulatedLab lab, string id)
    {
        lab.Machine.Join(new BenchPlug(this, id), _gate);
        lab.Changed = () =>
        {
            lock (_gate) Settle();
            Changed?.Invoke();
        };
    }

    /// <summary>Takes something out of the rack, with its cables.</summary>
    public bool Remove(string id)
    {
        lock (_gate)
        {
            if (_nodes.RemoveAll(n => n.Id == id) == 0) return false;
            _cables.RemoveAll(c => c.A.Node == id || c.B.Node == id);
            _switches.Remove(id);
            _routers.Remove(id);
            _machines.Remove(id);
            _leases.Remove(id);
            _hosts.Remove(id);
            Settle();
            return true;
        }
    }

    private int Ports(string node) => _switches.ContainsKey(node) ? SwitchPorts : 1;

    private bool Fits(BenchEnd end) => _nodes.Any(n => n.Id == end.Node) && end.Port >= 1 && end.Port <= Ports(end.Node);

    /// <summary>A cable between two free ports. Null when a port is taken or does not exist.</summary>
    public BenchCable? Plug(BenchEnd a, BenchEnd b)
    {
        lock (_gate)
        {
            if (a.Node == b.Node || !Fits(a) || !Fits(b) || CableAt(a) is not null || CableAt(b) is not null) return null;
            var n = 1;
            while (_cables.Any(c => c.Id == $"c{n}")) n++;
            var cable = new BenchCable($"c{n}", a, b);
            _cables.Add(cable);
            Settle();
            return cable;
        }
    }

    public bool Unplug(string cable)
    {
        lock (_gate)
        {
            if (_cables.RemoveAll(c => c.Id == cable) == 0) return false;
            Settle();
            return true;
        }
    }

    public bool Configure(string id, SwitchSettings settings)
    {
        lock (_gate)
        {
            if (!_switches.ContainsKey(id) || settings.Running.Ports.Length != SwitchPorts || settings.Startup.Ports.Length != SwitchPorts) return false;
            _switches[id] = settings;
            Settle();
            return true;
        }
    }

    public bool Configure(string id, RouterSettings settings)
    {
        lock (_gate)
        {
            if (!_routers.ContainsKey(id) || settings.Nets.Any(n => !System.Net.IPAddress.TryParse(n.Ip, out var ip) || ip.ToString() != n.Ip)
                || settings.Nets.Select(n => n.Vlan).Distinct().Count() != settings.Nets.Length) return false;
            _routers[id] = settings;
            Settle();
            return true;
        }
    }

    // A machine that has just been leased an address shows up on the wire.
    private void Settle()
    {
        foreach (var node in _machines.Keys)
        {
            var at = AddressOf(node);
            var lease = at is { Dhcp: true, Gateway: not null } ? at.Address! : "";
            if (lease.Length > 0 && _leases.GetValueOrDefault(node) != lease) Note(node, RouterName, "asks for an address", BenchResult.Given);
            _leases[node] = lease;
        }
    }

    /// <summary>One machine asks another for its web page, as someone using it would.</summary>
    public bool Ask(string from, string to)
    {
        lock (_gate)
        {
            if (from == to || !_machines.TryGetValue(from, out var asking) || !_machines.ContainsKey(to)) return false;
            new SimCommands(asking.Machine) { Interactive = false }.Run($"curl -s http://{to}");
            return true;
        }
    }

    public BenchState Export()
    {
        lock (_gate)
            return new(Version, [.. _nodes], [.. _cables], new(_switches), new(_routers),
                _machines.ToDictionary(m => m.Key, m => m.Value.Machine.Export()), new(_hosts));
    }

    /// <summary>
    /// Puts the rack back as a saved state has it. Every machine is a new one, so open terminals belong to the old ones
    /// and have to be opened again. The time on the wire goes on.
    /// </summary>
    public void Import(BenchState state)
    {
        if (state.Version != Version) throw new InvalidDataException($"This setup was saved as version {state.Version}, and this program reads version {Version}.");
        lock (_gate)
        {
            _nodes.Clear();
            _nodes.AddRange(state.Nodes);
            _cables.Clear();
            _cables.AddRange(state.Cables);
            _switches.Clear();
            foreach (var (id, settings) in state.Switches) _switches[id] = settings;
            _routers.Clear();
            foreach (var (id, settings) in state.Routers) _routers[id] = settings;
            _machines.Clear();
            _leases.Clear();
            _hosts.Clear();
            foreach (var (id, saved) in state.Machines)
            {
                var lab = new SimulatedLab(_clock);
                Attach(lab, id);
                lab.Machine.Import(saved);
                lab.Machine.Rename(id);
                _machines[id] = lab;
            }
            foreach (var node in _nodes.Where(n => _machines.ContainsKey(n.Id)))
                if (state.Hosts is not null && state.Hosts.TryGetValue(node.Id, out var host)) _hosts[node.Id] = host;
                else ReserveHost(node.Id);
            foreach (var node in _machines.Keys)
                if (AddressOf(node) is { Dhcp: true, Gateway: not null, Address: { } held }) _leases[node] = held;
        }
    }

    /// <summary>The files of a machine that are new, changed or gone since a saved state.</summary>
    public (string Path, string Change)[] ChangedSince(string id, BenchState mark)
    {
        lock (_gate)
        {
            if (!_machines.TryGetValue(id, out var lab) || !mark.Machines.TryGetValue(id, out var before)) return [];
            var now = lab.Machine.Export().Files;
            // What the system writes about itself is not something the person changed.
            static bool Kept(string path) => !path.StartsWith("/run/", StringComparison.Ordinal) && !path.StartsWith("/var/log/", StringComparison.Ordinal)
                && !path.StartsWith("/var/lib/veyralab/", StringComparison.Ordinal) && !path.StartsWith("/var/lib/NetworkManager/", StringComparison.Ordinal) && !path.StartsWith("/var/lib/docker/", StringComparison.Ordinal);
            return [.. now.Where(f => Kept(f.Key) && !f.Value.IsDirectory && (!before.Files.TryGetValue(f.Key, out var was)
                    || was.Content != f.Value.Content || was.Mode != f.Value.Mode || was.Owner != f.Value.Owner || was.Group != f.Value.Group))
                .Select(f => (f.Key, before.Files.ContainsKey(f.Key) ? "edited" : "new"))
                .Concat(before.Files.Where(f => Kept(f.Key) && !f.Value.IsDirectory && !now.ContainsKey(f.Key)).Select(f => (f.Key, "removed")))
                .OrderBy(c => c.Item1, StringComparer.Ordinal)];
        }
    }
}
