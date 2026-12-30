using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>What systemctl does before it gets to one unit: options, several units at once, and the lists.</summary>
public sealed partial class SimCommands
{
    private static readonly string[] UnitVerbs =
        ["start", "stop", "restart", "try-restart", "reload", "enable", "disable", "reenable", "is-active", "is-enabled", "is-failed", "status"];

    private static readonly string[] LongOptions =
        ["--all", "--failed", "--full", "--no-legend", "--no-pager", "--now", "--plain", "--property", "--quiet", "--runtime", "--signal", "--state", "--type", "--value"];

    private sealed record ListedUnit(string Name, string Active, string Sub, string Enabled, string Description);

    private Result Systemctl(List<string> operands, List<string> flags, List<string> args, string user)
    {
        // "--" only says that no more options follow.
        flags = [.. flags.Where(f => f != "--")];
        args = [.. args.Where(a => a != "--")];
        if (flags.FirstOrDefault(f => f.StartsWith("--", StringComparison.Ordinal) && !LongOptions.Contains(f.Split('=')[0])) is { } unknown)
            return Fail($"systemctl: unrecognized option '{unknown}'");
        var quiet = flags.Contains("-q") || flags.Contains("--quiet");
        var failedOnly = flags.Contains("--failed") || flags.Contains("--state=failed");
        // "-t service" and "--state x" take a word of their own, which is no unit.
        for (var i = 0; i + 1 < args.Count; i++)
            if (args[i] is "-t" or "--type" or "--state")
            {
                failedOnly |= args[i] == "--state" && args[i + 1] == "failed";
                operands.Remove(args[i + 1]);
            }
        var verb = operands.Count > 0 ? operands[0] : "list-units";
        if (verb == "show" && ShowState(args) is { } properties) return properties;

        if (verb is "get-default" or "set-default" or "default" or "isolate" or "reboot") return TargetVerb(operands, user);

        switch (verb)
        {
            case "list-units": return ListUnits(failedOnly, flags, [.. operands.Skip(1)], StatesAsked(args));
            case "list-unit-files": return ListUnitFiles();
            case "daemon-reexec":
                return user == "root" ? new Result("") : Fail("Failed to reexecute daemon: Access denied");
            case "mask" or "unmask": return Mask(verb, [.. operands.Skip(1)], flags, args, user);
            case "edit":
                return Fail("systemctl: the simulated server cannot edit units. Edit the unit file with sudo nano, then run sudo systemctl daemon-reload.");
            case "status" when operands.Count == 1: return SystemStatus();
            case "list-timers": return ListTimers(flags);
            case "revert": return Revert([.. operands.Skip(1)], user);
            case "cat" when operands.Count > 2:
                var shown = operands.Skip(1).Select(u => OneUnit(["cat", u], flags, args, user)).ToList();
                return new Result(string.Join('\n', shown.Select(r => r.Output).Where(o => o.Length > 0)),
                    shown.Select(r => r.Code).FirstOrDefault(c => c != 0), string.Concat(shown.Select(r => r.Error)));
        }
        if (!UnitVerbs.Contains(verb))
        {
            return verb is "daemon-reload" or "cat" or "show" or "kill" or "set-property" or "reset-failed" or "list-timers"
                ? OneUnit(operands, flags, args, user) : Fail($"Unknown command verb '{verb}'.");
        }
        if (operands.Count == 1) return Fail("Too few arguments.");

        var output = new StringBuilder();
        var errors = new StringBuilder();
        var codes = new List<int>();
        foreach (var unit in operands.Skip(1))
        {
            var result = OneUnit([verb, unit], flags, args, user);
            if (verb == "status" && output.Length > 0 && result.Output.Length > 0) output.Append('\n');
            output.Append(result.Output);
            errors.Append(result.Error);
            codes.Add(result.Code);
        }
        // Asked about several units, is-active and its like succeed when any one of them answers yes.
        var code = verb.StartsWith("is-", StringComparison.Ordinal) && codes.Contains(0) ? 0 : codes.FirstOrDefault(c => c != 0);
        return new Result(quiet && verb.StartsWith("is-", StringComparison.Ordinal) ? "" : output.ToString(), code, errors.ToString());
    }

    /// <summary>One verb for one unit.</summary>
    private Result OneUnit(List<string> operands, List<string> flags, List<string> args, string user)
    {
        var verb = operands[0];
        if (operands.Count > 1 && Masked(verb, WithSuffix(operands[1])) is { } masked) return masked;
        if (verb == "is-failed")
        {
            var state = OneUnit(["is-active", operands[1]], flags, args, user);
            return state with { Code = state.Output == "failed\n" ? 0 : 1 };
        }
        if (verb == "try-restart")
            return OneUnit(["is-active", operands[1]], flags, args, user).Output == "active\n"
                ? OneUnit(["restart", operands[1]], flags, args, user) : new Result("");
        if (verb == "reload" && operands[1] is not (NetworkFaults.Unit or NetworkFaults.Unit + ".service"))
            return Fail($"Failed to reload {operands[1]}: Job type reload is not applicable for this unit. Use restart.");
        if (verb == "reenable") return Reenable(operands, flags, args, user);
        if (operands.Count > 1 && SshUnit(verb, operands[1], user) is { } ssh) return ssh;
        if (operands.Count > 1 && DockerUnit(verb, operands[1], flags, user) is { } docker) return docker;

        if (DataMountUnit(verb, operands) is { } mount) return mount;

        if (StatusOfProcess(operands, flags, args, user) is { } process) return process;
        if (FirewallUnit(operands, flags, user) is { } firewall) return firewall;
        if (OwnUnit(operands, flags, args, user) is { } own) return own with { Error = ChangedOnDisk(operands) + own.Error };
        if (BackupUnit(operands, flags, args, user) is { } backup)
            return backup with { Error = TimerChangedOnDisk(operands) + backup.Error };
        return LabUnit(operands, flags, args, user);
    }

    /// <summary>"reenable" takes the unit's links away and makes them anew, as its [Install] section now says.</summary>
    private Result Reenable(List<string> operands, List<string> flags, List<string> args, string user)
    {
        var name = WithSuffix(operands[1]);
        if (user != "root") return Fail($"Failed to reenable {name}: Interactive authentication required.");
        if (name is "ssh.service" or "sshd.service") return new Result("");
        if (OneUnit(["is-enabled", name], flags, args, user) is { Output: "not-found\n" })
            return Fail($"Failed to reenable unit: Unit file {name} does not exist.");
        var removed = OneUnit(["is-enabled", name], flags, args, user).Output == "enabled\n"
            ? OneUnit(["disable", name], [.. flags.Where(f => f != "--now")], args, user) : new Result("");
        if (removed.Code != 0) return removed;
        var made = OneUnit(["enable", name], flags, args, user);
        return made with { Output = removed.Output + made.Output };
    }

    private string TimerChangedOnDisk(List<string> operands) =>
        operands is [("start" or "stop" or "restart" or "status"), BackupJob.Name + ".timer"] && machine.LoadedTimer is { } read
            && machine.Files.TryGetValue(BackupJob.TimerPath, out var file) && file.Content != read
                ? $"Warning: The unit file, source configuration file or drop-ins of {BackupJob.Name}.timer changed on disk. Run 'systemctl daemon-reload' to reload units.\n"
                : "";

    private bool IsMasked(string name) =>
        machine.Files.TryGetValue(SimMachine.UnitFolder + name, out var file) && file.Link == "/dev/null";

    /// <summary>What a masked unit answers, or null when the unit is not masked or the verb does not care.</summary>
    private Result? Masked(string verb, string name)
    {
        if (!IsMasked(name)) return null;
        return verb switch
        {
            "start" or "restart" or "try-restart" or "reload" => Fail($"Failed to {verb} {name}: Unit {name} is masked."),
            "enable" or "reenable" => Fail($"Failed to {verb} unit: Unit file {SimMachine.UnitFolder}{name} is masked."),
            "is-enabled" => new Result("masked\n", 1),
            "status" => new Result($"○ {name}\n     Loaded: masked (Reason: Unit {name} is masked.)\n     Active: "
                + (machine.Units.GetValueOrDefault(name) is { Active: true } ? "active (running)\n" : "inactive (dead)\n"), 3),
            _ => null,
        };
    }

    /// <summary>
    /// "mask" links the unit's name to /dev/null, so that nothing can start it. As systemd does, it refuses when a unit
    /// file of that name already stands in /etc/systemd/system.
    /// </summary>
    private Result Mask(string verb, List<string> units, List<string> flags, List<string> args, string user)
    {
        if (units.Count == 0) return Fail("Too few arguments.");
        if (user != "root") return Fail($"Failed to {verb} unit files: Interactive authentication required.");
        var said = new StringBuilder();
        foreach (var name in units.Select(WithSuffix))
        {
            var path = SimMachine.UnitFolder + name;
            if (verb == "unmask")
            {
                if (IsMasked(name) && machine.Files.Remove(path)) said.Append($"Removed \"{path}\".\n");
                continue;
            }
            if (IsMasked(name)) continue;
            if (name is "ssh.service" or "sshd.service") return Fail($"Failed to mask unit: the simulated server keeps SSH running, so that you are not locked out.");
            if (machine.Files.ContainsKey(path)) return Fail($"Failed to mask unit: File '{path}' already exists.");
            if (flags.Contains("--now") && machine.Units.ContainsKey(name) && OneUnit(["stop", name], flags, args, user) is { Code: not 0 } running) return running;
            machine.Put(path, "", "root", "root", "777");
            machine.Files[path].Link = "/dev/null";
            said.Append($"Created symlink {path} → /dev/null.\n");
        }
        if (verb == "unmask") machine.ReloadUnits();
        return new Result("", 0, said.ToString());
    }

    /// <summary>The SSH server, which runs on every machine and is what the learner is connected through.</summary>
    private Result? SshUnit(string verb, string given, string user)
    {
        if (given is not ("ssh" or "ssh.service" or "sshd" or "sshd.service")) return null;
        if (verb is "start" or "stop" or "restart" or "enable" or "disable" && user != "root")
            return Fail($"Failed to {verb} ssh.service: Interactive authentication required.");
        return verb switch
        {
            "start" or "restart" or "enable" => new Result(""),
            "stop" or "disable" => Fail($"Failed to {verb} ssh.service: the simulated server keeps SSH running, so that you are not locked out."),
            "is-active" => new Result("active\n"),
            "is-enabled" => new Result("enabled\n"),
            "status" => new Result("● ssh.service - OpenBSD Secure Shell server\n     Loaded: loaded (/usr/lib/systemd/system/ssh.service; enabled; preset: enabled)\n"
                + "     Active: active (running)\n" + MainProcessNumber(812, "sshd")),
            _ => null,
        };
    }

    private static string MainProcessNumber(int pid, string name) => $"   Main PID: {pid} ({name})\n";

    /// <summary>Every service and timer on the machine, with the state each is in.</summary>
    private List<ListedUnit> AllUnits()
    {
        var list = new List<ListedUnit> { new("ssh.service", "active", "running", "enabled", "OpenBSD Secure Shell server") };
        if (UsesDocker) list.Add(new("docker.service", DockerIsDown ? "inactive" : "active", DockerIsDown ? "dead" : "running", DockerIsDisabled ? "disabled" : "enabled", "Docker Application Container Engine"));
        if (machine.Files.ContainsKey(LabService.UnitPath))
            list.Add(new(LabService.Unit + ".service", machine.Active ? "active" : machine.Failed ? "failed" : "inactive",
                machine.Active ? "running" : machine.Failed ? "failed" : "dead", machine.Enabled ? "enabled" : "disabled", "Veyra inventory API"));
        if (machine.Files.ContainsKey(BackupJob.TimerPath))
        {
            list.Add(new(BackupJob.Name + ".service", machine.BackupFailed ? "failed" : "inactive", machine.BackupFailed ? "failed" : "dead", "static", "Nightly data backup"));
            list.Add(new(BackupJob.Name + ".timer", machine.TimerActive ? "active" : "inactive", machine.TimerActive ? "waiting" : "dead",
                machine.TimerEnabled ? "enabled" : "disabled", "Run the data backup every night"));
        }
        foreach (var (name, unit) in machine.Units)
            list.Add(new(name, unit.Active ? "active" : unit.Failed ? "failed" : "inactive",
                unit.Active ? name.EndsWith(".timer", StringComparison.Ordinal) ? "waiting" : "running" : unit.Failed ? "failed" : "dead",
                unit.Enabled ? "enabled" : SimMachine.Setting(unit, "WantedBy") is null ? "static" : "disabled",
                SimMachine.Setting(unit, "Description") ?? name));
        return [.. list.OrderBy(u => u.Name, StringComparer.Ordinal)];
    }

    private const string UnitLegend = "\nLegend: LOAD   → Reflects whether the unit definition was properly loaded.\n"
        + "        ACTIVE → The high-level unit activation state, i.e. generalization of SUB.\n"
        + "        SUB    → The low-level unit activation state, values depend on unit type.\n";

    /// <summary>The states named with --state, as in "--state=active,failed".</summary>
    private static string[] StatesAsked(List<string> args)
    {
        var at = args.IndexOf("--state");
        var given = args.FirstOrDefault(a => a.StartsWith("--state=", StringComparison.Ordinal))?["--state=".Length..]
            ?? (at >= 0 && at + 1 < args.Count ? args[at + 1] : "");
        return given.Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// "systemctl show" for the properties that say what state a unit is in: -p NAME, --property=NAME, and --value. Null
    /// when something else is asked for, which the unit's own part answers.
    /// </summary>
    private Result? ShowState(List<string> args)
    {
        var asked = new List<string>();
        var units = new List<string>();
        for (var i = args.IndexOf("show") + 1; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-p" or "--property" && i + 1 < args.Count) asked.AddRange(args[++i].Split(','));
            else if (a.StartsWith("--property=", StringComparison.Ordinal)) asked.AddRange(a["--property=".Length..].Split(','));
            else if (a.StartsWith("-p", StringComparison.Ordinal) && a.Length > 2) asked.AddRange(a[2..].Split(','));
            else if (!a.StartsWith('-')) units.Add(a);
        }
        string[] known = ["Id", "Description", "LoadState", "ActiveState", "SubState", "UnitFileState"];
        const string Changed = "NeedDaemonReload";
        if (units is not [var given] || asked.Any(p => p != Changed && !known.Contains(p))) return null;
        var name = WithSuffix(given == "sshd" ? "ssh" : given);
        var unit = AllUnits().FirstOrDefault(u => u.Name == name);
        var value = args.Contains("--value");
        var lines = (asked.Count > 0 ? asked : [.. known]).Select(property =>
        {
            var held = property switch
            {
                "Id" => name,
                "Description" => unit?.Description ?? name,
                "LoadState" => unit is null ? "not-found" : "loaded",
                "ActiveState" => unit?.Active ?? "inactive",
                "SubState" => unit?.Sub ?? "dead",
                // Edited on disk since systemd last read it.
                Changed => TimerChangedOnDisk(["status", name]).Length + ChangedOnDisk(["status", name]).Length > 0 ? "yes" : "no",
                _ => unit?.Enabled ?? "",
            };
            return value ? held : $"{property}={held}";
        });
        return new Result(Join(lines));
    }

    private Result ListUnits(bool failedOnly, List<string> flags, List<string> patterns, string[] states)
    {
        var all = flags.Contains("--all") || flags.Contains("-a");
        var wanted = patterns.Select(p => new Regex(@"\A" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + @"(\.service)?\z")).ToList();
        var units = AllUnits().Where(u => failedOnly ? u.Active == "failed"
                : states.Length > 0 ? states.Contains(u.Active) || states.Contains(u.Sub)
                : all || u.Active != "inactive")
            .Where(u => wanted.Count == 0 || wanted.Any(w => w.IsMatch(u.Name))).ToList();
        var width = units.Select(u => u.Name.Length).Append(4).Max();
        var text = new StringBuilder($"  {"UNIT".PadRight(width)} LOAD   ACTIVE SUB     DESCRIPTION\n");
        foreach (var u in units)
            text.Append($"{(u.Active == "failed" ? "●" : " ")} {u.Name.PadRight(width)} loaded {u.Active,-6} {u.Sub,-7} {u.Description}\n");
        if (flags.Contains("--no-legend"))
            return new Result(string.Concat(text.ToString().Split('\n').Skip(1).Where(l => l.Length > 0).Select(l => l + "\n")));
        if (units.Count > 0) text.Append(UnitLegend);
        text.Append($"\n{units.Count} loaded units listed.");
        if (!all) text.Append(" Pass --all to see loaded but inactive units, too.");
        text.Append("\nTo show all installed unit files use 'systemctl list-unit-files'.\n");
        return new Result(text.ToString());
    }

    private Result ListTimers(List<string> flags)
    {
        var all = flags.Contains("--all") || flags.Contains("-a");
        var timers = machine.Units.Where(u => u.Key.EndsWith(".timer", StringComparison.Ordinal))
            .Select(u => (Name: u.Key, u.Value.Active, When: SimMachine.Setting(u.Value, "OnCalendar") ?? ""))
            .ToList();
        if (machine.Files.ContainsKey(BackupJob.TimerPath))
            timers.Add((BackupJob.Name + ".timer", machine.TimerActive, machine.BackupTimer.Contains("*-*-01 ") || machine.BackupTimer.Contains("=monthly") ? "monthly" : "daily"));
        var rows = timers.Where(t => all || t.Active).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        if (rows.Count == 0) return new Result("0 timers listed.\n" + (all ? "" : "Pass --all to see loaded but inactive timers, too.\n"));

        string Next(string when) => when == "monthly"
            ? Stamp(new DateTime(machine.Now.Year, machine.Now.Month, 1).AddMonths(1).AddHours(2), "ddd yyyy-MM-dd HH:mm:ss")
            : when == "daily" || when.StartsWith("*-*-* 0", StringComparison.Ordinal)
                ? Stamp(machine.Now.Date.AddDays(1).AddHours(2), "ddd yyyy-MM-dd HH:mm:ss")
                : Stamp(machine.Now.AddMinutes(1), "ddd yyyy-MM-dd HH:mm:ss");
        var width = rows.Max(t => t.Name.Length);
        var text = new StringBuilder($"{"NEXT",-24} {"UNIT".PadRight(width)} ACTIVATES\n");
        foreach (var t in rows)
            text.Append($"{(t.Active ? Next(t.When) : "-"),-24} {t.Name.PadRight(width)} {t.Name[..^".timer".Length]}.service\n");
        return new Result(text.Append($"\n{rows.Count} timers listed.\n").ToString());
    }

    /// <summary>"systemctl revert": throws away the drop-in files that change a unit.</summary>
    private Result Revert(List<string> units, string user)
    {
        if (units.Count == 0) return Fail("Too few arguments.");
        if (user != "root") return Fail("Failed to revert unit files: Interactive authentication required.");
        var text = new StringBuilder();
        foreach (var unit in units)
        {
            var folder = SimMachine.UnitFolder + WithSuffix(unit) + ".d";
            lock (machine.Gate)
                foreach (var path in machine.Files.Keys.Where(k => k == folder || k.StartsWith(folder + "/", StringComparison.Ordinal))
                    .OrderByDescending(k => k.Length).ToList())
                {
                    machine.Files.Remove(path);
                    text.Append($"Removed \"{path}\".\n");
                }
        }
        return new Result("", 0, text.ToString());
    }

    private Result ListUnitFiles()
    {
        var units = AllUnits();
        var width = units.Select(u => u.Name.Length).Append(9).Max();
        return new Result($"{"UNIT FILE".PadRight(width)} STATE    PRESET\n"
            + Join(units.Select(u => $"{u.Name.PadRight(width)} {u.Enabled,-8} enabled")) + $"\n{units.Count} unit files listed.\n");
    }

    /// <summary>"systemctl status" with no unit: how the machine as a whole is doing.</summary>
    private Result SystemStatus()
    {
        var units = AllUnits();
        var failed = units.Count(u => u.Active == "failed");
        return new Result($"● {machine.Name}\n    State: {(failed == 0 ? "running" : "degraded")}\n    Units: {units.Count} loaded\n     Jobs: 0 queued\n   Failed: {failed} units\n");
    }

    /// <summary>systemctl for the lab service, and daemon-reload.</summary>
    private Result LabUnit(List<string> operands, List<string> flags, List<string> args, string user)
    {
        var verb = operands[0];
        if (verb == "daemon-reload") return user == "root" ? new Result("") : Fail("Reload daemon failed: Interactive authentication required.");
        var property = args.IndexOf("-p");
        var names = operands.Skip(1).Where(o => property < 0 || o != args[property + 1]).ToList();
        if (names.Count == 0) return Fail("Too few arguments.");
        var name = names[0].EndsWith(".service") ? names[0][..^8] : names[0];
        if (name != LabService.Unit || !machine.Files.ContainsKey(LabService.UnitPath))
            return verb switch
            {
                "is-active" => new Result("inactive\n", 4),
                "is-enabled" => new Result("not-found\n", 4),
                "cat" => Fail($"No files found for {WithSuffix(name)}."),
                _ => Fail($"Unit {WithSuffix(name)} could not be found.", 4),
            };

        if (verb is "start" or "stop" or "restart" or "enable" or "disable" && user != "root")
            return Fail($"Failed to {verb} {name}.service: Interactive authentication required.");
        switch (verb)
        {
            case "start":
                if (machine.Active) return new Result("");
                machine.Start();
                return machine.StartError is { } refused ? Fail(refused, 5) : new Result("");
            case "restart":
                machine.Start();
                return machine.StartError is { } error ? Fail(error.Replace("to start", "to restart"), 5) : new Result("");
            case "stop": machine.Stop(); return new Result("");
            case "enable" or "disable":
                machine.Enabled = verb == "enable";
                var message = machine.Enabled
                    ? $"Created symlink /etc/systemd/system/multi-user.target.wants/{name}.service → {LabService.UnitPath}.\n"
                    : $"Removed \"/etc/systemd/system/multi-user.target.wants/{name}.service\".\n";
                if (flags.Contains("--now")) { if (machine.Enabled) machine.Start(); else machine.Stop(); }
                return new Result(message);
            case "is-active":
                var state = machine.Active ? "active" : machine.Failed ? "failed" : "inactive";
                return new Result(state + "\n", machine.Active ? 0 : 3);
            case "is-enabled": return new Result(machine.Enabled ? "enabled\n" : "disabled\n", machine.Enabled ? 0 : 1);
            case "cat": return new Result($"# {LabService.UnitPath}\n{machine.Files[LabService.UnitPath].Content}"
                + string.Concat(machine.DropIns().Select(p => $"\n# {p}\n{machine.Files[p].Content}")));
            case "show" when property >= 0:
                var unitUser = machine.ServiceSettings().GetValueOrDefault("User", "");
                return new Result(args.Contains("--value") ? unitUser + "\n" : $"User={unitUser}\n");
            case "status":
                var text = new StringBuilder();
                text.Append($"{(machine.Active ? "●" : machine.Failed ? "×" : "○")} {name}.service - Veyra inventory API\n");
                text.Append($"     Loaded: loaded ({LabService.UnitPath}; {(machine.Enabled ? "enabled" : "disabled")}; preset: enabled)\n");
                foreach (var dropIn in machine.DropIns()) text.Append($"    Drop-In: {dropIn}\n");
                text.Append($"     Active: {(machine.Active ? "active (running)" : machine.Failed ? $"failed (Result: {machine.FailureResult()})" : "inactive (dead)")}\n");
                text.Append(MainProcess(name + ".service"));
                text.Append('\n').Append(Join(UnitLines(name).TakeLast(6)));
                return new Result(text.ToString(), machine.Active ? 0 : 3);
            default: return Fail($"Unknown command verb {verb}.");
        }
    }
}
