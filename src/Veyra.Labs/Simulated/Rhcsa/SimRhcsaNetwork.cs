using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The practice server's network. A connection profile is a keyfile under /etc, as NetworkManager keeps it, so it lasts.
/// What is in force now is a copy of it under /run, one file for each interface.
/// </summary>
public sealed partial class SimMachine
{
    internal const string ProfileFolder = "/etc/NetworkManager/system-connections/";
    private const string ActiveLinks = "/run/veyra/net/";
    private const string LabDns = "/var/lib/veyralab/dns";

    /// <summary>The interfaces of the machine. The first one carries the management connection, the second is spare.</summary>
    internal static readonly string[] Interfaces = ["enp1s0", "enp2s0"];

    internal const string PeerName = "serverb";

    private void SetUpNetwork()
    {
        DefineUnit("NetworkManager.service", "Network Manager", enabled: true);
        SaveProfile(new(StringComparer.Ordinal)
        {
            ["connection.id"] = "enp1s0", ["connection.interface-name"] = "enp1s0",
            ["ipv4.method"] = "manual", ["ipv4.addresses"] = "172.25.250.10/24", ["ipv4.gateway"] = "172.25.250.254",
            ["ipv4.dns"] = "172.25.250.254", ["ipv4.dns-search"] = "lab.example", ["ipv6.method"] = "auto",
        });
        Put(LabDns, "servera.lab.example 172.25.250.10\nserverb.lab.example 172.25.250.11\ngateway.lab.example 172.25.250.254\n");
        Put("/etc/hostname", "servera.lab.example\n");
        Put("/etc/hosts", "127.0.0.1   localhost localhost.localdomain\n::1         localhost localhost.localdomain\n");
        Put("/etc/nsswitch.conf", "passwd:     files\ngroup:      files\nhosts:      files dns myhostname\n");
        SetUpFirewall();
        SetUpSshServer();
        // serverb itself has no other machine behind it.
        if (!Files.ContainsKey(PeerMarker)) AddPeer(PeerName, MakePeer());
    }

    // serverb: the other machine, for SSH, file copies and shares. It runs, and its own settings do not change.
    private SimMachine MakePeer()
    {
        var peer = new SimMachine(Clock);
        peer.Put(PeerMarker, "");
        peer.SetUpRhcsa();
        peer.Rename(PeerName);
        peer.Put("/etc/hostname", "serverb\n");
        peer.SaveProfile(new(StringComparer.Ordinal)
        {
            ["connection.id"] = "enp1s0", ["connection.interface-name"] = "enp1s0",
            ["ipv4.method"] = "manual", ["ipv4.addresses"] = "172.25.250.11/24", ["ipv4.gateway"] = "172.25.250.254",
            ["ipv4.dns"] = "172.25.250.254", ["ipv4.dns-search"] = "lab.example",
        });
        peer.Reboot();
        return peer;
    }

    private void BootNetwork()
    {
        var name = Files.GetValueOrDefault("/etc/hostname")?.Content.Trim().Split('.')[0].ToLowerInvariant() ?? "";
        if (HostLabel(name)) Name = name;
        if (IsUnitActive("NetworkManager.service"))
            foreach (var device in Interfaces)
                if (Profiles().Where(p => Fits(p, device) && p.GetValueOrDefault("connection.autoconnect") != "no")
                    .OrderByDescending(p => int.TryParse(p.GetValueOrDefault("connection.autoconnect-priority"), out var n) ? n : 0)
                    .ThenByDescending(p => Uses().IndexOf(p.GetValueOrDefault("connection.uuid") ?? ""))
                    .FirstOrDefault(p => ProfileError(p) is null) is { } chosen)
                    Activate(chosen, device);
        WriteResolvConf();
        BootRemoteMounts();
    }

    internal static bool HostLabel(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-z][a-z0-9-]{0,30}\z");

    private string? StartingNetwork(string unit) => unit switch
    {
        "firewalld.service" => LoadFirewall(),
        "autofs.service" => StartAutofs(),
        "httpd.service" => StartingHttpd(),
        _ => StartShare(unit),
    };

    private void StoppedNetwork(string unit)
    {
        if (unit == "firewalld.service") DropFirewall();
        else if (unit == "autofs.service") StopAutofs();
        else if (NfsUnits().FirstOrDefault(u => u.Unit == unit) is { Unit: not null } share) UnmountNfs(share.Target);
    }

    // ---- connection profiles -------------------------------------------------------------------

    /// <summary>The profile's settings, under names such as "ipv4.addresses". Lists are joined by commas.</summary>
    internal IEnumerable<Dictionary<string, string>> Profiles() => Files.Keys
        .Where(p => p.StartsWith(ProfileFolder, StringComparison.Ordinal) && p.EndsWith(".nmconnection", StringComparison.Ordinal))
        // NetworkManager passes over a file that others may read, since it can hold passwords.
        .Where(p => (Files[p].Mode & Octal("077")) == 0)
        .Order(StringComparer.Ordinal).Select(p => ParseKeyfile(Files[p].Content, p));

    internal bool ProfileFileTaken(string id) => Files.ContainsKey($"{ProfileFolder}{id}.nmconnection");

    internal Dictionary<string, string>? Profile(string id) => Profiles().FirstOrDefault(p => p["connection.id"] == id || p.GetValueOrDefault("connection.uuid") == id);

    private static Dictionary<string, string> ParseKeyfile(string text, string path)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["file"] = path };
        var section = "";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                section = line.Trim('[', ']');
                if (section == "ethernet") section = "802-3-ethernet";
                continue;
            }
            if (line.StartsWith('#') || line.IndexOf('=') is var at && at <= 0) continue;
            var (key, value) = (line[..at].Trim(), line[(at + 1)..].Trim());
            if (key.StartsWith("address", StringComparison.Ordinal) && key[7..].All(char.IsDigit))
            {
                // The older form puts the gateway after the address.
                if (value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [var first, var gateway, ..])
                {
                    value = first;
                    settings.TryAdd($"{section}.gateway", gateway);
                }
                else value = value.TrimEnd(';');
                var had = settings.GetValueOrDefault($"{section}.addresses");
                value = ShortIps(value);
                settings[$"{section}.addresses"] = had is null ? value : $"{had},{value}";
            }
            else settings[$"{section}.{key}"] = key switch
            {
                "dns" => ShortIps(value.Replace(';', ',')),
                "dns-search" => value.TrimEnd(';').Replace(';', ','),
                "gateway" => ShortIps(value),
                _ => value,
            };
        }
        if (settings.GetValueOrDefault("connection.autoconnect") is "false" or "no") settings["connection.autoconnect"] = "no";
        settings.TryAdd("connection.id", path[ProfileFolder.Length..^".nmconnection".Length]);
        return settings;
    }

    internal void SaveProfile(Dictionary<string, string> settings)
    {
        var id = settings["connection.id"];
        settings.TryAdd("connection.uuid", NameUuid(id));
        var text = new StringBuilder($"[connection]\nid={id}\nuuid={settings["connection.uuid"]}\ntype=ethernet\n");
        if (settings.GetValueOrDefault("connection.interface-name") is { Length: > 0 } device) text.Append($"interface-name={device}\n");
        if (settings.GetValueOrDefault("connection.autoconnect") == "no") text.Append("autoconnect=false\n");
        if (settings.GetValueOrDefault("connection.autoconnect-priority") is { Length: > 0 } priority) text.Append($"autoconnect-priority={priority}\n");
        if (settings.GetValueOrDefault("connection.zone") is { Length: > 0 } zone) text.Append($"zone={zone}\n");
        text.Append("\n[ethernet]\n");
        foreach (var family in new[] { "ipv4", "ipv6" })
        {
            text.Append($"\n[{family}]\n");
            var n = 0;
            foreach (var address in Listed(settings.GetValueOrDefault($"{family}.addresses"))) text.Append($"address{++n}={address}\n");
            foreach (var key in new[] { "dns", "dns-search" })
                if (settings.GetValueOrDefault($"{family}.{key}") is { Length: > 0 } list) text.Append($"{key}={list.Replace(',', ';')};\n");
            foreach (var key in new[] { "gateway", "ignore-auto-dns", "never-default" })
                if (settings.GetValueOrDefault($"{family}.{key}") is { Length: > 0 } value) text.Append($"{key}={value}\n");
            text.Append($"method={settings.GetValueOrDefault($"{family}.method", "auto")}\n");
        }
        var path = settings.GetValueOrDefault("file") ?? $"{ProfileFolder}{id}.nmconnection";
        Put(path, text.ToString(), "root", "root", "600");
        settings["file"] = path;
    }

    private static string NameUuid(string name)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name));
        return new Guid(bytes.AsSpan(0, 16)).ToString();
    }

    internal static IEnumerable<string> Listed(string? list) => (list ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A list of addresses as NetworkManager shows them: IPv6 in its short form, however it was typed.</summary>
    internal static string ShortIps(string list) => string.Join(',', Listed(list).Select(item =>
    {
        var parts = item.Split('/', 2);
        return parts[0].Contains(':') && IPAddress.TryParse(parts[0], out var ip) ? string.Join('/', [ip.ToString(), .. parts[1..]]) : item;
    }));

    internal static bool Fits(IReadOnlyDictionary<string, string> profile, string device) =>
        !profile.TryGetValue("connection.interface-name", out var wanted) || wanted.Length == 0 || wanted == device;

    /// <summary>Why the profile cannot be brought up, or null.</summary>
    internal static string? ProfileError(IReadOnlyDictionary<string, string> profile) =>
        profile.GetValueOrDefault("ipv4.method") == "manual" && !Listed(profile.GetValueOrDefault("ipv4.addresses")).Any()
            ? "ipv4.addresses: this property cannot be empty for 'ipv4.method=manual'"
        : profile.GetValueOrDefault("ipv6.method") == "manual" && !Listed(profile.GetValueOrDefault("ipv6.addresses")).Any()
            ? "ipv6.addresses: this property cannot be empty for 'ipv6.method=manual'"
        : null;

    internal void Activate(Dictionary<string, string> profile, string device)
    {
        // One profile is on one interface at a time.
        foreach (var other in Interfaces)
            if (ActiveOn(other)?.GetValueOrDefault("connection.uuid") == profile.GetValueOrDefault("connection.uuid")) Files.Remove(ActiveLinks + other);
        var snapshot = new StringBuilder();
        foreach (var (key, value) in profile) snapshot.Append($"{key}={value}\n");
        Put(ActiveLinks + device, snapshot.ToString());
        RememberUse(profile.GetValueOrDefault("connection.uuid") ?? "");
        Log("NetworkManager", $"<info>  device ({device}): Activation: successful, device activated.");
        WriteResolvConf();
        PlaceCards();
    }

    private const string ProfileUses = "/var/lib/NetworkManager/timestamps";

    // The profiles in the order they were last connected, the latest last. At a start the latest one wins.
    private void RememberUse(string uuid) =>
        Put(ProfileUses, string.Concat(Uses().Where(u => u != uuid).Append(uuid).Select(u => u + "\n")), mode: "600");

    private List<string> Uses() => (Files.GetValueOrDefault(ProfileUses)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

    internal void Deactivate(string device)
    {
        Files.Remove(ActiveLinks + device);
        WriteResolvConf();
    }

    /// <summary>The settings in force on an interface, or null when nothing is connected there.</summary>
    private bool InProfileOf(IReadOnlyDictionary<string, string> args, string setting, string value) =>
        !args.TryGetValue("device", out var device)
        || ActiveOn(device) is { } active && new[] { "ipv4", "ipv6" }.Any(family => Listed(active.GetValueOrDefault($"{family}.{setting}")).Contains(args[value]));

    internal Dictionary<string, string>? ActiveOn(string device) => Files.TryGetValue(ActiveLinks + device, out var file)
        ? file.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2)).ToDictionary(w => w[0], w => w[1], StringComparer.Ordinal)
        : null;

    private const string AddedFolder = "/run/veyra/ip-added/";

    internal List<string> AddedAddresses(string device) =>
        (Files.GetValueOrDefault(AddedFolder + device)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

    internal void SetAddedAddresses(string device, IEnumerable<string> addresses) =>
        Put(AddedFolder + device, string.Concat(addresses.Select(a => a + "\n")));

    /// <summary>The addresses an interface has now, each with its prefix length.</summary>
    internal IEnumerable<string> AddressesOn(string device)
    {
        foreach (var added in AddedAddresses(device)) yield return added;
        if (ActiveOn(device) is not { } active) yield break;
        foreach (var family in new[] { "ipv4", "ipv6" })
        {
            var any = false;
            foreach (var address in Listed(active.GetValueOrDefault($"{family}.addresses")))
            {
                any = true;
                yield return address;
            }
            // With no address of its own, an interface set to "auto" gets one from the lab's DHCP on the first family.
            if (!any && family == "ipv4" && active.GetValueOrDefault("ipv4.method", "auto") == "auto")
            {
                if (Wire is null) yield return device == "enp1s0" ? "172.25.250.10/24" : "192.168.50.100/24";
                else if (device == "enp1s0" && Wire.Address is { Address: { } leased } lease) yield return $"{leased}/{lease.Prefix}";
            }
        }
    }

    internal IEnumerable<string> OwnAddresses() => Interfaces.SelectMany(AddressesOn).Select(a => a.Split('/')[0]);

    internal static bool SameSubnet(string address, string withPrefix)
    {
        var parts = withPrefix.Split('/');
        if (!IPAddress.TryParse(address, out var a) || !IPAddress.TryParse(parts[0], out var b) || a.AddressFamily != b.AddressFamily) return false;
        var bits = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : a.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var (x, y) = (a.GetAddressBytes(), b.GetAddressBytes());
        for (var i = 0; i < x.Length && bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : 0xFF << (8 - bits) & 0xFF;
            if ((x[i] & mask) != (y[i] & mask)) return false;
        }
        return true;
    }

    /// <summary>The address of this machine that would be used to reach another one, or null when there is no way.</summary>
    internal string? SourceTo(string address) => Wire is not null
        ? Wire.To(address) is { Way: Bench.Way.Open, From: var from } ? from : null
        : Interfaces.SelectMany(AddressesOn).FirstOrDefault(own => SameSubnet(address, own))?.Split('/')[0];

    /// <summary>Whether a gateway takes what is not on one of this machine's own networks.</summary>
    internal bool HasDefaultRoute(bool six) => Wire is null
        && Interfaces.Any(device => ActiveOn(device)?.GetValueOrDefault(six ? "ipv6.gateway" : "ipv4.gateway") is { Length: > 0 });

    /// <summary>The other machine at an address, when it can be reached from here.</summary>
    internal SimMachine? PeerAt(string address) => Wire is not null
        ? Wire.To(address) is { Machine: { } there } && there != this ? there : null
        : (FirstServer is { } first ? Peers.Values.Append(first) : Peers.Values).FirstOrDefault(p => p.OwnAddresses().Contains(address)) is { } peer
        && SourceTo(address) is not null ? peer : null;

    // ---- names ---------------------------------------------------------------------------------

    private void WriteResolvConf()
    {
        var servers = new List<string>();
        var search = new List<string>();
        foreach (var device in Interfaces)
            if (ActiveOn(device) is { } active)
                foreach (var family in new[] { "ipv4", "ipv6" })
                {
                    servers.AddRange(Listed(active.GetValueOrDefault($"{family}.dns")).Where(s => !servers.Contains(s)));
                    search.AddRange(Listed(active.GetValueOrDefault($"{family}.dns-search")).Where(s => !search.Contains(s)));
                }
        // A leased address comes with the router's name server.
        if (Wire?.Address is { Dhcp: true } lease) servers.AddRange(lease.Dns.Where(s => !servers.Contains(s)));
        Put("/etc/resolv.conf", "# Generated by NetworkManager\n" + (search.Count > 0 ? $"search {string.Join(' ', search)}\n" : "")
            + string.Concat(servers.Select(s => $"nameserver {s}\n")));
    }

    private IEnumerable<string[]> ConfigWords(string path) => (Files.GetValueOrDefault(path)?.Content ?? "").Split('\n')
        .Select(l => l.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Length > 1);

    /// <summary>The address a name stands for: /etc/hosts first, then the DNS server, then the machine's own name.</summary>
    internal IEnumerable<string> AddressesInHosts(string name) => ConfigWords("/etc/hosts")
        .Where(w => w.Skip(1).Contains(name, StringComparer.OrdinalIgnoreCase)).Select(w => w[0]).Distinct();

    private void AddDnsName(string name, string address)
    {
        if (Files.TryGetValue(LabDns, out var records) && ConfigWords(LabDns).All(w => w[0] != name)) records.Content += $"{name} {address}\n";
    }

    /// <summary>What DNS alone says of a name, as "host" and "dig" ask it: /etc/hosts has no part in it.</summary>
    internal (string Address, string Name)? FromNameServer(string name)
    {
        var resolv = ConfigWords("/etc/resolv.conf").ToList();
        if (Wire?.NameServer(name) is { } known) return (known, name);
        // The lab has one DNS server, which answers only when the machine can reach it.
        if (resolv.Any(w => w is ["nameserver", "172.25.250.254", ..]) && SourceTo("172.25.250.254") is not null)
        {
            var domains = resolv.Where(w => w[0] == "search").SelectMany(w => w.Skip(1)).ToList();
            foreach (var full in name.Contains('.') ? [name] : domains.Select(d => $"{name}.{d}").ToList())
            {
                if (ConfigWords(LabDns).FirstOrDefault(w => w[0].Equals(full, StringComparison.OrdinalIgnoreCase)) is { } record) return (record[1], record[0]);
                // The time servers chronyc reaches by name have an address too.
                if (full.EndsWith(".example.com", StringComparison.OrdinalIgnoreCase) && TimeServerAnswers(full)) return ("172.25.250.254", full);
            }
        }
        return null;
    }

    internal (string Address, string Name)? Lookup(string name)
    {
        if (IPAddress.TryParse(name, out _)) return (name, name);
        foreach (var words in ConfigWords("/etc/hosts"))
            if (words.Skip(1).Contains(name, StringComparer.OrdinalIgnoreCase)) return (words[0], words[1]);
        if (FromNameServer(name) is { } answer) return answer;
        var own = Files.GetValueOrDefault("/etc/hostname")?.Content.Trim() ?? Name;
        return name == own || name == Name ? (OwnAddresses().FirstOrDefault() ?? "127.0.0.2", own) : null;
    }

    // ---- tasks and checks ----------------------------------------------------------------------

    private bool ApplyNetworkTask(StepSpec step)
    {
        var args = step.Args;
        switch (step.Op)
        {
            case "rhcsa_network_profile":
                var profile = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["connection.id"] = args["name"], ["connection.interface-name"] = args["device"],
                    ["ipv4.method"] = args.GetValueOrDefault("method", "manual"), ["ipv4.addresses"] = args.GetValueOrDefault("address", ""),
                    ["ipv4.gateway"] = args.GetValueOrDefault("gateway", ""), ["ipv6.method"] = "auto",
                };
                if (args.GetValueOrDefault("autoconnect") == "no") profile["connection.autoconnect"] = "no";
                SaveProfile(profile);
                if (args.GetValueOrDefault("up") == "yes") Activate(profile, args["device"]);
                return true;
            case "rhcsa_network_name":
                Put("/etc/hostname", args["name"] + "\n");
                if (HostLabel(args["name"].Split('.')[0])) Name = args["name"].Split('.')[0];
                return true;
            case "rhcsa_network_hosts":
                Files["/etc/hosts"].Content = string.Concat(Files["/etc/hosts"].Content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => !line.Split((char[])[' ', '\t']).Contains(args["name"])).Append($"{args["address"]} {args["name"]}").Select(line => line + "\n"));
                return true;
            case "rhcsa_network_dns_record":
                var peer = Peers[PeerName];
                Files[LabDns].Content += $"{args["name"]} {args.GetValueOrDefault("address", "172.25.250.11")}\n";
                peer.Files[LabDns].Content = Files[LabDns].Content;
                return true;
            default:
                return ApplyFirewallTask(step) || ApplySshTask(step) || ApplyWebTask(step) || ApplyShareTask(step);
        }
    }

    private bool? NetworkHolds(string type, IReadOnlyDictionary<string, string> args) => type switch
    {
        "rhcsa_network_address" => AddressesOn(args["device"]).Any(a => SameAddress(a, args["address"])),
        "rhcsa_network_static" => ActiveOn(args["device"]) is { } a && a.GetValueOrDefault(args.GetValueOrDefault("family", "ipv4") + ".method") == "manual",
        "rhcsa_network_gateway" => ActiveOn(args["device"]) is { } g
            && (g.GetValueOrDefault("ipv4.gateway") == args["gateway"] || g.GetValueOrDefault("ipv6.gateway") == args["gateway"]),
        "rhcsa_network_dns" => ConfigWords("/etc/resolv.conf").Any(w => w[0] == "nameserver" && w[1] == args["server"]) && InProfileOf(args, "dns", "server"),
        "rhcsa_network_search" => ConfigWords("/etc/resolv.conf").Any(w => w[0] == "search" && w.Contains(args["domain"])) && InProfileOf(args, "dns-search", "domain"),
        "rhcsa_network_only_address" => AddressesOn(args["device"]).Where(a => !a.Contains(':')).ToList() is [var only] && SameAddress(only, args["address"]),
        "rhcsa_network_connection" => ActiveOn(args["device"])?.GetValueOrDefault("connection.id") == args["name"],
        "rhcsa_network_hostname" => Files.GetValueOrDefault("/etc/hostname")?.Content.Trim() == args["name"],
        "rhcsa_network_resolves" => Lookup(args["name"])?.Address == args["address"]
            && (!args.ContainsKey("only") || Text("/etc/hosts").Split('\n').Select(l => l.Split('#')[0].Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                .All(words => !words.Skip(1).Contains(args["name"]) || words[0] == args["address"])),
        "rhcsa_network_profile_untouched" => Profile(args["name"]) is { } p && Listed(p.GetValueOrDefault("ipv4.addresses")).Contains(args["address"]),
        _ => FirewallHolds(type, args) ?? SshHolds(type, args) ?? WebHolds(type, args) ?? ShareHolds(type, args),
    };

    // The same address written another way, as IPv6 allows.
    private static bool SameAddress(string one, string other)
    {
        var (a, b) = (one.Split('/'), other.Split('/'));
        return a.Length == 2 && b.Length == 2 && a[1] == b[1] && IPAddress.TryParse(a[0], out var x) && IPAddress.TryParse(b[0], out var y) && x.Equals(y);
    }
}
