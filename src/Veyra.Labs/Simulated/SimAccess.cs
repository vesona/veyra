using Veyra.Labs.Environments;

using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>The team's sudo rule and handbook on the simulated server.</summary>
public sealed partial class SimMachine
{
    private bool ApplyAccess(StepSpec step)
    {
        switch (step.Op)
        {
            case OperationCatalog.OpsRule:
                Put(OpsSudo.Path, OpsSudo.Rule(step.Args["rule"]), mode: "440");
                return true;
            case OperationCatalog.InstallHandbook:
                Put(Handbook.File, "Welcome to the team (practice data).\n", "root", LabUser.Group, "640");
                foreach (var folder in new[] { Handbook.Folder, Handbook.Guides })
                    (Files[folder].Group, Files[folder].Mode) = (LabUser.Group, Octal(step.Args["mode"]));
                return true;
            default: return false;
        }
    }

    // As sudo reads a rule: a path alone allows any arguments. In the arguments * stands for any text, spaces too, and in
    // the path for any part of one name.
    private static bool Matches(string allowed, string command)
    {
        var rule = allowed.Split(' ', 2);
        var asked = command.Split(' ', 2);
        // /bin is a link to /usr/bin on Ubuntu, so either spelling names the same program.
        static string Full(string path) => path.StartsWith("/bin/", StringComparison.Ordinal) ? "/usr" + path : path;
        (rule[0], asked[0]) = (Full(rule[0]), Full(asked[0]));
        static bool Like(string pattern, string text, string any) => Regex.IsMatch(text,
            @"\A" + Regex.Escape(pattern).Replace(@"\*", any).Replace(@"\?", ".") + @"\z", RegexOptions.None, TimeSpan.FromSeconds(1));
        return Like(rule[0], asked[0], "[^/]*") && (rule.Length == 1 || asked.Length == 2 && Like(rule[1], asked[1], ".*"));
    }

    /// <summary>
    /// Whether the sudo rules let a user run a command line. Reads the lines of /etc/sudoers.d and the sudo group;
    /// a command listed with arguments allows only those, one listed alone allows any.
    /// </summary>
    public bool MaySudo(string user, string command)
    {
        if (IsRhcsa) return RhcsaMaySudo(user, command);
        var groups = GroupsOf(user).ToHashSet(StringComparer.Ordinal);
        if (user == "root" || groups.Contains("sudo")) return true;
        foreach (var (path, file) in Files)
        {
            if (file.IsDirectory || !path.StartsWith("/etc/sudoers.d/", StringComparison.Ordinal)) continue;
            foreach (var line in file.Content.Split('\n').Select(l => l.Trim()))
            {
                var words = line.Split((char[])[' ', '\t'], 2);
                if (line.StartsWith('#') || words.Length < 2) continue;
                if (words[0] != user && !(words[0].StartsWith('%') && groups.Contains(words[0][1..]))) continue;
                var list = words[1][(words[1].IndexOf('=') + 1)..].Trim();
                if (list.StartsWith('(')) list = list[(list.IndexOf(')') + 1)..];
                list = list.Replace("NOPASSWD:", "", StringComparison.Ordinal);
                foreach (var allowed in list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (allowed == "ALL" || Matches(allowed, command))
                        return true;
            }
        }
        return false;
    }
}

public sealed partial class SimCommands
{
    /// <summary>"sudo -l [-U USER] [COMMAND]": what the rules allow, without running anything.</summary>
    private Result SudoList(List<string> args, string user)
    {
        var target = user;
        if (args is ["-U", var other, ..])
        {
            if (user != "root" && user != SimMachine.Learner) return Fail($"Sorry, user {user} may not list other users' rules.");
            target = other;
            args = args[2..];
        }
        if (!machine.UserExists(target)) return Fail($"sudo: unknown user {target}");
        if (args.Count == 0)
        {
            var rules = machine.Files.Where(f => !f.Value.IsDirectory && f.Key.StartsWith("/etc/sudoers.d/", StringComparison.Ordinal))
                .SelectMany(f => f.Value.Content.Split('\n'))
                // Spaces or a tab may follow the name.
                .Where(l => l.Split(' ', '\t') is [var who, _, ..] && (who == target
                    || who.StartsWith('%') && machine.GroupsOf(target).Contains(who[1..]))).ToList();
            if (machine.GroupsOf(target).Contains("sudo")) rules.Add("%sudo ALL=(ALL:ALL) ALL");
            // As sudo prints them: the part after the "=", with "(ALL:ALL)" spread out.
            rules = rules.Select(r => r[(r.IndexOf('=') + 1)..].Trim().Replace("(ALL:ALL)", "(ALL : ALL)", StringComparison.Ordinal)).ToList();
            return new Result(rules.Count == 0 ? $"User {target} is not allowed to run sudo on {machine.Name}.\n"
                : $"User {target} may run the following commands on {machine.Name}:\n" + Join(rules.Select(r => "    " + r)));
        }
        var command = string.Join(' ', args);
        if (command.StartsWith("/bin/", StringComparison.Ordinal)) command = "/usr" + command;
        else if (!command.StartsWith('/')) command = "/usr/bin/" + command;
        return machine.MaySudo(target, command) ? new Result(command + "\n") : new Result("", 1);
    }
}
