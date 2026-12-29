using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>The account commands a Ubuntu admin reaches for, and the files that list accounts.</summary>
public sealed partial class SimCommands
{
    private const string PasswdFile = "/etc/passwd", GroupFile = "/etc/group", ShadowFile = "/etc/shadow", SudoersFile = "/etc/sudoers";

    private static bool IsAccountFile(string path) => path is PasswdFile or GroupFile or ShadowFile or SudoersFile;

    private string ShellOf(string name) => machine.UserShells.GetValueOrDefault(name, name is SimMachine.Learner or "root" ? "/bin/bash" : "/usr/sbin/nologin");

    private string HomeFor(string name) => name == "root" ? "/root" : Id(name) < 1000 || name == "nobody" ? "/nonexistent" : $"/home/{name}";

    private List<string> AllAccounts() => [.. new[] { "root", SimMachine.Learner, Environments.LabService.User, Environments.BackupJob.User, "nobody" }
        .Concat(machine.Groups.Keys).Where(machine.UserExists).Distinct().OrderBy(Id).ThenBy(n => n, StringComparer.Ordinal)];

    private List<string> AllGroups() => [.. new[] { "root", "sudo", SimMachine.Learner, Environments.LabService.User, Environments.BackupJob.User, "nogroup" }
        .Concat(machine.Groups.Keys).Concat(machine.Groups.Values.SelectMany(g => g)).Concat(machine.NamedGroups)
        .Where(machine.GroupExists).Distinct().OrderBy(Id).ThenBy(n => n, StringComparer.Ordinal)];

    private string PasswdLine(string name) => $"{name}:x:{Id(name)}:{Id(machine.IsRhcsa ? name : machine.PrimaryGroup(name))}:{(name is "root" or "nobody" ? name : "")}:{HomeFor(name)}:{ShellOf(name)}";

    private string GroupLine(string name) =>
        $"{name}:x:{Id(name)}:{string.Join(',', machine.Groups.Where(p => p.Value.Contains(name)).Select(p => p.Key).Order(StringComparer.Ordinal))}";

    /// <summary>
    /// The accounts are kept in the machine itself; these files only show them, as an admin expects to find them.
    /// </summary>
    private void SyncAccountFiles()
    {
        lock (machine.Gate)
        {
            // A machine with no /etc yet has nothing on it to list.
            // On the practice server the files are the accounts, and nothing is written over them.
            if (machine.IsRhcsa || !machine.Files.ContainsKey("/etc")) return;
            var passwd = new StringBuilder();
            var shadow = new StringBuilder();
            foreach (var name in AllAccounts())
            {
                passwd.Append(PasswdLine(name)).Append('\n');
                var password = name is SimMachine.Learner || machine.Groups.ContainsKey(name) ? "$y$j9T$simulated$hash" : "*";
                if (machine.LockedUsers.GetValueOrDefault(name)) password = "!" + password;
                var expires = machine.AccountExpiry.TryGetValue(name, out var day) ? day.ToString() : machine.ExpiredUsers.GetValueOrDefault(name) ? "0" : "";
                shadow.Append($"{name}:{password}:20454:0:99999:7::{expires}:\n");
            }
            Show(PasswdFile, passwd.ToString(), "root", "644");
            Show(GroupFile, string.Concat(AllGroups().Select(g => GroupLine(g) + "\n")), "root", "644");
            Show(ShadowFile, shadow.ToString(), "shadow", "640");
            Show(SudoersFile, "Defaults\tenv_reset\nroot\tALL=(ALL:ALL) ALL\n%sudo\tALL=(ALL:ALL) ALL\n@includedir /etc/sudoers.d\n", "root", "440");
        }

        void Show(string path, string content, string group, string mode)
        {
            if (!machine.Files.TryGetValue(path, out var file)) machine.Put(path, content, "root", group, mode);
            else file.Content = content;
        }
    }

    /// <summary>usermod with its usual options, together or one at a time.</summary>
    private Result UserMod(List<string> args, string user)
    {
        const string usage = "usage here: usermod [-g GROUP] [-aG GROUPS] [-G GROUPS] [-s SHELL] [-e DATE] [-L|-U] USER";
        string? groups = null, shell = null, expires = null, primary = null;
        bool append = false, lockIt = false, unlock = false;
        var words = new Queue<string>(args);
        var names = new List<string>();
        while (words.TryDequeue(out var word))
        {
            if (word.Length < 2 || word[0] != '-') { names.Add(word); continue; }
            var (option, value) = word.StartsWith("--", StringComparison.Ordinal) && word.IndexOf('=') is var at and > 0
                ? (word[..at], word[(at + 1)..]) : (word, null);
            // Short options may be written together, the last of them taking the value: -aG, -Le.
            var letters = option switch
            {
                "--append" => "a", "--gid" => "g", "--groups" => "G", "--shell" => "s", "--expiredate" => "e", "--lock" => "L", "--unlock" => "U",
                _ => option.StartsWith("--", StringComparison.Ordinal) ? "?" : option[1..],
            };
            foreach (var letter in letters)
            {
                if (letter == 'a') append = true;
                else if (letter == 'L') lockIt = true;
                else if (letter == 'U') unlock = true;
                else if (letter is 'g' or 'G' or 's' or 'e')
                {
                    var given = value ?? (words.TryDequeue(out var next) ? next : null);
                    if (given is null) return Fail($"usermod: option requires an argument -- '{letter}'", 2);
                    if (letter == 'g') primary = given;
                    else if (letter == 'G') groups = given;
                    else if (letter == 's') shell = given;
                    else expires = given.Trim('"', '\'');
                }
                else return Fail(usage, 2);
            }
        }
        if (names is not [var name] || (primary is null && groups is null && shell is null && expires is null && !lockIt && !unlock) || (append && groups is null))
            return Fail(usage, 2);
        if (user != "root") return Fail("usermod: Permission denied.");
        if (!machine.Groups.ContainsKey(name) && name != SimMachine.Learner) return Fail($"usermod: user '{name}' does not exist", 6);
        // A group may be given by its number.
        if (primary is not null && int.TryParse(primary, out var number))
            primary = AllGroups().FirstOrDefault(g => Id(g) == number) ?? primary;
        if (primary is not null && !machine.GroupExists(primary)) return Fail($"usermod: group '{primary}' does not exist", 6);
        var joined = groups?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (joined.FirstOrDefault(g => !machine.GroupExists(g)) is { } missing) return Fail($"usermod: group '{missing}' does not exist", 6);
        if (expires is not null && Run($"chage -E \"{(expires.Length == 0 ? "-1" : expires)}\" {name}", "root") is { Code: not 0 } bad) return bad;

        if (primary is not null) ChangePrimaryGroup(name, primary);
        if (groups is not null)
        {
            if (!machine.Groups.TryGetValue(name, out var member)) machine.Groups[name] = member = [];
            if (!append) member.Clear();
            foreach (var group in joined) member.Add(group);
        }
        if (shell is not null) machine.UserShells[name] = shell;
        if (lockIt) machine.LockedUsers[name] = true;
        if (unlock) machine.LockedUsers[name] = false;
        return new Result("");
    }

    // The files in the home folder that had the old group follow to the new one, as usermod moves them.
    private void ChangePrimaryGroup(string name, string group)
    {
        var old = machine.PrimaryGroup(name);
        lock (machine.Gate)
        {
            // The group a user was made with stays when it is no longer theirs.
            if (old == name) machine.NamedGroups.Add(old);
            if (group == name) machine.PrimaryGroups.Remove(name);
            else machine.PrimaryGroups[name] = group;
            var home = HomeFor(name);
            foreach (var (path, file) in machine.Files)
                if (file.Owner == name && file.Group == old && (path == home || path.StartsWith(home + "/", StringComparison.Ordinal)))
                    file.Group = group;
        }
    }

    private Result Chsh(List<string> args, string user)
    {
        string? shell = null, name = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-s" or "--shell" && i + 1 < args.Count) shell = args[++i];
            else name = args[i];
        if (shell is null) return Fail("usage here: chsh -s SHELL [USER]");
        name ??= user;
        if (!machine.UserExists(name)) return Fail($"chsh: user '{name}' does not exist", 1);
        if (user != "root" && user != name) return Fail($"chsh: You may not change the shell for '{name}'.");
        if (!shell.StartsWith('/')) return Fail($"chsh: {shell} is an invalid shell");
        machine.UserShells[name] = shell;
        return new Result("");
    }

    /// <summary>Debian's friendlier adduser and deluser: a new account, or a person into or out of a group.</summary>
    private Result AddUser(List<string> args, string user)
    {
        var names = new List<string>();
        var joining = new List<string>();
        for (var i = 0; i < args.Count; i++)
            if (args[i] == "--ingroup" && i + 1 < args.Count) joining.Add(args[++i]);
            // These take a value of their own, which names nobody.
            else if (args[i] is "--gecos" or "--comment" or "--shell" or "--home" or "--uid" or "--gid") i++;
            else if (!args[i].StartsWith('-')) names.Add(args[i]);
        if (user != "root") return Fail("adduser: Only root may add a user or group to the system.");
        if (names is [var person, var group])
        {
            if (!machine.UserExists(person)) return Fail($"adduser: The user `{person}' does not exist.");
            if (!machine.GroupExists(group)) return Fail($"adduser: The group `{group}' does not exist.");
            if (machine.GroupsOf(person).Contains(group)) return new Result($"info: The user `{person}' is already a member of `{group}'.\n");
            var added = Membership("gpasswd", ["-a", person, group], user);
            return added.Code != 0 ? added : new Result($"info: Adding user `{person}' to group `{group}' ...\n");
        }
        if (names is not [var name]) return Fail("usage here: adduser [--system] NAME, or adduser USER GROUP");
        // A person gets a home folder, as Debian's adduser makes one.
        List<string> options = args.Contains("--system") || args.Contains("--no-create-home") ? [] : ["-m"];
        if (joining.Count > 0) options.AddRange(["-G", string.Join(',', joining)]);
        var made = UserAdd([.. options, name], user);
        if (made.Code != 0) return made;
        // A person gets a shell to work in, a system account does not.
        if (!args.Contains("--system")) machine.UserShells[name] = "/bin/bash";
        if (args.Contains("--group")) machine.NamedGroups.Add(name);
        return new Result($"info: Adding user `{name}' ...\n");
    }

    private Result DelUser(List<string> args, string user)
    {
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (user != "root") return Fail("deluser: Only root may remove a user or group from the system.");
        if (names is not [var person, var group]) return Fail("usage here: deluser USER GROUP. The simulated server does not delete accounts.");
        if (!machine.UserExists(person)) return Fail($"deluser: The user `{person}' does not exist.");
        if (!machine.GroupExists(group)) return Fail($"deluser: The group `{group}' does not exist.");
        var removed = Membership("gpasswd", ["-d", person, group], user);
        return removed.Code != 0 ? Fail($"fatal: The user `{person}' is not a member of group `{group}'.")
            : new Result($"info: Removing user `{person}' from group `{group}' ...\n");
    }

    /// <summary>visudo -c: whether the sudo rules can be read. Editing is the terminal's part.</summary>
    private Result Visudo(List<string> args, string user)
    {
        if (!args.Contains("-c")) return Fail("visudo: edit a rules file with sudo visudo -f /etc/sudoers.d/NAME, and check them with sudo visudo -c.");
        if (user != "root") return Fail("visudo: /etc/sudoers: Permission denied");
        var at = args.IndexOf("-f");
        var paths = at >= 0 && at + 1 < args.Count ? [Full(args[at + 1])]
            : machine.Files.Keys.Where(k => k == SudoersFile || k.StartsWith("/etc/sudoers.d/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        var output = new StringBuilder();
        foreach (var path in paths)
        {
            if (!machine.Files.TryGetValue(path, out var file)) return Fail($"visudo: unable to open {path}: No such file or directory");
            var lines = file.Content.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('@') || line.StartsWith("Defaults", StringComparison.Ordinal)
                    || line.Contains("_Alias ", StringComparison.Ordinal) || SudoRule().IsMatch(line)) continue;
                return Fail($"{path}:{i + 1}:1: syntax error\n{lines[i]}\n^");
            }
            output.Append(path).Append(": parsed OK\n");
        }
        return new Result(output.ToString());
    }

    // who host=(as whom) [TAG:] commands
    [System.Text.RegularExpressions.GeneratedRegex(@"\A%?[\w.+-]+\s+[\w.,-]+\s*=\s*(\([^)]*\)\s*)?([A-Z]+:\s*)*(ALL|/\S.*)\z")]
    private static partial System.Text.RegularExpressions.Regex SudoRule();

    /// <summary>getent group, passwd and hosts: the named entries, or all of them when none is named.</summary>
    private Result Getent(List<string> operands)
    {
        if (operands is [var other, ..] && other is not ("group" or "passwd" or "hosts" or "services" or "shadow" or "gshadow" or "ahosts" or "ahostsv4"
            or "ahostsv6" or "aliases" or "ethers" or "initgroups" or "netgroup" or "networks" or "protocols" or "rpc"))
            return Fail($"Unknown database: {other}\nTry `getent --help' or `getent --usage' for more information.");
        if (operands is ["ahostsv4", var host])
            return machine.Resolve(host, ipv4Only: true) is { } v4
                ? new Result($"{v4,-15} STREAM {host}\n{v4,-15} DGRAM  \n{v4,-15} RAW    \n") : new Result("", 2);
        if (operands is not [var database, .. var keys] || database is not ("group" or "passwd" or "hosts"))
            return Fail("usage: getent group [NAME...], getent passwd [USER...], or getent hosts [NAME...]");
        if (database == "hosts" && keys.Count == 0)
            return new Result(Join((machine.Files.GetValueOrDefault("/etc/hosts")?.Content ?? "").Split('\n')
                .Select(l => l.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Where(w => w.Length > 1).Select(w => $"{w[0],-15} {string.Join(' ', w.Skip(1))}")));

        // Every account and group the machine knows, in the order of their numbers.
        var known = new[] { "root", SimMachine.Learner, LabService.User, BackupJob.User, database == "group" ? "nogroup" : "nobody" }
            .Concat(machine.Groups.Keys);
        if (database == "group") known = known.Concat(machine.Groups.Values.SelectMany(g => g)).Concat(machine.NamedGroups);
        if (keys.Count == 0)
            keys = [.. known.Where(n => database == "group" ? machine.GroupExists(n) : machine.UserExists(n)).Distinct().OrderBy(Id).ThenBy(n => n, StringComparer.Ordinal)];

        var lines = new List<string>();
        var missing = false;
        foreach (var key in keys)
        {
            if (database == "hosts")
            {
                if (machine.Resolve(key) is { } address) lines.Add($"{address,-15} {key}");
                else missing = true;
            }
            else if (database == "group" ? !machine.GroupExists(key) : !machine.UserExists(key)) missing = true;
            else if (database == "group")
                lines.Add(GroupLine(key));
            else lines.Add(PasswdLine(key));
        }
        // getent answers 2 when a key was not found.
        return new Result(Join(lines), missing ? 2 : 0);
    }
}
