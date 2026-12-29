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
    public string User => _loginUser ?? (machine.BootStage is "emergency" or SimMachine.Rescue ? "root" : SimMachine.Learner);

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
        RhcsaMore(command, args, stdin, user)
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
            "uname" => new Result(args.Contains("-r") ? "6.12.0-124.el10.x86_64\n" : args.Contains("-a") ? $"Linux {machine.Name} 6.12.0-124.el10.x86_64 #1 SMP x86_64 GNU/Linux\n" : "Linux\n"),
            _ when UbuntuOnlyNames.Contains(command) => Fail($"bash: {command}: command not found", 127),
            _ => null,
        };

    private Result? Session(string command, List<string> args, string user)
    {
        switch (command)
        {
            case "systemctl" when machine.BootStage == SimMachine.Rescue && args is ["default"] or ["isolate", _]:
                return LeaveRescue(args is [_, var named] ? named.Contains('.') ? named : named + ".target" : machine.DefaultTargetName);
            case "exit" or "logout" when Nesting == 0 && _logins.Count == 0 && machine.BootStage == SimMachine.Rescue:
                return LeaveRescue(machine.DefaultTargetName);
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
        var said = new StringBuilder($"Connection to {host} closed by remote host.\n");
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
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (args.Contains("--failed") || args.Contains("--state=failed"))
        {
            var broken = machine.UnitNamesOnDisk().Where(u => !machine.IsUnitActive(u) && machine.HasUnitFailed(u)).ToList();
            var list = broken.Count == 0 ? "" : "  UNIT                         LOAD   ACTIVE SUB    DESCRIPTION\n" + string.Concat(broken.Select(u => $"● {u,-28} loaded failed failed {Description(u)}\n")) + "\n";
            return new Result($"{list}{broken.Count} loaded units listed.\n");
        }
        if (words.Count == 0 || words[0] is "list-units" or "list-unit-files")
        {
            var files = words.Count > 0 && words[0] == "list-unit-files";
            var lines = new StringBuilder(files ? "UNIT FILE                      STATE\n" : "UNIT                           LOAD   ACTIVE SUB     DESCRIPTION\n");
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
        if (verb is "get-default" or "set-default" or "isolate" or "default") return TargetVerb(words, user);
        if (verb == "status" && words.Count == 2 && int.TryParse(words[1], out var pid)) return RhcsaStatusOfProcess(pid, user);
        var names = words.Skip(1).Select(WithSuffix).ToList();
        if (names.Count == 0) return Fail("Too few arguments.");
        if (verb is not ("status" or "is-active" or "is-enabled" or "cat") && user != "root")
            return Fail($"Failed to {verb} {names[0]}: Interactive authentication required.");
        var now = args.Contains("--now");
        var said = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        foreach (var name in names)
        {
            var path = machine.UnitFileOf(name);
            if (path is null) { errors.Append($"Unit {name} could not be found.\n"); code = verb == "is-enabled" ? 1 : verb == "status" || verb == "is-active" ? 4 : 5; continue; }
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
                case "reset-failed": machine.ForgetFailure(name); break;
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
                    if (machine.Files.ContainsKey(SimMachine.UnitFolder + name) && !masked) { errors.Append($"Failed to mask unit: File '{SimMachine.UnitFolder}{name}' already exists.\n"); code = 1; break; }
                    if (now) machine.StopUnit(name);
                    machine.Put(SimMachine.UnitFolder + name, "", "root", "root", "777");
                    machine.Files[SimMachine.UnitFolder + name].Link = "/dev/null";
                    said.Append($"Created symlink '{SimMachine.UnitFolder}{name}' → '/dev/null'.\n");
                    break;
                case "unmask":
                    if (masked) { machine.Files.Remove(SimMachine.UnitFolder + name); said.Append($"Removed '{SimMachine.UnitFolder}{name}'.\n"); }
                    break;
                case "is-active":
                    var active = machine.IsUnitActive(name);
                    said.Append(active ? "active\n" : machine.HasUnitFailed(name) ? "failed\n" : "inactive\n");
                    code = active ? 0 : 3;
                    break;
                case "is-enabled":
                    var enabled = machine.IsUnitEnabled(name);
                    said.Append(masked ? "masked\n" : enabled ? "enabled\n" : "disabled\n");
                    code = enabled && !masked ? 0 : 1;
                    break;
                case "cat":
                    said.Append($"# {path}\n{machine.Files[path].Content}");
                    break;
                case "status":
                    var on = machine.IsUnitActive(name);
                    var broken = !on && machine.HasUnitFailed(name);
                    said.Append($"{(on ? "●" : broken ? "×" : "○")} {name} - {Description(name)}\n     Loaded: "
                        + (masked ? $"masked (Reason: Unit {name} is masked.)" : $"loaded ({path}; {(machine.IsUnitEnabled(name) ? "enabled" : "disabled")}; preset: disabled)")
                        + $"\n     Active: {(on ? "active (running)" : broken ? "failed (Result: exit-code)" : "inactive (dead)")}\n");
                    if (!on) code = 3;
                    break;
                default: return Fail($"Unknown command verb '{verb}'.");
            }
        }
        return new Result(said.ToString(), code, errors.ToString());

        string Description(string unit) => machine.Files.GetValueOrDefault(machine.UnitFileOf(unit) ?? "")?.Content.Split('\n')
            .FirstOrDefault(l => l.StartsWith("Description=", StringComparison.Ordinal))?[12..] ?? unit;
    }
}
