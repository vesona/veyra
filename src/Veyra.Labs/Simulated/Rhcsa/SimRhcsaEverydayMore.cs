using System.Globalization;
using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>More everyday commands: the folder stack, eval, tracing scripts, and what a learner asks a running system.</summary>
public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaMoreNames = ["dirs", "eval", "last", "nproc", "popd", "pushd", "shutdown", "sysctl", "yes"];

    private readonly Stack<string> _folders = new();
    private Result? RhcsaMore(string command, List<string> args, string stdin, string user) => command switch
    {
        "pushd" => PushDirectory(args, user),
        "popd" => PopDirectory(user),
        "dirs" => new Result(Stack()),
        "eval" => Interpret(string.Join(' ', args), user, stdin),
        "bash" or "sh" when args is [var option and ("-x" or "-n" or "-v"), var file, .. var rest] => RunScriptFile(command, file, rest, stdin, user, $"set {option}; "),
        "help" when args is [var builtin] && RhcsaManualPages.Entry("builtin/" + builtin) is { } text => new Result(text.TrimEnd('\n') + "\n"),
        "nproc" => new Result("2\n"),
        // It never ends by itself. Whatever reads it here takes no more than this.
        "yes" => new Result(string.Concat(Enumerable.Repeat((args.Count > 0 ? string.Join(' ', args) : "y") + "\n", 5000))),
        "last" => new Result(LastLogins()),
        "sysctl" => Sysctl(args, user),
        "shutdown" => Scheduled(args, user),
        "systemctl" when args.Contains("show") => UnitProperties(args),
        "systemctl" when args.Contains("daemon-reload") && user == "root" => ReadFstabAgain(),
        "systemctl" when args.Contains("list-units") && (args.Contains("--type=target") || args.Contains("target")) => TargetList(),
        _ => null,
    };

    // daemon-reload itself is answered further down; on the way there systemd reads /etc/fstab again.
    private Result? ReadFstabAgain()
    {
        machine.SystemdReadFstab();
        machine.ReadUnitsAgain();
        return null;
    }

    // The folder stack as bash prints it: the folder you are in first, with ~ for home.
    private string Stack()
    {
        var home = HomeOf(User);
        string Short(string folder) => folder == home ? "~" : folder.StartsWith(home + "/", StringComparison.Ordinal) ? "~" + folder[home.Length..] : folder;
        return string.Join(' ', _folders.Prepend(Cwd).Select(Short)) + "\n";
    }

    private Result PushDirectory(List<string> args, string user)
    {
        if (args.Count == 0 && _folders.Count == 0) return Fail("bash: pushd: no other directory");
        var from = Cwd;
        var moved = Execute(["cd", args.Count > 0 ? args[0] : _folders.Pop()], "", user);
        if (moved.Code != 0) return moved with { Error = moved.Error.Replace("bash: cd:", "bash: pushd:") };
        _folders.Push(from);
        return new Result(Stack());
    }

    private Result PopDirectory(string user)
    {
        if (_folders.Count == 0) return Fail("bash: popd: directory stack empty");
        var moved = Execute(["cd", _folders.Pop()], "", user);
        return moved.Code != 0 ? moved : new Result(Stack());
    }

    private string LastLogins()
    {
        var booted = machine.Now.AddMinutes(-machine.Now.Minute % 20).ToString("ddd MMM d HH:mm", CultureInfo.InvariantCulture);
        return $"student  pts/0        10.0.2.2         {booted}   still logged in\n"
            + $"reboot   system boot  6.12.0-124.el10. {booted}   still running\n\nwtmp begins {booted}:00 {machine.Now.Year}\n";
    }

    // "sysctl name", "-n", "-a" and "-w name=value". A change lasts until the next restart.
    private Result Sysctl(List<string> args, string user)
    {
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["kernel.hostname"] = machine.Name,
            ["net.ipv4.ip_forward"] = "0",
            ["vm.swappiness"] = machine.Files.GetValueOrDefault("/etc/tuned/active_profile")?.Content.Trim() switch { "virtual-guest" => "30", "throughput-performance" => "10", _ => "60" },
        };
        foreach (var set in machine.Files.Where(f => f.Key.StartsWith("/run/sysctl/", StringComparison.Ordinal)))
            values[set.Key["/run/sysctl/".Length..]] = set.Value.Content.Trim();

        var terse = args.Contains("-n");
        string Line(string name) => terse ? values[name] + "\n" : $"{name} = {values[name]}\n";
        if (args is ["-a"]) return new Result(string.Concat(values.Keys.Select(Line)));
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var arg in args.Where(a => !a.StartsWith('-')))
        {
            var split = arg.IndexOf('=');
            var name = split < 0 ? arg : arg[..split];
            if (!values.ContainsKey(name)) errors.Append(CultureInfo.InvariantCulture, $"sysctl: cannot stat /proc/sys/{name.Replace('.', '/')}: No such file or directory\n");
            else if (split < 0) output.Append(Line(name));
            else if (user != "root") errors.Append(CultureInfo.InvariantCulture, $"sysctl: permission denied on key \"{name}\"\n");
            else
            {
                values[name] = arg[(split + 1)..];
                machine.Put("/run/sysctl/" + name, values[name] + "\n");
                output.Append(Line(name));
            }
        }
        if (args.Count == 0) return Fail("sysctl: no variables specified", 1);
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    // "shutdown +15", "--show" and "-c". "now" is left to the restart itself.
    private Result? Scheduled(List<string> args, string user)
    {
        if (args.Contains("--show")) return PlannedShutdown() is { } planned ? new Result("", 0, planned) : Fail("No scheduled shutdown.");
        if (args.Contains("-c"))
        {
            if (user != "root") return Fail("Failed to cancel scheduled shutdown: Interactive authentication required.");
            machine.Files.Remove(SimMachine.PlannedShutdownFile);
            return new Result("");
        }
        var when = args.FirstOrDefault(a => a.Length > 1 && (a[0] == '+' || a.Contains(':') && char.IsAsciiDigit(a[0])));
        if (when is null || when == "+0") return null;
        if (user != "root") return Fail("Failed to schedule shutdown: Interactive authentication required.");
        DateTime at;
        if (when[0] == '+' && int.TryParse(when.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)) at = machine.Now.AddMinutes(minutes);
        else if (TimeOnly.TryParse(when, CultureInfo.InvariantCulture, out var time)) at = machine.Now.Date.AddDays(time.ToTimeSpan() > machine.Now.TimeOfDay ? 0 : 1) + time.ToTimeSpan();
        else return Fail($"Failed to parse time specification: {when}");
        machine.PlanShutdown(at, args.Any(a => a is "-r" or "--reboot") ? "reboot" : args.Any(a => a is "-H" or "--halt") ? "halt" : "poweroff", string.Join(' ', args.Skip(args.IndexOf(when) + 1)));
        return new Result("", 0, PlannedShutdown() ?? "");
    }

    /// <summary>The planned restart or power-off as systemd tells it, or null when there is none.</summary>
    private string? PlannedShutdown()
    {
        if (!machine.Files.TryGetValue(SimMachine.PlannedShutdownFile, out var file)) return null;
        var plan = SimMachine.KeyValues(file.Content);
        if (!long.TryParse(plan.GetValueOrDefault("USEC"), NumberStyles.None, CultureInfo.InvariantCulture, out var microseconds)) return null;
        var at = DateTime.UnixEpoch.AddTicks(microseconds * TimeSpan.TicksPerMicrosecond) + machine.AheadOfUtc;
        var kind = plan.GetValueOrDefault("MODE") == "reboot" ? "Reboot" : "Shutdown";
        return string.Create(CultureInfo.InvariantCulture, $"{kind} scheduled for {at:ddd yyyy-MM-dd HH:mm:ss} {ZoneLabel()}, use 'shutdown -c' to cancel.\n");
    }

    // "systemctl show [-p NAME] [--value] UNIT": anyone may ask.
    private Result UnitProperties(List<string> args)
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
        if (units.Count == 0) return new Result("Version=257\nDefaultStandardOutput=journal\n");
        var name = units[0].Contains('.') ? units[0] : units[0] + ".service";
        var target = name.EndsWith(".target", StringComparison.Ordinal);
        var there = target ? BootLab.Targets.Contains(name) : machine.UnitFileOf(name) is not null;
        var active = target ? machine.IsTargetActive(name) : there && machine.IsUnitActive(name);
        var description = machine.Files.GetValueOrDefault(machine.UnitFileOf(name) ?? "")?.Content.Split('\n')
            .FirstOrDefault(l => l.StartsWith("Description=", StringComparison.Ordinal))?[12..] ?? name;
        var (state, sub) = target ? (active ? ("active", "active") : ("inactive", "dead")) : machine.UnitStateOf(name);
        var settings = machine.UnitSettingsOf(name);
        var end = machine.LastEnd(name);
        var service = name.EndsWith(".service", StringComparison.Ordinal);
        var known = new (string Name, string Value)[]
        {
            ("Id", name), ("Description", description), ("LoadState", machine.IsUnitMasked(name) ? "masked" : there ? "loaded" : "not-found"), ("ActiveState", state), ("SubState", sub),
            ("UnitFileState", !there || target ? "" : machine.UnitFileStateOf(name)), ("UnitFilePreset", !there || target ? "" : SimMachine.PresetOf(name)),
            ("FragmentPath", machine.UnitFileOf(name) ?? (target && there ? "/usr/lib/systemd/system/" + name : "")), ("DropInPaths", string.Join(' ', machine.DropInsOf(name))),
            ("NeedDaemonReload", machine.UnitChangedOnDisk(name) ? "yes" : "no"), ("Result", end?.Result ?? "success"),
            ("ExecMainStatus", end is null || active ? "0" : end.Status.Split('/')[0]), ("NRestarts", "0"),
            ("AllowIsolate", name is "rescue.target" or "emergency.target" or "multi-user.target" or "graphical.target" ? "yes" : "no"),
        };
        if (service) known = [.. known, ("Type", settings.GetValueOrDefault("Type", "simple")), ("Restart", settings.GetValueOrDefault("Restart", "no")),
            ("User", settings.GetValueOrDefault("User", "")), ("Group", settings.GetValueOrDefault("Group", "")), ("Nice", settings.GetValueOrDefault("Nice", "0"))];
        known = [.. known, ("WantedBy", string.Join(' ', Wants(name).Select(w => w[SimMachine.UnitFolder.Length..w.IndexOf(".wants/", StringComparison.Ordinal)])))];
        var pid = !active || target ? 0 : RockyProcesses().FirstOrDefault(p => p.Unit == name || p.Name + ".service" == name)?.Pid
            ?? (name == "httpd.service" ? 1300 : 900 + name.Aggregate(0, (hash, c) => (hash * 31 + c) % 900));
        known = [.. known, ("MainPID", pid.ToString(CultureInfo.InvariantCulture))];
        var value = args.Contains("--value");
        var shown = asked.Count == 0 ? known : [.. asked.SelectMany(p => known.Where(k => k.Name == p))];
        return new Result(string.Concat(shown.Select(p => (value ? p.Value : $"{p.Name}={p.Value}") + "\n")));
    }

    private Result TargetList()
    {
        if (machine.InRescue) return new Result(RescueTargets());
        var targets = new List<(string Name, string Description)>
        {
            ("basic.target", "Basic System"), ("getty.target", "Login Prompts"), ("local-fs.target", "Local File Systems"),
            ("multi-user.target", "Multi-User System"), ("network.target", "Network"), ("sysinit.target", "System Initialization"), ("timers.target", "Timer Units"),
        };
        if (machine.DefaultTargetName == "graphical.target") targets.Insert(1, ("graphical.target", "Graphical Interface"));
        return new Result("  UNIT              LOAD   ACTIVE SUB    DESCRIPTION\n"
            + string.Concat(targets.Select(t => $"  {t.Name,-17} loaded active active {t.Description}\n")));
    }
}
