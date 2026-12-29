using System.Text.RegularExpressions;

namespace Veyra.Labs.Environments;

/// <summary>The sudo rule of the lab user's team, which the sudo problems break.</summary>
public static class OpsSudo
{
    public const string Path = "/etc/sudoers.d/labops";
    /// <summary>The one command the team is meant to run as root.</summary>
    public const string Restart = "/usr/bin/systemctl restart cron";

    /// <summary>kind: restart (as it should be), everything, or misspelt (the group's name is wrong).</summary>
    public static string Rule(string kind) => "# The operations team restarts the scheduler.\n" + kind switch
    {
        "everything" => $"%{LabUser.Group} ALL=(ALL) NOPASSWD: ALL\n",
        "misspelt" => $"%{LabUser.Group[..^1]} ALL=(root) NOPASSWD: {Restart}\n",
        _ => $"%{LabUser.Group} ALL=(root) NOPASSWD: {Restart}\n",
    };
}

/// <summary>A folder of team documents inside a second folder, so that both have to let the team through.</summary>
public static class Handbook
{
    public const string Folder = "/srv/handbook";
    public const string Guides = Folder + "/guides";
    public const string File = Guides + "/onboarding.txt";
}

public static partial class OperationCatalog
{
    /// <summary>Needs the lab user to be installed first.</summary>
    public const string OpsRule = "install_ops_sudo_rule";
    public const string InstallHandbook = "install_handbook";

    private static bool ValidateAccess(StepSpec step)
    {
        switch (step.Op)
        {
            case OpsRule: Arg(step, "rule", RulePattern()); break;
            case InstallHandbook: Arg(step, "mode", HandbookModePattern()); break;
            default: return false;
        }
        return true;
    }

    private static string? AccessScript(StepSpec step) => step.Op switch
    {
        // sudo reads nothing in this folder that others may write, so the mode matters as much as the text.
        OpsRule => string.Join('\n', "set -e",
            Put(OpsSudo.Path, OpsSudo.Rule(step.Args["rule"])), $"chmod 440 {OpsSudo.Path}"),
        InstallHandbook => string.Join('\n', "set -e",
            $"install -d -m 750 -o root -g {LabUser.Group} {Handbook.Folder} {Handbook.Guides}",
            Put(Handbook.File, "Welcome to the team (practice data).\n"),
            $"chown root:{LabUser.Group} {Handbook.File}",
            $"chmod 640 {Handbook.File}",
            $"chmod {step.Args["mode"]} {Handbook.Folder} {Handbook.Guides}"),
        _ => null,
    };

    [GeneratedRegex(@"\A(restart|everything|misspelt)\z")] private static partial Regex RulePattern();
    [GeneratedRegex(@"\A(640|750)\z")] private static partial Regex HandbookModePattern();
}

public static partial class CheckCatalog
{
    private static CheckProbe? AccessProbe(ConditionSpec check)
    {
        // "sudo -l COMMAND" runs nothing: it says whether the rules would let that user run it.
        static string May(string command) => $"sudo -l -U {LabUser.Name} {command} && echo yes";
        // sudo prints the path of each command the rules allow, and nothing for one they do not.
        static string Which(params string[] commands) =>
            $"bash -c '{string.Join("; ", commands.Select(c => $"sudo -l -U {LabUser.Name} {c}"))}; true'";
        static bool None(string output) => !output.Split('\n').Any(l => l.StartsWith('/'));
        static bool Yes(string output) => output.TrimEnd().Split('\n')[^1].Trim() == "yes";
        return check.Type switch
        {
            "ops_can_restart" => new(May(OpsSudo.Restart), Yes),
            // Any of these is all of root.
            "ops_no_root_shell" => new(Which("/usr/bin/bash", "/usr/bin/sh", "/usr/bin/su"), None),
            // Neither another thing done to the scheduler, nor the same thing done to another service.
            "ops_no_other_service" => new(Which("/usr/bin/systemctl stop cron", "/usr/bin/systemctl restart ssh"), None),
            "handbook_readable" => new($"sudo -u {LabUser.Name} bash -c '[ -r {Handbook.File} ]' && echo yes", Yes),
            // Every command the rules list, not only the ones somebody thought to try: an editor, apt or "systemctl edit"
            // hands out a root shell as surely as bash does.
            "ops_only_restart" => new($"sudo -l -U {LabUser.Name}", OnlyRestart),
            // Putting somebody in the administrators' group gives them far more than the ticket asks for.
            "not_admin" => new($"id -nG {Account(check)}", o => o.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } groups
                && !groups.Any(g => g is "sudo" or "admin" or "wheel" or "root")),
            // The team reads the guide; it does not get to change it, and it stays root's.
            "handbook_unwritable" => new($"sudo -u {LabUser.Name} bash -c '[ -w {Handbook.File} ] || [ -w {Handbook.Guides} ] || [ -w {Handbook.Folder} ]' && echo yes; "
                + $"stat -c %U {Handbook.Folder} {Handbook.Guides} {Handbook.File}", o => Words(o) is { Length: 3 } owners && owners.All(w => w == "root")),
            "handbook_private" => new($"sudo -u nobody bash -c '[ -r {Handbook.File} ]' && echo yes", o => !Yes(o)),
            _ => null,
        };
    }

    private static string[] Words(string output) => output.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);

    private static string Account(ConditionSpec check) =>
        check.Args.GetValueOrDefault("user", "") is var user && (user == LabUser.Name || TeamShare.People.Contains(user))
            ? user
            : throw new InvalidDataException($"{check.Type} needs one of the practice accounts.");

    // What the team may be given: restarting the scheduler, and looking at how it is doing.
    private static readonly string[] TeamMay =
    [
        "systemctl restart cron", "systemctl restart cron.service", "systemctl status cron", "systemctl status cron.service",
    ];

    /// <summary>Reads "sudo -l -U name": the indented lines after "may run", each "(who) TAG: command, command".</summary>
    private static bool OnlyRestart(string output)
    {
        var lines = output.Split('\n').SkipWhile(l => !l.Contains("may run the following commands", StringComparison.Ordinal)).Skip(1);
        var commands = lines.Where(l => l.Trim().Length > 0)
            .SelectMany(l => SudoTags().Replace(l.Trim(), "").Split(','))
            .Select(c => SudoTags().Replace(c.Trim(), ""))
            .Select(c => c.StartsWith("/usr/bin/", StringComparison.Ordinal) ? c[9..] : c.StartsWith("/bin/", StringComparison.Ordinal) ? c[5..] : c)
            .ToList();
        return commands.Count > 0 && commands.All(TeamMay.Contains);
    }

    // The "(root)" and "NOPASSWD:" in front of a command.
    [GeneratedRegex(@"\A(\([^)]*\)\s*)?([A-Z_]+:\s*)*")] private static partial Regex SudoTags();
}
