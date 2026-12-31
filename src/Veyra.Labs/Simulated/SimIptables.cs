using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// "iptables" as Ubuntu has it, the one that writes nftables rules (iptables-nft 1.8). Its rules live in the table
/// "ip filter" of the same ruleset nft reads and changes, so the two always agree. Like the real one it does not show
/// the tables that were written with nft alone.
/// </summary>
public sealed partial class SimCommands
{
    private static readonly string[] IptablesChains = ["INPUT", "FORWARD", "OUTPUT"];

    private const string IptablesSupports = "The simulated server's iptables has: -A -I -D -C -F -P -L -S, with -s, -i, -p tcp|udp|icmp, --dport, "
        + "-m state or conntrack, and -j ACCEPT, DROP or REJECT.";

    // One rule, however it was written.
    private sealed record PacketRule
    {
        public string? Source, Interface, Protocol, Ports, States, IcmpType, With;
        public bool NotSource, StateModule, StateFirst;
        public string Target = "";
    }

    private sealed class PacketChain
    {
        public string Policy = "accept";
        public List<string> Rules = [];
        // The "type ... hook ..." line of a chain somebody made with nft, kept as it was.
        public string? Hook;
    }

    private Result Iptables(List<string> args, string user)
    {
        if (user != "root") return Fail("iptables v1.8.11 (nf_tables): Could not fetch rule set generation id: Permission denied (you must be root)", 4);
        var table = "filter";
        if (args.IndexOf("-t") is var at and >= 0 && at + 1 < args.Count) (table, args) = (args[at + 1], [.. args.Take(at), .. args.Skip(at + 2)]);
        if (table == "nat" && args.Count > 0 && args.All(a => a is "-L" or "-n" or "-v" or "-S" or "-nL" or "-Ln" or "-nvL" or "-vnL"))
            return ListPackets(args, ["PREROUTING", "INPUT", "OUTPUT", "POSTROUTING"], new Dictionary<string, PacketChain>());
        if (table != "filter") return Fail("The simulated server's iptables changes the filter table only.", 2);
        if (args.Count == 0) return Fail("iptables v1.8.11 (nf_tables): no command specified\nTry `iptables -h' or 'iptables --help' for more information.", 2);

        var chains = ReadPacketChains();
        var verb = args[0] switch
        {
            "--append" => "-A", "--insert" => "-I", "--delete" => "-D", "--check" => "-C", "--flush" => "-F", "--policy" => "-P", var other => other,
        };
        if (verb is not ("-A" or "-I" or "-D" or "-C" or "-F" or "-P")) return ListPackets(args, IptablesChains, chains);

        var chain = args.Count > 1 ? args[1] : null;
        if (chain is not null && !IptablesChains.Contains(chain))
            return Fail(verb == "-P" ? "iptables: No chain/target/match by that name."
                : $"iptables v1.8.11 (nf_tables): Chain '{chain}' does not exist\nTry `iptables -h' or 'iptables --help' for more information.", verb == "-P" ? 1 : 2);
        if (verb == "-F")
        {
            foreach (var (name, held) in chains)
                if (chain is null || name == chain) held.Rules.Clear();
            WritePacketChains(chains);
            return new Result("");
        }
        if (chain is null) return Fail($"iptables v1.8.11 (nf_tables): option \"{verb}\" requires an argument", 2);
        if (!chains.TryGetValue(chain, out var rules)) chains[chain] = rules = new PacketChain();

        var rest = args.Skip(2).ToList();
        if (verb == "-P")
        {
            if (rest is not ["ACCEPT" or "DROP"]) return Fail("iptables: Bad policy name. Run `dmesg' for more information.");
            rules.Policy = rest[0].ToLowerInvariant();
            WritePacketChains(chains);
            return new Result("");
        }

        var number = 0;
        if (verb is "-I" or "-D" && rest.Count > 0 && int.TryParse(rest[0], NumberStyles.None, CultureInfo.InvariantCulture, out number)) rest = rest.Skip(1).ToList();
        if (verb == "-D" && number > 0)
        {
            if (number > rules.Rules.Count) return Fail("iptables: Index of deletion too big.");
            rules.Rules.RemoveAt(number - 1);
            WritePacketChains(chains);
            return new Result("");
        }
        var (rule, wrong) = ParsePacketRule(rest);
        if (rule is null) return Fail(wrong!, 2);
        var written = NftText(rule);
        switch (verb)
        {
            case "-A": rules.Rules.Add(written); break;
            case "-I":
                if (number > rules.Rules.Count + 1) return Fail("iptables: Index of insertion too big.");
                rules.Rules.Insert(Math.Max(number, 1) - 1, written);
                break;
            default:
                var found = rules.Rules.FindIndex(r => ReadNftRule(r) is { } held && NftText(held) == written);
                if (found < 0) return Fail("iptables: Bad rule (does a matching rule exist in that chain?).");
                if (verb == "-C") return new Result("");
                rules.Rules.RemoveAt(found);
                break;
        }
        WritePacketChains(chains);
        return new Result("");
    }

    // ---- the options ---------------------------------------------------------------------------

    private static (PacketRule? Rule, string? Wrong) ParsePacketRule(List<string> args)
    {
        var rule = new PacketRule();
        var not = false;
        static (PacketRule?, string) Unknown(string option) =>
            (null, $"iptables v1.8.11 (nf_tables): unknown option \"{option}\"\nTry `iptables -h' or 'iptables --help' for more information.");
        for (var i = 0; i < args.Count; i++)
        {
            var option = args[i];
            if (option == "!") { not = true; continue; }
            if (i + 1 >= args.Count) return Unknown(option);
            var value = args[++i];
            var negated = not;
            not = false;
            if (negated && option is not ("-s" or "--source")) return (null, IptablesSupports);
            switch (option)
            {
                case "-s" or "--source":
                    if (SourceNetwork(value) is not { } network) return (null, $"iptables v1.8.11 (nf_tables): host/network `{value}' not found");
                    (rule.Source, rule.NotSource) = (network, negated);
                    break;
                case "-i" or "--in-interface": rule.Interface = value; break;
                case "-p" or "--protocol" when value.ToLowerInvariant() is "tcp" or "udp" or "icmp": rule.Protocol = value.ToLowerInvariant(); break;
                case "-m" or "--match" when value is "tcp" or "udp" or "icmp" or "state" or "conntrack": break;
                case "--dport" or "--destination-port" when rule.Protocol is "tcp" or "udp":
                    var ends = value.Split(':').Select(PortNumber).ToArray();
                    if (ends.Length > 2 || ends.Any(e => e is null)) return (null, $"iptables v1.8.11 (nf_tables): invalid port/service `{value}' specified");
                    rule.Ports = string.Join('-', ends);
                    break;
                case "--state" or "--ctstate":
                    var states = value.ToLowerInvariant().Split(',');
                    if (states.Any(s => s is not ("new" or "established" or "related" or "invalid"))) return (null, $"iptables v1.8.11 (nf_tables): Bad state \"{value}\"");
                    rule.States = string.Join(',', new[] { "invalid", "related", "established", "new" }.Where(states.Contains));
                    (rule.StateModule, rule.StateFirst) = (option == "--state", rule.Ports is null);
                    break;
                case "--icmp-type" when rule.Protocol == "icmp" && value is "echo-request" or "8": rule.IcmpType = "echo-request"; break;
                case "-j" or "--jump" when value is "ACCEPT" or "DROP" or "REJECT": rule.Target = value.ToLowerInvariant(); break;
                case "-j" or "--jump": return (null, $"iptables v1.8.11 (nf_tables): Chain '{value}' does not exist");
                case "--reject-with" when rule.Target == "reject" && value is "tcp-reset" or "icmp-port-unreachable" or "icmp-host-prohibited" or "icmp-host-unreachable" or "icmp-admin-prohibited":
                    rule.With = value == "icmp-port-unreachable" ? null : value == "tcp-reset" ? "tcp reset" : "icmp " + value[5..];
                    break;
                case "-p" or "--protocol" or "-m" or "--match" or "--icmp-type" or "--reject-with": return (null, IptablesSupports);
                default: return Unknown(option);
            }
        }
        return rule.Target.Length > 0 || args.Count > 0 ? (rule, null) : (null, IptablesSupports);
    }

    private static int? PortNumber(string word) => word switch
    {
        "ssh" => 22, "telnet" => 23, "smtp" => 25, "domain" => 53, "http" => 80, "https" => 443, "mysql" => 3306, "postgresql" => 5432, "http-alt" => 8080,
        _ => int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 0 and <= 65535 ? port : null,
    };

    // "10.1.2.3/24" is kept as the network it names, "10.0.0.5/32" as the one address.
    private static string? SourceNetwork(string value)
    {
        var parts = value.Split('/');
        if (parts.Length > 2 || parts[0].Count(c => c == '.') != 3 || !IPAddress.TryParse(parts[0], out var address)) return null;
        var bits = 32;
        if (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out bits) || bits > 32)) return null;
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < 4; i++) bytes[i] &= (byte)(0xFF << Math.Clamp(8 * (i + 1) - bits, 0, 8));
        return bits == 32 ? parts[0] : $"{new IPAddress(bytes)}/{bits}";
    }

    // ---- as nft writes a rule, and back -------------------------------------------------------

    private static string NftText(PacketRule rule)
    {
        var parts = new List<string>();
        if (rule.Interface is not null) parts.Add($"iifname \"{rule.Interface}\"");
        if (rule.Source is not null) parts.Add($"ip saddr {(rule.NotSource ? "!= " : "")}{rule.Source}");
        var state = rule.States is null ? null : $"ct state {rule.States}";
        // A protocol with nothing more about it is named by itself.
        if (rule.Protocol is not null && rule.IcmpType is null && (rule.Ports is null || state is not null && rule.StateFirst)) parts.Add($"ip protocol {rule.Protocol}");
        if (state is not null && rule.StateFirst) parts.Add(state);
        if (rule.Ports is not null) parts.Add($"{rule.Protocol} dport {rule.Ports}");
        if (rule.IcmpType is not null) parts.Add($"icmp type {rule.IcmpType}");
        if (state is not null && !rule.StateFirst) parts.Add(state);
        parts.Add("counter");
        if (rule.Target.Length > 0) parts.Add(rule.With is null ? rule.Target : $"{rule.Target} with {rule.With}");
        // nft has one match for both of iptables' state modules, so which was asked for is noted beside the rule.
        return string.Join(' ', parts) + (rule.StateModule ? " # state" : "");
    }

    private static PacketRule? ReadNftRule(string line)
    {
        var pieces = line.Split('#');
        var text = Regex.Replace(pieces[0], @"\bcounter( packets \d+ bytes \d+)?", " ").Trim().TrimEnd(';').Trim();
        var rule = new PacketRule { StateModule = pieces.Skip(1).Any(p => p.Trim() == "state") };
        while (text.Length > 0)
        {
            if (NftPart().Match(text) is not { Success: true } part) return null;
            if (part.Groups["iif"].Success) rule.Interface = part.Groups["iif"].Value;
            else if (part.Groups["saddr"].Success) (rule.Source, rule.NotSource) = (part.Groups["saddr"].Value, part.Groups["not"].Success);
            else if (part.Groups["proto"].Success) rule.Protocol = part.Groups["proto"].Value;
            else if (part.Groups["ports"].Success)
            {
                var ends = part.Groups["ports"].Value.Split('-').Select(PortNumber).ToArray();
                if (ends.Any(e => e is null)) return null;
                (rule.Protocol, rule.Ports) = (part.Groups["l4"].Value, string.Join('-', ends));
            }
            else if (part.Groups["icmp"].Success) (rule.Protocol, rule.IcmpType) = ("icmp", part.Groups["icmp"].Value);
            else if (part.Groups["states"].Success) (rule.States, rule.StateFirst) = (part.Groups["states"].Value, rule.Ports is null);
            else (rule.Target, rule.With) = (part.Groups["verdict"].Value, part.Groups["with"].Success ? part.Groups["with"].Value : null);
            text = text[part.Length..].TrimStart();
        }
        return rule;
    }

    [GeneratedRegex("""\A(?:iif(?:name)? "?(?<iif>[\w.-]+)"?|ip saddr (?<not>!= ?)?(?<saddr>[\d./]+)|ip protocol (?<proto>tcp|udp|icmp)|(?<l4>tcp|udp) dport (?<ports>[\w-]+)|icmp type (?<icmp>[\w-]+)|ct state (?<states>[a-z]+(?:,[a-z]+)*)|(?<verdict>accept|drop|reject)(?: with (?<with>tcp reset|icmp [\w-]+))?)(?=\s|\z)""")]
    private static partial Regex NftPart();

    // ---- the table in the ruleset ---------------------------------------------------------------

    // Where "table ip filter { ... }" stands in the ruleset, or (-1, -1).
    private static (int From, int To) FilterTable(List<string> lines)
    {
        var (from, depth) = (-1, 0);
        for (var i = 0; i < lines.Count; i++)
        {
            var text = lines[i].Split('#')[0].Trim();
            if (from < 0 && text.TrimEnd('{').Trim() != "table ip filter") continue;
            if (from < 0) from = i;
            if (text.EndsWith('{')) depth++;
            else if (text == "}" && --depth == 0) return (from, i);
        }
        return (-1, -1);
    }

    private Dictionary<string, PacketChain> ReadPacketChains()
    {
        var chains = new Dictionary<string, PacketChain>(StringComparer.Ordinal);
        var lines = machine.Ruleset.Split('\n').ToList();
        var (from, to) = FilterTable(lines);
        PacketChain? chain = null;
        for (var i = from + 1; from >= 0 && i < to; i++)
        {
            var text = lines[i].Split('#')[0].Trim();
            if (text.StartsWith("chain ", StringComparison.Ordinal)) chains[text[6..].TrimEnd('{').Trim()] = chain = new PacketChain();
            else if (text == "}") chain = null;
            else if (chain is null || text.Length == 0) continue;
            else if (text.StartsWith("type ", StringComparison.Ordinal) || text.StartsWith("policy ", StringComparison.Ordinal))
            {
                if (Regex.Match(text, @"\bpolicy (\w+)") is { Success: true } policy) chain.Policy = policy.Groups[1].Value;
                if (text.StartsWith("type ", StringComparison.Ordinal)) chain.Hook = lines[i].Trim();
            }
            else chain.Rules.Add(lines[i].Trim());
        }
        return chains;
    }

    private void WritePacketChains(Dictionary<string, PacketChain> chains)
    {
        var table = new List<string> { "table ip filter {" };
        foreach (var (name, chain) in chains)
        {
            table.Add($"\tchain {name} {{");
            // A chain made with nft under another name keeps its own hook, or stays hooked to nothing.
            if (IptablesChains.Contains(name)) table.Add($"\t\ttype filter hook {name.ToLowerInvariant()} priority filter; policy {chain.Policy};");
            else if (chain.Hook is not null) table.Add("\t\t" + chain.Hook);
            table.AddRange(chain.Rules.Select(r => "\t\t" + r));
            table.Add("\t}");
        }
        table.Add("}");
        var lines = machine.Ruleset.Split('\n').ToList();
        var (from, to) = FilterTable(lines);
        if (from >= 0) lines.RemoveRange(from, to - from + 1);
        else from = lines.Count;
        lines.InsertRange(from, table);
        machine.LoadRules(string.Join('\n', lines).Trim('\n') + "\n");
    }

    // ---- listing --------------------------------------------------------------------------------

    private Result ListPackets(List<string> args, string[] names, Dictionary<string, PacketChain> chains)
    {
        bool Has(char letter, string word) => args.Any(a => a == word || a is ['-', not '-', ..] && a.Contains(letter));
        var (listing, saving) = (Has('L', "--list"), Has('S', "--list-rules"));
        var understood = args.Where(a => a.StartsWith('-')).All(a => a is "--list" or "--list-rules" or "--numeric" or "--verbose" or "--line-numbers" || a is ['-', not '-', ..] && a[1..].All(c => "LSnv".Contains(c)));
        var named = args.Where(a => !a.StartsWith('-')).ToList();
        if (!understood || listing == saving || named.Count > 1) return Fail(IptablesSupports, 2);
        if (named is [var one])
        {
            if (!names.Contains(one)) return Fail("iptables: No chain/target/match by that name.");
            names = [one];
        }
        var unreadable = "";
        List<PacketRule> RulesOf(string name)
        {
            var read = chains.GetValueOrDefault(name)?.Rules.Select(ReadNftRule).ToList() ?? [];
            if (read.Any(r => r is null)) unreadable = "# Warning: table ip filter has a rule written with nft that iptables cannot show. See: nft list ruleset\n";
            return read.OfType<PacketRule>().ToList();
        }
        string Policy(string name) => (chains.GetValueOrDefault(name)?.Policy ?? "accept").ToUpperInvariant();
        var text = new StringBuilder();
        if (saving)
        {
            foreach (var name in names) text.Append($"-P {name} {Policy(name)}\n");
            foreach (var name in names)
                foreach (var rule in RulesOf(name)) text.Append($"-A {name}{Saved(rule)}\n");
        }
        else
        {
            var (numeric, counted, numbered) = (Has('n', "--numeric"), Has('v', "--verbose"), args.Contains("--line-numbers"));
            var heading = (numbered ? "num  " : "") + (counted ? " pkts bytes target     prot opt in     out     source               destination         "
                : "target     prot opt source               destination         ");
            foreach (var name in names)
            {
                if (text.Length > 0) text.Append('\n');
                text.Append($"Chain {name} (policy {Policy(name)}{(counted ? " 0 packets, 0 bytes" : "")})\n{heading}\n");
                var at = 0;
                foreach (var rule in RulesOf(name))
                {
                    var protocol = rule.Protocol is null ? numeric ? "0" : "all" : !numeric ? rule.Protocol : rule.Protocol switch { "tcp" => "6", "udp" => "17", _ => "1" };
                    var anywhere = numeric ? "0.0.0.0/0" : "anywhere";
                    if (numbered) text.Append($"{++at,-4} ");
                    if (counted) text.Append($"{0,5} {0,5} ");
                    text.Append($"{rule.Target.ToUpperInvariant(),-10} {protocol,-4} -- ");
                    if (counted) text.Append($" {rule.Interface ?? "*",-6} {"*",-6} ");
                    text.Append($"{(rule.NotSource ? "!" : " ") + (rule.Source ?? anywhere),-21} {anywhere,-20}");
                    if (Described(rule, numeric) is { Length: > 0 } extra) text.Append(' ').Append(extra);
                    text.Append('\n');
                }
            }
        }
        return new Result(unreadable + text);
    }

    // "tcp dpt:ssh state NEW", as the last column of -L says it.
    private static string Described(PacketRule rule, bool numeric)
    {
        string Port(string port) => numeric ? port : port switch
        {
            "22" => "ssh", "23" => "telnet", "25" => "smtp", "53" => "domain", "80" => "http", "443" => "https", "3306" => "mysql", "5432" => "postgresql", "8080" => "http-alt", _ => port,
        };
        var parts = new List<string>();
        var state = rule.States is null ? null : $"{(rule.StateModule ? "state" : "ctstate")} {rule.States.ToUpperInvariant()}";
        if (state is not null && rule.StateFirst) parts.Add(state);
        if (rule.Ports is not null) parts.Add(rule.Ports.Contains('-') ? $"{rule.Protocol} dpts:{rule.Ports.Replace('-', ':')}" : $"{rule.Protocol} dpt:{Port(rule.Ports)}");
        if (rule.IcmpType is not null) parts.Add("icmptype 8");
        if (state is not null && !rule.StateFirst) parts.Add(state);
        if (rule.Target == "reject") parts.Add("reject-with " + RejectName(rule));
        return string.Join(' ', parts);
    }

    private static string RejectName(PacketRule rule) => rule.With is null ? "icmp-port-unreachable" : rule.With == "tcp reset" ? "tcp-reset" : rule.With.Replace(' ', '-');

    // As "iptables -S" writes a rule back, in the order of iptables-save.
    private static string Saved(PacketRule rule)
    {
        var text = new StringBuilder();
        if (rule.Source is not null) text.Append($"{(rule.NotSource ? " !" : "")} -s {rule.Source}{(rule.Source.Contains('/') ? "" : "/32")}");
        if (rule.Interface is not null) text.Append($" -i {rule.Interface}");
        if (rule.Protocol is not null) text.Append($" -p {rule.Protocol}");
        var state = rule.States is null ? "" : rule.StateModule ? $" -m state --state {rule.States.ToUpperInvariant()}" : $" -m conntrack --ctstate {rule.States.ToUpperInvariant()}";
        if (rule.StateFirst) text.Append(state);
        if (rule.Ports is not null) text.Append($" -m {rule.Protocol} --dport {rule.Ports.Replace('-', ':')}");
        if (rule.IcmpType is not null) text.Append(" -m icmp --icmp-type 8");
        if (!rule.StateFirst) text.Append(state);
        if (rule.Target.Length > 0) text.Append($" -j {rule.Target.ToUpperInvariant()}");
        if (rule.Target == "reject") text.Append($" --reject-with {RejectName(rule)}");
        return text.ToString();
    }
}
