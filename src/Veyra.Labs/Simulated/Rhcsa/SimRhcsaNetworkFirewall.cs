using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>One firewalld zone: what it lets in, and which connections it is about.</summary>
internal sealed class PracticeFirewallZone
{
    public string Target = "default";
    public List<string> Services = [];
    public List<string> Ports = [];
    public List<string> Sources = [];
    public List<string> Interfaces = [];
    public List<string> Rules = [];

    public List<string> Of(string kind) => kind switch { "service" => Services, "port" => Ports, "source" => Sources, "interface" => Interfaces, _ => Rules };

    public bool Changed => Services.Count + Ports.Count + Sources.Count + Interfaces.Count + Rules.Count > 0;
}

/// <summary>
/// firewalld: the permanent zones are XML files under /etc/firewalld, and the ones in force are copies under /run.
/// </summary>
public sealed partial class SimMachine
{
    internal const string FirewallConf = "/etc/firewalld/firewalld.conf";
    private const string PermanentZones = "/etc/firewalld/zones/";
    private const string RuntimeZones = "/run/veyra/firewalld/";
    private const string RuntimeDefault = "/run/veyra/firewalld-default";

    internal static readonly string[] RhcsaZones = ["block", "dmz", "drop", "external", "home", "internal", "nm-shared", "public", "trusted", "work"];

    /// <summary>The stock zones and any made with --new-zone, which are in force only after a reload.</summary>
    internal string[] FirewallZoneNames(bool permanent)
    {
        var folder = permanent ? PermanentZones : RuntimeZones;
        var made = Files.Keys.Where(k => k.StartsWith(folder, StringComparison.Ordinal) && k.EndsWith(".xml", StringComparison.Ordinal)).Select(k => k[folder.Length..^4]);
        return [.. RhcsaZones.Union(made).Order(StringComparer.Ordinal)];
    }

    internal void DeleteZone(string name) => Files.Remove(PermanentZones + name + ".xml");

    internal static readonly Dictionary<string, string[]> FirewallServices = new(StringComparer.Ordinal)
    {
        ["cockpit"] = ["9090/tcp"], ["dhcpv6-client"] = ["546/udp"], ["dns"] = ["53/tcp", "53/udp"], ["ftp"] = ["21/tcp"],
        ["http"] = ["80/tcp"], ["https"] = ["443/tcp"], ["mdns"] = ["5353/udp"], ["mountd"] = ["20048/tcp", "20048/udp"],
        ["mysql"] = ["3306/tcp"], ["nfs"] = ["2049/tcp"], ["ntp"] = ["123/udp"], ["postgresql"] = ["5432/tcp"], ["rpc-bind"] = ["111/tcp", "111/udp"],
        ["samba"] = ["139/tcp", "445/tcp", "137/udp", "138/udp"], ["smtp"] = ["25/tcp"], ["ssh"] = ["22/tcp"], ["tftp"] = ["69/udp"],
    };

    private void SetUpFirewall()
    {
        DefineUnit("firewalld.service", "firewalld - dynamic firewall daemon", enabled: true);
        Put(FirewallConf, "# firewalld config file\n\nDefaultZone=public\n");
    }

    private static PracticeFirewallZone Stock(string zone) => new()
    {
        Target = zone switch { "drop" => "DROP", "block" => "%%REJECT%%", "trusted" or "nm-shared" => "ACCEPT", _ => "default" },
        Services = zone switch
        {
            "public" or "work" => ["cockpit", "dhcpv6-client", "ssh"],
            "home" or "internal" => ["cockpit", "dhcpv6-client", "mdns", "samba-client", "ssh"],
            "dmz" or "external" => ["ssh"],
            "nm-shared" => ["dhcp", "dns", "ssh"],
            _ => [],
        },
    };

    internal PracticeFirewallZone Zone(string name, bool permanent)
    {
        var path = (permanent ? PermanentZones : RuntimeZones) + name + ".xml";
        if (!Files.TryGetValue(path, out var file)) return Stock(name);
        var zone = new PracticeFirewallZone { Target = Regex.Match(file.Content, "<zone target=\"([^\"]+)\"").Groups[1].Value is { Length: > 0 } t ? t : "default" };
        foreach (Match m in Regex.Matches(file.Content, "<(service|interface) name=\"([^\"]+)\""))
            zone.Of(m.Groups[1].Value).Add(m.Groups[2].Value);
        foreach (Match m in Regex.Matches(file.Content, "^  <source address=\"([^\"]+)\"", RegexOptions.Multiline)) zone.Sources.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(file.Content, "^  <port port=\"([^\"]+)\" protocol=\"([^\"]+)\"", RegexOptions.Multiline))
            zone.Ports.Add($"{m.Groups[1].Value}/{m.Groups[2].Value}");
        foreach (Match m in Regex.Matches(file.Content, "<!-- (rule .*?) -->")) zone.Rules.Add(m.Groups[1].Value);
        return zone;
    }

    internal void SaveZone(string name, PracticeFirewallZone zone, bool permanent)
    {
        var text = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
        text.Append(zone.Target == "default" ? "<zone>\n" : $"<zone target=\"{zone.Target}\">\n");
        text.Append(CultureInfo.InvariantCulture, $"  <short>{char.ToUpperInvariant(name[0])}{name[1..]}</short>\n");
        foreach (var i in zone.Interfaces) text.Append($"  <interface name=\"{i}\"/>\n");
        foreach (var s in zone.Sources) text.Append($"  <source address=\"{s}\"/>\n");
        foreach (var s in zone.Services) text.Append($"  <service name=\"{s}\"/>\n");
        foreach (var p in zone.Ports.Select(p => p.Split('/'))) text.Append($"  <port port=\"{p[0]}\" protocol=\"{p[1]}\"/>\n");
        // A rich rule is kept as it was typed, which reads better here than the XML firewalld would make of it.
        foreach (var rule in zone.Rules) text.Append($"  <!-- {rule} -->\n");
        text.Append("  <forward/>\n</zone>\n");
        Put((permanent ? PermanentZones : RuntimeZones) + name + ".xml", text.ToString());
    }

    internal string PracticeZone(bool permanent) =>
        !permanent && Files.TryGetValue(RuntimeDefault, out var live) ? live.Content.Trim()
            : Regex.Match(Files.GetValueOrDefault(FirewallConf)?.Content ?? "", "^DefaultZone=(\\S+)", RegexOptions.Multiline).Groups[1].Value is { Length: > 0 } z ? z : "public";

    internal void SetDefaultZone(string name)
    {
        var text = Files.GetValueOrDefault(FirewallConf)?.Content ?? "DefaultZone=public\n";
        Put(FirewallConf, Regex.Replace(text, "^DefaultZone=.*$", "DefaultZone=" + name, RegexOptions.Multiline));
        Put(RuntimeDefault, name + "\n");
    }

    internal string? LoadFirewall()
    {
        DropFirewall();
        foreach (var name in FirewallZoneNames(permanent: true))
        {
            var zone = Zone(name, permanent: true);
            SaveZone(name, zone, permanent: false);
        }
        Put(RuntimeDefault, PracticeZone(permanent: true) + "\n");
        return null;
    }

    private void DropFirewall()
    {
        foreach (var path in Files.Keys.Where(p => p.StartsWith(RuntimeZones, StringComparison.Ordinal) || p == RuntimeDefault).ToList()) Files.Remove(path);
    }

    /// <summary>The zone that handles a connection: the one naming its source, else the interface's, else the default.</summary>
    private string ZoneFor(string? from, string device, bool permanent)
    {
        if (from is not null)
            foreach (var name in FirewallZoneNames(permanent))
                if (Zone(name, permanent).Sources.Any(s => SameSubnet(from, s))) return name;
        return FirewallZoneNames(permanent).FirstOrDefault(n => Zone(n, permanent).Interfaces.Contains(device)) ?? PracticeZone(permanent);
    }

    /// <summary>Whether a connection from an address gets through the firewall in force. Without firewalld all do.</summary>
    internal bool FirewallLets(string from, int port, string proto = "tcp", string device = "enp1s0", bool permanent = false)
    {
        if (!permanent && !IsUnitActive("firewalld.service")) return true;
        var zone = Zone(ZoneFor(from, device, permanent), permanent);
        var services = FirewallServices.Where(s => s.Value.Any(p => CoversPort(p, port, proto))).Select(s => s.Key).ToList();
        foreach (var rule in zone.Rules.OrderBy(r => r.EndsWith("accept", StringComparison.Ordinal) ? 1 : 0))
        {
            var source = Regex.Match(rule, "source (NOT )?address=\"?([0-9a-fA-F.:/]+)\"?");
            if (source.Success && SameSubnet(from, source.Groups[2].Value) == source.Groups[1].Success) continue;
            var service = Regex.Match(rule, "service name=\"?([a-z0-9-]+)\"?");
            if (service.Success && !services.Contains(service.Groups[1].Value)) continue;
            var named = Regex.Match(rule, "port port=\"?([0-9-]+)\"? protocol=\"?(tcp|udp)\"?");
            if (named.Success && !CoversPort($"{named.Groups[1].Value}/{named.Groups[2].Value}", port, proto)) continue;
            if (Regex.IsMatch(rule, "\\b(reject|drop)\\b")) return false;
            if (Regex.IsMatch(rule, "\\baccept\\b")) return true;
        }
        return zone.Target == "ACCEPT" || zone.Services.Any(services.Contains) || zone.Ports.Any(p => CoversPort(p, port, proto));
    }

    private static bool CoversPort(string listed, int port, string proto)
    {
        var parts = listed.Split('/');
        var range = parts[0].Split('-');
        return parts.Length == 2 && parts[1] == proto && int.TryParse(range[0], out var low) && int.TryParse(range[^1], out var high) && port >= low && port <= high;
    }

    /// <summary>Whether the permanent firewall opens a port to the machines on the management network.</summary>
    internal bool FirewallOpens(int port, string proto = "tcp") => IsUnitEnabled("firewalld.service")
        ? FirewallLets("172.25.250.11", port, proto, permanent: true) : true;

    private bool ApplyFirewallTask(StepSpec step)
    {
        if (step.Op != "rhcsa_network_zone") return false;
        var zone = Zone(step.Args["zone"], permanent: true);
        foreach (var kind in new[] { "service", "port", "source" })
            if (step.Args.GetValueOrDefault(kind) is { } value && !zone.Of(kind).Contains(value)) zone.Of(kind).Add(value);
        if (step.Args.GetValueOrDefault("remove") is { } gone) zone.Services.Remove(gone);
        SaveZone(step.Args["zone"], zone, permanent: true);
        if (IsUnitActive("firewalld.service")) LoadFirewall();
        return true;
    }

    private bool? FirewallHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        if (!type.StartsWith("rhcsa_network_firewall", StringComparison.Ordinal)) return null;
        if (type == "rhcsa_network_firewall_running") return IsUnitActive("firewalld.service") && IsUnitEnabled("firewalld.service");
        var port = int.Parse(args["port"], CultureInfo.InvariantCulture);
        var from = args.GetValueOrDefault("from", "172.25.250.11");
        var lets = IsUnitActive("firewalld.service") && FirewallLets(from, port, args.GetValueOrDefault("proto", "tcp"), args.GetValueOrDefault("device", "enp1s0"));
        return type switch
        {
            "rhcsa_network_firewall_open" => lets,
            "rhcsa_network_firewall_closed" => IsUnitActive("firewalld.service") && !lets,
            _ => null,
        };
    }
}

public sealed partial class SimCommands
{
    private Result Firewalld(List<string> args, string user, bool offline = false)
    {
        if (!offline && !machine.IsUnitActive("firewalld.service") && args is not ["--state"]) return Fail("FirewallD is not running", 252);
        if (user != "root") return Fail("Authorization failed.\n    Make sure polkit agent is running or run the application as superuser.", 253);
        var running = offline || machine.IsUnitActive("firewalld.service");
        if (args is ["--state"]) return running ? new Result("running\n") : Fail("not running", 252);

        var permanent = offline || args.Contains("--permanent");
        var zoneArg = args.FirstOrDefault(a => a.StartsWith("--zone=", StringComparison.Ordinal))?[7..];
        var zoneAt = args.IndexOf("--zone");
        if (zoneAt >= 0 && zoneAt + 1 < args.Count) zoneArg = args[zoneAt + 1];
        if (zoneArg is not null && !machine.FirewallZoneNames(permanent).Contains(zoneArg)) return Fail($"Error: INVALID_ZONE: {zoneArg}", 112);
        var zoneName = zoneArg ?? machine.PracticeZone(permanent);
        // firewalld takes one kind of change in a command: the same option may be repeated, two different ones may not.
        var changes = args.Select(a => a.Split('=', 2)[0])
            .Where(a => a.StartsWith("--add-", StringComparison.Ordinal) || a.StartsWith("--remove-", StringComparison.Ordinal)).Distinct().ToList();
        if (changes.Count > 1)
            return Fail($"usage: 'firewall-cmd --help' for usage information or see firewall-cmd(1) man page\nfirewall-cmd: error: argument {changes[1]}: not allowed with argument {changes[0]}", 2);

        var said = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        var acted = false;

        for (var i = 0; i < args.Count; i++)
        {
            var option = args[i].Split('=', 2);
            var name = option[0];
            var value = option.Length > 1 ? args[i][(name.Length + 1)..] : null;
            if (name is "--permanent") continue;
            if (name is "--timeout")
            {
                // The change stays until the next reload or restart; the practice server does not count the time down.
                if (permanent) return Fail("usage: see firewall-cmd --help\nfirewall-cmd: error: --timeout can not be used with --permanent", 2);
                if (value is null) i++;
                continue;
            }
            if (name is "--zone") { if (value is null) i++; continue; }
            acted = true;
            var zone = machine.Zone(zoneName, permanent);
            if (name == "--reload" || name == "--complete-reload")
            {
                machine.LoadFirewall();
                said.Append("success\n");
                continue;
            }
            if (name == "--runtime-to-permanent")
            {
                foreach (var each in machine.FirewallZoneNames(permanent: false)) machine.SaveZone(each, machine.Zone(each, permanent: false), permanent: true);
                machine.SetDefaultZone(machine.PracticeZone(permanent: false));
                said.Append("success\n");
                continue;
            }
            if (name == "--get-default-zone") { said.Append(machine.PracticeZone(permanent: false) + "\n"); continue; }
            if (name == "--set-default-zone")
            {
                value ??= i + 1 < args.Count ? args[++i] : "";
                if (!machine.FirewallZoneNames(permanent: false).Contains(value)) return Fail($"Error: INVALID_ZONE: {value}", 112);
                if (value == machine.PracticeZone(permanent: false)) said.Append($"Warning: ZONE_ALREADY_SET: {value}\n");
                machine.SetDefaultZone(value);
                said.Append("success\n");
                continue;
            }
            if (name == "--info-service")
            {
                value ??= i + 1 < args.Count ? args[++i] : "";
                if (!SimMachine.FirewallServices.TryGetValue(value, out var ports)) return Fail($"Error: INVALID_SERVICE: {value}", 101);
                said.Append($"{value}\n  ports: {string.Join(' ', ports)}\n  protocols: \n  source-ports: \n  modules: \n  destination: \n  includes: \n  helpers: \n");
                continue;
            }
            if (name == "--get-zones") { said.Append(string.Join(' ', machine.FirewallZoneNames(permanent)) + "\n"); continue; }
            if (name is "--new-zone" or "--delete-zone")
            {
                value ??= i + 1 < args.Count ? args[++i] : "";
                if (!permanent) return Fail($"usage: see firewall-cmd --help\nfirewall-cmd: error: {name} needs --permanent", 2);
                var there = machine.FirewallZoneNames(permanent: true).Contains(value);
                if (name == "--new-zone")
                {
                    if (there) return Fail($"Error: NAME_CONFLICT: new_zone(): '{value}'", 26);
                    if (!Regex.IsMatch(value, "^[A-Za-z0-9_-]{1,17}$")) return Fail($"Error: INVALID_NAME: '{value}'", 36);
                    machine.SaveZone(value, new PracticeFirewallZone { Target = "default" }, permanent: true);
                }
                else
                {
                    if (!there) return Fail($"Error: INVALID_ZONE: {value}", 112);
                    if (SimMachine.RhcsaZones.Contains(value)) return Fail($"Error: BUILTIN_ZONE: '{value}' is built-in", 3);
                    machine.DeleteZone(value);
                }
                said.Append("success\n");
                continue;
            }
            if (name == "--get-services") { said.Append(string.Join(' ', SimMachine.FirewallServices.Keys.Order()) + "\n"); continue; }
            if (name == "--get-active-zones")
            {
                foreach (var each in machine.FirewallZoneNames(permanent: false))
                {
                    var z = machine.Zone(each, permanent: false);
                    var on = SimMachine.Interfaces.Where(d => machine.ActiveOn(d) is not null
                        && (z.Interfaces.Contains(d) || each == machine.PracticeZone(false) && !machine.FirewallZoneNames(permanent: false).Any(o => machine.Zone(o, false).Interfaces.Contains(d)))).ToList();
                    if (on.Count == 0 && z.Sources.Count == 0) continue;
                    said.Append($"{each}{(each == machine.PracticeZone(false) ? " (default)" : "")}\n");
                    if (on.Count > 0) said.Append($"  interfaces: {string.Join(' ', on)}\n");
                    if (z.Sources.Count > 0) said.Append($"  sources: {string.Join(' ', z.Sources)}\n");
                }
                continue;
            }
            if (name is "--list-all" or "--list-all-zones")
            {
                foreach (var each in name == "--list-all" ? [zoneName] : machine.FirewallZoneNames(permanent)) Describe(each);
                continue;
            }
            if (name is "--list-services" or "--list-ports" or "--list-sources" or "--list-interfaces" or "--list-rich-rules")
            {
                var kind = name switch { "--list-services" => "service", "--list-ports" => "port", "--list-sources" => "source", "--list-interfaces" => "interface", _ => "rich-rule" };
                said.Append(string.Join(kind == "rich-rule" ? '\n' : ' ', kind == "service" ? zone.Of(kind).Order(StringComparer.Ordinal) : zone.Of(kind).AsEnumerable()) + "\n");
                continue;
            }
            var match = Regex.Match(name, "^--(add|remove|query|change)-(service|port|source|interface|rich-rule)$");
            if (!match.Success) return Fail($"usage: 'firewall-cmd --help' for usage information or see firewall-cmd(1) man page\nfirewall-cmd: error: unrecognized arguments: {args[i]}", 2);
            var (verb, what) = (match.Groups[1].Value, match.Groups[2].Value);
            value ??= i + 1 < args.Count ? args[++i] : "";
            if (what == "service" && !SimMachine.FirewallServices.ContainsKey(value) && value != "samba-client")
                return Fail($"Error: INVALID_SERVICE: {value}", 101);
            if (what == "port" && !Regex.IsMatch(value, "^[0-9]{1,5}(-[0-9]{1,5})?/(tcp|udp|sctp|dccp)$"))
                return Fail("Error: INVALID_PORT: bad port (most likely missing protocol), correct syntax is portid[-portid]/protocol", 102);
            if (what == "source" && !Regex.IsMatch(value, "^[0-9a-fA-F.:]+(/[0-9]{1,3})?$")) return Fail($"Error: INVALID_ADDR: {value}", 105);
            if (what == "rich-rule")
            {
                if (!value.StartsWith("rule", StringComparison.Ordinal))
                    return Fail($"Error: INVALID_RULE: unknown element {value.Split(' ')[0]}", 122);
                // firewalld keeps and lists a rule with its values in quotes, however they were typed.
                value = Regex.Replace(value.Trim(), "([a-z-]+)=([\"']?)([^\\s\"']+)\\2", "$1=\"$3\"");
                if (!Regex.IsMatch(value, "\\b(accept|reject|drop|log)\\b"))
                    return Fail($"Error: INVALID_RULE: {value}", 207);
            }
            var list = zone.Of(what);
            if (verb == "query")
            {
                said.Append(list.Contains(value) ? "yes\n" : "no\n");
                code = list.Contains(value) ? 0 : 1;
                continue;
            }
            if (verb == "remove")
            {
                if (!list.Remove(value)) said.Append(Already("NOT_ENABLED", "not", value));
                machine.SaveZone(zoneName, zone, permanent);
            }
            else
            {
                if (what is "source" or "interface")
                    foreach (var other in machine.FirewallZoneNames(permanent).Where(n => n != zoneName))
                    {
                        var z = machine.Zone(other, permanent);
                        if (!z.Of(what).Contains(value)) continue;
                        if (verb == "add") return Fail($"Error: ZONE_CONFLICT: '{value}' already bound to '{other}'", 113);
                        z.Of(what).Remove(value);
                        machine.SaveZone(other, z, permanent);
                    }
                if (list.Contains(value)) said.Append(Already("ALREADY_ENABLED", "already", value));
                else list.Add(value);
                machine.SaveZone(zoneName, zone, permanent);
            }
            said.Append("success\n");
        }
        if (!acted) return Fail("usage: see firewall-cmd --help", 2);
        return new Result(said.ToString(), code, errors.ToString());

        // The warning comes before "success", and names the zone only for a change to what is in force now.
        string Already(string code_, string how, string value)
        {
            var shown = value.Replace('/', ':');
            return permanent ? $"Warning: {code_}: {shown}\n" : $"Warning: {code_}: '{shown}' {how} in '{zoneName}'\n";
        }

        void Describe(string each)
        {
            var z = machine.Zone(each, permanent);
            var isDefault = each == machine.PracticeZone(permanent);
            var on = SimMachine.Interfaces.Where(d => z.Interfaces.Contains(d)
                || !permanent && isDefault && machine.ActiveOn(d) is not null && !machine.FirewallZoneNames(permanent: false).Any(o => machine.Zone(o, false).Interfaces.Contains(d))).ToList();
            var tags = new[] { isDefault ? "default" : "", !permanent && (on.Count > 0 || z.Sources.Count > 0) ? "active" : "" }.Where(t => t.Length > 0).ToList();
            said.Append($"{each}{(tags.Count > 0 ? $" ({string.Join(", ", tags)})" : "")}\n  target: {z.Target}\n  ingress-priority: 0\n  egress-priority: 0\n  icmp-block-inversion: no\n"
                + $"  interfaces: {string.Join(' ', on)}\n  sources: {string.Join(' ', z.Sources)}\n  services: {string.Join(' ', z.Services.Order())}\n"
                + $"  ports: {string.Join(' ', z.Ports)}\n  protocols: \n  forward: yes\n  masquerade: no\n  forward-ports: \n  source-ports: \n  icmp-blocks: \n  rich rules: \n");
            foreach (var rule in z.Rules) said.Append($"\t{rule}\n");
        }
    }
}
