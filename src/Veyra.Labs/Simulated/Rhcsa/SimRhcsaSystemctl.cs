using System.Globalization;
using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>systemctl on the practice server, with the words, columns and exit codes of systemd 257 on Rocky Linux 10.</summary>
public sealed partial class SimCommands
{
    private static readonly string[] SystemctlVerbs =
    [
        "list-units", "list-unit-files", "list-sockets", "list-timers", "list-jobs", "list-dependencies", "clean", "cancel", "start", "stop", "reload", "restart",
        "try-restart", "reload-or-restart", "try-reload-or-restart", "kill", "is-active", "is-failed", "show", "cat", "status", "help", "daemon-reload",
        "daemon-reexec", "default", "rescue", "emergency", "halt", "poweroff", "reboot", "exit", "enable", "disable", "is-enabled", "reenable", "preset",
        "mask", "unmask", "link", "revert", "edit", "get-default", "set-default", "isolate", "set-property", "is-system-running", "reset-failed", "add-wants",
    ];

    private static readonly string[] UnitTypes = [".service", ".socket", ".timer", ".target", ".mount", ".automount", ".swap", ".path", ".slice", ".scope", ".device"];

    // Options that take the next word with them.
    private static readonly HashSet<string> SystemctlValues = new(StringComparer.Ordinal) { "-t", "--type", "--state", "-p", "--property", "-n", "--lines", "-s", "--signal", "-o", "--output" };

    private const string UnitColumnsLegend = "\nLegend: LOAD   → Reflects whether the unit definition was properly loaded.\n        ACTIVE → The high-level unit activation state, i.e. generalization of SUB.\n"
        + "        SUB    → The low-level unit activation state, values depend on unit type.\n";

    private const string NoInstallSection = "The unit files have no installation config (WantedBy=, RequiredBy=, UpheldBy=,\nAlso=, or Alias= settings in the [Install] section, and DefaultInstance= for\n"
        + "template units). This means they are not meant to be enabled or disabled using systemctl.\n \nPossible reasons for having these kinds of units are:\n"
        + "• A unit may be statically enabled by being symlinked from another unit's\n  .wants/, .requires/, or .upholds/ directory.\n"
        + "• A unit's purpose may be to act as a helper for some other unit which has\n  a requirement dependency on it.\n"
        + "• A unit may be started when needed via activation (socket, path, timer,\n  D-Bus, udev, scripted systemctl call, ...).\n"
        + "• In case of template units, the unit is meant to be enabled with some\n  instance name specified.\n";

    private static string UnitName(string word) => UnitTypes.Any(t => word.EndsWith(t, StringComparison.Ordinal)) ? word : word + ".service";

    private Result RhcsaSystemctl(List<string> args, string user) => RhcsaSystemctl(args, user, trusted: user == "root");

    private Result RhcsaSystemctl(List<string> args, string user, bool trusted)
    {
        var words = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (SystemctlValues.Contains(a) && i + 1 < args.Count) options[a.TrimStart('-')] = args[++i];
            else if (a.StartsWith("--", StringComparison.Ordinal)) options[a.TrimStart('-').Split('=')[0]] = a.IndexOf('=') is var at and > 0 ? a[(at + 1)..] : "";
            else if (a is ['-', 't' or 's' or 'n' or 'p', _, ..]) options[a[1..2]] = a[2..].TrimStart('=');
            else if (a.StartsWith('-')) options[a[1..]] = "";
            else words.Add(a);
        }
        string Option(string shortName, string longName) => options.GetValueOrDefault(shortName) ?? options.GetValueOrDefault(longName) ?? "";
        var type = Option("t", "type");
        var state = options.ContainsKey("failed") ? "failed" : options.GetValueOrDefault("state", "");
        var all = options.ContainsKey("all") || options.ContainsKey("a");
        var verb = words.Count > 0 ? words[0] : "list-units";
        var asked = words.Skip(1).ToList();
        var quiet = options.ContainsKey("q") || options.ContainsKey("quiet");
        if (RescueVerb(words, trusted ? "root" : user) is { } switched) return quiet ? switched with { Output = "" } : switched;
        if (!SystemctlVerbs.Contains(verb)) return Fail($"Unknown command verb '{verb}'{(Closest(verb, SystemctlVerbs) is { } near ? $", did you mean '{near}'?" : ".")}");
        if (type == "help") return new Result("Available unit types:\nservice\nmount\nswap\nsocket\ntarget\ndevice\nautomount\ntimer\npath\nslice\nscope\n");
        if (type.Split(',').FirstOrDefault(t => t.Length > 0 && !UnitTypes.Contains("." + t)) is { } odd) return Fail($"Unknown unit type or load state '{odd}'.\nUse -t help to see a list of allowed values.");
        switch (verb)
        {
            case "list-sockets": return ListSockets();
            case "list-units": return ListUnits(asked, type, state, all);
            case "list-unit-files": return ListUnitFiles(asked, type, state);
            case "list-dependencies": return ListDependencies(asked.Count > 0 ? UnitName(asked[0]) : "default.target", options.ContainsKey("reverse"));
            case "is-system-running": return FailedUnits() is [] ? new Result("running\n") : new Result("degraded\n", 1);
            case "status" when asked.Count == 0: return MachineStatus();
            case "status" when asked.Count == 1 && int.TryParse(asked[0], out var pid): return RhcsaStatusOfProcess(pid, user);
            case "get-default" or "default": return TargetVerb(words, user);
            case "reset-failed" when asked.Count == 0 && trusted: foreach (var failed in FailedUnits()) machine.ForgetFailure(failed); return new Result("");
        }
        var names = asked.Select(UnitName).ToList();
        if (names.Count == 0 && verb is not ("daemon-reload" or "daemon-reexec" or "reset-failed" or "list-jobs" or "list-sockets")) return Fail("Too few arguments.");
        if (verb is "is-active" or "is-failed" or "is-enabled") return quiet ? UnitQuestion(verb, names) with { Output = "" } : UnitQuestion(verb, names);
        if (verb == "status") return UnitStatus(names, user, Option("n", "lines"));
        if (verb == "cat") return CatUnits(names);
        var now = options.ContainsKey("now");
        if (!trusted) return AskPolkit(verb, args, names, now, user, options.ContainsKey("no-ask-password"));
        switch (verb)
        {
            case "isolate" or "set-default":
                var target = asked[0].Contains('.') ? asked[0] : asked[0] + ".target";
                if (IsTarget(target) || target == "default.target") return TargetVerb(words, user);
                return verb == "set-default" ? Fail($"Failed to set default target: Unit {target} does not exist")
                    : Fail($"Failed to start {target}: Operation refused, unit may not be isolated.\nSee system logs and 'systemctl status {target}' for details.", 4);
            case "daemon-reload": machine.ReadUnitsAgain(); return new Result("");
            case "daemon-reexec": return new Result("");
            case "enable" or "disable" or "reenable" or "mask" or "unmask": return InstallUnits(verb, names, now, args.Contains("--runtime"));
            case "start" or "stop" or "restart" or "try-restart" or "reload" or "reload-or-restart" or "try-reload-or-restart": return RunUnits(verb, names);
            case "kill": return KillUnits(names, Option("s", "signal"), user);
            case "reset-failed":
                if (names.FirstOrDefault(n => machine.UnitFileOf(n) is null) is { } missing) return Fail($"Failed to reset failed state of unit {missing}: Unit {missing} not loaded.");
                foreach (var name in names) machine.ForgetFailure(name);
                return new Result("");
            default: return Fail($"systemctl {verb}: the practice server does not have this one.");
        }
    }

    // The word systemctl suggests: one that starts the same way, or the one with the fewest letters changed.
    internal static string? Closest(string word, IReadOnlyList<string> known)
    {
        if (known.FirstOrDefault(k => k.StartsWith(word, StringComparison.Ordinal)) is { } longer) return longer;
        var (best, distance) = ((string?)null, 6);
        foreach (var each in known)
            if (Distance(word, each) is var changed && changed < distance) (best, distance) = (each, changed);
        return best;

        // Two letters the wrong way round count as one change.
        static int Distance(string a, string b)
        {
            var table = new int[a.Length + 1, b.Length + 1];
            for (var i = 0; i <= a.Length; i++)
                for (var j = 0; j <= b.Length; j++)
                {
                    if (i == 0 || j == 0) { table[i, j] = i + j; continue; }
                    table[i, j] = Math.Min(Math.Min(table[i - 1, j], table[i, j - 1]) + 1, table[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) table[i, j] = Math.Min(table[i, j], table[i - 2, j - 2] + 1);
                }
            return table[a.Length, b.Length];
        }
    }

    // ---- lists ---------------------------------------------------------------------------------

    private List<string> FailedUnits() => [.. machine.UnitNamesOnDisk().Where(machine.IsUnitFailed)];

    private static bool Asked(string unit, List<string> patterns, string type) => (type.Length == 0 || type.Split(',').Any(t => unit.EndsWith("." + t, StringComparison.Ordinal)))
        && (patterns.Count == 0 || patterns.Any(p => p.AsSpan().ContainsAny('*', '?', '[') ? Glob(p, unit) : UnitName(p) == unit));

    // Services first, then timers and the rest, each by name.
    private static IEnumerable<string> InListOrder(IEnumerable<string> units) => units.OrderBy(u => u[(u.LastIndexOf('.') + 1)..], StringComparer.Ordinal).ThenBy(u => u, StringComparer.OrdinalIgnoreCase);

    private Result ListUnits(List<string> patterns, string type, string state, bool all)
    {
        var rows = new List<(string Mark, string[] Cells)>();
        foreach (var unit in InListOrder(machine.UnitNamesOnDisk().Concat(machine.UnitsMountedByHand()).Where(machine.IsUnitLoaded)
            .Concat(SimMachine.OtherUnits.Keys.Where(machine.IsOtherUnitActive)).Where(u => Asked(u, patterns, type))))
        {
            var (active, sub) = machine.UnitStateOf(unit);
            if (state.Length > 0 ? !state.Split(',').Any(s => s == active || s == sub || s == "loaded") : !all && active == "inactive") continue;
            rows.Add((active == "failed" ? "●" : " ", [unit, machine.IsUnitMasked(unit) ? "masked" : "loaded", active, sub, machine.DescriptionOf(unit)]));
        }
        if (RescueShell() is { } shell && Asked(shell.Unit, patterns, type) && (state.Length == 0 || state.Split(',').Any(s => s is "active" or "running" or "loaded")))
            rows.Insert(rows.FindIndex(r => string.CompareOrdinal(r.Cells[0], shell.Unit) > 0) is var at and >= 0 ? at : rows.Count, (" ", [shell.Unit, "loaded", "active", "running", shell.Description]));
        string[] titles = ["UNIT", "LOAD", "ACTIVE", "SUB", "DESCRIPTION"];
        var widths = Enumerable.Range(0, 4).Select(i => rows.Select(r => r.Cells[i].Length).Append(titles[i].Length).Max()).ToArray();
        string Row(string mark, string[] cells) => $"{mark} " + string.Join(' ', cells.Take(4).Select((c, i) => c.PadRight(widths[i]))) + $" {cells[4]}\n";
        var text = new StringBuilder(Row(" ", titles));
        foreach (var (mark, cells) in rows) text.Append(Row(mark, cells));
        text.Append(rows.Count > 0 ? UnitColumnsLegend : "").Append($"\n{rows.Count} loaded units listed.");
        if (state.Length == 0) text.Append(all ? "" : " Pass --all to see loaded but inactive units, too.").Append("\nTo show all installed unit files use 'systemctl list-unit-files'.");
        return new Result(text.Append('\n').ToString());
    }

    private Result ListUnitFiles(List<string> patterns, string type, string state)
    {
        var rows = InListOrder(machine.UnitNamesOnDisk().Concat(SimMachine.KernelMountUnits)
            .Concat(SimMachine.OtherUnits.Where(u => u.Value.FileState.Length > 0).Select(u => u.Key)).Concat(MaskedUnits()).Distinct().Where(u => Asked(u, patterns, type)))
            .Select(u => (Unit: u, State: machine.UnitFileStateOf(u))).Where(r => state.Length == 0 || state.Split(',').Contains(r.State)).ToList();
        var (first, second) = (rows.Select(r => r.Unit.Length).Append(9).Max(), rows.Select(r => r.State.Length).Append(5).Max());
        var text = new StringBuilder($"{"UNIT FILE".PadRight(first)} {"STATE".PadRight(second)} PRESET\n");
        foreach (var (unit, is_) in rows) text.Append($"{unit.PadRight(first)} {is_.PadRight(second)} {(is_ is "static" or "generated" or "alias" ? "-" : SimMachine.PresetOf(unit))}\n");
        return new Result(text.Append($"\n{rows.Count} unit files listed.\n").ToString(), rows.Count == 0 && patterns.Count > 0 ? 1 : 0);
    }

    private IEnumerable<string> MaskedUnits() => machine.Files.Where(f => f.Value.Link == "/dev/null" && f.Key.StartsWith(SimMachine.UnitFolder, StringComparison.Ordinal))
        .Select(f => f.Key[SimMachine.UnitFolder.Length..]).Where(n => !n.Contains('/'));

    // One level of the tree: what the unit wants, or with --reverse what wants it.
    private Result ListDependencies(string unit, bool reverse)
    {
        if (unit == "default.target") unit = machine.DefaultTargetName;
        var target = unit.EndsWith(".target", StringComparison.Ordinal);
        if (!target && machine.UnitFileOf(unit) is null) return Fail($"Unit {unit} could not be found.");
        List<string> found;
        if (reverse) found = [.. Wants(unit).Select(w => w[SimMachine.UnitFolder.Length..w.IndexOf(".wants/", StringComparison.Ordinal)])];
        else if (target)
        {
            found = [.. machine.UnitNamesOnDisk().Where(u => Wants(u).Any(w => w.StartsWith($"{SimMachine.UnitFolder}{unit}.wants/", StringComparison.Ordinal))).Order(StringComparer.OrdinalIgnoreCase)];
            if (unit == "multi-user.target") found.AddRange(["basic.target", "getty.target", "remote-fs.target"]);
            else if (unit == "graphical.target") found.Add("multi-user.target");
            else if (unit is "local-fs.target" or "remote-fs.target") found.AddRange(machine.UnitNamesOnDisk().Where(u => machine.IsGenerated(u) && machine.Text(machine.UnitFileOf(u)!).Contains($"Before={unit}\n", StringComparison.Ordinal)).Order(StringComparer.OrdinalIgnoreCase));
        }
        else found = unit.EndsWith(".service", StringComparison.Ordinal) ? ["system.slice", "sysinit.target"] : ["sysinit.target"];
        var text = new StringBuilder(unit + "\n");
        for (var i = 0; i < found.Count; i++)
        {
            var on = machine.UnitFileOf(found[i]) is null || machine.UnitStateOf(found[i]).Active == "active";
            text.Append($"{(on ? "●" : machine.IsUnitFailed(found[i]) ? "×" : "○")} {(i == found.Count - 1 ? "└─" : "├─")}{found[i]}\n");
        }
        return new Result(text.ToString());
    }

    // ---- questions -----------------------------------------------------------------------------

    private Result UnitQuestion(string verb, List<string> names)
    {
        var text = new StringBuilder();
        var (yes, missing) = (false, false);
        foreach (var name in names)
        {
            var there = machine.UnitFileOf(name) is not null || machine.IsUnitMasked(name) || verb != "is-enabled" && machine.IsUnitActive(name);
            var known = SimMachine.OtherUnits.ContainsKey(name);
            var said = verb == "is-enabled" ? machine.UnitFileStateOf(name) : known || there ? machine.UnitStateOf(name).Active : "inactive";
            text.Append(said).Append('\n');
            yes |= said is "enabled" or "enabled-runtime" or "static" or "generated" or "indirect" or "alias" || said == (verb == "is-failed" ? "failed" : "active");
            missing |= !there && !known;
        }
        return new Result(text.ToString(), yes ? 0 : missing ? 4 : verb == "is-active" ? 3 : 1);
    }

    private static bool IsTarget(string name) => name.EndsWith(".target", StringComparison.Ordinal) && SimMachine.OtherUnits.ContainsKey(name);

    private Result CatUnits(List<string> names)
    {
        var said = new List<string>();
        var errors = new StringBuilder();
        foreach (var name in names)
        {
            if (machine.IsUnitMasked(name)) { said.Add($"# Unit {name} is masked.\n"); continue; }
            if (machine.UnitFileOf(name) is not { } path) { errors.Append($"No files found for {name}.\n"); continue; }
            if (machine.UnitChangedOnDisk(name))
            {
                // A real server writes this to standard error, where it shows first.
                var warning = $"# Warning: {name} changed on disk, the version systemd has loaded is outdated.\n# This output shows the current version of the unit's original fragment and drop-in files.\n"
                    + "# If fragments or drop-ins were added or removed, they are not properly reflected in this output.\n# Run 'systemctl daemon-reload' to reload units.\n";
                if (_toTerminal) said.Add(warning.TrimEnd('\n')); else errors.Append(warning);
            }
            said.AddRange(machine.DropInsOf(name).Prepend(path).Select(f => $"# {f}\n{machine.Text(f).TrimEnd('\n')}\n"));
        }
        return new Result(string.Join('\n', said), errors.ToString().Contains("No files found", StringComparison.Ordinal) ? 1 : 0, errors.ToString());
    }

    private static string ChangedOnDisk(string unit) =>
        $"Warning: The unit file, source configuration file or drop-ins of {unit} changed on disk. Run 'systemctl daemon-reload' to reload units.\n";

    private Result MachineStatus()
    {
        var failed = FailedUnits().Count;
        var up = machine.ReadTime("/run/veyra/boot-time", machine.Now);
        return new Result($"● {machine.Name}\n    State: {(failed > 0 ? "degraded" : "running")}\n    Units: 388 loaded (incl. loaded aliases)\n     Jobs: 0 queued\n   Failed: {failed} units\n"
            + $"    Since: {SystemdTime(up)}; {Ago(machine.Now - up)} ago\n  systemd: 257-33.el10.rocky.0.1\n   CGroup: /\n           ├─init.scope\n           │ └─1 /usr/lib/systemd/systemd --switched-root --system --deserialize=51\n"
            + "           └─system.slice\n" + string.Concat(machine.UnitNamesOnDisk().Where(u => MainProcessOf(u) is not null).Select(u => $"             ├─{u}\n             │ └─{MainProcessOf(u)!.Pid} {MainProcessOf(u)!.Args}\n")));
    }

    // ---- status --------------------------------------------------------------------------------

    private Proc? MainProcessOf(string unit)
    {
        if (!machine.IsUnitActive(unit) || !unit.EndsWith(".service", StringComparison.Ordinal)) return null;
        if (machine.Procs().FirstOrDefault(p => p.Unit == unit) is { } own) return own;
        return RockyProcesses().FirstOrDefault(p => p.Unit == unit || p.Name + ".service" == unit) is { } row
            ? new Proc { Pid = row.Pid, Comm = row.Name, Args = row.CommandLine, Unit = unit, Kib = row.Kib } : null;
    }

    /// <summary>How long ago, or how long until, in the short form systemd uses: "38min", "2h 17min", "1 day 3h".</summary>
    // A process that waits has used a moment of the processor since it started, a busy one its share of the time.
    private string CpuUsed(Proc process)
    {
        var used = TimeSpan.FromMilliseconds(40 + process.Pid % 90) + (process.State == "T" ? TimeSpan.Zero : (machine.Now - process.Started) * (process.Cpu / 100));
        return used.TotalSeconds < 1 ? $"{used.TotalMilliseconds:0}ms" : used.TotalMinutes < 1 ? $"{used.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)}s"
            : $"{(int)used.TotalMinutes}min {(used.TotalSeconds % 60).ToString("0.000", CultureInfo.InvariantCulture)}s";
    }

    internal static string Ago(TimeSpan span)
    {
        var (days, hours, minutes) = ((int)span.TotalDays, (int)span.TotalHours, (int)span.TotalMinutes);
        static string Many(int n, string one) => n == 1 ? $"1 {one}" : $"{n} {one}s";
        if (span < TimeSpan.Zero) return "0s";
        if (days >= 365) return Many(days / 365, "year") + (days % 365 / 30 is var months and > 0 ? " " + Many(months, "month") : "");
        if (days >= 30) return Many(days / 30, "month") + (days % 30 is var left and > 0 ? " " + Many(left, "day") : "");
        if (days >= 7) return Many(days / 7, "week") + (days % 7 is var rest and > 0 ? " " + Many(rest, "day") : "");
        if (days >= 2) return $"{days} days";
        if (hours >= 25) return $"1 day {hours - 24}h";
        if (hours >= 6) return $"{hours}h";
        if (hours >= 1) return $"{hours}h {minutes % 60}min";
        if (minutes >= 5) return $"{minutes}min";
        return minutes >= 1 ? $"{minutes}min {span.Seconds}s" : span.TotalSeconds >= 1 ? $"{(int)span.TotalSeconds}s" : $"{Math.Max(1, (int)span.TotalMilliseconds)}ms";
    }

    private Result UnitStatus(List<string> names, string user, string lines)
    {
        var said = new List<string>();
        var errors = new StringBuilder();
        var code = 0;
        foreach (var name in names)
        {
            if ((machine.UnitFileOf(name) ?? (machine.IsUnitActive(name) ? SimMachine.MountSource(name) : SimMachine.OtherUnits.ContainsKey(name) ? SimMachine.VendorUnits + name : null)) is not { } path) { errors.Append($"Unit {name} could not be found.\n"); code = 4; continue; }
            if (machine.UnitChangedOnDisk(name)) errors.Append(ChangedOnDisk(name));
            said.Add(OneStatus(name, path, user, int.TryParse(lines, out var n) ? n : 10));
            if (machine.UnitStateOf(name).Active != "active" && code == 0) code = 3;
        }
        return new Result(string.Join('\n', said), code, errors.ToString());
    }

    private string OneStatus(string name, string path, string user, int lines)
    {
        var (active, sub) = machine.UnitStateOf(name);
        var (on, loaded, masked) = (active == "active", machine.IsUnitLoaded(name) || machine.IsUnitMasked(name), machine.IsUnitMasked(name));
        var end = loaded ? machine.LastEnd(name) : null;
        var refused = !on && !masked && machine.RefusedUnit(name) is not null;
        var fileState = machine.UnitFileStateOf(name);
        var mark = active switch { "active" or "activating" => "●", "failed" => "×", _ => "○" };
        var text = new StringBuilder($"{mark} {(masked ? name : machine.NamedUnit(name))}\n     Loaded: ");
        text.Append(masked ? $"masked (Reason: Unit {name} is masked.)\n" : refused ? $"bad-setting (Reason: Unit {name} {SimMachine.BadSettingEnding})\n"
            : fileState switch
            {
                "not-found" when SimMachine.OtherUnits.ContainsKey(name) => "loaded\n",
                "not-found" => SimMachine.IsSwapUnit(name) ? "loaded\n" : $"loaded ({path})\n",
                "generated" when SimMachine.OtherUnits.ContainsKey(name) => $"loaded ({SimMachine.GeneratedUnits}{name}; generated)\n",
                "generated" => "loaded (/etc/fstab; generated)\n",
                _ => $"loaded ({path}; {fileState}{(fileState == "static" ? "" : $"; preset: {SimMachine.PresetOf(name)}")})\n",
            });
        foreach (var folder in machine.DropInsOf(name).GroupBy(f => f[..f.LastIndexOf('/')]))
            text.Append($"    Drop-In: {folder.Key}\n             └─{string.Join(", ", folder.Select(f => f[(f.LastIndexOf('/') + 1)..]))}\n");
        var result = end?.Result[(end.Result.IndexOf(':') + 1)..] ?? "";
        var since = on ? machine.UnitSince(name) : end?.At;
        text.Append($"     Active: {active}{(active == "failed" || sub == active ? "" : $" ({sub})")}{(active is "failed" or "activating" ? $" (Result: {result})" : "")}");
        text.Append(since is { } at ? $" since {SystemdTime(at)}; {Ago(machine.Now - at)} ago\n" : "\n");
        var service = name.EndsWith(".service", StringComparison.Ordinal);
        var settings = machine.UnitSettingsOf(name);
        var oneshot = settings.GetValueOrDefault("Type") == "oneshot";
        if (!on && !oneshot && end is { Since: { } from }) text.Append($"   Duration: {Ago(end.At - from)}\n");
        if (since is { } run) text.Append($" Invocation: {Invocation(name, run)}\n");
        if (machine.TimerOf(name) is { } timer) text.Append($"TriggeredBy: ● {timer}\n");
        if (name.EndsWith(".timer", StringComparison.Ordinal))
        {
            var next = on ? machine.NextElapse(name, machine.Now) : null;
            text.Append($"    Trigger: {(next is { } n ? $"{SystemdTime(n)}; {Ago(n - machine.Now)} left" : "n/a")}\n   Triggers: ● {machine.TimerTarget(name)}\n");
        }
        if (SimMachine.OtherUnits.GetValueOrDefault(name) is { Listens.Length: > 0 } socket)
            text.Append(socket.Activates.Length > 0 ? $"   Triggers: ● {socket.Activates}\n" : "").Append($"     Listen: {string.Join("\n             ", socket.Listens)}\n");
        if (SimMachine.IsSwapUnit(name)) text.Append($"       What: {machine.SwapPlace(name)}\n");
        if (name.EndsWith(".mount", StringComparison.Ordinal) && machine.MountPlace(name) is var place) text.Append($"      Where: {place.Where}\n       What: {place.What}\n");
        if (settings.GetValueOrDefault("Documentation") is { Length: > 0 } documents)
            text.Append($"       Docs: {string.Join("\n             ", documents.Split(' ', StringSplitOptions.RemoveEmptyEntries))}\n");
        if (service && !on && end is { Pid: > 0 })
        {
            var killed = end.Result == "signal";
            var how = killed ? $"code=killed, signal={end.Status}" : $"code=exited, status={ShortStatus(end.Status)}";
            if (end.Command.Length > 0) text.Append($"    Process: {end.Pid} ExecStart={end.Command.Replace("\"", "", StringComparison.Ordinal)} ({how})\n");
            text.Append($"   Main PID: {end.Pid} ({how})\n");
        }
        if (MainProcessOf(name) is { } main)
        {
            var kib = main.Kib;
            text.Append($"   Main PID: {main.Pid} ({main.Comm})\n      Tasks: 1 (limit: 17235)\n     Memory: {Size(kib)} (peak: {Size(kib + kib / 4)})\n        CPU: {CpuUsed(main)}\n"
                + $"     CGroup: /system.slice/{name}\n             └─{main.Pid} {main.Args}\n");
        }
        if (lines == 0) return text.ToString();
        var log = RhcsaJournalctl(["-b", "-u", name, "-n", lines.ToString(CultureInfo.InvariantCulture), "--no-pager", "-q"], user);
        if (log.Code == 0 && log.Output.Length > 0 && !log.Output.StartsWith("-- No entries", StringComparison.Ordinal)) text.Append('\n').Append(log.Output);
        return text.ToString();

        static string Size(int kib) => kib < 1024 ? $"{kib}K" : (kib / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + "M";
    }

    // "3/NOTIMPLEMENTED" in the journal is plain "3" here: status only names 0, 1 and systemd's own codes.
    private static string ShortStatus(string status) => status.Split('/') is [var code, _] && int.TryParse(code, out var n) && n is > 1 and < 200 ? code : status;

    // Every start of a unit has its own long id.
    private static string Invocation(string name, DateTime at)
    {
        var (high, low) = (14695981039346656037UL, 1099511628211UL);
        foreach (var c in name + at.ToString("s", CultureInfo.InvariantCulture)) { high = (high ^ c) * 1099511628211UL; low = (low + c) * 6364136223846793005UL + 1; }
        return high.ToString("x16", CultureInfo.InvariantCulture) + low.ToString("x16", CultureInfo.InvariantCulture);
    }

    // ---- changes -------------------------------------------------------------------------------

    private Result RunUnits(string verb, List<string> names)
    {
        var errors = new StringBuilder();
        var code = 0;
        foreach (var name in names)
        {
            var on = machine.IsUnitActive(name);
            if (verb is "start" or "restart" && machine.IsFstabUnit(name)) { machine.WatchFstabFolders(name); continue; }
            if (IsTarget(name)) continue;
            if (machine.UnitFileOf(name) is null || machine.IsUnitMasked(name) && verb != "stop")
            {
                var masked = machine.IsUnitMasked(name);
                errors.Append(verb == "stop" ? $"Failed to stop {name}: Unit {name} not loaded.\n" : $"Failed to {verb} {name}: Unit {name} {(masked ? "is masked" : "not found")}.\n");
                code = masked ? 1 : 5;
                continue;
            }
            if (machine.UnitChangedOnDisk(name)) errors.Append(ChangedOnDisk(name));
            if (verb == "stop")
            {
                machine.StopUnit(name);
                if (machine.TimerOf(name) is { } timer) errors.Append($"Stopping '{name}', but its triggering units are still active:\n{timer}\n");
                continue;
            }
            if (verb is "try-restart" or "try-reload-or-restart" && !on) continue;
            if (verb is "reload" or "reload-or-restart" or "try-reload-or-restart")
            {
                var reloads = machine.UnitSettingsOf(name).ContainsKey("ExecReload");
                if (verb == "reload" && !reloads) { errors.Append($"Failed to reload {name}: Job type reload is not applicable for unit {name}.\n"); code = 3; continue; }
                if (verb == "reload" && !on) { errors.Append($"{name} is not active, cannot reload.\n"); code = 1; continue; }
                if (reloads && on)
                {
                    if (machine.ReloadUnit(name) is { } bad)
                    {
                        errors.Append(bad.Replace(" because the control process exited with error code.", ".", StringComparison.Ordinal) + "\n");
                        code = 1;
                    }
                    continue;
                }
            }
            if (verb == "start" && on) continue;
            // A unit systemd refuses keeps running as it was.
            if (on && machine.RefusedUnit(name) is null) machine.StopUnit(name);
            if (machine.StartUnit(name) is not { } why) continue;
            errors.Append(why.Replace("Failed to start ", $"Failed to {verb} ", StringComparison.Ordinal)).Append('\n');
            code = why.EndsWith("not found.", StringComparison.Ordinal) ? 5 : 1;
        }
        return new Result("", code, errors.ToString());
    }

    private Result InstallUnits(string verb, List<string> names, bool now, bool untilRestart)
    {
        var said = new StringBuilder();
        var acts = verb switch { "enable" or "reenable" => "enable", _ => verb };
        if (verb is "enable" or "disable" or "reenable")
        {
            if (names.FirstOrDefault(n => machine.UnitFileOf(n) is null && !IsTarget(n)) is { } missing) return Fail($"Failed to {acts} unit: Unit {missing} does not exist");
            if (acts == "enable" && names.FirstOrDefault(machine.IsGenerated) is { } made) return Fail($"Failed to enable unit: Unit {machine.UnitFileOf(made)} is transient or generated");
            if (acts == "enable" && names.FirstOrDefault(machine.IsUnitMasked) is { } hidden) return Fail($"Failed to enable unit: Unit {SimMachine.UnitFolder}{hidden} is masked");
        }
        foreach (var name in names)
        {
            var link = SimMachine.UnitFolder + name;
            var path = machine.UnitFileOf(name);
            switch (verb)
            {
                case "disable" or "reenable":
                    said.Append(string.Concat(Wants(name).Select(w => $"Removed '{w}'.\n")));
                    machine.EnableUnit(name, false);
                    if (verb == "reenable") goto case "enable";
                    break;
                case "enable":
                    if (machine.UnitFileStateOf(name) is var state && state != "disabled" && (untilRestart || state != "enabled-runtime")) break;
                    machine.EnableUnit(name, true, untilRestart ? SimMachine.RuntimeUnits : SimMachine.UnitFolder);
                    if (untilRestart) said.Append(string.Concat(machine.Files.Keys.Where(k => k.StartsWith(SimMachine.RuntimeUnits, StringComparison.Ordinal) && k.EndsWith(".wants/" + name, StringComparison.Ordinal)).Select(w => $"Created symlink '{w}' → '{path}'.\n")));
                    said.Append(string.Concat(Wants(name).Select(w => $"Created symlink '{w}' → '{path}'.\n")));
                    break;
                case "mask":
                    if (machine.IsUnitMasked(name)) break;
                    if (path == link) return new Result("", 1, said + $"Failed to mask unit: File '{link}' already exists\n");
                    if (path is null) said.Append($"Unit {name} does not exist, proceeding anyway.\n");
                    if (now) machine.StopUnit(name);
                    var mask = untilRestart ? SimMachine.RuntimeUnits + name : link;
                    machine.Put(mask, "", "root", "root", "777");
                    machine.Files[mask].Link = "/dev/null";
                    said.Append($"Created symlink '{mask}' → '/dev/null'.\n");
                    break;
                case "unmask":
                    foreach (var folder in new[] { SimMachine.UnitFolder, SimMachine.RuntimeUnits })
                        if (machine.IsUnitMaskedIn(folder, name)) { machine.Files.Remove(folder + name); said.Append($"Removed '{folder}{name}'.\n"); }
                    break;
            }
        }
        machine.ReadUnitsAgain();
        if (verb is "enable" or "disable" && names.All(n => machine.UnitFileStateOf(n) is "static" or "generated") && !names.Any(n => IsTarget(n))) said.Append(NoInstallSection);
        if (!now || verb is "mask" or "unmask") return new Result("", 0, said.ToString());
        var ran = RunUnits(verb == "disable" ? "stop" : "start", names);
        return ran with { Error = said + ran.Error };
    }

    private Result KillUnits(List<string> names, string signal, string user)
    {
        var number = signal.Length == 0 ? 15 : SignalNumber(signal);
        if (number is not { } sent) return Fail($"Failed to parse signal string {signal}.");
        foreach (var name in names)
        {
            if (!machine.IsUnitActive(name)) return Fail($"Failed to kill unit {name}: Unit {name} not loaded.");
            machine.Note("systemd[1]", $"{name}: Sent signal SIG{RhcsaSignals.ElementAtOrDefault(sent)} to main process on client request.", 6, name);
            foreach (var process in machine.Procs().Where(p => p.Unit == name)) Deliver(process, sent, user, new StringBuilder());
        }
        return new Result("");
    }

    /// <summary>
    /// Without sudo, systemctl asks for a password itself: the user's own for a member of wheel, otherwise root's.
    /// </summary>
    private Result AskPolkit(string verb, List<string> args, List<string> names, bool now, string user, bool quiet)
    {
        var failed = verb switch
        {
            "daemon-reload" or "daemon-reexec" => "Reload daemon failed: ",
            "enable" or "disable" or "reenable" or "mask" or "unmask" => $"Failed to {(verb == "reenable" ? "enable" : verb)} unit: ",
            "kill" => $"Failed to kill unit {names[0]}: ",
            _ => $"Failed to {verb} {(names.Count > 0 ? names[0] : "")}: ",
        };
        var hint = verb is "start" or "stop" or "restart" or "reload" or "try-restart" or "reload-or-restart" ? $"\nSee system logs and 'systemctl status {names[0]}' for details." : "";
        if (quiet || !Interactive) return Fail($"{failed}Interactive authentication required.{hint}");
        List<(string Action, string Text)> questions = verb switch
        {
            "daemon-reload" or "daemon-reexec" => [],
            "enable" or "disable" or "reenable" or "mask" or "unmask" => [("manage-unit-files", "Authentication is required to manage system service or unit files.")],
            _ => [("manage-units", $"Authentication is required to {verb} '{(names.Count > 0 ? names[0] : "")}'.")],
        };
        if (hint.Length == 0 && verb != "kill") questions.Add(("reload-daemon", "Authentication is required to reload the systemd state."));
        if (now) questions.Add(("manage-units", $"Authentication is required to {(verb is "enable" ? "start" : "stop")} '{names[0]}'."));
        var asked = machine.RhcsaGroupsOf(user).Contains("wheel") ? user : "root";
        var name = (machine.Text("/etc/passwd").Split('\n').FirstOrDefault(l => l.StartsWith(asked + ":", StringComparison.Ordinal))?.Split(':').ElementAtOrDefault(4) ?? "").Split(',')[0];
        return Next(0, "");

        Result Next(int at, string said) => Ask($"{said}==== AUTHENTICATING FOR org.freedesktop.systemd1.{questions[at].Action} ====\n{questions[at].Text}\nAuthenticating as: {(name.Length > 0 ? $"{name} ({asked})" : asked)}\n",
            "Password: ", true, "", password =>
            {
                if (!machine.PasswordMatches(asked, password))
                    return Fail($"polkit-agent-helper-1: pam_authenticate failed: Authentication failure\n==== AUTHENTICATION FAILED ====\n{failed}Access denied{hint}", hint.Length > 0 ? 4 : 1);
                const string Done = "==== AUTHENTICATION COMPLETE ====\n";
                if (at + 1 < questions.Count) return Next(at + 1, Done);
                var result = RhcsaSystemctl(args, user, trusted: true);
                return result with { Error = Done + result.Error };
            });
    }

    // Sections and settings that "systemd-analyze verify" knows. A name outside them is most likely a typing mistake.
    private static readonly Dictionary<string, string[]> UnitKeys = new(StringComparer.Ordinal)
    {
        ["Unit"] = ["Description", "Documentation", "After", "Before", "Wants", "Requires", "Requisite", "BindsTo", "PartOf", "Conflicts", "OnFailure", "OnSuccess", "DefaultDependencies",
            "StartLimitBurst", "StartLimitIntervalSec", "RefuseManualStart", "RefuseManualStop", "AllowIsolate", "StopWhenUnneeded", "RequiresMountsFor", "JobTimeoutSec", "SourcePath"],
        ["Service"] = ["Type", "ExecStart", "ExecStartPre", "ExecStartPost", "ExecReload", "ExecStop", "ExecStopPost", "ExecCondition", "Restart", "RestartSec", "User", "Group", "SupplementaryGroups",
            "WorkingDirectory", "Nice", "RemainAfterExit", "PIDFile", "BusName", "KillMode", "KillSignal", "Slice", "GuessMainPID", "SuccessExitStatus", "UMask", "IgnoreSIGPIPE", "OOMScoreAdjust", "RootDirectory",
            "SELinuxContext", "AmbientCapabilities", "CapabilityBoundingSet", "SyslogIdentifier", "SyslogFacility", "SyslogLevel", "Delegate", "WatchdogSec", "NotifyAccess", "RuntimeMaxSec"],
        ["Timer"] = ["OnCalendar", "OnBootSec", "OnStartupSec", "OnActiveSec", "OnUnitActiveSec", "OnUnitInactiveSec", "Persistent", "Unit", "AccuracySec", "RandomizedDelaySec", "FixedRandomDelay", "WakeSystem", "RemainAfterElapse"],
        ["Install"] = ["WantedBy", "RequiredBy", "UpheldBy", "Also", "Alias", "DefaultInstance"],
    };

    // Whole families of settings that are not worth listing one by one.
    private static readonly string[] UnitKeyFamilies = ["Condition", "Assert", "Environment", "Standard", "Limit", "Private", "Protect", "Restrict", "Memory", "CPU", "IO", "Tasks", "Timeout", "X-", "ReadWrite", "ReadOnly", "Runtime", "State", "Cache", "Logs", "Configuration", "SystemCall", "Lock", "NoNew", "Device", "Dynamic", "Load", "Bind", "Propagates", "Keyring", "PAM", "TTY", "Inaccessible", "Exec", "Remove"];

    internal static IEnumerable<string> UnitSections => UnitKeys.Keys;

    internal static bool BelongsIn(string section, string key) =>
        !UnitKeys.TryGetValue(section, out var keys) || keys.Contains(key) || UnitKeyFamilies.Any(f => key.StartsWith(f, StringComparison.Ordinal));

    private Result VerifyUnits(List<string> files)
    {
        var errors = new StringBuilder();
        foreach (var file in files)
        {
            var path = file.Contains('/') ? Full(file) : machine.UnitFileOf(file) ?? "";
            var unit = file[(file.LastIndexOf('/') + 1)..];
            if (!machine.Files.ContainsKey(path)) { errors.Append($"Unit {unit} not found.\n"); continue; }
            var (section, lines) = ("", machine.Text(path).Split('\n'));
            for (var n = 0; n < lines.Length; n++)
            {
                var line = lines[n].Trim();
                if (line.Length == 0 || line[0] is '#' or ';') continue;
                var where = $"{path}:{n + 1}: ";
                if (line[0] == '[')
                {
                    section = line.Trim('[', ']');
                    if (!UnitKeys.ContainsKey(section) && !section.StartsWith("X-", StringComparison.Ordinal)) errors.Append($"{where}Unknown section '{section}'. Ignoring.\n");
                }
                else if (line.IndexOf('=') is var at && at < 0) errors.Append($"{where}Missing '=', ignoring line.\n");
                else if (section.Length == 0) errors.Append($"{where}Assignment outside of section. Ignoring.\n");
                else if (line[..at].Trim() is var key && !BelongsIn(section, key))
                    errors.Append($"{where}Unknown key '{key}' in section [{section}], ignoring.\n");
                else if (section == "Timer" && line.StartsWith("OnCalendar=", StringComparison.Ordinal) && line.Length > 11 && CalendarSpec.Parse(line[11..].Trim()) is null)
                    errors.Append($"{where}Failed to parse calendar specification, ignoring: {line[11..].Trim()}\n");
            }
            if (machine.RefusedUnit(unit) is { } refused) errors.Append($"{unit}: {refused}\nUnit {unit} {SimMachine.BadSettingEnding}\n");
            else foreach (var command in machine.CommandsOf(unit))
                if (machine.MissingProgram(unit, command) is { } missing) errors.Append($"{unit}: Command {missing.Program} is not executable: {missing.Reason}\n");
        }
        return new Result("", errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    /// <summary>"service sshd status" is the older way to write it.</summary>
    private Result Service(List<string> args, string user)
    {
        if (args.Count == 0) return Fail("Usage: service < option > | --status-all | [ service_name [ command | --full-restart ] ]");
        if (args.ElementAtOrDefault(1) is not ("start" or "stop" or "restart" or "try-restart" or "reload" or "reload-or-restart" or "try-reload-or-restart" or "force-reload" or "status" or "condrestart"))
            return Fail("The service command supports only basic LSB actions (start, stop, restart, try-restart, reload, reload-or-restart, try-reload-or-restart, force-reload, status, condrestart). For other actions, please try to use systemctl.", 2);
        var verb = args[1] switch { "force-reload" => "reload-or-restart", "condrestart" => "try-restart", var same => same };
        var result = RhcsaSystemctl([verb, args[0]], user);
        return result with { Output = $"Redirecting to /bin/systemctl {args[1]} {UnitName(args[0])}\n" + result.Output };
    }
}
