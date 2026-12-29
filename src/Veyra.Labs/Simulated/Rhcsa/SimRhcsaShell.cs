using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The shell of the practice server: who is logged in (student, root, or a user on another machine), restarting, and
/// systemctl. Each area adds its commands in its own file.
/// </summary>
public sealed partial class SimCommands
{
    // The logins under the one that is typing: "sudo -i", "su -" and ssh stack up, and exit goes back.
    private readonly Stack<(SimMachine Machine, string? User, string Cwd)> _logins = new();
    private string? _loginUser;

    /// <summary>Who is typing: the learner, unless they became somebody else.</summary>
    public string User => _loginUser ?? (machine.BootStage == "emergency" || machine.InRescue ? "root" : SimMachine.Learner);

    /// <summary>The machine the typing goes to, which is another one after ssh.</summary>
    public SimMachine Machine => machine;

    /// <summary>The home folder of who is typing.</summary>
    public string Home => machine.IsRhcsa ? machine.HomeDirOf(User) : User == "root" ? "/root" : $"/home/{User}";

    // A program that is waiting for its own lines, such as fdisk or a yes-or-no question. It gets every line until it ends.
    private Func<string, Result>? _program;

    /// <summary>What the waiting program shows where the shell prompt would be, or null when the shell is reading.</summary>
    public string? ProgramPrompt { get; private set; }

    internal void Wait(string prompt, Func<string, Result> program) => (ProgramPrompt, _program) = (prompt, program);

    internal void EndWait() => (ProgramPrompt, _program) = (null, null);

    /// <summary>Starts a session for another user, on this machine or on a peer. "exit" ends it.</summary>
    internal Result? Enter(SimMachine on, string user, string kind = "login")
    {
        PushShell();
        _logins.Push((machine, _loginUser, Cwd));
        machine = on;
        _loginUser = user;
        _masks.Remove(_logins.Count);
        Cwd = Home;
        return StartShell(user, kind);
    }

    /// <summary>Ends the innermost session. False when only the first one is left.</summary>
    public bool Leave()
    {
        if (_logins.Count == 0) return false;
        NoteLeaving();
        (machine, _loginUser, var cwd) = _logins.Pop();
        Cwd = cwd;
        PopShell();
        return true;
    }

    private void LeaveAll()
    {
        while (Leave()) { }
    }

    /// <summary>The practice server's own answer to a command. Null leaves it to the rest of the shell.</summary>
    private Result? Rhcsa(string command, List<string> args, string stdin, string user) =>
        LacksPackage(command) ? Fail($"bash: {command}: command not found", 127)
        : RhcsaHelp(command, args)
        ?? RhcsaMore(command, args, stdin, user)
        ?? RhcsaLogins(command, args, stdin, user)
        ?? Session(command, args, user)
        ?? RhcsaBoot(command, args, stdin, user)
        ?? RhcsaManuals(command, args, stdin, user)
        ?? RhcsaStorage(command, args, stdin, user)
        ?? RhcsaNetwork(command, args, stdin, user)
        ?? RhcsaAdmin(command, args, stdin, user)
        ?? RhcsaEveryday(command, args, stdin, user)
        ?? RhcsaGaps(command, args, user)
        ?? command switch
        {
            "systemctl" => RhcsaSystemctl(args, user),
            "uname" => Uname(args, SimMachine.Kernel, "#1 SMP PREEMPT_DYNAMIC Sat Nov 15 13:41:11 UTC 2025", "unknown"),
            _ when UbuntuOnlyNames.Contains(command) => Fail($"bash: {command}: command not found", 127),
            _ => null,
        };

    private Result? Session(string command, List<string> args, string user)
    {
        switch (command)
        {
            case "exit" or "logout" when Nesting == 0 && AtRescueShell: return LeaveRescue(machine.DefaultTargetName);
            case "exit" or "logout" when Nesting == 0 && _logins.Count > 0:
                Leave();
                return new Result("logout\n" + LeftNote());
            case "reboot" or "poweroff" or "shutdown" or "halt":
                return Restart(command, user);
            case "systemctl" when args is ["reboot"] or ["poweroff"]:
                return Restart(args[0], user);
            default: return null;
        }
    }

    private Result Restart(string command, string user)
    {
        // Somebody at the console may restart it without being root, which is how a lost root password is dealt with.
        if (user != "root" && !machine.Files.ContainsKey(SimMachine.RootLockedFile)) return Fail($"Failed to {command}: Interactive authentication required.");
        var host = machine.Name;
        machine.Reboot();
        LeaveAll();
        EndWait();
        if (machine.AtConsole && machine.BootStage.Length == 0) machine.SetBootStage("grub");
        var said = new StringBuilder(machine.AtConsole ? "" : $"Connection to {host} closed by remote host.\n");
        if (command != "reboot") said.Append("A practice server cannot stay off, so it has started again.\n");
        said.Append($"... {host} is starting ...\n");
        if (machine.BootStage == "emergency")
        {
            said.Append("You are in emergency mode. After logging in, type \"journalctl -xb\" to view\nsystem logs, \"systemctl reboot\" to reboot.\n"
                + "You are on the console as root.\n");
        }
        else if (machine.BootStage.Length > 0) said.Append(BootMessage());
        else said.Append($"Reconnected. You are logged in as {SimMachine.Learner}.\n");
        return new Result(said.ToString());
    }

    // The links that make a unit start at boot.
    private List<string> Wants(string name) => [.. machine.Files.Keys.Where(p => p.StartsWith(SimMachine.UnitFolder, StringComparison.Ordinal) && p.EndsWith(".wants/" + name, StringComparison.Ordinal))];

    private Result RhcsaSystemctl(List<string> args, string user)
    {
        // "systemctl kill -s USR1 name", or --signal=USR1. Without one it is TERM.
        var signal = 15;
        if (args.Contains("kill"))
        {
            var at = args.FindIndex(a => a is "-s" or "--signal" || a.StartsWith("--signal=", StringComparison.Ordinal));
            if (at >= 0)
            {
                var joined = args[at].Contains('=');
                var given = joined ? args[at][(args[at].IndexOf('=') + 1)..] : args.ElementAtOrDefault(at + 1) ?? "";
                if (SignalNumber(given) is not { } named) return Fail($"Failed to parse signal string \"{given}\".");
                signal = named;
                args = [.. args[..at], .. args[Math.Min(args.Count, at + (joined ? 1 : 2))..]];
            }
        }
        // "--state failed" and "--state=failed" ask the same as "--failed".
        var failedOnly = args.Contains("--failed") || args.Contains("--state=failed") || args.IndexOf("--state") is var state and >= 0 && args.ElementAtOrDefault(state + 1) == "failed";
        var words = args.Where((a, i) => !a.StartsWith('-') && (i == 0 || args[i - 1] != "--state")).ToList();
        if (failedOnly && (words.Count == 0 || words[0] == "list-units")) return FailedUnits();
        if (words.Count == 0 || words[0] is "list-units" or "list-unit-files")
        {
            var files = words.Count > 0 && words[0] == "list-unit-files";
            var lines = new StringBuilder(files ? "UNIT FILE                      STATE\n" : "UNIT                           LOAD   ACTIVE SUB     DESCRIPTION\n");
            if (!files && machine.InRescue) lines.Append(RescueServices());
            foreach (var each in machine.UnitNamesOnDisk())
                if (files) lines.Append($"{each,-30} {(machine.IsUnitMasked(each) ? "masked" : machine.IsUnitEnabled(each) ? "enabled" : "disabled")}\n");
                else if (machine.IsUnitActive(each)) lines.Append($"{each,-30} loaded active running {Description(each)}\n");
            return new Result(lines.ToString());
        }
        var verb = words[0];
        if (verb == "reset-failed" && words.Count == 1)
        {
            if (user != "root") return Fail("Failed to reset failed state: Interactive authentication required.");
            foreach (var each in machine.UnitNamesOnDisk()) machine.ForgetFailure(each);
            return new Result("");
        }
        if (verb == "daemon-reload") return user == "root" ? new Result("") : Fail("Failed to reload daemon: Interactive authentication required.");
        if (RescueVerb(words, user) is { } switched) return switched;
        if (verb is "get-default" or "set-default" or "isolate" or "default") return TargetVerb(words, user);
        if (verb == "status" && words.Count == 2 && int.TryParse(words[1], out var pid)) return RhcsaStatusOfProcess(pid, user);
        var names = words.Skip(1).Select(WithSuffix).ToList();
        if (names.Count == 0) return Fail("Too few arguments.");
        if (verb is not ("status" or "is-active" or "is-enabled" or "is-failed" or "cat") && user != "root")
            return Fail($"Failed to {verb} {names[0]}: Interactive authentication required.");
        var now = args.Contains("--now");
        var said = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        var yes = false; // one good answer is enough when is-active or is-enabled is asked about several units
        foreach (var name in names)
        {
            var path = machine.UnitFileOf(name);
            if (path is null && verb is "start" or "restart" && machine.IsFstabUnit(name)) { machine.WatchFstabFolders(name); continue; }
            // Asked about a unit that does not exist, these two answer on standard output.
            if (path is null && (verb is "is-active" or "is-enabled"))
            {
                said.Append(verb == "is-active" ? "inactive\n" : "not-found\n");
                code = 4;
                continue;
            }
            if (path is null) { errors.Append($"Unit {name} could not be found.\n"); code = verb == "status" ? 4 : 5; continue; }
            var masked = machine.IsUnitMasked(name);
            switch (verb)
            {
                case "start" or "restart" or "reload-or-restart" or "try-restart" or "reload":
                    if (verb == "try-restart" && !machine.IsUnitActive(name)) break;
                    if (verb == "reload" && !machine.IsUnitActive(name)) { errors.Append($"{name} is not active, cannot reload.\n"); code = 1; break; }
                    if (verb is "restart" or "try-restart") machine.StopUnit(name);
                    if (machine.StartUnit(name) is { } why) { errors.Append(why + "\n"); code = 1; }
                    break;
                case "stop": machine.StopUnit(name); break;
                case "enable":
                    if (masked) { errors.Append($"Failed to enable unit: Unit file {SimMachine.UnitFolder}{name} is masked.\n"); code = 1; break; }
                    if (!machine.IsUnitEnabled(name))
                    {
                        machine.EnableUnit(name, true);
                        said.Append(string.Concat(Wants(name).Select(w => $"Created symlink '{w}' → '{path}'.\n")));
                    }
                    if (now && machine.StartUnit(name) is { } failed) { errors.Append(failed + "\n"); code = 1; }
                    break;
                case "disable":
                    said.Append(string.Concat(Wants(name).Select(w => $"Removed '{w}'.\n")));
                    machine.EnableUnit(name, false);
                    if (now) machine.StopUnit(name);
                    break;
                case "mask":
                    var folder = args.Contains("--runtime") ? SimMachine.RuntimeUnits : SimMachine.UnitFolder;
                    if (machine.Files.ContainsKey(SimMachine.UnitFolder + name) && !masked) { errors.Append($"Failed to mask unit: File '{SimMachine.UnitFolder}{name}' already exists.\n"); code = 1; break; }
                    if (now) machine.StopUnit(name);
                    machine.Put(folder + name, "", "root", "root", "777");
                    machine.Files[folder + name].Link = "/dev/null";
                    said.Append($"Created symlink '{folder}{name}' → '/dev/null'.\n");
                    break;
                case "unmask":
                    if (masked) { machine.Files.Remove(SimMachine.UnitFolder + name); machine.Files.Remove(SimMachine.RuntimeUnits + name); said.Append($"Removed '{SimMachine.UnitFolder}{name}'.\n"); }
                    break;
                case "is-active":
                    var active = machine.IsUnitActive(name);
                    said.Append(StateOf(name) + "\n");
                    yes |= active;
                    code = active ? 0 : 3;
                    break;
                case "is-failed":
                    said.Append(StateOf(name) + "\n");
                    code = machine.UnitFailure(name) is null ? 1 : 0;
                    break;
                case "reset-failed": machine.ForgetFailure(name); break;
                case "is-enabled":
                    var enabled = machine.IsUnitEnabled(name);
                    said.Append(masked ? "masked\n" : enabled ? "enabled\n" : "disabled\n");
                    yes |= enabled && !masked;
                    code = enabled && !masked ? 0 : 1;
                    break;
                case "cat":
                    said.Append($"# {path}\n{machine.Files[path].Content}");
                    break;
                case "status":
                    var on = machine.IsUnitActive(name);
                    var failure = machine.UnitFailure(name);
                    said.Append($"{(on ? "●" : failure is null ? "○" : "×")} {name} - {Description(name)}\n     Loaded: "
                        + (masked ? $"masked (Reason: Unit {name} is masked.)" : $"loaded ({path}; {(machine.IsUnitEnabled(name) ? "enabled" : "disabled")}; preset: disabled)")
                        + $"\n     Active: {(on ? "active (running)" : failure is null ? "inactive (dead)" : $"failed (Result: {failure})")}\n");
                    if (!on) code = 3;
                    break;
                case "kill":
                    foreach (var process in machine.Procs().Where(p => p.Unit == name).ToList())
                        if (Deliver(process, signal, user, new StringBuilder()) is { } refused) { errors.Append($"Failed to kill unit {name}: {refused}\n"); code = 1; }
                    break;
                default: return Fail($"Unknown command verb '{verb}'.");
            }
        }
        var quiet = (verb is "is-active" or "is-enabled") && args.Any(a => a is "-q" or "--quiet");
        return new Result(quiet ? "" : said.ToString(), yes ? 0 : code, errors.ToString());

        string StateOf(string unit) => machine.IsUnitActive(unit) ? "active" : machine.UnitFailure(unit) is null ? "inactive" : "failed";

        Result FailedUnits()
        {
            var failed = machine.UnitNamesOnDisk().Where(u => machine.UnitFailure(u) is not null).ToList();
            var rows = failed.Select(u => $"● {u,-28} loaded failed failed  {Description(u)}\n");
            return new Result($"  {"UNIT",-28} LOAD   ACTIVE SUB     DESCRIPTION\n{string.Concat(rows)}\n{failed.Count} loaded units listed.\n");
        }

        string Description(string unit) => machine.Files.GetValueOrDefault(machine.UnitFileOf(unit) ?? "")?.Content.Split('\n')
            .FirstOrDefault(l => l.StartsWith("Description=", StringComparison.Ordinal))?[12..] ?? unit;
    }
}
