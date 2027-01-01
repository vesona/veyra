using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>nmcli, ip, ping, hostnamectl and name lookups on the practice server.</summary>
public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaNetworkNames =
    [
        "nmcli", "ip", "ping", "hostnamectl", "hostname", "getent", "firewall-cmd", "curl", "ss",
        "mount", "umount", "findmnt", "showmount", "automount", "nfsstat", "firewall-offline-cmd", "nmtui", "nc", "ncat",
    ];

    private Result? RhcsaNetwork(string command, List<string> args, string stdin, string user)
    {
        TriggerAutomounts(args);
        return command switch
        {
            "nmcli" => NetworkTool(args, user),
            "ip" => IpCommand(args, user),
            "ping" => PingCommand(args),
            "hostname" => HostnameCommand(args, user),
            "hostnamectl" => Hostnamectl(args, user),
            "getent" when args is ["hosts" or "ahosts" or "ahostsv4", .. var names] && names.Count > 0 => GetentHosts(args[0], names),
            "firewall-cmd" => Firewalld(args, user),
            "firewall-offline-cmd" => Firewalld(args, user, offline: true),
            "nmtui" => args.Contains("--help") || args.Contains("-h") ? new Result("Usage:\n  nmtui [OPTION…] [edit | connect | hostname]\n")
                : Fail("nmtui: the text screen is not on this practice server. Use nmcli.", 1),
            "curl" => CurlCommand(args),
            "ss" or "netstat" => Sockets(args, user),
            "showmount" => ShowExports(args),
            "nfsstat" when machine.IsInstalled("nfs-utils") => NfsStatistics(args),
            "automount" when machine.IsInstalled("autofs") && args is ["-m" or "--dumpmaps"] => DumpMaps(),
            "nc" or "ncat" => TryPort(args),
            _ => null,
        };
    }

    /// <summary>nc -zv HOST PORT, also with a time limit as in "-zvw 2": whether anything answers there. A refusing firewall says "No route to host".</summary>
    private Result TryPort(List<string> args)
    {
        var letters = string.Concat(args.Where(a => a.StartsWith('-')).Select(a => a[1..]));
        var words = args.Where((a, i) => !a.StartsWith('-') && (i == 0 || !(args[i - 1].StartsWith('-') && args[i - 1].EndsWith('w')))).ToList();
        if (!letters.Contains('z') || letters.Any(c => !"zvnw46".Contains(c))) return Fail("The practice server has nc -zv HOST PORT.");
        if (words is not [var host, var number] || !int.TryParse(number, out var port) || port is < 1 or > 65535) return Fail("The practice server has nc -zv HOST PORT.");
        var version = letters.Contains('v') ? "Ncat: Version 7.92 ( https://nmap.org/ncat )\n" : "";
        if (machine.Lookup(host) is not { } found) return new Result("", 2, $"{version}Ncat: Could not resolve hostname \"{host}\": Name or service not known. QUITTING.\n");
        var self = found.Address is "::1" || found.Address.StartsWith("127.", StringComparison.Ordinal) || machine.OwnAddresses().Contains(found.Address);
        if (!self && machine.SourceTo(found.Address) is null) return new Result("", 1, version + "Ncat: Network is unreachable.\n");
        var server = self ? machine : machine.PeerAt(found.Address);
        if (server is null || !self && !server.FirewallLets(machine.SourceTo(found.Address)!, port)) return new Result("", 1, version + "Ncat: No route to host.\n");
        var answers = server.Listens("sshd", port) || server.Listens("httpd", port) || port == 2049 && server.IsUnitActive("nfs-server.service");
        return !answers ? new Result("", 1, version + "Ncat: Connection refused.\n")
            : new Result("", 0, letters.Contains('v') ? $"{version}Ncat: Connected to {found.Address}:{port}.\nNcat: 0 bytes sent, 0 bytes received in 0.01 seconds.\n" : "");
    }

    private Result GetentHosts(string database, List<string> names)
    {
        var said = new StringBuilder();
        var missing = false;
        foreach (var name in names)
            if (machine.Lookup(name) is not { } found) missing = true;
            else if (database == "hosts") said.Append($"{found.Address,-15} {found.Name}{(found.Name == name ? "" : " " + name)}\n");
            else
                // Every line of /etc/hosts that names the host gives an address, not only the first.
                foreach (var address in machine.AddressesInHosts(name).DefaultIfEmpty(found.Address).Where(a => database != "ahostsv4" || !a.Contains(':')))
                    said.Append($"{address,-15} STREAM {found.Name}\n{address,-15} DGRAM  \n{address,-15} RAW    \n");
        return new Result(said.ToString(), missing ? 2 : 0);
    }

    private Result? HostnameCommand(List<string> args, string user) => args switch
    {
        [] => new Result(RunningName() + "\n"),
        ["-s"] => new Result(machine.Name + "\n"),
        ["-f"] => new Result((machine.Lookup(RunningName())?.Name ?? RunningName()) + "\n"),
        ["-I"] => new Result(string.Join(' ', machine.OwnAddresses()) + " \n"),
        [var name] when !name.StartsWith('-') && user == "root" => SetRunningName(name),
        _ => Fail("hostname: you must be root to change the host name"),
    };

    // The name from hostname NAME or hostnamectl --transient. It lasts until the next restart, which reads /etc/hostname again.
    private const string Transient = "/run/veyralab/hostname";

    private string RunningName() => machine.Files.GetValueOrDefault(Transient)?.Content.Trim() is { Length: > 0 } name ? name : StaticName();

    private Result SetRunningName(string name)
    {
        var label = name.Split('.')[0].ToLowerInvariant();
        if (!SimMachine.HostLabel(label) || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            return Fail("hostname: the specified hostname is invalid");
        var kept = machine.Files.GetValueOrDefault("/etc/hostname")?.Content;
        machine.Rename(label);
        if (kept is not null) machine.Put("/etc/hostname", kept);
        machine.Put(Transient, name + "\n");
        return new Result("");
    }

    private string StaticName() => machine.Files.GetValueOrDefault("/etc/hostname")?.Content.Trim() is { Length: > 0 } name ? name : "localhost";

    private Result Hostnamectl(List<string> args, string user)
    {
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (words is [] or ["status"])
            return new Result(args.Contains("--static") ? StaticName() + "\n"
                : $" Static hostname: {StaticName()}\n{(RunningName() != StaticName() ? $"Transient hostname: {RunningName()}\n" : "")}       Icon name: computer-vm\n         Chassis: vm\n  Virtualization: kvm\n"
                    + "Operating System: Rocky Linux 10.3 (Red Quartz)\n          Kernel: Linux 6.12.0-124.el10.x86_64\n    Architecture: x86-64\n");
        if (words is ["hostname"]) return new Result(RunningName() + "\n");
        if (words is not ["set-hostname" or "hostname", var name]) return Fail($"Unknown command verb '{words[0]}'.");
        if (user != "root") return Fail("Could not set static hostname: Interactive authentication required.");
        var label = name.Split('.')[0].ToLowerInvariant();
        if (!SimMachine.HostLabel(label) || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            return Fail($"Could not set static hostname: Invalid hostname '{name}'");
        // A pretty name is only a description.
        if (args.Contains("--pretty")) return new Result("");
        machine.Files.Remove(Transient);
        machine.Put(args.Contains("--transient") ? Transient : "/etc/hostname", name + "\n");
        machine.Rename(label);
        return new Result("");
    }

    // ---- ping and ip ---------------------------------------------------------------------------

    private Result PingCommand(List<string> args)
    {
        var count = 3;
        var counted = false;
        string? host = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-c" or "-W" or "-i" && i + 1 < args.Count)
            {
                if (args[i] == "-c" && int.TryParse(args[i + 1], out var n)) (count, counted) = (Math.Clamp(n, 1, 10), true);
                i++;
            }
            else if (args[i].StartsWith("-c", StringComparison.Ordinal) && int.TryParse(args[i][2..], out var attached))
                (count, counted) = (Math.Clamp(attached, 1, 10), true);
            else if (!args[i].StartsWith('-')) host = args[i];
        if (host is null) return Fail("ping: usage error: Destination address required", 1);
        if (machine.Lookup(host) is not { } found) return Fail($"ping: {host}: Name or service not known", 2);
        var address = found.Address;
        var local = address.StartsWith("127.", StringComparison.Ordinal) || address == "::1" || machine.OwnAddresses().Contains(address);
        var source = local ? null : machine.SourceTo(address);
        if (!local && source is null && !machine.HasDefaultRoute(address.Contains(':'))) return Fail("ping: connect: Network is unreachable", 2);
        var answers = local || address == "172.25.250.254" || machine.PeerAt(address) is not null;
        // A name is printed as the machine's full name. An address that was typed stays an address.
        var literal = System.Net.IPAddress.TryParse(host, out _);
        var target = literal ? host : found.Name;
        var from = literal ? address : $"{found.Name} ({address})";
        var said = new StringBuilder(address.Contains(':') ? $"PING {target} ({address}) 56 data bytes\n" : $"PING {target} ({address}) 56(84) bytes of data.\n");
        for (var seq = 1; seq <= count && answers; seq++) said.Append($"64 bytes from {from}: icmp_seq={seq} ttl=64 time=0.{3 + seq % 3}41 ms\n");
        // Only a neighbour on the same network can be reported as missing. Past a gateway there is no word at all.
        if (!answers && source is not null) said.Append($"From {source} icmp_seq=1 Destination Host Unreachable\n");
        said.Append($"\n--- {target} ping statistics ---\n{count} packets transmitted, {(answers ? count : 0)} received, {(answers ? 0 : 100)}% packet loss, time {(count > 1 ? $"{count - 1}004" : "0")}ms\n");
        if (!counted) said.Append("^C (stopped after three; give -c to choose the number)\n");
        return new Result(said.ToString(), answers ? 0 : 1);
    }

    private Result IpCommand(List<string> args, string user)
    {
        var brief = args.Contains("-br") || args.Contains("-brief");
        var only = args.Contains("-4") ? "4" : args.Contains("-6") ? "6" : "";
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        var what = words.Count > 0 ? words[0] : "";
        var named = words.Skip(1).FirstOrDefault(w => SimMachine.Interfaces.Contains(w));
        var address_ = what.Length > 0 && "address".StartsWith(what, StringComparison.Ordinal);
        if (address_ && words is [_, "add" or "del" or "delete", ..]) return IpChange(words, user);
        var at = words.IndexOf("dev") is var dev && dev > 0 ? dev + 1 : words.Count > 2 && words[1] is "show" or "list" or "ls" ? 2 : -1;
        if (at > 0 && at < words.Count && words[at] != "lo" && !SimMachine.Interfaces.Contains(words[at]))
            return Fail(words.Contains("set") ? $"Cannot find device \"{words[at]}\"" : $"Device \"{words[at]}\" does not exist.");
        if (words is [_, "set", var link_, ..] && link_ is not ("lo" or "dev") && !SimMachine.Interfaces.Contains(link_)) return Fail($"Cannot find device \"{link_}\"");
        if (words.Skip(1).Any(w => w is "add" or "del" or "delete" or "set" or "flush" or "replace"))
            return Fail("ip: this practice server does not make that change with ip. Change the connection profile with nmcli.");
        if (what.Length > 0 && "address".StartsWith(what, StringComparison.Ordinal) || "link".StartsWith(what, StringComparison.Ordinal) && what.Length > 0)
        {
            var link = what[0] == 'l';
            var said = new StringBuilder();
            var index = 1;
            if (named is null)
                said.Append(brief ? $"{"lo",-16} {"UNKNOWN",-14} {(link ? "00:00:00:00:00:00" : string.Join(' ', new[] { "127.0.0.1/8", "::1/128" }.Concat(machine.AddedAddresses("lo"))))}\n"
                    : "1: lo: <LOOPBACK,UP,LOWER_UP> mtu 65536 qdisc noqueue state UNKNOWN group default qlen 1000\n    link/loopback 00:00:00:00:00:00 brd 00:00:00:00:00:00\n"
                        + (link ? "" : "    inet 127.0.0.1/8 scope host lo\n       valid_lft forever preferred_lft forever\n    inet6 ::1/128 scope host\n       valid_lft forever preferred_lft forever\n") + (link ? "" : string.Concat(machine.AddedAddresses("lo").Select(a => $"    {(a.Contains(':') ? "inet6" : "inet")} {a} scope global lo\n       valid_lft forever preferred_lft forever\n"))));
            foreach (var device in SimMachine.Interfaces)
            {
                index++;
                if (named is not null && named != device) continue;
                var mac = CardAddress(device);
                var addresses = machine.AddressesOn(device).Where(a => only == "" || (only == "6") == a.Contains(':')).ToList();
                if (brief)
                {
                    said.Append($"{device,-16} {"UP",-14} {(link ? mac + " <BROADCAST,MULTICAST,UP,LOWER_UP>" : string.Join(' ', addresses))}\n");
                    continue;
                }
                said.Append($"{index}: {device}: <BROADCAST,MULTICAST,UP,LOWER_UP> mtu 1500 qdisc fq_codel state UP group default qlen 1000\n    link/ether {mac} brd ff:ff:ff:ff:ff:ff\n");
                if (!link)
                    foreach (var address in addresses)
                        said.Append($"    {(address.Contains(':') ? "inet6" : "inet")} {address} scope global noprefixroute {device}\n       valid_lft forever preferred_lft forever\n");
            }
            return new Result(said.ToString());
        }
        if (what.Length > 0 && "route".StartsWith(what, StringComparison.Ordinal))
        {
            var six = only == "6";
            var said = new StringBuilder();
            foreach (var device in SimMachine.Interfaces)
                if (machine.ActiveOn(device)?.GetValueOrDefault(six ? "ipv6.gateway" : "ipv4.gateway") is { Length: > 0 } gateway)
                    said.Append($"default via {gateway} dev {device} proto static metric {(device == "enp1s0" ? 100 : 101)} \n");
                // On the bench the router's address service names the way out too.
                else if (!six && device == "enp1s0" && machine.Wire?.Address is { Dhcp: true, Gateway: { } leased })
                    said.Append($"default via {leased} dev {device} proto dhcp metric 100 \n");
            foreach (var device in SimMachine.Interfaces)
                foreach (var address in machine.AddressesOn(device).Where(a => a.Contains(':') == six))
                    said.Append($"{Network(address)} dev {device} proto kernel {(six ? "" : $"scope link src {address.Split('/')[0]} ")}metric {(device == "enp1s0" ? 100 : 101)} \n");
            return new Result(said.ToString());
        }
        return Fail("Usage: ip [-br] [-4|-6] { address | link | route } [show [dev NAME]]");
    }

    // An address given with ip is there at once and gone after a restart, since only /run holds it.
    private Result IpChange(List<string> words, string user)
    {
        if (user != "root") return Fail("RTNETLINK answers: Operation not permitted", 2);
        var dev = words.IndexOf("dev");
        if (words.Count < 3 || dev < 0 || dev + 1 >= words.Count) return Fail("Not enough information: \"dev\" argument is required.", 1);
        var (address, device) = (words[2], words[dev + 1]);
        if (device != "lo" && !SimMachine.Interfaces.Contains(device)) return Fail($"Cannot find device \"{device}\"");
        var split = address.Split('/');
        var six = split[0].Contains(':');
        var bits = split.Length < 2 ? (six ? 128 : 32) : int.TryParse(split[1], out var n) && n >= 0 && n <= (six ? 128 : 32) ? n : -1;
        if (!ValidIp(split[0], six) || bits < 0) return Fail($"Error: any valid prefix is expected rather than \"{address}\".", 1);
        var full = $"{split[0]}/{bits}";
        var there = machine.AddressesOn(device).Concat(machine.AddedAddresses(device)).Contains(full);
        if (words[1] == "add")
        {
            if (there) return Fail($"Error: ipv{(six ? 6 : 4)}: Address already assigned.", 2);
            machine.SetAddedAddresses(device, [.. machine.AddedAddresses(device), full]);
        }
        else
        {
            if (!machine.AddedAddresses(device).Contains(full))
                return Fail(there ? "ip: this practice server only takes away addresses that ip added. Change the connection profile with nmcli." : "Error: ipv4: Address not found.", 2);
            machine.SetAddedAddresses(device, machine.AddedAddresses(device).Where(a => a != full));
        }
        return new Result("");
    }

    private static string Network(string withPrefix)
    {
        var parts = withPrefix.Split('/');
        if (!IPAddress.TryParse(parts[0], out var address) || !int.TryParse(parts[1], out var bits)) return withPrefix;
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++) bytes[i] &= (byte)(0xFF << Math.Clamp(8 - (bits - i * 8), 0, 8));
        return $"{new IPAddress(bytes)}/{bits}";
    }

    // ---- nmcli ---------------------------------------------------------------------------------

    private static readonly string[] IpKeys = ["method", "dns", "dns-search", "addresses", "gateway", "ignore-auto-dns", "never-default"];

    private Result NetworkTool(List<string> args, string user)
    {
        var (terse, valuesOnly) = (false, false);
        string? fields = null;
        var words = new List<string>();
        for (var i = 0; i < args.Count; i++)
            if (words.Count == 0 && args[i] is "-t" or "--terse") terse = true;
            else if (words.Count == 0 && args[i] is "-f" or "--fields" or "-g" or "--get-values" && i + 1 < args.Count)
            {
                valuesOnly |= args[i] is "-g" or "--get-values";
                fields = args[++i];
            }
            else if (words.Count == 0 && args[i] is "-p" or "--pretty") { }
            else if (words.Count == 0 && args[i] is "-v" or "--version") return new Result("nmcli tool, version 1.54.0\n");
            else words.Add(args[i]);
        if (!machine.IsUnitActive("NetworkManager.service")) return Fail("Error: NetworkManager is not running.", 8);
        var group = words.Count > 0 ? words[0] : "";
        var rest = words.Skip(1).ToList();
        if (group.Length == 0 || "general".StartsWith(group, StringComparison.Ordinal))
            return rest is ["hostname", ..] ? Hostnamectl(rest.Count > 1 ? ["set-hostname", rest[1]] : ["hostname"], user)
                : new Result("STATE      CONNECTIVITY  WIFI-HW  WIFI     WWAN-HW  WWAN     METERED      \nconnected  full          missing  enabled  missing  enabled  no (guessed) \n");
        if ("connection".StartsWith(group, StringComparison.Ordinal)) return NmConnection(rest, fields, terse || valuesOnly, valuesOnly, user);
        if ("device".StartsWith(group, StringComparison.Ordinal)) return NmDevice(rest, user, fields, terse || valuesOnly, valuesOnly);
        if ("networking".StartsWith(group, StringComparison.Ordinal)) return new Result("enabled\n");
        return Fail($"Error: argument '{group}' not understood. Try passing --help instead.", 2);
    }

    private static bool Verb(string typed, string full) => typed.Length > 0 && full.StartsWith(typed, StringComparison.Ordinal);

    private Result NmDevice(List<string> args, string user, string? fields = null, bool terse = false, bool valuesOnly = false)
    {
        var verb = args.Count > 0 ? args[0] : "status";
        var name = args.Count > 1 ? args[1] : null;
        if (name is not null && !SimMachine.Interfaces.Contains(name)) return Fail($"Error: Device '{name}' not found.", 10);
        if (Verb(verb, "status"))
        {
            if (terse || fields is not null)
            {
                string[] columns = ["DEVICE", "TYPE", "STATE", "CONNECTION"];
                var rows = SimMachine.Interfaces.Select(d => (d, machine.ActiveOn(d)?.GetValueOrDefault("connection.id")))
                    .Select(a => new[] { a.d, "ethernet", a.Item2 is null ? "disconnected" : "connected", a.Item2 ?? "" })
                    .Append(["lo", "loopback", "connected (externally)", "lo"]).ToList();
                var picked = (fields ?? string.Join(',', columns)).ToUpperInvariant().Split(',').Select(f => Array.IndexOf(columns, f)).ToList();
                if (picked.Contains(-1)) return Fail($"Error: 'device status': invalid field '{fields}'; allowed fields: {string.Join(',', columns)}.", 2);
                if (terse) return new Result(string.Concat(rows.Select(r => string.Join(':', picked.Select(i => r[i])) + "\n")));
                return new Result(string.Concat(rows.Prepend(columns).Select(r => string.Concat(picked.Select(i => r[i].PadRight(24))) + "\n")));
            }
            var said = new StringBuilder("DEVICE  TYPE      STATE                   CONNECTION \n");
            foreach (var device in SimMachine.Interfaces)
            {
                var on = machine.ActiveOn(device)?.GetValueOrDefault("connection.id");
                said.Append($"{device,-7} ethernet  {(on is null ? "disconnected" : "connected"),-23} {on ?? "--"}\n");
            }
            said.Append("lo      loopback  connected (externally)  lo\n");
            return new Result(said.ToString());
        }
        if (Verb(verb, "show"))
        {
            var said = new List<string>();
            foreach (var device in SimMachine.Interfaces.Where(d => name is null || d == name))
            {
                if (NmFields(DeviceFacts(device), fields, terse, valuesOnly, DeviceFields, "'device show': ", out var text) is { } wrong) return wrong;
                said.Add(text);
            }
            return new Result(string.Join('\n', said));
        }
        if (name is not null && user != "root") return Fail("Error: Insufficient privileges", 4);
        if (Verb(verb, "connect") && name is not null)
        {
            var profile = machine.Profiles().FirstOrDefault(p => SimMachine.Fits(p, name));
            if (profile is null)
            {
                profile = new(StringComparer.Ordinal) { ["connection.id"] = name, ["connection.interface-name"] = name, ["ipv4.method"] = "auto", ["ipv6.method"] = "auto" };
                machine.SaveProfile(profile);
            }
            machine.Activate(profile, name);
            return new Result($"Device '{name}' successfully activated with '{profile["connection.uuid"]}'.\n");
        }
        if (Verb(verb, "disconnect") && name is not null)
        {
            machine.Deactivate(name);
            return new Result($"Device '{name}' successfully disconnected.\n");
        }
        if (Verb(verb, "reapply") && name is not null)
        {
            if (machine.ActiveOn(name)?.GetValueOrDefault("connection.id") is { } id && machine.Profile(id) is { } profile) machine.Activate(profile, name);
            return new Result($"Connection successfully reapplied to device '{name}'.\n");
        }
        return Fail($"Error: argument '{verb}' not understood. Try passing --help instead.", 2);
    }

    private const string DeviceFields = "GENERAL,CAPABILITIES,INTERFACE-FLAGS,WIFI-PROPERTIES,AP,WIRED-PROPERTIES,WIMAX-PROPERTIES,NSP,IP4,DHCP4,IP6,DHCP6,BOND,TEAM,BRIDGE,VLAN,BLUETOOTH,CONNECTIONS";
    private const string ConnectionFields = "connection,802-3-ethernet,ipv4,ipv6,match,proxy and GENERAL,IP4,DHCP4,IP6,DHCP6,VPN, or profile,active";

    // What "nmcli device show" knows about a card. "nmcli connection show" adds the part about addresses for a connection in use.
    private List<(string Key, string Value)> DeviceFacts(string device)
    {
        var active = machine.ActiveOn(device);
        List<(string, string)> facts =
        [
            ("GENERAL.DEVICE", device), ("GENERAL.TYPE", "ethernet"), ("GENERAL.HWADDR", CardAddress(device).ToUpperInvariant()), ("GENERAL.MTU", "1500"),
            ("GENERAL.STATE", active is null ? "30 (disconnected)" : "100 (connected)"), ("GENERAL.CONNECTION", active?.GetValueOrDefault("connection.id") ?? ""),
            ("WIRED-PROPERTIES.CARRIER", "on"),
        ];
        facts.AddRange(AddressFacts(device));
        return facts;
    }

    private List<(string Key, string Value)> AddressFacts(string device)
    {
        var active = machine.ActiveOn(device);
        var facts = new List<(string, string)>();
        foreach (var (family, prefix) in new[] { ("ipv4", "IP4"), ("ipv6", "IP6") })
        {
            var n = 0;
            foreach (var address in machine.AddressesOn(device).Where(a => a.Contains(':') == (family == "ipv6"))) facts.Add(($"{prefix}.ADDRESS[{++n}]", address));
            facts.Add(($"{prefix}.GATEWAY", active?.GetValueOrDefault($"{family}.gateway") ?? ""));
            n = 0;
            foreach (var server in SimMachine.Listed(active?.GetValueOrDefault($"{family}.dns"))) facts.Add(($"{prefix}.DNS[{++n}]", server));
        }
        return facts;
    }

    private static string CardAddress(string device) => $"52:54:00:fa:0{Array.IndexOf(SimMachine.Interfaces, device)}:0a";

    /// <summary>Prints settings as nmcli does: all or the chosen fields, as "-t" with names, or as "-g" the values alone.</summary>
    private static Result? NmFields(List<(string Key, string Value)> facts, string? fields, bool terse, bool valuesOnly, string known, string about, out string text)
    {
        text = "";
        if (fields is not null)
        {
            var chosen = new List<(string, string)>();
            foreach (var field in fields.Split(','))
            {
                var found = facts.Where(f => f.Key.Equals(field, StringComparison.OrdinalIgnoreCase) || f.Key.StartsWith(field + ".", StringComparison.OrdinalIgnoreCase)
                    || f.Key.StartsWith(field + "[", StringComparison.OrdinalIgnoreCase)).ToList();
                // A known group without this field is empty, such as the DNS servers of a card that has none.
                if (found.Count == 0 && !known.Split(',', ' ').Contains(field.Split('.')[0], StringComparer.OrdinalIgnoreCase))
                    return Fail($"Error: {about}invalid field '{field}'; allowed fields: {known}.", 2);
                chosen.AddRange(valuesOnly && found.Count > 1 && found[0].Key.EndsWith("[1]", StringComparison.Ordinal) && field.Contains('.')
                    ? [(field, string.Join(" | ", found.Select(f => f.Value)))] : found);
            }
            facts = chosen;
        }
        text = string.Concat(facts.Select(f => (valuesOnly ? Escaped(f.Value) : terse ? $"{f.Key}:{f.Value}" : $"{f.Key + ":",-40}{(f.Value.Length > 0 ? f.Value : "--")}") + "\n"));
        return null;
    }

    private Result NmConnection(List<string> args, string? fields, bool terse, bool valuesOnly, string user)
    {
        var verb = args.Count > 0 ? args[0] : "show";
        var rest = args.Skip(1).Where(a => a != "--active").ToList();
        var activeOnly = args.Contains("--active");
        if (rest.Count > 1 && rest[0] is "id" or "uuid") rest.RemoveAt(0);
        if (Verb(verb, "show")) return NmShow(rest, activeOnly, fields, terse, valuesOnly);
        if (user != "root") return Fail($"Error: Failed to {(verb.StartsWith('m') ? "modify" : "change")} connection: Insufficient privileges", 4);
        if (Verb(verb, "reload")) return new Result("");
        if (Verb(verb, "load")) return new Result("");
        if (Verb(verb, "add")) return NmAdd(rest);
        if (rest.Count == 0) return Fail("Error: No connection specified.", 2);
        var id = rest[0];
        var profile = machine.Profile(id);
        if (profile is null)
        {
            // "up" also takes the name of an interface.
            if (Verb(verb, "up") && SimMachine.Interfaces.Contains(id)) return NmDevice(["connect", id], user);
            return Fail($"Error: unknown connection '{id}'.", 10);
        }
        var name = profile["connection.id"];
        if (Verb(verb, "modify") || Verb(verb, "edit"))
        {
            if (Verb(verb, "edit")) return Fail("nmcli: the interactive editor is not on this practice server. Use nmcli connection modify.");
            if (NmSet(profile, rest.Skip(1).ToList()) is { } why) return why;
            if (GatewayAlone(profile) is { } alone) return Fail($"Error: Failed to modify connection '{name}': {alone}", 1);
            // The file is renamed with the profile, unless another profile's file has that name: two profiles may share a name.
            if (profile["connection.id"] != name && !machine.ProfileFileTaken(profile["connection.id"]))
            {
                machine.Files.Remove(profile["file"]);
                profile.Remove("file");
            }
            machine.SaveProfile(profile);
            machine.ZoneChanged(profile);
            return new Result("");
        }
        if (Verb(verb, "delete"))
        {
            foreach (var device in SimMachine.Interfaces)
                if (machine.ActiveOn(device)?.GetValueOrDefault("connection.uuid") == profile.GetValueOrDefault("connection.uuid")) machine.Deactivate(device);
            machine.Files.Remove(profile["file"]);
            return new Result($"Connection '{name}' ({profile.GetValueOrDefault("connection.uuid")}) successfully deleted.\n");
        }
        if (Verb(verb, "up"))
        {
            var device = profile.GetValueOrDefault("connection.interface-name") is { Length: > 0 } wanted ? wanted : "enp2s0";
            if (!SimMachine.Interfaces.Contains(device))
                return Fail($"Error: Connection activation failed: No suitable device found for this connection (device lo not available because device is strictly unmanaged).", 4);
            if (SimMachine.ProfileError(profile) is { } error) return Fail($"Error: Connection activation failed: {error}", 4);
            machine.Activate(profile, device);
            return new Result("Connection successfully activated (D-Bus active path: /org/freedesktop/NetworkManager/ActiveConnection/4)\n");
        }
        if (Verb(verb, "down"))
        {
            var device = SimMachine.Interfaces.FirstOrDefault(d => machine.ActiveOn(d)?.GetValueOrDefault("connection.id") == name);
            if (device is null) return Fail($"Error: '{name}' is not an active connection.\nError: no active connection provided.", 10);
            machine.Deactivate(device);
            return new Result($"Connection '{name}' successfully deactivated (D-Bus active path: /org/freedesktop/NetworkManager/ActiveConnection/4)\n");
        }
        return Fail($"Error: argument '{verb}' not understood. Try passing --help instead.", 2);
    }

    private Result NmAdd(List<string> args)
    {
        var profile = new Dictionary<string, string>(StringComparer.Ordinal) { ["ipv4.method"] = "auto", ["ipv6.method"] = "auto" };
        var type = "";
        var pairs = new List<string>();
        for (var i = 0; i + 1 < args.Count; i += 2)
        {
            var (key, value) = (args[i], args[i + 1]);
            if (key is "type") type = value;
            else if (key is "con-name") profile["connection.id"] = value;
            else if (key is "ifname") { if (value != "*") profile["connection.interface-name"] = value; }
            else if (key is "autoconnect") pairs.AddRange(["connection.autoconnect", value]);
            else if (key is "ip4" or "ip6")
            {
                var family = key == "ip4" ? "ipv4" : "ipv6";
                pairs.AddRange([$"{family}.addresses", value, $"{family}.method", "manual"]);
            }
            else if (key is "gw4" or "gw6") pairs.AddRange([key == "gw4" ? "ipv4.gateway" : "ipv6.gateway", value]);
            else pairs.AddRange([key, value]);
        }
        if (args.Count % 2 != 0) return Fail($"Error: <setting>.<property> argument is missing a value: '{args[^1]}'.", 2);
        if (type.Length == 0) return Fail("Error: 'type' argument is required.", 2);
        if (type is not ("ethernet" or "802-3-ethernet")) return Fail($"Error: invalid or not allowed connection type: '{type}' is not on this practice server.", 2);
        profile.TryAdd("connection.id", profile.GetValueOrDefault("connection.interface-name") is { } device ? $"ethernet-{device}" : "ethernet");
        // Real nmcli allows two profiles with one name; here each keeps a name of its own.
        if (machine.Profile(profile["connection.id"]) is not null) return Fail($"Error: a connection named '{profile["connection.id"]}' is already there. Change it, or delete it first.", 4);
        // A profile that names no property is a complete one: it asks for its address.
        if (pairs.Count > 0 && NmSet(profile, pairs) is { } why) return why;
        if (GatewayAlone(profile) is { } alone) return Fail($"Error: Failed to add '{profile["connection.id"]}' connection: {alone}", 1);
        if (SimMachine.ProfileError(profile) is { } error) return Fail($"Error: Failed to add '{profile["connection.id"]}' connection: {error}", 4);
        machine.SaveProfile(profile);
        var text = $"Connection '{profile["connection.id"]}' ({profile["connection.uuid"]}) successfully added.\n";
        if (profile.GetValueOrDefault("connection.autoconnect") != "no" && profile.GetValueOrDefault("connection.interface-name") is { } on
            && SimMachine.Interfaces.Contains(on) && machine.ActiveOn(on) is null)
            machine.Activate(profile, on);
        return new Result(text);
    }

    // "property value" pairs, with + to add to a list and - to take from it. Null when all of them were accepted.
    private Result? NmSet(Dictionary<string, string> profile, List<string> pairs)
    {
        if (pairs.Count == 0 || pairs.Count % 2 != 0) return Fail($"Error: value for '{(pairs.Count > 0 ? pairs[^1] : "property")}' is missing.", 2);
        for (var i = 0; i < pairs.Count; i += 2)
        {
            var (property, value) = (pairs[i], pairs[i + 1]);
            var sign = property[0] is '+' or '-' ? property[0] : ' ';
            if (sign != ' ') property = property[1..];
            if (property is "autoconnect") property = "connection.autoconnect";
            if (property is "ifname") property = "connection.interface-name";
            var parts = property.Split('.', 2);
            if (parts.Length != 2 || parts[0] is not ("connection" or "ipv4" or "ipv6"))
                return Fail($"Error: invalid <setting>.<property> '{property}'.", 2);
            var (setting, key) = (parts[0], parts[1]);
            var known = setting == "connection" ? ["id", "interface-name", "autoconnect", "autoconnect-priority", "zone"] : IpKeys;
            // nmcli takes any beginning of a name that fits one property only.
            if (!known.Contains(key) && known.Where(k => k.StartsWith(key, StringComparison.Ordinal)).ToList() is [var whole])
                (key, property) = (whole, $"{setting}.{whole}");
            if (!known.Contains(key)) return Fail($"Error: invalid property '{key}': '{key}' not among [{string.Join(", ", known)}].", 2);
            var six = setting == "ipv6";
            string Bad(string what) => $"Error: failed to modify {property}: {what}.";
            switch (key)
            {
                case "method":
                    var allowed = six ? new[] { "ignore", "auto", "dhcp", "link-local", "manual", "shared", "disabled" } : ["auto", "link-local", "manual", "shared", "disabled"];
                    if (!allowed.Contains(value)) return Fail(Bad($"'{value}' not among [{string.Join(", ", allowed)}]"), 2);
                    break;
                case "autoconnect" or "ignore-auto-dns" or "never-default":
                    if (value is "yes" or "true") value = "yes";
                    else if (value is "no" or "false") value = "no";
                    else return Fail(Bad($"'{value}' is not a valid boolean"), 2);
                    break;
                case "addresses":
                    var addresses = new List<string>();
                    foreach (var item in SimMachine.Listed(value))
                    {
                        var split = item.Split('/');
                        if (!ValidIp(split[0], six)) return Fail(Bad($"invalid IP address: Invalid IPv{(six ? 6 : 4)} address '{split[0]}'"), 2);
                        var max = six ? 128 : 32;
                        var prefix = split.Length == 1 ? max : int.TryParse(split[1], out var n) && n >= 1 && n <= max ? n : -1;
                        if (prefix < 0) return Fail(Bad($"invalid prefix '{split[1]}'; <1-{max}> allowed"), 2);
                        addresses.Add($"{split[0]}/{prefix}");
                    }
                    value = SimMachine.ShortIps(string.Join(',', addresses));
                    break;
                case "gateway" or "dns":
                    foreach (var item in SimMachine.Listed(value))
                        if (!ValidIp(item, six)) return Fail(Bad($"invalid IP address: Invalid IPv{(six ? 6 : 4)} address '{item}'"), 2);
                    value = SimMachine.ShortIps(value);
                    break;
                case "dns-search": value = string.Join(',', SimMachine.Listed(value)); break;
            }
            var list = key is "addresses" or "dns" or "dns-search";
            var had = SimMachine.Listed(profile.GetValueOrDefault(property)).ToList();
            if (list && sign == '+') profile[property] = string.Join(',', had.Concat(SimMachine.Listed(value)).Distinct());
            else if (list && sign == '-') profile[property] = string.Join(',', had.Except(SimMachine.Listed(value)));
            else profile[property] = value;
            if (property == "connection.autoconnect" && value == "yes") profile.Remove(property);
        }
        return null;
    }

    private static string? GatewayAlone(IReadOnlyDictionary<string, string> profile) => new[] { "ipv4", "ipv6" }
        .Where(f => profile.GetValueOrDefault($"{f}.gateway") is { Length: > 0 } && !SimMachine.Listed(profile.GetValueOrDefault($"{f}.addresses")).Any())
        .Select(f => $"{f}.gateway: gateway cannot be set if there are no addresses configured").FirstOrDefault();

    private static bool ValidIp(string text, bool six) => IPAddress.TryParse(text, out var address)
        && address.AddressFamily == (six ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork)
        && (six || text.Count(c => c == '.') == 3);

    // NetworkManager keeps one for the loopback device since version 1.42, in memory only.
    private static readonly Dictionary<string, string> Loopback = new(StringComparer.Ordinal)
    {
        ["connection.id"] = "lo", ["connection.uuid"] = "3abf28e5-6a75-4d3a-9281-a1eb213c9f72", ["connection.interface-name"] = "lo",
        ["connection.autoconnect"] = "no", ["file"] = "/run/NetworkManager/system-connections/lo.nmconnection",
    };

    private Result NmShow(List<string> rest, bool activeOnly, string? fields, bool terse, bool valuesOnly)
    {
        var active = SimMachine.Interfaces.Select(d => (Device: d, Settings: machine.ActiveOn(d))).Where(a => a.Settings is not null)
            .GroupBy(a => a.Settings!.GetValueOrDefault("connection.uuid", ""))
            .ToDictionary(g => g.Key, g => g.First().Device, StringComparer.Ordinal);
        if (rest.Count == 0)
        {
            // The connections in use come first, with that of lo last among them.
            bool InUse(Dictionary<string, string> p) => active.ContainsKey(p.GetValueOrDefault("connection.uuid", ""));
            active[Loopback["connection.uuid"]] = "lo";
            var shown = machine.Profiles().Where(InUse).Append(Loopback).Concat(machine.Profiles().Where(p => !activeOnly && !InUse(p))).ToList();
            if (fields is not null || terse) return NmList(shown, active, fields ?? "NAME,UUID,TYPE,DEVICE", terse);
            var rows = shown.Select(p => new[] { p["connection.id"], p.GetValueOrDefault("connection.uuid", ""), p == Loopback ? "loopback" : "ethernet", active.GetValueOrDefault(p.GetValueOrDefault("connection.uuid", ""), "--") }).ToList();
            var wide = Math.Max(4, rows.Count == 0 ? 0 : rows.Max(r => r[0].Length)) + 2;
            return new Result($"{"NAME".PadRight(wide)}{"UUID",-38}{"TYPE",-10}DEVICE \n"
                + string.Concat(rows.Select(r => $"{r[0].PadRight(wide)}{r[1],-38}{r[2],-10}{r[3]}\n")));
        }
        if ((machine.Profile(rest[0]) ?? (rest[0] == "lo" ? Loopback : null)) is not { } profile) return Fail($"Error: {rest[0]} - no such connection profile.", 10);
        var all = new List<(string Key, string Value)>
        {
            ("connection.id", profile["connection.id"]), ("connection.uuid", profile.GetValueOrDefault("connection.uuid", "")),
            ("connection.type", profile == Loopback ? "loopback" : "802-3-ethernet"), ("connection.interface-name", profile.GetValueOrDefault("connection.interface-name", "")),
            ("connection.autoconnect", profile.GetValueOrDefault("connection.autoconnect", "yes")),
            ("connection.autoconnect-priority", profile.GetValueOrDefault("connection.autoconnect-priority", "0")),
            ("connection.zone", profile.GetValueOrDefault("connection.zone") is { Length: > 0 } zone ? zone : ""),
        };
        foreach (var family in new[] { "ipv4", "ipv6" })
            foreach (var key in IpKeys)
                all.Add(($"{family}.{key}", profile.GetValueOrDefault($"{family}.{key}") is { Length: > 0 } value ? value
                    : key == "method" ? "auto" : key is "ignore-auto-dns" or "never-default" ? "no" : ""));
        all = all.Select(f => f.Key.EndsWith(".addresses", StringComparison.Ordinal) ? (f.Key, f.Value.Replace(",", ", ")) : f).ToList();
        if (active.TryGetValue(profile.GetValueOrDefault("connection.uuid", ""), out var on))
        {
            all.AddRange([("GENERAL.NAME", profile["connection.id"]), ("GENERAL.UUID", profile.GetValueOrDefault("connection.uuid", "")), ("GENERAL.DEVICES", on), ("GENERAL.IP-IFACE", on),
                ("GENERAL.STATE", "activated"), ("GENERAL.ZONE", machine.ActiveOn(on)?.GetValueOrDefault("connection.zone", "") ?? "")]);
            all.AddRange(AddressFacts(on));
        }
        return NmFields(all, fields, terse, valuesOnly, ConnectionFields, "", out var text) ?? new Result(text);
    }

    // "nmcli -g", and "nmcli -t" in a list, put colons between the values, so a colon inside a value gets a backslash.
    private static string Escaped(string value) => value.Replace("\\", "\\\\").Replace(":", "\\:");

    // "nmcli -f NAME,AUTOCONNECT connection show": the chosen columns of every profile.
    private static Result NmList(List<Dictionary<string, string>> profiles, Dictionary<string, string> active, string fields, bool terse)
    {
        string[] known = ["NAME", "UUID", "TYPE", "TIMESTAMP", "TIMESTAMP-REAL", "AUTOCONNECT", "AUTOCONNECT-PRIORITY", "READONLY", "DBUS-PATH", "ACTIVE", "DEVICE", "STATE", "ACTIVE-PATH", "PORT", "FILENAME"];
        var wanted = fields.ToUpperInvariant().Split(',').SelectMany(f => f is "ALL" ? known : f is "COMMON" ? ["NAME", "UUID", "TYPE", "DEVICE"] : [f]).ToList();
        if (wanted.Find(f => !known.Contains(f)) is { } wrong)
            return Fail($"Error: invalid field '{fields.Split(',').First(f => f.Equals(wrong, StringComparison.OrdinalIgnoreCase))}'; allowed fields: {string.Join(',', known)}.", 2);
        var rows = profiles.Select(p => wanted.Select(f => Column(p, f)).ToList()).ToList();
        if (terse) return new Result(string.Concat(rows.Select(r => string.Join(':', r.Select(Escaped)) + "\n")));
        var widths = wanted.Select((f, i) => rows.Select(r => Math.Max(2, r[i].Length)).Append(f.Length).Max()).ToList();
        return new Result(string.Concat(rows.Prepend(wanted).Select(r => string.Join("  ", r.Select((v, i) => (v.Length == 0 ? "--" : v).PadRight(widths[i]))) + " \n")));

        string Column(Dictionary<string, string> profile, string field)
        {
            var device = active.GetValueOrDefault(profile.GetValueOrDefault("connection.uuid", ""), "");
            return field switch
            {
                "NAME" => profile["connection.id"],
                "UUID" => profile.GetValueOrDefault("connection.uuid", ""),
                "TYPE" => profile == Loopback ? "loopback" : terse ? "802-3-ethernet" : "ethernet",
                "AUTOCONNECT" => profile.GetValueOrDefault("connection.autoconnect", "yes"),
                "AUTOCONNECT-PRIORITY" => profile.GetValueOrDefault("connection.autoconnect-priority", "0"),
                "READONLY" => "no",
                "ACTIVE" => device.Length > 0 ? "yes" : "no",
                "DEVICE" => device,
                "STATE" => device.Length > 0 ? "activated" : "",
                "FILENAME" => profile.GetValueOrDefault("file", ""),
                _ => "",
            };
        }
    }
}
