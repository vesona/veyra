using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

// Time: chrony, the zone, and the tuned profiles.
public sealed partial class SimMachine
{
    internal const string TunedActive = "/etc/tuned/active_profile";
    private const string ChronySources = "/run/veyra/chrony";

    internal static readonly (string Name, string Summary)[] TunedProfiles =
    [
        ("accelerator-performance", "Throughput performance based tuning with disabled higher latency STOP states"),
        ("aws", "Optimize for aws ec2 instances"), ("balanced", "General non-specialized tuned profile"),
        ("balanced-battery", "Balanced profile biased towards power savings changes for battery"), ("desktop", "Optimize for the desktop use-case"),
        ("hpc-compute", "Optimize for HPC compute workloads"), ("intel-sst", "Configure for Intel Speed Select Base Frequency"),
        ("latency-performance", "Optimize for deterministic performance at the cost of increased power consumption"),
        ("network-latency", "Optimize for deterministic performance at the cost of increased power consumption, focused on low latency network performance"),
        ("network-throughput", "Optimize for streaming network throughput, generally only necessary on older CPUs or 40G+ networks"),
        ("optimize-serial-console", "Optimize for serial console use."), ("powersave", "Optimize for low power consumption"),
        ("throughput-performance", "Broadly applicable tuning that provides excellent performance across a variety of common server workloads"),
        (RecommendedProfile, "Optimize for running inside a virtual guest"), ("virtual-host", "Optimize for running KVM guests"),
    ];

    /// <summary>What tuned recommends here: this server is a virtual machine.</summary>
    internal const string RecommendedProfile = "virtual-guest";

    internal static readonly string[] Zones = [.. (
        "Africa/Abidjan Africa/Accra Africa/Addis_Ababa Africa/Algiers Africa/Cairo Africa/Casablanca Africa/Johannesburg Africa/Lagos Africa/Nairobi Africa/Tunis "
        + "America/Anchorage America/Argentina/Buenos_Aires America/Bogota America/Caracas America/Chicago America/Denver America/Edmonton America/Halifax America/Havana "
        + "America/Lima America/Los_Angeles America/Mexico_City America/Montevideo America/New_York America/Panama America/Phoenix America/Santiago America/Sao_Paulo "
        + "America/St_Johns America/Toronto America/Vancouver America/Winnipeg Asia/Almaty Asia/Amman Asia/Baghdad Asia/Baku Asia/Bangkok Asia/Beirut Asia/Colombo "
        + "Asia/Damascus Asia/Dhaka Asia/Dubai Asia/Ho_Chi_Minh Asia/Hong_Kong Asia/Jakarta Asia/Jerusalem Asia/Kabul Asia/Karachi Asia/Kathmandu Asia/Kolkata "
        + "Asia/Kuala_Lumpur Asia/Kuwait Asia/Manila Asia/Riyadh Asia/Seoul Asia/Shanghai Asia/Singapore Asia/Taipei Asia/Tashkent Asia/Tbilisi Asia/Tehran Asia/Tokyo "
        + "Asia/Yangon Asia/Yerevan Atlantic/Azores Atlantic/Reykjavik Australia/Adelaide Australia/Brisbane Australia/Darwin Australia/Melbourne Australia/Perth "
        + "Australia/Sydney Europe/Amsterdam Europe/Athens Europe/Belgrade Europe/Berlin Europe/Brussels Europe/Bucharest Europe/Budapest Europe/Copenhagen Europe/Dublin "
        + "Europe/Helsinki Europe/Istanbul Europe/Kyiv Europe/Lisbon Europe/London Europe/Madrid Europe/Minsk Europe/Moscow Europe/Oslo Europe/Paris Europe/Prague "
        + "Europe/Riga Europe/Rome Europe/Sofia Europe/Stockholm Europe/Tallinn Europe/Vienna Europe/Vilnius Europe/Warsaw Europe/Zurich Indian/Maldives Indian/Mauritius "
        + "Pacific/Auckland Pacific/Fiji Pacific/Guam Pacific/Honolulu Pacific/Port_Moresby UTC").Split(' ')];

    // The zone a new practice server is set to. The bench gives its machines the computer's own, so the rack has one time.
    private string HomeZone = "Etc/UTC";

    private void SetUpTimeAndTuning()
    {
        Put("/etc/chrony.conf", "# Use public servers from the pool.ntp.org project.\n# Please consider joining the pool (https://www.pool.ntp.org/join.html).\npool 2.rocky.pool.ntp.org iburst\n\n"
            + "# Use NTP servers from DHCP.\nsourcedir /run/chrony-dhcp\n\n# Record the rate at which the system clock gains/losses time.\ndriftfile /var/lib/chrony/drift\n\n"
            + "# Allow the system clock to be stepped in the first three updates\n# if its offset is larger than 1 second.\nmakestep 1.0 3\n\n# Enable kernel synchronization of the real-time clock (RTC).\nrtcsync\n\n"
            + "# Allow NTP client access from local network.\n#allow 192.168.0.0/16\n\n# Save NTS keys and cookies.\nntsdumpdir /var/lib/chrony\n\n# Specify directory for log files.\nlogdir /var/log/chrony\n");
        foreach (var zone in Zones) Put("/usr/share/zoneinfo/" + zone, "TZif2\n");
        Put("/usr/share/zoneinfo/Etc/UTC", "TZif2\n");
        Put("/usr/share/zoneinfo/" + HomeZone, "TZif2\n");
        Put("/etc/localtime", "");
        Files["/etc/localtime"].Link = "../usr/share/zoneinfo/" + HomeZone;
        foreach (var (name, summary) in TunedProfiles) Put($"/usr/lib/tuned/profiles/{name}/tuned.conf", $"#\n# tuned configuration\n#\n\n[main]\nsummary={summary}\n");
        MakeFolder("/etc/tuned/profiles");
        Put(TunedActive, "virtual-guest\n");
        Put("/etc/tuned/profile_mode", "auto\n");
    }

    internal IEnumerable<string[]> ChronyLines()
    {
        var files = new List<string> { "/etc/chrony.conf" };
        foreach (var line in Text("/etc/chrony.conf").Split('\n').Select(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)))
            if (line is ["include" or "confdir" or "sourcedir", var where])
                files.AddRange(Files.Keys.Where(f => line[0] == "include" ? f == where : f.StartsWith(where.TrimEnd('/') + "/", StringComparison.Ordinal)
                    && f.EndsWith(line[0] == "confdir" ? ".conf" : ".sources", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        return files.SelectMany(f => Text(f).Split('\n').Select((l, n) => (Words: l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries), File: f, Line: n + 1)))
            .Where(x => x.Words.Length > 0 && x.Words[0][0] is not ('#' or '!' or ';' or '%'))
            .Select(x => (string[])[x.File, x.Line.ToString(CultureInfo.InvariantCulture), .. x.Words]);
    }

    private static readonly HashSet<string> ChronyDirectives = new(StringComparer.OrdinalIgnoreCase)
    {
        "server", "pool", "peer", "refclock", "sourcedir", "confdir", "include", "driftfile", "makestep", "rtcsync", "ntsdumpdir", "logdir", "log", "allow", "deny",
        "local", "keyfile", "leapsectz", "leapsecmode", "hwtimestamp", "minsources", "maxupdateskew", "port", "cmdport", "bindaddress", "bindcmdaddress", "authselectmode",
        "maxdistance", "stratumweight", "noclientlog", "clientloglimit", "iburst", "ntsserverkey", "ntsservercert", "dumpdir", "user",
    };

    private string? StartingChrony()
    {
        foreach (var line in ChronyLines())
        {
            var fault = !ChronyDirectives.Contains(line[2]) || line[2] == "iburst" ? "Invalid directive " + line[2]
                : line[2] is "server" or "pool" && line.Length < 4 ? "Missing arguments for " + line[2] + " directive" : null;
            if (fault is null) continue;
            Note("chronyd[1]", $"Fatal error : {fault} at line {line[1]} in file {line[0]}", 3, "chronyd.service");
            return JobFailed("chronyd.service");
        }
        return null;
    }

    // chronyd reads its file when it starts: a later edit changes nothing until it is restarted.
    private void StartChrony()
    {
        Put(ChronySources, string.Concat(ChronyLines().Where(l => l[2] is "server" or "pool" && l.Length > 3).Select(l => $"{l[2].ToLowerInvariant()} {l[3]}\n")));
        foreach (var (_, name) in ChronyRunning().Where(s => TimeServerAnswers(s.Name)).Take(1))
            Note("chronyd[1]", $"Selected source {name}", 6, "chronyd.service");
    }

    internal List<(string Kind, string Name)> ChronyRunning() => !IsUnitActive("chronyd.service") ? []
        : [.. Text(ChronySources).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')).Select(w => (w[0], w[1]))];

    /// <summary>The time servers that exist on the practice network.</summary>
    internal static bool TimeServerAnswers(string name) => name.EndsWith(".pool.ntp.org", StringComparison.Ordinal) || name == "pool.ntp.org"
        || name is "time.example.com" or "ntp.example.com" or "ntp1.example.com" or "ntp2.example.com" or "classroom.example.com";

    internal bool ClockSynchronised => ChronyRunning().Any(s => TimeServerAnswers(s.Name));
}

public sealed partial class SimCommands
{
    // Only "chronyd -p": the settings it would start with, those of the files it includes in their place.
    private Result Chronyd(List<string> args) => args is ["-p"]
        ? new(string.Concat(machine.ChronyLines().Where(l => l[2] is not ("include" or "confdir") && !l[0].EndsWith(".sources", StringComparison.Ordinal)).Select(l => string.Join(' ', l.Skip(2)) + "\n")))
        : Fail("chronyd: systemd runs this program. Use systemctl, or chronyd -p to see its settings.");

    private Result Chronyc(List<string> args, string user)
    {
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (words.Count != 1) return Fail("chronyc: give one command: sources, sourcestats, tracking, activity or makestep.");
        if (!machine.IsUnitActive("chronyd.service")) return Fail("506 Cannot talk to daemon");
        var sources = machine.ChronyRunning().SelectMany(s => !SimMachine.TimeServerAnswers(s.Name)
            ? [(Name: s.Name, Good: false)]
            : s.Kind == "pool" ? Enumerable.Range(1, 4).Select(n => (Name: $"ntp{n}.{s.Name}", Good: true)) : [(s.Name, true)]).ToList();
        var chosen = sources.FindIndex(s => s.Good);
        switch (words[0])
        {
            case "sources":
                var text = new StringBuilder("MS Name/IP address         Stratum Poll Reach LastRx Last sample\n===============================================================================\n");
                for (var i = 0; i < sources.Count; i++)
                {
                    var (name, good) = sources[i];
                    if (name.Length > 27) name = name[..27];
                    text.Append(good ? $"^{(i == chosen ? '*' : '+')} {name,-27}{2,4}{6,4}{377,6}{21 + i * 3,6}  {$"+{120 + i * 37}us[ +{150 + i * 41}us] +/-",0}   {12 + i}ms\n"
                        : $"^? {name,-27}{0,4}{6,4}{0,6}{"-",6}  +0ns[   +0ns] +/-    0ns\n");
                }
                return new Result(text.ToString());
            case "sourcestats":
                return new Result("Name/IP Address            NP  NR  Span  Frequency  Freq Skew  Offset  Std Dev\n==============================================================================\n"
                    + Join(sources.Select(s => $"{(s.Name.Length > 25 ? s.Name[..25] : s.Name),-25}{(s.Good ? 6 : 0),4}{(s.Good ? 3 : 0),4}{(s.Good ? "320" : "0"),6}{(s.Good ? "+0.012" : "+0.000"),11}{(s.Good ? "0.310" : "2000.000"),11}{(s.Good ? "+12us" : "+0ns"),8}{(s.Good ? "45us" : "4000ms"),9}")));
            case "tracking":
                var synced = chosen >= 0;
                var now = machine.Clock.GetUtcNow().UtcDateTime;
                return new Result($"Reference ID    : {(synced ? $"C0000201 ({sources[chosen].Name})" : "00000000 ()")}\nStratum         : {(synced ? 3 : 0)}\n"
                    + $"Ref time (UTC)  : {(synced ? now.ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture) : "Thu Jan 01 00:00:00 1970")}\n"
                    + $"System time     : {(synced ? "0.000010303" : "0.000000000")} seconds fast of NTP time\nLast offset     : {(synced ? "+0.000001436" : "+0.000000000")} seconds\n"
                    + $"RMS offset      : {(synced ? "0.000001436" : "0.000000000")} seconds\nFrequency       : 0.149 ppm slow\nResidual freq   : +0.000 ppm\nSkew            : {(synced ? "13.145" : "0.000")} ppm\n"
                    + $"Root delay      : {(synced ? "0.012027182" : "1.000000000")} seconds\nRoot dispersion : {(synced ? "0.000064820" : "1.000000000")} seconds\nUpdate interval : {(synced ? "64.2" : "0.0")} seconds\n"
                    + $"Leap status     : {(synced ? "Normal" : "Not synchronised")}\n");
            case "activity":
                return new Result($"200 OK\n{sources.Count(s => s.Good)} sources online\n0 sources offline\n0 sources doing burst (return to online)\n0 sources doing burst (return to offline)\n{sources.Count(s => !s.Good)} sources with unknown address\n");
            case "makestep":
                return user == "root" ? new Result("200 OK\n") : Fail("501 Not authorised");
            default:
                return Fail($"chronyc: the simulated server does not have \"chronyc {words[0]}\".");
        }
    }

    private Result Timedatectl(List<string> args, string user)
    {
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        var verb = words.FirstOrDefault() ?? "status";
        var ntp = machine.IsUnitActive("chronyd.service");
        var utc = machine.Clock.GetUtcNow().UtcDateTime;
        var offset = SimMachine.ZoneOffset(machine.ZoneName, machine.Clock.GetUtcNow());
        var shown = (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString("hhmm", CultureInfo.InvariantCulture);
        switch (verb)
        {
            case "status":
                return new Result($"               Local time: {SystemdTime(machine.Now)}\n           Universal time: {utc.ToString("ddd yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC\n"
                    + $"                 RTC time: {utc.ToString("ddd yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}\n                Time zone: {machine.ZoneName} ({ZoneLabel()}, {shown})\n"
                    + $"System clock synchronized: {(machine.ClockSynchronised ? "yes" : "no")}\n              NTP service: {(ntp ? "active" : "inactive")}\n          RTC in local TZ: no\n");
            case "show":
                var values = new[] { ("Timezone", machine.ZoneName), ("LocalRTC", "no"), ("CanNTP", "yes"), ("NTP", ntp ? "yes" : "no"), ("NTPSynchronized", machine.ClockSynchronised ? "yes" : "no") };
                var wanted = args.Select((a, i) => a.StartsWith("--property=", StringComparison.Ordinal) ? a[11..] : a == "-p" && i + 1 < args.Count ? args[i + 1] : null).OfType<string>().ToList();
                return new Result(Join(values.Where(v => wanted.Count == 0 || wanted.Contains(v.Item1)).Select(v => args.Contains("--value") ? v.Item2 : $"{v.Item1}={v.Item2}")));
            case "list-timezones":
                return new Result(Join(SimMachine.Zones));
            case "set-timezone":
                if (words.Count != 2) return Fail("Too few arguments.");
                if (user != "root") return Fail("Failed to set time zone: Interactive authentication required.");
                if (!SimMachine.Zones.Contains(words[1]) && words[1] != "Etc/UTC") return Fail($"Failed to set time zone: Invalid or not installed time zone '{words[1]}'");
                var before = SimMachine.ZoneOffset(machine.ZoneName, machine.Clock.GetUtcNow());
                machine.Put("/etc/localtime", "");
                machine.Files["/etc/localtime"].Link = "../usr/share/zoneinfo/" + words[1];
                machine.ShiftTimes(SimMachine.ZoneOffset(machine.ZoneName, machine.Clock.GetUtcNow()) - before, written: true);
                machine.Put("/var/lib/veyralab/ran-to", machine.Now.ToString("s", CultureInfo.InvariantCulture));
                return new Result("");
            case "set-ntp":
                if (words.Count != 2 || words[1] is not ("true" or "false" or "yes" or "no" or "on" or "off" or "1" or "0")) return Fail($"Failed to parse NTP setting: {words.ElementAtOrDefault(1)}");
                if (user != "root") return Fail("Failed to set ntp: Interactive authentication required.");
                var on = words[1] is "true" or "yes" or "on" or "1";
                machine.EnableUnit("chronyd.service", on);
                if (on) machine.ForgetSetClock();
                if (!on) machine.StopUnit("chronyd.service");
                else if (machine.StartUnit("chronyd.service") is { } why) return Fail(why);
                return new Result("");
            case "set-time":
                return SetTime(words, user, ntp);
            default:
                return Fail($"Unknown command verb '{verb}'.");
        }
    }

    private Result SetTime(List<string> words, string user, bool ntp)
    {
        if (words.Count != 2) return Fail(words.Count < 2 ? "Too few arguments." : "Too many arguments.");
        var text = words[1];
        string[] forms = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd", "HH:mm:ss", "HH:mm"];
        if (!DateTime.TryParseExact(text, forms, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var wanted))
            return Fail($"Failed to parse time specification '{text}': Invalid argument");
        if (user != "root") return Fail("Failed to set time: Interactive authentication required.");
        if (ntp) return Fail("Failed to set time: Automatic time synchronization is enabled");
        // A time with no date is today's.
        if (wanted.Year == 1) wanted = machine.Now.Date + wanted.TimeOfDay;
        var was = machine.Now;
        machine.SetClock(wanted);
        // What is running has run no longer for the clock having moved.
        machine.ShiftTimes(machine.Now - was, written: false);
        machine.Put("/var/lib/veyralab/ran-to", machine.Now.ToString("s", CultureInfo.InvariantCulture));
        return new Result("");
    }

    // ---- tuned -------------------------------------------------------------------------------

    private List<(string Name, string Summary)> TunedKnown() => [.. SimMachine.TunedProfiles.Concat(machine.Files.Keys
        .Where(f => f.StartsWith("/etc/tuned/profiles/", StringComparison.Ordinal) && f.EndsWith("/tuned.conf", StringComparison.Ordinal))
        .Select(f => (Name: f.Split('/')[^2], Summary: machine.Text(f).Split('\n').FirstOrDefault(l => l.StartsWith("summary=", StringComparison.Ordinal))?[8..] ?? "")))
        .OrderBy(p => p.Name, StringComparer.Ordinal)];

    private Result Tuned(List<string> args, string user)
    {
        const string recommended = SimMachine.RecommendedProfile;
        var verb = args.FirstOrDefault(a => !a.StartsWith('-')) ?? "";
        var running = machine.IsUnitActive("tuned.service");
        var preset = machine.Text(SimMachine.TunedActive).Trim();
        var current = running ? machine.Text("/run/veyra/tuned").Trim() : "";
        const string TunedVerbs = "{list,active,off,profile,profile_info,recommend,verify,auto_profile,profile_mode,instance_acquire_devices,get_instances,instance_get_devices}";
        const string down = "Cannot talk to TuneD daemon via DBus. Is TuneD daemon running?";
        Result Use(string profiles, string mode)
        {
            if (user != "root") return Fail("Unable to switch profile: Unauthorized");
            machine.Put(SimMachine.TunedActive, profiles + "\n");
            machine.Put("/etc/tuned/profile_mode", mode + "\n");
            if (running) machine.Put("/run/veyra/tuned", profiles + "\n");
            return new Result("");
        }
        switch (verb)
        {
            case "active":
                if (!running && preset.Length == 0) return Fail(down + "\nNo current active profile.");
                if (!running) return new Result($"It seems that tuned daemon is not running, preset profile is not activated.\nPreset profile: {preset}\n", 0, down + "\n");
                return current.Length == 0 ? Fail("No current active profile.") : new Result($"Current active profile: {current}\n");
            case "list":
                return new Result("Available profiles:\n" + Join(TunedKnown().Select(p => $"- {p.Name,-27} - {p.Summary}"))
                    + (running && current.Length > 0 ? $"Current active profile: {current}\n" : "No current active profile.\n"));
            // Without root and without its service it cannot see that this is a virtual machine.
            case "recommend" when !running && user != "root":
                return new Result("throughput-performance\n", 0, down + "\nWARNING  tuned.utils.profile_recommender: Profile recommender is running without root privileges. Profiles with virt recommendation condition will be omitted.\n");
            case "recommend": return new Result(recommended + "\n");
            case "profile_mode": return new Result($"Profile selection mode: {machine.Text("/etc/tuned/profile_mode").Trim()}\n");
            case "profile_info":
                var asked = args.Count > 1 ? args[1] : current;
                var info = TunedKnown().FirstOrDefault(p => p.Name == asked);
                return info.Name is null ? Fail($"Requested profile '{asked}' doesn't exist.")
                    : new Result($"Profile name:\n{info.Name}\n\nProfile summary:\n{info.Summary}\n\nProfile description:\n\n");
            case "profile":
                var names = args.SkipWhile(a => a != "profile").Skip(1).ToList();
                if (names.Count == 0) return Tuned(["list"], user);
                if (names.FirstOrDefault(n => TunedKnown().All(p => p.Name != n)) is { } unknown)
                    return Fail($"Unable to switch profile: Requested profile '{unknown}' doesn't exist.");
                if (running || user != "root") return running ? Use(string.Join(' ', names), "manual") : Fail(down);
                // tuned-adm starts the service itself. That does not make it start at the next boot.
                Use(string.Join(' ', names), "manual");
                return machine.StartUnit("tuned.service") is null ? new Result("TuneD (re)started.\n", 0, down + "\nTrying to (re)start tuned...\n") : Fail(down + "\nTrying to (re)start tuned...\nTuneD (re)start failed, check TuneD logs for details.");
            case "off": return running ? Use("", "manual") : Fail(down);
            case "auto_profile": return running ? Use(recommended, "auto") : Fail(down);
            case "verify":
                return !running ? Fail(down) : new Result("Verification succeeded, current system settings match the preset profile.\nSee TuneD log file ('/var/log/tuned/tuned.log') for details.\n");
            default:
                return Fail($"usage: tuned-adm [-h] [--version] [--debug] [--async] [--timeout TIMEOUT] [--loglevel LOGLEVEL]\n                 {TunedVerbs} ...\n"
                    + $"tuned-adm: error: argument {TunedVerbs}: invalid choice: '{verb}' (choose from {string.Join(", ", TunedVerbs.Trim('{', '}').Split(',').Select(v => $"'{v}'"))})", 2);
        }
    }
}
