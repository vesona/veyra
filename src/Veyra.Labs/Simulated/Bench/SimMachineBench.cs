using Veyra.Labs.Bench;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>What a machine's network card was told to do, read from the machine's own settings.</summary>
internal sealed record BenchNic(bool Up, bool Dhcp, string[] Addresses, string? Gateway, string[] Dns);

/// <summary>
/// A machine that stands in the open bench. Its settings are its own files, as on any simulated server; what they
/// reach is up to the bench it is plugged into.
/// </summary>
public sealed partial class SimMachine
{
    internal const string BenchInterface = "enp0s3";
    internal const string NetplanFile = "/etc/netplan/50-cloud-init.yaml";
    private const string BenchState = "/run/veyra/bench/net";

    /// <summary>The bench this machine is plugged into, or null for a machine on its own.</summary>
    internal BenchPlug? Wire { get; private set; }

    /// <summary>The machines of one bench share a lock, since a command on one reads the others.</summary>
    internal void Join(BenchPlug plug, Lock gate) => (Wire, _gate) = (plug, gate);

    internal void SetUpBenchUbuntu(string name, string? address)
    {
        Rename(name);
        var card = address is null ? "      dhcp4: true\n"
            : $"      dhcp4: false\n      addresses: [{address}/24]\n      routes:\n        - to: default\n          via: 10.0.0.1\n      nameservers:\n        addresses: [10.0.0.1]\n";
        Put(NetplanFile, $"network:\n  version: 2\n  ethernets:\n    {BenchInterface}:\n{card}", "root", "root", "600");
        ApplyBenchNetplan();
        // A new machine on the bench has just started.
        Put(BootTimeFile, Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture));
        // The files that list accounts are there from the start, or the first look would count them as new.
        new SimCommands(this).SyncAccountFiles();
    }

    internal void SetUpBenchRocky(string name, string address)
    {
        // Named the way Linux names zones, also where Windows has its own names for them.
        var zone = Clock.LocalTimeZone.Id;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(zone, out var linux)) zone = linux;
        if (ZoneOffset(zone, Clock.GetUtcNow()) != TimeSpan.Zero || zone.Contains('/')) HomeZone = zone;
        Apply(new StepSpec { Op = RhcsaCatalog.Server, Args = new() });
        Rename(name);
        // The practice server brings a second machine with it. On the bench, only what is in the rack exists.
        Peers.Clear();
        // A default Rocky 10 has iptables too: firewalld recommends it, and dnf installs what is recommended.
        SavePackages([.. InstalledPackages(), new Installed("iptables-nft", "1.8.11-16.el10_2", "x86_64", "baseos", "base", Now.AddDays(-40))]);
        SaveProfile(new(StringComparer.Ordinal)
        {
            ["connection.id"] = "enp1s0", ["connection.interface-name"] = "enp1s0", ["ipv4.method"] = "manual",
            ["ipv4.addresses"] = $"{address}/24", ["ipv4.gateway"] = "10.0.0.1", ["ipv4.dns"] = "10.0.0.1", ["ipv6.method"] = "auto",
        });
        Activate(Profile("enp1s0")!, "enp1s0");
        Put("/etc/hostname", name + "\n");
        SetPassword(Learner, SimBench.Password);
        // It started as one of the two practice servers. On the bench it knows neither name, only its own.
        Put("/etc/hosts", "127.0.0.1   localhost localhost.localdomain\n::1         localhost localhost.localdomain\n");
        Files.Remove(LabDns);
        for (var i = 0; i < Journal.Count; i++) Journal[i] = Journal[i].Replace("servera", name, StringComparison.Ordinal);
        foreach (var kept in Files.Where(f => f.Key.StartsWith("/var/lib/veyralab/journal", StringComparison.Ordinal)).ToList())
            Put(kept.Key, kept.Value.Content.Replace("servera", name, StringComparison.Ordinal), kept.Value.Owner, kept.Value.Group);
    }

    internal BenchNic BenchNic()
    {
        if (IsRhcsa)
        {
            var added = AddedAddresses("enp1s0");
            if (ActiveOn("enp1s0") is not { } active) return new(false, false, [.. added], null, []);
            string[] given = [.. added, .. Listed(active.GetValueOrDefault("ipv4.addresses"))];
            var leased = given.Length == 0 && active.GetValueOrDefault("ipv4.method", "auto") == "auto";
            return new(true, leased, given, active.GetValueOrDefault("ipv4.gateway") is { Length: > 0 } way ? way : null,
                [.. Listed(active.GetValueOrDefault("ipv4.dns"))]);
        }
        var lines = (Files.GetValueOrDefault(BenchState)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', 2)).ToList();
        string[] All(string key) => [.. lines.Where(l => l[0] == key).Select(l => l[1])];
        return new(!All("link").Contains("down"), All("dhcp").Contains("true"), All("address"), All("gateway").FirstOrDefault(), All("dns"));
    }

    internal void SetBenchNic(BenchNic nic) => Put(BenchState,
        $"link {(nic.Up ? "up" : "down")}\ndhcp {(nic.Dhcp ? "true" : "false")}\n"
        + string.Concat(nic.Addresses.Select(a => $"address {a}\n")) + (nic.Gateway is null ? "" : $"gateway {nic.Gateway}\n")
        + string.Concat(nic.Dns.Select(d => $"dns {d}\n")));

    /// <summary>Puts the netplan files in force. Returns the file and what is wrong with it, or nothing.</summary>
    internal (string Path, Yaml.Problem Problem)? ApplyBenchNetplan()
    {
        var nic = new BenchNic(true, false, [], null, []);
        foreach (var (path, file) in Files.Where(f => f.Key.StartsWith("/etc/netplan/", StringComparison.Ordinal) && f.Key.EndsWith(".yaml", StringComparison.Ordinal))
                     .OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var (routes, problem) = Netplan.Routes(file.Content);
            if (problem is not null) return (path, problem);
            if (Yaml.Parse(file.Content).Root is not Yaml.Mapping top || top["network"] is not Yaml.Mapping network
                || network["ethernets"] is not Yaml.Mapping cards || cards[BenchInterface] is not Yaml.Mapping card) continue;
            if (card["dhcp4"] is Yaml.Scalar dhcp) nic = nic with { Dhcp = dhcp.Value is "true" or "yes" or "on" };
            if (card["addresses"] is { } addresses) nic = nic with { Addresses = Words(addresses) };
            if (card["nameservers"] is Yaml.Mapping names && names["addresses"] is { } servers) nic = nic with { Dns = Words(servers) };
            if (routes.FirstOrDefault(r => r.To == "default") is { } route) nic = nic with { Gateway = route.Via };
        }
        if (nic.Addresses.FirstOrDefault(a => a.Split('/') is not [var ip, var bits] || !RouteLab.IsAddress(ip)
                || !int.TryParse(bits, out var n) || n is < 1 or > 32) is { } odd)
            return (NetplanFile, new($"Error in network definition: address '{odd}' is missing /prefixlength or is not an address", 1, 1));
        SetBenchNic(nic);
        return null;

        // "[a, b]" or a list of lines.
        static string[] Words(Yaml.Node node) => node switch
        {
            Yaml.Sequence list => [.. list.Items.OfType<Yaml.Scalar>().Select(s => s.Value)],
            Yaml.Scalar one => one.Value.Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            _ => [],
        };
    }
}
