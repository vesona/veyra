using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// The rhcsa_cover_* tasks on the simulated server, and starting it in the rescue target by hand. The screens follow a real Rocky Linux 10.3.
public sealed partial class SimMachine
{
    private const string ConsoleFile = "/var/lib/veyralab/console";

    /// <summary>The learner sits at the server's own screen, so a restart shows them the boot menu.</summary>
    internal bool AtConsole => Files.ContainsKey(ConsoleFile);

    /// <summary>In the shell of the rescue or emergency target. The stage is "rescue" and the target's name.</summary>
    internal bool InRescue => BootStage.StartsWith("rescue ", StringComparison.Ordinal);

    internal bool IsTargetActive(string name) => InRescue ? BootStage.EndsWith(" " + name, StringComparison.Ordinal) : name == DefaultTargetName;

    // A repair target that was saved as the default, or on the kernel's saved line, is where every start ends.
    private string? SavedRescue()
    {
        var named = KernelArgs().Split(' ').FirstOrDefault(w => w.StartsWith("systemd.unit=", StringComparison.Ordinal))?["systemd.unit=".Length..] ?? DefaultTargetName;
        return named is "rescue.target" or "emergency.target" ? named : null;
    }

    internal void StopAtRescue(string target)
    {
        SetBootStage("rescue-ask " + target);
        StartUnit("systemd-journald.service");
    }

    /// <summary>What "systemctl isolate" does on the way down: everything the rescue target does not need is stopped.</summary>
    internal void IsolateRescue(string target)
    {
        foreach (var unit in UnitNamesOnDisk().Where(IsUnitActive).ToList()) StopUnit(unit);
        StopAtRescue(target);
    }

    /// <summary>Goes on from the repair shell to a target. Where that is a repair target too, the server asks for the password again.</summary>
    internal void LeaveRescue(string target)
    {
        SetBootStage("");
        if (target is "rescue.target" or "emergency.target") StopAtRescue(target);
        else StartServices();
    }

    private bool ApplyCoverTask(StepSpec step)
    {
        string A(string name) => step.Args.GetValueOrDefault(name) ?? "";
        switch (step.Op)
        {
            case "rhcsa_cover_console":
                SetPassword("root", A("password"));
                Put(ConsoleFile, "");
                return true;
            case "rhcsa_cover_job":
                Put(ProgramFolder + A("name"), RhcsaCatalog.JobScript(A("name")), mode: "755");
                Put($"{UnitFolder}{A("name")}.service", RhcsaCatalog.JobUnit(A("name")));
                return true;
            case "rhcsa_cover_file":
                Put(A("path"), A("text").Replace('+', ' ') + "\n", A("owner"), A("group"), A("mode"));
                return true;
            case "rhcsa_cover_journal":
                MakeFolder("/var/log/journal", "root", "systemd-journal", "2755");
                DecideJournal();
                var yesterday = RhcsaCatalog.JournalErrors(step.Args).SelectMany(e =>
                {
                    var at = Now.Date.AddDays(-1) + TimeSpan.Parse(e.At, System.Globalization.CultureInfo.InvariantCulture);
                    return new[] { (at, 6, "starting a run"), (at, 3, $"the run failed with error {e.Code}") };
                });
                NoteEarlier(A("name"), [.. yesterday]);
                Note(A("name"), "starting a run");
                Note(A("name"), $"the run failed with error {A("last")}", 3);
                return true;
            case "rhcsa_cover_power_off_plan":
                PlanShutdown(Now.AddMinutes(300), "poweroff", "");
                return true;
            case "rhcsa_cover_info": return true;
            case "rhcsa_cover_peer_account":
                Peers[PeerName].AddNetworkUser(A("user"));
                return true;
            default: return false;
        }
    }

    internal const string PlannedShutdownFile = "/run/systemd/shutdown/scheduled";

    /// <summary>Plans a restart or power-off, which systemd keeps in a file under /run. The time is the server's own.</summary>
    internal void PlanShutdown(DateTime at, string mode, string message)
    {
        var utc = at - AheadOfUtc;
        var microseconds = (utc - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;
        Put(PlannedShutdownFile, $"USEC={microseconds}\nWARN_WALL=1\nMODE={mode}\n" + (message.Length > 0 ? $"WALL_MESSAGE={message.Replace(" ", "\\x20", StringComparison.Ordinal)}\n" : ""));
    }

    private bool? CoverHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string name) => args.GetValueOrDefault(name) ?? "";
        switch (type)
        {
            case "rhcsa_cover_rescue_list":
                var listed = (Files.GetValueOrDefault(A("path"))?.Content ?? "").Split('\n')
                    .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).SkipWhile(w => w == "●").ToArray())
                    .Where(w => w is [_, "loaded", "active", ..]).Select(w => w[0]).ToList();
                return listed.Contains("rescue.target") && !listed.Contains("multi-user.target") && !listed.Contains("graphical.target");
            case "rhcsa_cover_rescue_start":
                return Journal.Exists(l => l.Contains(CommandLine, StringComparison.Ordinal)
                    && l.Split(' ').Intersect(["systemd.unit=rescue.target", "rescue", "single", "s", "S", "1"]).Any());
            case "rhcsa_cover_script":
                return Runnable(A("path")) && RunAs($"{A("path")} {string.Join(' ', A("args").Split('+').Select(w => w.Contains('%') ? $"'{w.Replace('%', ' ')}'" : w))}", Learner) is { Code: 0 } said
                    && said.Output.TrimEnd('\n') == A("says").Replace('+', ' ').Replace('%', ' ').Replace(',', '\n');
            case "rhcsa_cover_first_line":
                return Regex.IsMatch(Text(A("path")).Split('\n')[0], "^#! */(usr/)?bin/(env +)?(ba)?sh( |$)");
            case "rhcsa_cover_sshd":
                return IsUnitActive("sshd.service") && (Sshd(A("setting"), Learner, "yes") == A("value")
                    || (A("setting"), A("value")) == ("passwordauthentication", "no") && Sshd("authenticationmethods", Learner, "any") == "publickey");
            case "rhcsa_cover_answer":
                return Files.TryGetValue(A("path"), out var answer) && answer.Content.Trim() == A("text");
            case "rhcsa_cover_restart_plan":
                return Text(A("path")).Split('\n').Any(l => l.StartsWith("Reboot scheduled for ", StringComparison.Ordinal) && l.Contains($" {A("time")}:00 ", StringComparison.Ordinal));
            case "rhcsa_cover_info_page":
                return Text(A("path")).Split('\n').Take(3).Any(l => l.Contains($"Node: {A("name")} invocation", StringComparison.Ordinal))
                    && (!args.ContainsKey("has") || Text(A("path")).Contains(A("has").Replace('+', ' '), StringComparison.Ordinal));
            case "rhcsa_cover_one_of":
                // "--sort size" and "--sort=size" are the same option.
                return A("texts").Split(',').Contains(string.Join('=', Text(A("path")).Split((char[])[' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries)));
            case "rhcsa_cover_peer_no_password":
                // A password that is only locked would come back with one command.
                return Peers[PeerName].TextLines("/etc/shadow").Select(l => l.Split(':')).Any(f => f[0] == A("user") && Regex.IsMatch(f[1], "^[!*]+$"));
            case "rhcsa_cover_mode":
                return Files.TryGetValue(A("path"), out var file) && file.Owner == A("owner") && file.Group == A("group") && Convert.ToString(file.Mode, 8) == A("mode")
                    && (!args.ContainsKey("reach") || RunAs("test -r " + A("path"), A("owner")).Code == 0);
            default: return null;
        }
    }
}

public sealed partial class SimCommands
{
    /// <summary>The first shell of the rescue target, which "exit" ends by going on with the start.</summary>
    internal bool AtRescueShell => _logins.Count == 0 && machine.InRescue;

    private const string AskRoot = "Give root password for maintenance\n(or press Control-D to continue): \n";

    private static string Welcome(string target) =>
        $"You are in {target[..^".target".Length]} mode. After logging in, type \"journalctl -xb\" to view\nsystem logs, \"systemctl reboot\" to reboot, or \"exit\"\nto continue bootup.\n"
        + (target == "emergency.target" ? "(On a real server / is read-only here until you run mount -o remount,rw /.)\n" : "")
        + "(Here, type ctrl-d for Control-D, or reset to go back to the boot menu.)\n" + AskRoot;

    // The boot menu's line named a target for this one start. systemd goes to the rescue target when it does not know the name.
    private Result StartInto(string target, string words)
    {
        var started = Restarted("... starting Linux ...\n", BootLab.Targets.Contains(target) ? target : "rescue.target");
        machine.Files["/proc/cmdline"].Content = $"{machine.Files["/proc/cmdline"].Content.TrimEnd()} {words}\n";
        var at = machine.Journal.FindLastIndex(l => l.Contains(SimMachine.CommandLine, StringComparison.Ordinal));
        machine.Journal[at] += " " + words;
        return started;
    }

    private Result RescuePassword(string typed)
    {
        if (typed.Trim() == "reset")
        {
            machine.SetBootStage("grub");
            return new Result(GrubMenu());
        }
        if (typed.Trim().Equals("ctrl-d", StringComparison.OrdinalIgnoreCase) || typed.Trim().Equals("Ctrl+D", StringComparison.OrdinalIgnoreCase)) return LeaveRescue(machine.DefaultTargetName);
        if (!machine.PasswordMatches("root", typed)) return new Result("Login incorrect\n\n" + AskRoot);
        machine.SetBootStage("rescue " + machine.BootStage.Split(' ')[1]);
        Cwd = Home;
        return new Result("");
    }

    private Result LeaveRescue(string target)
    {
        machine.LeaveRescue(target);
        Cwd = Home;
        return new Result(BootMessage() is { Length: > 0 } stopped ? stopped : $"... {machine.Name} goes on starting ...\nYou are logged in as {SimMachine.Learner}.\n");
    }

    /// <summary>Going to a repair target and back with systemctl. Null leaves the line to the other verbs.</summary>
    private Result? RescueVerb(List<string> words, string user)
    {
        var target = words switch
        {
            ["rescue"] or ["isolate", "rescue" or "rescue.target"] => "rescue.target",
            ["emergency"] or ["isolate", "emergency" or "emergency.target"] => "emergency.target",
            ["default"] => machine.DefaultTargetName,
            ["isolate", var named] => named.Contains('.') ? named == "default.target" ? machine.DefaultTargetName : named : named + ".target",
            _ => "",
        };
        if (words is ["is-active", var asked] && asked.EndsWith(".target", StringComparison.Ordinal))
            return machine.IsOtherUnitActive(asked) ? new Result("active\n") : new Result("inactive\n", 3);
        if (user != "root" || target.Length == 0) return null;
        if (machine.InRescue && BootLab.Targets.Contains(target)) return LeaveRescue(target);
        if (!machine.AtConsole || target is not ("rescue.target" or "emergency.target")) return null;
        LeaveAll();
        machine.IsolateRescue(target);
        return new Result(Welcome(target));
    }

    // The shell of a repair target is a service of its own.
    private (string Unit, string Description)? RescueShell() => !machine.InRescue ? null
        : machine.IsTargetActive("emergency.target") ? ("emergency.service", "Emergency Shell") : ("rescue.service", "Rescue Shell");
}
