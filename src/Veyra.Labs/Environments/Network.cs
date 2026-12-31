using System.Text.RegularExpressions;

namespace Veyra.Labs.Environments;

/// <summary>The firewall rules used by the networking problems, and how the checks read them.</summary>
public static partial class NetworkFaults
{
    public const string ConfigPath = "/etc/nftables.conf";
    public const string Unit = "nftables";
    public const string NameServicePath = "/etc/nsswitch.conf";

    /// <summary>"block" drops the service's port; "allowlist" drops everything and lets the wrong port through.</summary>
    public static string Ruleset(int port, string mode)
    {
        var (policy, rules) = mode == "allowlist"
            ? ("drop", $"\t\tct state established,related accept\n\t\ttcp dport 22 accept\n\t\ttcp dport {port - 1} accept\n")
            : ("accept", $"\t\ttcp dport 23 drop\n\t\ttcp dport {port} drop\n");
        return "#!/usr/sbin/nft -f\n\nflush ruleset\n\ntable inet inventory_fw {\n\tchain input {\n"
            + $"\t\ttype filter hook input priority 0; policy {policy};\n{rules}\t}}\n}}\n";
    }

    /// <summary>What a new connection meets: it gets through, is dropped without a word, or is refused at once.</summary>
    public enum Answer { Open, Dropped, Rejected }

    /// <summary>Whether these rules stop a new connection from the machine itself to the port.</summary>
    public static bool Blocks(string ruleset, int port) => FromHere(ruleset, port) != Answer.Open;

    /// <summary>What a new connection from the machine itself meets. What it says to itself passes the input rules too.</summary>
    public static Answer FromHere(string ruleset, int port) => Ask(ruleset, port, Loopback, local: true);

    /// <summary>What a new connection from another computer meets. With its address, rules about the sender count too.</summary>
    public static Answer FromOutside(string ruleset, int port, string? from = null) => Ask(ruleset, port, from, local: false);

    private const string Loopback = "127.0.0.1";

    // Every input chain has its say, as in the kernel: an accept in one does not undo a drop in another.
    private static Answer Ask(string ruleset, int port, string? from, bool local)
    {
        // A chain written without its table is read as one of the usual table.
        var whole = TableLine().IsMatch(ruleset) ? ruleset : $"table ip filter {{\n{ruleset}\n}}";
        var chains = Chains(ServiceNames(whole));
        foreach (var chain in chains.Where(c => c.Hook == "input"))
        {
            var (refuses, rule) = Verdict(chain, port, chains, 0, from, local) ?? (chain.Policy == "drop", "drop");
            if (refuses) return rule.StartsWith("reject", StringComparison.Ordinal) || rule.Contains(" reject", StringComparison.Ordinal) ? Answer.Rejected : Answer.Dropped;
        }
        return Answer.Open;
    }

    // A comment or a trailing semicolon does not change what a rule does.
    private static string[] Rules(string ruleset) =>
        [.. ruleset.Split('\n').Select(l => Regex.Replace(l.Split('#')[0], @"\s+comment\s+""[^""]*""", "").Trim().TrimEnd(';').Trim())];

    /// <summary>One port, a range like 8000-9000, or a set of either: { 22, 8000-9000 }.</summary>
    private static bool Covers(string ports, int port) => ports.Trim('{', '}').Split(',', StringSplitOptions.TrimEntries).Any(part =>
        part.Split('-') is var ends && int.TryParse(ends[0], out var low)
        && int.TryParse(ends[^1], out var high) && port >= low && port <= high);

    [GeneratedRegex(@"\b(?:tcp|th) dport (\{[^}]*\}|\d+(?:-\d+)?)")] private static partial Regex DestinationPort();

    /// <summary>
    /// Whether these rules, a file or what "nft list ruleset" prints, let only SSH in from the network. An input chain
    /// of a table for both IPv4 and IPv6 (inet), or one each for ip and ip6, drops by default, and its rules accept no
    /// more than replies, loopback, ICMP and port 22. No input chain refuses SSH, and the given port stays closed.
    /// </summary>
    public static bool OnlySshGetsIn(string ruleset, int port)
    {
        var chains = Chains(ServiceNames(ruleset));
        var inputs = chains.Where(c => c.Hook == "input").ToArray();
        if (inputs.Length == 0 || inputs.Any(c => Refuses(c, 22, chains))) return false;
        var guarded = inputs.Where(c => c.Policy == "drop" && Narrow(c, chains, 0) && Refuses(c, 23, chains) && Refuses(c, port, chains))
            .Select(c => c.Family).ToHashSet();
        return guarded.Contains("inet") || guarded.Contains("ip") && guarded.Contains("ip6");
    }

    public sealed record Chain(string Family, string Table, string Name, string? Hook, string? Policy, string[] Rules);

    /// <summary>The chains of a ruleset written as nested blocks, which both a file and "nft list ruleset" use.</summary>
    public static List<Chain> Chains(string ruleset)
    {
        var chains = new List<Chain>();
        // Braces of a set, such as "{ 22, 80 }", stay inside their rule.
        var text = Regex.Replace(string.Join('\n', Rules(ruleset)), @"(?<!\b(?:chain \S+|table \S+ \S+|table \S+) )\{([^{};\n]*)\}", m => "<" + m.Groups[1].Value + ">");
        foreach (Match table in TableBlock().Matches(text))
            foreach (Match chain in ChainBlock().Matches(table.Groups["body"].Value))
            {
                var lines = chain.Groups["body"].Value.Split((char[])['\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Replace('<', '{').Replace('>', '}')).ToArray();
                var hook = lines.Select(l => Regex.Match(l, @"\bhook (\w+)")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
                var policy = lines.Select(l => Regex.Match(l, @"\Apolicy (\w+)\z")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
                var rules = lines.Where(l => !l.StartsWith("type ", StringComparison.Ordinal) && !l.StartsWith("policy ", StringComparison.Ordinal)
                    && !l.StartsWith("comment ", StringComparison.Ordinal)).ToArray();
                chains.Add(new(table.Groups["family"].Value, table.Groups["name"].Value, chain.Groups["name"].Value, hook, policy ?? (hook is null ? null : "accept"), rules));
            }
        return chains;
    }

    // Port names that nft also accepts, written as the numbers "nft list ruleset" prints.
    private static string ServiceNames(string ruleset) => Regex.Replace(ruleset, @"\b(ssh|telnet|https?)\b(?=[^\n]*\b(accept|drop|reject)\b)",
        m => m.Value switch { "ssh" => "22", "telnet" => "23", "http" => "80", _ => "443" });

    private static string Verdictless(string rule) => Regex.Replace(rule, @"\bcounter( packets \d+ bytes \d+)?\s*", "").Trim();

    /// <summary>Whether a new connection to the port is turned away, as the firewall decides: the first rule that settles it wins.</summary>
    private static bool Refuses(Chain chain, int port, List<Chain> all) => Verdict(chain, port, all, 0, null, false)?.Refuses ?? chain.Policy == "drop";

    /// <summary>What the first rule that settles the port decides, following jumps, or null when none does.</summary>
    private static (bool Refuses, string Rule)? Verdict(Chain chain, int port, List<Chain> all, int depth, string? from, bool local)
    {
        foreach (var rule in chain.Rules.Select(Verdictless))
        {
            if (Jump(rule, chain, all) is { } target)
            {
                if (depth >= 4) return (true, "drop");
                if (Verdict(target, port, all, depth + 1, from, local) is { } inner) return inner;
                continue;
            }
            // From the machine itself everything arrives on the loopback interface, and on no other.
            if (local && AllFromHere().IsMatch(rule)) return (false, rule);
            if (local && OnAnInterface().Match(rule) is { Success: true } card && (card.Groups["name"].Value == "lo") == card.Groups["not"].Success) continue;
            // What the rule asks of the loopback side is already true here, so only the rest of it counts.
            var asked = local && !rule.Contains("!=", StringComparison.Ordinal) ? FromLoopback().Replace(rule, " ").Trim() : rule;
            if (local && rule.Contains("ip6 ", StringComparison.Ordinal)) continue;
            if (Decides(asked, port, from) is { } refuses) return (refuses, rule);
        }
        return null;
    }

    private static Chain? Jump(string rule, Chain from, List<Chain> all) =>
        Regex.Match(rule, @"\A(?:jump|goto) (\S+)\z") is { Success: true } jump
            ? all.FirstOrDefault(c => c.Table == from.Table && c.Family == from.Family && c.Name == jump.Groups[1].Value) : null;

    /// <summary>
    /// True for a rule that refuses the port, false for one that lets it in, null for one that does not say. With a
    /// sender, a rule about other senders does not say anything. Without one, who a rule is about is not looked at.
    /// </summary>
    private static bool? Decides(string rule, int port, string? from)
    {
        var aboutSender = from is not null && Sender().IsMatch(rule);
        if (aboutSender)
        {
            if (!IsFrom(rule, from!)) return null;
            rule = Sender().Replace(rule, "").Trim();
        }
        if (port == Ping && Icmp().IsMatch(rule)) return !rule.EndsWith("accept", StringComparison.Ordinal);
        // Nothing here asks over UDP, and a rule for ICMP says nothing about a port.
        if (OtherProtocol().IsMatch(rule)) return null;
        // "-p tcp" and nothing more is every TCP port.
        if (rule.StartsWith("ip protocol tcp ", StringComparison.Ordinal)) rule = rule["ip protocol tcp ".Length..];
        if (Regex.Match(rule, @"\b(?:tcp|th) dport vmap \{([^}]*)\}") is { Success: true } map)
            foreach (var entry in map.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries))
                if (entry.Split(':', StringSplitOptions.TrimEntries) is [var ports, var verdict] && Covers(ports, port))
                    return verdict != "accept";
        var accepts = rule.EndsWith("accept", StringComparison.Ordinal);
        var refuses = rule.EndsWith("drop", StringComparison.Ordinal) || rule.Contains("reject", StringComparison.Ordinal);
        // A port that is not the one asked about, whatever else the rule says.
        if (!accepts && !refuses || FromLoopback().IsMatch(rule)) return null;
        if (DestinationPort().Match(rule) is { Success: true } match) return Covers(match.Groups[1].Value, port) ? refuses : null;
        // A rule about replies, loopback or ICMP is not about a new connection from the network.
        if (Harmless(rule) || RepliesOnly().IsMatch(rule)) return null;
        // Anything else that accepts lets everything it matches in, which is more than SSH.
        if (accepts) return false;
        // Without a condition, or with only the sender as one, it refuses everything that comes this far.
        return aboutSender || rule == "drop" || rule.StartsWith("reject", StringComparison.Ordinal) ? true : null;
    }

    // Stands for "no port": a ping is let in by a rule about ICMP or about its sender.
    private const int Ping = 0;

    private static bool IsFrom(string rule, string from)
    {
        var sender = Sender().Match(rule);
        var named = sender.Groups["who"].Value.Trim('{', '}').Split(',', StringSplitOptions.TrimEntries).Any(who => Simulated.SimMachine.SameSubnet(from, who));
        return named != sender.Groups["not"].Success;
    }

    /// <summary>Every rule that accepts is about replies, loopback, ICMP or port 22 alone, also in the chains it jumps to.</summary>
    private static bool Narrow(Chain chain, List<Chain> all, int depth)
    {
        foreach (var rule in chain.Rules.Select(Verdictless))
        {
            if (rule.StartsWith("jump ", StringComparison.Ordinal) || rule.StartsWith("goto ", StringComparison.Ordinal))
            {
                if (depth >= 4 || Jump(rule, chain, all) is not { } target || !Narrow(target, all, depth + 1)) return false;
                continue;
            }
            if (Regex.Match(rule, @"\b(?:tcp|th) dport vmap \{([^}]*)\}") is { Success: true } map)
            {
                if (map.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries).Any(e => e.EndsWith("accept", StringComparison.Ordinal) && e.Split(':')[0].Trim() != "22"))
                    return false;
                continue;
            }
            if (Regex.Match(rule, @"\Act state vmap \{([^}]*)\}") is { Success: true } states)
            {
                if (states.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries).Any(e => e.EndsWith("accept", StringComparison.Ordinal)
                    && e.Split(':')[0].Trim() is not ("established" or "related"))) return false;
                continue;
            }
            if (!rule.EndsWith("accept", StringComparison.Ordinal) || Harmless(rule)) continue;
            if (DestinationPort().Match(rule) is not { Success: true } ports || ports.Groups[1].Value.Trim('{', '}').Split(',', StringSplitOptions.TrimEntries) is not ["22"]
                || rule.Contains("udp", StringComparison.Ordinal)) return false;
        }
        return true;
    }

    [GeneratedRegex(@"\A(?:ip saddr (?:!= ?)?\S+ )?(?:ip protocol (?:udp|icmp)\b|udp dport\b|icmp type\b)")] private static partial Regex OtherProtocol();
    [GeneratedRegex(@"\bct state (?:established|related)(?: ?, ?(?:established|related))? ")] private static partial Regex RepliesOnly();
    [GeneratedRegex(@"\b(?:iif|iifname) (?<not>!= ?)?""?(?<name>[\w.-]+)""?")] private static partial Regex OnAnInterface();

    private static bool Harmless(string rule) => FromLoopback().IsMatch(rule) || Replies().IsMatch(rule) || Icmp().IsMatch(rule);

    [GeneratedRegex(@"\btable (?:(?<family>ip|ip6|inet) )?(?<name>\S+) \{(?<body>(?:[^{}]|\{(?:[^{}])*\})*)\}")] private static partial Regex TableBlock();
    [GeneratedRegex(@"^\s*table\s", RegexOptions.Multiline)] private static partial Regex TableLine();
    [GeneratedRegex(@"\bchain (?<name>\S+) \{(?<body>[^{}]*)\}")] private static partial Regex ChainBlock();
    [GeneratedRegex(@"\Act state \{? ?(established|related)( ?, ?(established|related))? ?\}?( accept)?\z")] private static partial Regex Replies();
    // Everything from the server to itself, whether said by the interface or by the address. IPv4, as 127.0.0.1 is asked.
    [GeneratedRegex(@"\A(?:(?:meta )?(iif|iifname) ""?lo""?|ip (saddr|daddr) 127\.0\.0\.(1|0/8)) accept\z")] private static partial Regex AllFromHere();
    [GeneratedRegex(@"(?:\b(?:meta )?(iif|iifname) ""?lo""?|\bip (saddr|daddr) 127\.\S+|\bip6 (saddr|daddr) ::1)(\s|\z)")] private static partial Regex FromLoopback();
    [GeneratedRegex(@"\bip saddr (?<not>!= ?)?(?<who>\{[^}]*\}|\S+)")] private static partial Regex Sender();
    [GeneratedRegex(@"\A(?:meta l4proto (?:icmp|ipv6-icmp|icmpv6|\{ ?icmp, ?ipv6-icmp ?\})|ip protocol icmp|ip6 nexthdr (?:icmpv6|ipv6-icmp)|icmp type .+|icmpv6 type .+)( accept| drop| reject(?: with .+)?)?\z")] private static partial Regex Icmp();

    /// <summary>Whether another computer is turned away from the port. A rule for loopback alone does not let it in.</summary>
    public static bool ClosedToOthers(string ruleset, int port, string? from = null)
    {
        return FromOutside(ruleset, port, from) != Answer.Open;
    }

    /// <summary>Whether a ping from another computer gets no answer.</summary>
    public static bool ClosedToPing(string ruleset, string from) => ClosedToOthers(ruleset, Ping, from);

    /// <summary>
    /// The fix opened one door: the protection that was there before is still there. An input chain still turns
    /// telnet away, by its own rule or by its policy, however that is written.
    /// </summary>
    public static bool StillGuards(string ruleset)
    {
        return ClosedToOthers(ruleset, 23);
    }
}

public static partial class OperationCatalog
{
    public const string Firewall = "set_firewall";

    /// <summary>Takes /etc/hosts out of the places names are looked up.</summary>
    public const string NameSources = "set_name_sources";

    private static bool ValidateNetwork(StepSpec step)
    {
        if (step.Op == NameSources)
        {
            Arg(step, "sources", NameSourcePattern());
            return true;
        }
        if (step.Op != Firewall) return false;
        Arg(step, "port", PortPattern());
        Arg(step, "mode", FirewallModePattern());
        return true;
    }

    private static string FirewallScript(int port, string mode) => string.Join('\n',
        "set -e",
        Put(NetworkFaults.ConfigPath, NetworkFaults.Ruleset(port, mode)),
        $"systemctl enable {NetworkFaults.Unit}",
        $"systemctl restart {NetworkFaults.Unit}");

    private static string NameSourceScript(string sources) => string.Join('\n',
        "set -e",
        $"sed -i 's/^hosts:.*/hosts:          {sources}/' {NetworkFaults.NameServicePath}");

    [GeneratedRegex(@"\Amyhostname\z")] private static partial Regex NameSourcePattern();
    [GeneratedRegex(@"\A(block|allowlist)\z")] private static partial Regex FirewallModePattern();
}
