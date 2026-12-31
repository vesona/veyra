using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>"timedatectl" and "iptables" as the Ubuntu server has them: enough to look, not to change.</summary>
public sealed partial class SimCommands
{
    private Result UbuntuTimedatectl(List<string> args)
    {
        var utc = machine.Clock.GetUtcNow().UtcDateTime;
        // The server keeps the time of the computer it runs on, so it is in that computer's zone.
        var zone = TimeZoneInfo.TryConvertWindowsIdToIanaId(machine.Clock.LocalTimeZone.Id, out var iana) ? iana : machine.Clock.LocalTimeZone.Id;
        var offset = machine.Clock.LocalTimeZone.GetUtcOffset(machine.Clock.GetUtcNow());
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        string At(DateTime time) => time.ToString("ddd yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        switch (words.FirstOrDefault() ?? "status")
        {
            case "status":
                var abbreviation = SimMachine.ZoneAbbreviation(zone, machine.Clock.GetUtcNow());
                return new Result($"               Local time: {At(machine.Now)} {abbreviation}\n           Universal time: {At(utc)} UTC\n                 RTC time: {At(utc)}\n"
                    + $"                Time zone: {zone} ({abbreviation}, {(offset < TimeSpan.Zero ? "-" : "+")}{offset.ToString("hhmm", CultureInfo.InvariantCulture)})\n"
                    + "System clock synchronized: yes\n              NTP service: active\n          RTC in local TZ: no\n");
            case "show":
                return new Result($"Timezone={zone}\nLocalRTC=no\nCanNTP=yes\nNTP=yes\nNTPSynchronized=yes\n");
            case "list-timezones":
                return new Result(Join(SimMachine.Zones));
            default:
                return Fail("The simulated server can only show its time: timedatectl status");
        }
    }

    // The firewall here is written with nft, in a table of its own. The real iptables does not list such tables either,
    // so its own three chains are empty.
    private Result Iptables(List<string> args, string user)
    {
        if (user != "root") return Fail("iptables v1.8.11 (nf_tables): Could not fetch rule set generation id: Permission denied (you must be root)", 4);
        var table = "filter";
        if (args.IndexOf("-t") is var at and >= 0 && at + 1 < args.Count)
        {
            table = args[at + 1];
            args = [.. args.Take(at), .. args.Skip(at + 2)];
        }
        string[]? chains = table switch { "filter" => ["INPUT", "FORWARD", "OUTPUT"], "nat" => ["PREROUTING", "INPUT", "OUTPUT", "POSTROUTING"], _ => null };
        var listing = args.Any(a => a is "--list" || a is ['-', not '-', ..] && a.Contains('L'));
        var saving = args.Any(a => a is "-S" or "--list-rules");
        var counted = args.Any(a => a is "--verbose" || a is ['-', not '-', ..] && a.Contains('v'));
        var rest = args.Where(a => !a.StartsWith('-')).ToList();
        var understood = args.All(a => a is "--list" or "--list-rules" or "--numeric" or "--verbose" or "--line-numbers" || a is ['-', not '-', ..] && a[1..].All(c => "LSnv".Contains(c)));
        if (chains is null || !understood || listing == saving || rest.Count > 1)
            return Fail("The simulated server can only list these: iptables -L or iptables -S. Its firewall is changed with nft.", 2);
        if (rest is [var one])
        {
            if (!chains.Contains(one)) return Fail("iptables: No chain/target/match by that name.");
            chains = [one];
        }
        if (saving) return new Result(Join(chains.Select(c => $"-P {c} ACCEPT")));
        var lines = args.Contains("--line-numbers") ? "num  " : "";
        var heading = counted
            ? $"{lines} pkts bytes target     prot opt in     out     source               destination         \n"
            : $"{lines}target     prot opt source               destination         \n";
        return new Result(string.Join('\n', chains.Select(c => $"Chain {c} (policy ACCEPT{(counted ? " 0 packets, 0 bytes" : "")})\n{heading}")));
    }
}
