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
    public string User => _loginUser ?? (machine.BootStage == "emergency" || machine.InRescue || AtRecoveryShell ? "root" : SimMachine.Learner);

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
        if (kind == "login") _plainShells.Remove(_logins.Count);
        else _plainShells.Add(_logins.Count);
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
        : RhcsaRecovery(command, args, stdin, user)
        ?? RhcsaHelp(command, args)
        ?? OnReadOnly(command, args, stdin, user)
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
            "service" => Service(args, user),
            // Only where the package is, which is the bench's Rocky server: anywhere else it was refused above.
            "iptables" => Iptables(args, user),
            "httpd" or "apachectl" => WebServer(command, args, user),
            "uname" => Uname(args, SimMachine.Kernel, "#1 SMP PREEMPT_DYNAMIC Sat Nov 15 13:41:11 UTC 2025", "unknown"),
            _ when UbuntuOnlyNames.Contains(command) => Fail($"bash: {command}: command not found", 127),
            _ => null,
        };

    private Result? Session(string command, List<string> args, string user)
    {
        switch (command)
        {
            case "exit" or "logout" when Nesting == 0 && AtRescueShell: return LeaveRescue(machine.DefaultTargetName);
            case "logout" when Nesting == 0 && !InLoginShell: return Fail("bash: logout: not login shell: use `exit'");
            case "exit" or "logout" when Nesting == 0 && _logins.Count > 0:
                Leave();
                return new Result(LeftNote());
            case "reboot" or "poweroff" or "shutdown" or "halt":
                return Restart(command, user, args);
            case "systemctl" when args is ["reboot"] or ["poweroff"]:
                return Restart(args[0], user, []);
            default: return null;
        }
    }

    private Result Restart(string command, string user, List<string> args)
    {
        // Somebody at the console may restart it without being root, which is how a lost root password is dealt with.
        if (user != "root" && !machine.AtConsole && !machine.Files.ContainsKey(SimMachine.RootLockedFile)) return Fail($"Failed to {command}: Interactive authentication required.");
        if (args.Count(a => !a.StartsWith('-')) > (command == "reboot" ? 1 : 0) && command != "shutdown") return Fail("Too many arguments.");
        var host = machine.Name;
        machine.Reboot();
        LeaveAll();
        EndWait();
        // At the screen the menu comes first, also before a start that will stop in emergency mode.
        if (machine.AtConsole && machine.BootStage is "" or "emergency") machine.SetBootStage("grub");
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
}
