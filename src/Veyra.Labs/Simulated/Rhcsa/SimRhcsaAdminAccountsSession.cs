using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>su and sudo, who somebody is, the umask of a session, and editing the sudo rules.</summary>
public sealed partial class SimCommands
{
    // The umask a session was given when it began, or was set to since, by how deep the login is.
    private readonly Dictionary<int, (int Boots, string User, int Mask)> _masks = [];

    // Who has given their password to sudo in this terminal.
    private readonly HashSet<string> _sudoers = new(StringComparer.Ordinal);

    // A restart forgets who has proved themselves.
    private string SudoKey(string user) => $"{machine.Boots}:{user}";

    private int Umask(string user)
    {
        // Run as somebody else by sudo: the caller's own mask, and never looser than 022.
        if (user != User) return SessionMask(User) | SimMachine.Octal("022");
        return SessionMask(user);
    }

    private int SessionMask(string user)
    {
        if (_masks.TryGetValue(_logins.Count, out var kept) && kept.Boots == machine.Boots && kept.User == user) return kept.Mask;
        var mask = machine.LoginUmask(user);
        _masks[_logins.Count] = (machine.Boots, user, mask);
        return mask;
    }

    private void KeepMask(string user, int mask) => _masks[_logins.Count] = (machine.Boots, user, mask);

    /// <summary>The permission bits of a file or folder this user makes now.</summary>
    private int NewMode(string user, bool folder) => SimMachine.Octal(folder ? "777" : "666") & ~Umask(user);

    /// <summary>su and sudo, which are taken before the shell's own handling of logins.</summary>
    private Result? RhcsaLogins(string command, List<string> args, string stdin, string user) => command switch
    {
        "su" => RhSu(args, stdin, user),
        "sudo" => RhSudo(args, stdin, user),
        "bash" or "/bin/bash" or "/usr/bin/bash" when Nesting == 0 && stdin.Length == 0 && args is [] or ["-i"] or ["-l"] or ["--login"] => InnerShell(args is ["-l"] or ["--login"], user),
        _ => null,
    };

    private const string NoSuchUser = " does not exist or the user entry does not contain all the required fields";

    // "bash" at the prompt: a shell inside the shell, until exit. It goes on with the umask and reads the startup files again.
    private Result InnerShell(bool login, string user)
    {
        var (here, start) = (Cwd, Umask(user));
        var hello = Enter(machine, user, login ? "login" : "su");
        Cwd = here;
        KeepMask(user, login ? machine.LoginUmask(user, start) : machine.PlainUmask(user, start));
        return hello ?? new Result("");
    }

    // Why a program given with its path does not start when no shell stands in between, or null.
    private string? CannotStart(string program, string user)
    {
        const string Denied = "Permission denied", Gone = "No such file or directory";
        if (!program.Contains('/')) return null;
        var path = Follow(Full(program));
        if (!Reachable(path, user)) return Denied;
        if (!machine.Files.TryGetValue(path, out var file)) return HasProgram(program) ? null : Gone;
        if (file.IsDirectory || !machine.Allows(file, user, 1)) return Denied;
        return file.Content.Split('\n')[0] is ['#', '!', .. var line] && line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var reader, ..] && !HasProgram(reader) ? Gone : null;
    }

    // runuser is su without a password, for root alone. "-u name -- command" runs the command as it is, without a shell.
    private Result RunUser(List<string> args, string stdin, string user)
    {
        if (user != "root") return Fail("runuser: may not be used by non-root users");
        var at = args.FindIndex(a => a is "-u" or "--user");
        if (at < 0) return RhSu(args, stdin, user, Umask(user));
        if (args.ElementAtOrDefault(at + 1) is not { } name || machine.FindUser(name) is null) return Fail($"runuser: user {args.ElementAtOrDefault(at + 1)}{NoSuchUser}");
        var words = args.Skip(at + 2).SkipWhile(a => a == "--").ToList();
        if (words.Count == 0) return Fail("runuser: no command was specified");
        if (CannotStart(words[0], name) is { } why) return Fail($"runuser: failed to execute {words[0]}: {why}");
        var command = words.Select(a => "'" + a.Replace("'", "'\\''", StringComparison.Ordinal) + "'");
        var ran = RhSu(["-s", "/bin/bash", "-c", string.Join(' ', command), name], stdin, user, Umask(user));
        return ran.Code == 127 && ran.Error.TrimEnd('\n').EndsWith($"{words[0]}: command not found", StringComparison.Ordinal) ? Fail($"runuser: failed to execute {words[0]}: No such file or directory") : ran;
    }

    // "mask" is what the new shell starts with. su leaves it out: there PAM sets the one of login.defs.
    private Result RhSu(List<string> args, string stdin, string user, int? mask = null)
    {
        var login = false;
        string? run = null, shell = null, name = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-" or "-l" or "--login") login = true;
            else if (a is "-c" or "--command" && i + 1 < args.Count) run = args[++i];
            else if (a.StartsWith("--command=", StringComparison.Ordinal)) run = a[10..];
            else if (a is "-s" or "--shell" && i + 1 < args.Count) shell = args[++i];
            else if (a is "-m" or "-p" or "--preserve-environment") continue;
            else if (a.StartsWith('-')) return Fail($"su: invalid option -- '{a.TrimStart('-')}'\nTry 'su --help' for more information.");
            else name ??= a;
        }
        Pending = null;
        name ??= "root";
        if (machine.FindUser(name) is not { } account) return Fail($"su: user {name}{NoSuchUser}");
        var target = name;
        Result Go(string said) => Become(account, login, run, shell, said, mask ?? machine.PamUmask(account.Name));
        if (user == "root") return Go("");
        return Ask("", "Password: ", true, stdin, password =>
        {
            if (!machine.PasswordMatches(target, password) || target == "root" && machine.Files.ContainsKey(SimMachine.RootLockedFile))
                return Fail("su: Authentication failure");
            if (machine.AccountRefusal(target) is { } refused) return Fail(refused + "\nsu: User account has expired");
            if (machine.PasswordDue(target) is { } due)
                return Ask(due + "\n", "Current password: ", true, "", current => !machine.PasswordMatches(target, current)
                    ? Fail("su: Authentication token manipulation error")
                    : NewPassword("", target, target, "", () => Go("")));
            var warning = "";
            if (machine.FindShadow(target) is { Changed: > 0 and var since, Max: { } max and < 10000, Warn: { } warn })
                if (since + max - machine.Today is var left && left >= 0 && left < warn)
                    warning = $"Warning: your password will expire in {left} day{(left == 1 ? "" : "s")}.\n";
            return Go(warning);
        });
    }

    private Result Become(RhcsaUser account, bool login, string? run, string? shell, string said, int start, string stdin = "")
    {
        var using_ = shell ?? account.Shell;
        if (SimMachine.IsNoLoginShell(using_)) return new Result(said + "This account is currently not available.\n", 1);
        var warning = "";
        var home = account.Home;
        var homeThere = machine.Files.TryGetValue(home, out var folder) && folder.IsDirectory;
        if (login && !homeThere) warning = $"su: warning: cannot change directory to {home}: No such file or directory\n";
        // A login shell reads every file, a plain one at a prompt only .bashrc, and one that runs a single command none.
        var mask = login ? machine.LoginUmask(account.Name, start) : run is null ? machine.PlainUmask(account.Name, start) : start;
        if (run is not null)
        {
            // Each "su -c" and "sudo -i" starts another shell, and a line of thousands would use up the stack.
            if (Nesting > MostNested) return Fail("The simulated server stops shells this deep.");
            var child = Child();
            child._loginUser = account.Name;
            if (login)
            {
                // A login starts with its own variables and path, not with those of sudo or the shell before it.
                child._variables.Clear();
                child._exported.Clear();
            }
            child.Cwd = login && homeThere ? home : Cwd;
            child.KeepMask(account.Name, mask);
            // What is piped in reaches a single command, as in "echo COMMAND | sudo -iu nora at 02:15".
            var before = machine.Procs().Select(p => p.Pid).ToHashSet();
            var result = stdin.Length > 0 && !run.Any("|&;<>()$`*?\n".Contains) ? child.Execute([.. Tokenize(run).Select(t => t.Text)], stdin, account.Name) : child.RunScript(run, account.Name);
            // What that shell left running is not a job of the shell that called it.
            foreach (var left in machine.Procs().Where(p => p.Job > 0 && !before.Contains(p.Pid)))
            {
                left.Job = 0;
                machine.Keep(left);
            }
            // A question asked inside is answered at this terminal.
            Pending = child.Pending;
            return new Result(said + result.Output, result.Code, warning + result.Error);
        }
        if (Nesting == 0)
        {
            var here = Cwd;
            var hello = Enter(machine, account.Name, login ? "login" : "su");
            (said, warning) = (said + hello?.Output, warning + hello?.Error);
            // Without a home folder to go to, the shell stays where it was.
            if (!login || !homeThere) Cwd = here;
            KeepMask(account.Name, mask);
        }
        return new Result(said, 0, warning);
    }

    private Result RhSudo(List<string> args, string stdin, string user)
    {
        var target = "root";
        string? other = null;
        bool list = false, never = false, piped = false, loginShell = false, shellOnly = false, keepAll = false;
        var kept = new List<string>();
        var rest = args.ToList();
        while (rest.Count > 0 && rest[0].Length > 1 && rest[0][0] == '-')
        {
            var option = rest[0];
            rest.RemoveAt(0);
            if (option == "--") break;
            string? Value() { if (rest.Count == 0) return null; var v = rest[0]; rest.RemoveAt(0); return v; }
            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                var (name, value) = option.IndexOf('=') is var at and > 0 ? (option[..at], option[(at + 1)..]) : (option, null);
                if (name == "--user") target = value ?? Value() ?? "";
                else if (name == "--list") list = true;
                else if (name == "--other-user") other = value ?? Value();
                else if (name == "--login") loginShell = true;
                else if (name == "--shell") shellOnly = true;
                else if (name == "--non-interactive") never = true;
                else if (name == "--stdin") piped = true;
                else if (name == "--preserve-env") { if (value is null) keepAll = true; else kept.AddRange(value.Split(',')); }
                else return Fail($"sudo: unrecognized option '{option}'");
                continue;
            }
            for (var j = 1; j < option.Length; j++)
            {
                var letter = option[j];
                if (letter is 'u' or 'U' or 'g')
                {
                    var value = j + 1 < option.Length ? option[(j + 1)..] : Value();
                    if (value is null) return Fail($"sudo: option requires an argument -- '{letter}'");
                    if (letter == 'u') target = value;
                    else if (letter == 'U') other = value;
                    break;
                }
                if (letter == 'l') list = true;
                else if (letter == 'n') never = true;
                else if (letter == 'S') piped = true;
                else if (letter == 'i') loginShell = true;
                else if (letter == 's') shellOnly = true;
                else if (letter == 'E') keepAll = true;
                else if (letter is 'k' or 'K') { _sudoers.Remove(SudoKey(user)); if (rest.Count == 0 && option.Length == 2) return new Result(""); }
                else if (letter is not ('v' or 'H' or 'b' or 'P')) return Fail($"sudo: invalid option -- '{letter}'");
            }
        }
        // "sudo EDITOR=nano visudo": the settings in front of the command are for it alone.
        var given = _exported.Where(n => (keepAll || kept.Contains(n)) && _variables.ContainsKey(n)).Select(n => (Name: n, Value: _variables[n])).ToList();
        while (rest.Count > 0 && Assigned(rest[0]) is { } name)
        {
            given.Add((name, rest[0][(name.Length + 1)..]));
            rest.RemoveAt(0);
        }
        // sudo always looks for programs in its own path.
        given.RemoveAll(g => g.Name == "PATH");
        Pending = null;
        if (target.StartsWith('#')) target = machine.RhcsaUsers().FirstOrDefault(u => "#" + u.Uid.ToString(CultureInfo.InvariantCulture) == target)?.Name ?? target;
        if (machine.FindUser(target) is null) return Fail($"sudo: unknown user {target}");
        if (other is not null && machine.FindUser(other) is null) return Fail($"sudo: unknown user {other}");
        if (!list && rest.Count == 0 && !loginShell && !shellOnly && !args.Contains("-v")) return Fail("usage: sudo -h | -K | -k | -V\nusage: sudo [-ABbEHnPS] [-g group] [-u user] [VAR=value] [-i | -s] [command [arg ...]]");

        var bad = string.Concat(machine.SudoFiles().SelectMany(p => machine.WritableByAll(p) ? [$"sudo: {p} is world writable"]
            : machine.SudoMistakes(p, machine.Files[p].Content).Select(m => m.ToString())).Select(m => m + "\n"));
        var command = rest.Count > 0 ? rest[0] : "/bin/bash";
        if (rest.Count > 0 && command is "cd") return Fail("sudo: cd: command not found\nsudo: \"cd\" is a shell built-in command, it cannot be run directly.");
        // sudo looks only in its secure_path, which has no /usr/local/bin on Rocky 10.
        if (rest.Count > 0 && !command.Contains('/') && machine.Files.ContainsKey("/usr/local/bin/" + command)
            && !machine.Files.ContainsKey("/usr/bin/" + command) && machine.Files.GetValueOrDefault("/etc/sudoers")?.Content.Contains("secure_path = /sbin:/bin:/usr/sbin:/usr/bin\n", StringComparison.Ordinal) == true)
            return Fail($"sudo: {command}: command not found");
        var path = command.Contains('/') ? Full(command) : (IsProgramIn("/usr/bin", command) ? "/bin/" : "/sbin/") + command;
        var line = string.Join(' ', new[] { path }.Concat(rest.Skip(1)));
        var grants = machine.SudoGrants(user);
        var decision = user == "root" ? null : machine.SudoDecision(user, line, target);

        Result Go(string input)
        {
            if (list)
            {
                if (user != "root" && other is not null && other != user && machine.SudoDecision(user, "/usr/bin/bash", other) is not { Denied: false })
                    return Fail($"Sorry, user {user} is not allowed to execute 'list' as {other} on {machine.Name}.");
                return ListRules(other ?? user, rest.Count > 0 ? line : null);
            }
            if (user != "root" && target != user)
            {
                var locked = target == "root" && machine.Files.ContainsKey(SimMachine.RootLockedFile);
                if (grants.Count == 0 || locked)
                {
                    machine.NoteSudo(user, target, Cwd, rest.Skip(1).Prepend(path), "user NOT in sudoers ; ");
                    return Fail($"{user} is not in the sudoers file.");
                }
                if (decision is not { Denied: false })
                {
                    machine.NoteSudo(user, target, Cwd, rest.Skip(1).Prepend(path), "command not allowed ; ");
                    return Fail($"Sorry, user {user} is not allowed to execute '{line}' as {target} on {machine.Name}.");
                }
            }
            // Only a rule for every command, or one with SETENV, lets the caller set variables that sudo does not keep itself.
            if (user != "root" && decision is { SetsVariables: false } && given.Select(g => g.Name).Where(n => !KeptBySudo(n)).ToList() is { Count: > 0 } unwanted)
                return Fail($"sudo: sorry, you are not allowed to set the following environment variables: {string.Join(", ", unwanted)}");
            if (args.Contains("-v") && rest.Count == 0) return new Result("");
            if (loginShell)
            {
                var account = machine.FindUser(target)!;
                machine.NoteSudo(user, target, account.Home, rest.Count == 0 ? [account.Shell] : [account.Shell, "-c", string.Join(' ', rest)], login: true);
                var became = Become(account, true, rest.Count == 0 ? null : string.Join(' ', rest), null, "", Umask(user) | SimMachine.Octal("022"), input);
                // A shell left open at the prompt has not ended yet.
                if (rest.Count > 0) machine.NoteSudoEnded(target, login: true);
                return became;
            }
            machine.NoteSudo(user, target, Cwd, rest.Count == 0 ? ["/bin/bash"] : rest.Skip(1).Prepend(path));
            if (shellOnly && rest.Count == 0)
            {
                if (Nesting == 0)
                {
                    var (here, mask) = (Cwd, Umask(user) | SimMachine.Octal("022"));
                    var hello = Enter(machine, target, "sudo");
                    Cwd = here;
                    KeepMask(target, mask);
                    return hello ?? new Result("");
                }
                return new Result("");
            }
            var before = (_underSudo, _sudoGiven);
            (_underSudo, _sudoGiven) = (true, given);
            try
            {
                var ran = Execute(AsProgram(rest), input, target);
                machine.NoteSudoEnded(target);
                // sudo itself says that it cannot find a program, also one that may not be run, and ends with 1.
                var missing = ran.Code is 126 or 127 && ran.Error.TrimEnd('\n') is var why
                    && (why.EndsWith($"{command}: command not found", StringComparison.Ordinal) || why == $"bash: {command}: Permission denied");
                return missing ? Fail($"sudo: {command}: command not found") : ran;
            }
            finally { (_underSudo, _sudoGiven) = before; }
        }

        var free = user == "root" || target == user || decision is { NoPassword: true, Denied: false }
            || (list || args.Contains("-v")) && grants.Any(g => g.NoPassword) || _sudoers.Contains(SudoKey(user)) || _sudoAnswered;
        Result Answer()
        {
            if (free) return Go(stdin);
            if (never) return Fail("sudo: a password is required");
            var tries = 0;
            Result Question(string said, string input) => Ask(said, $"[sudo] password for {user}: ", true, input, password =>
            {
                if (machine.PasswordMatches(user, password) && machine.AccountRefusal(user) is null)
                {
                    if (grants.Count > 0) _sudoers.Add(SudoKey(user));
                    return Go(piped ? "" : stdin);
                }
                return ++tries < 3 ? Question("Sorry, try again.\n", "") : Fail("sudo: 3 incorrect password attempts");
            });
            return Question("", piped ? stdin : "");
        }
        var result = Answer();
        return bad.Length == 0 ? result : result with { Error = bad + result.Error };
    }

    // env_keep in Rocky's /etc/sudoers.
    private static bool KeptBySudo(string name) => name.StartsWith("LC_", StringComparison.Ordinal) || name is "LANG" or "LANGUAGE" or "LINGUAS"
        or "COLORS" or "DISPLAY" or "HOSTNAME" or "HISTSIZE" or "KDEDIR" or "LS_COLORS" or "MAIL" or "PS1" or "PS2" or "QTDIR" or "USERNAME" or "XAUTHORITY";

    /// <summary>The editor the first of these variables names, for a command that opens one. sudo passes none of them on unless told to.</summary>
    internal string? EditorIn(params string[] names) => names.Select(n => _underSudo ? _sudoGiven.LastOrDefault(g => g.Name == n).Value : _exported.Contains(n) ? _variables.GetValueOrDefault(n) : null)
        .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    // "/usr/bin/nano -w" is nano.
    internal static string? ProgramOf(string? command) => command?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split('/')[^1];

    // The password for the sudo in a longer line has been typed already.
    private bool _sudoAnswered;

    /// <summary>
    /// "sudo dnf list | grep http" asks for the password before anything of the line runs, so that the rest of the line
    /// gets what sudo's command says. A line that is one sudo command asks for itself.
    /// </summary>
    private Result? AskSudoFirst(string line, string user, string input)
    {
        if (Nesting > 0 || !Interactive || _sudoAnswered || user == "root" || !line.Contains("sudo", StringComparison.Ordinal) || _sudoers.Contains(SudoKey(user))) return null;
        var tokens = Tokenize(line);
        if (!tokens.Any(t => t.Operator)) return null;
        var at = -1;
        for (var i = 0; i < tokens.Count && at < 0; i++)
            if (!tokens[i].Operator && tokens[i].Text == "sudo" && (i == 0 || tokens[i - 1].Operator && tokens[i - 1].Text is "|" or "||" or "&&" or ";" or "|&")) at = i;
        if (at < 0) return null;
        var words = tokens.Skip(at + 1).TakeWhile(t => !t.Operator).Select(t => t.Text).ToList();
        var target = "root";
        while (words.Count > 0 && words[0].StartsWith('-'))
        {
            if (words[0].Any(c => c is 'n' or 'k' or 'K' or 'S' or 'l' or 'v') && !words[0].StartsWith("--", StringComparison.Ordinal)) return null;
            if (words[0] is "-u" or "-g" && words.Count > 1) { if (words[0] == "-u") target = words[1]; words.RemoveAt(0); }
            words.RemoveAt(0);
        }
        words = words.SkipWhile(w => Assigned(w) is not null).ToList();
        if (words.Count == 0 || machine.FindUser(target) is null || target == user) return null;
        var command = words[0].Contains('/') ? Full(words[0]) : (IsProgramIn("/usr/bin", words[0]) ? "/bin/" : "/sbin/") + words[0];
        if (machine.SudoDecision(user, string.Join(' ', words.Skip(1).Prepend(command)), target) is { NoPassword: true, Denied: false }) return null;
        var tries = 0;
        return Question("");

        Result Question(string said) => Ask(said, $"[sudo] password for {user}: ", true, "", password =>
        {
            if (!machine.PasswordMatches(user, password) || machine.AccountRefusal(user) is not null)
                return ++tries < 3 ? Question("Sorry, try again.\n") : Fail("sudo: 3 incorrect password attempts");
            if (machine.SudoGrants(user).Count > 0) _sudoers.Add(SudoKey(user));
            _sudoAnswered = true;
            try { return Interpret(line, user, input); }
            finally { _sudoAnswered = false; }
        });
    }

    private Result ListRules(string who, string? command)
    {
        if (command is not null)
            return machine.SudoDecision(who, command) is { Denied: false } || who == "root" ? new Result(command + "\n") : new Result("", 1);
        var grants = machine.SudoGrants(who);
        if (grants.Count == 0) return new Result($"User {who} is not allowed to run sudo on {machine.Name}.\n");
        var text = new StringBuilder($"Matching Defaults entries for {who} on {machine.Name}:\n    !visiblepw, always_set_home, match_group_by_gid, always_query_group_plugin,\n    env_reset, env_keep=\"COLORS DISPLAY HOSTNAME HISTSIZE KDEDIR LS_COLORS\",\n"
            + "    env_keep+=\"MAIL PS1 PS2 QTDIR USERNAME LANG LC_ADDRESS LC_CTYPE\",\n    env_keep+=\"LC_COLLATE LC_IDENTIFICATION LC_MEASUREMENT LC_MESSAGES\",\n"
            + "    env_keep+=\"LC_MONETARY LC_NAME LC_NUMERIC LC_PAPER LC_TELEPHONE\",\n    env_keep+=\"LC_TIME LC_ALL LANGUAGE LINGUAS _XKB_CHARSET XAUTHORITY\",\n"
            + "    secure_path=/sbin\\:/bin\\:/usr/sbin\\:/usr/bin\n\n" + $"User {who} may run the following commands on {machine.Name}:\n");
        for (var i = 0; i < grants.Count;)
        {
            var (runAs, rule) = (grants[i].RunAs, grants[i].Rule);
            text.Append("    (").Append(runAs.Replace(":", " : ", StringComparison.Ordinal)).Append(") ");
            var free = false;
            for (var first = true; i < grants.Count && grants[i].Rule == rule; i++, first = false)
            {
                if (!first) text.Append(", ");
                if (grants[i].NoPassword != free) text.Append((free = grants[i].NoPassword) ? "NOPASSWD: " : "PASSWD: ");
                text.Append(grants[i].Denied ? "!" : "").Append(grants[i].Command);
            }
            text.Append('\n');
        }
        return new Result(text.ToString());
    }

    private Result RhId(List<string> args, string user)
    {
        var (options, operands, error) = GetOpts(args, "ugGnr", "", ("user", 'u'), ("group", 'g'), ("groups", 'G'), ("name", 'n'), ("real", 'r'));
        if (error is not null) return BadUsage("id", error, "id [OPTION]... [USER]...");
        var chosen = options.Select(o => o.Option).ToHashSet();
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var who in operands.Count > 0 ? operands : [user])
        {
            if (machine.FindUser(who) is null) { errors.Append($"id: ‘{who}’: no such user\n"); continue; }
            var groups = machine.RhcsaGroupsOf(who).ToList();
            var names = chosen.Contains('n');
            string Tagged(string group) => $"{machine.RhcsaGid(group)}({group})";
            output.Append(chosen.Contains('G') ? string.Join(' ', groups.Select(g => names ? g : machine.RhcsaGid(g).ToString(CultureInfo.InvariantCulture)))
                : chosen.Contains('u') ? names ? who : machine.RhcsaId(who).ToString(CultureInfo.InvariantCulture)
                : chosen.Contains('g') ? names ? groups[0] : machine.RhcsaGid(groups[0]).ToString(CultureInfo.InvariantCulture)
                : $"uid={machine.RhcsaId(who)}({who}) gid={Tagged(groups[0])} groups={string.Join(',', groups.Select(Tagged))}"
                    // About oneself, id adds the SELinux context of the login.
                    + (operands.Count == 0 && JobPath is null ? " context=unconfined_u:unconfined_r:unconfined_t:s0-s0:c0.c1023" : "")).Append('\n');
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result RhGroups(List<string> args, string user)
    {
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var who in args.Count > 0 ? args : [user])
            if (machine.FindUser(who) is null) errors.Append($"groups: ‘{who}’: no such user\n");
            else output.Append(args.Count > 0 ? $"{who} : " : "").Append(string.Join(' ', machine.RhcsaGroupsOf(who))).Append('\n');
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    // getent for the account files; the other databases are left to the shell's own.
    private Result? RhGetent(List<string> args, string user)
    {
        args = [.. args.Where(a => a != "--")];
        if (args is not [var database and ("passwd" or "group" or "shadow" or "gshadow"), .. var keys]) return null;
        var path = "/etc/" + database;
        if (database is "shadow" or "gshadow" && user != "root") return new Result("", keys.Count > 0 ? 2 : 0);
        var lines = Lines(machine.Files.GetValueOrDefault(path)?.Content ?? "").Where(l => l.Length > 0 && l[0] != '#').ToList();
        if (keys.Count == 0) return new Result(Join(lines));
        var found = new List<string>();
        var missing = false;
        foreach (var key in keys)
        {
            var line = lines.FirstOrDefault(l => l.Split(':')[0] == key)
                ?? (database is "passwd" or "group" ? lines.FirstOrDefault(l => l.Split(':') is { Length: > 2 } f && f[2] == key) : null);
            if (line is null) missing = true;
            else found.Add(line);
        }
        return new Result(Join(found), missing ? 2 : 0);
    }

    private Result RhUmask(List<string> args, string user)
    {
        var mask = Umask(user);
        static string Letters(int mask) => string.Join(',', new[] { ('u', 6), ('g', 3), ('o', 0) }.Select(w =>
            $"{w.Item1}={((mask >> w.Item2 & 4) == 0 ? "r" : "")}{((mask >> w.Item2 & 2) == 0 ? "w" : "")}{((mask >> w.Item2 & 1) == 0 ? "x" : "")}"));
        var octal = Convert.ToString(mask, 8).PadLeft(4, '0');
        switch (args)
        {
            case []: return new Result(octal + "\n");
            case ["-S"]: return new Result(Letters(mask) + "\n");
            case ["-p"]: return new Result($"umask {octal}\n");
            case [var value] when !value.StartsWith('-') || value.Length > 1 && value[1] is 'r' or 'w' or 'x':
                if (value.All(char.IsAsciiDigit) && (value.Length > 4 || value.Any(c => c > '7'))) return Fail($"bash: umask: {value}: octal number out of range");
                if (SimMachine.ParseUmask(value, mask) is not { } next) return Fail($"bash: umask: `{value}': invalid symbolic mode operator");
                KeepMask(user, next);
                return new Result("");
            default: return Fail("bash: umask: usage: umask [-p] [-S] [mode]", 2);
        }
    }

    /// <summary>Reads a startup file as this user's shell does, and returns the umask it leaves behind.</summary>
    internal static int UmaskAfter(SimMachine machine, string text, int mask, string user)
    {
        // The mask is given first: making the shell would ask for it, which reads the files again.
        var shell = new SimCommands(machine) { Interactive = false, Nesting = 1, _loginUser = user };
        shell.KeepMask(user, mask);
        // A startup file is read, not run, so it may "return". A function may do so too.
        new SimScriptHost(machine, shell, user, "", [0]).Run($"{shell.ShellNumbers(user)}{shell.ShellEnvironment(user)}\n__file() {{\n{text}\n}}\n__file\n");
        return shell._masks.TryGetValue(0, out var kept) ? kept.Mask : mask;
    }

    // "source FILE" for a file that sets the umask; anything else is not this area's.
    private Result? RhSource(List<string> args, string user)
    {
        if (args is not [var file]) return null;
        var (content, _) = Read(Full(file), user);
        if (content is null || !content.Replace(SimMachine.ShippedUmaskLine, "", StringComparison.Ordinal).Contains("umask", StringComparison.Ordinal)) return null;
        KeepMask(user, machine.Sourced(Full(file), Umask(user), user));
        return new Result("");
    }

    // ---- editing the files that need care ---------------------------------------------------

    private Result RhVisudo(List<string> args, string stdin, string user)
    {
        var (options, operands, error) = GetOpts(args, "csq", "f", ("check", 'c'), ("file", 'f'), ("strict", 's'), ("quiet", 'q'));
        if (error is not null || operands.Count > 1) return BadUsage("visudo", error ?? "too many arguments", "visudo [-chqsV] [[-f] sudoers ]");
        var given = options.LastOrDefault(o => o.Option == 'f').Value ?? operands.FirstOrDefault();
        var path = given is null ? SimMachine.SudoersPath : Full(given);
        var check = options.Any(o => o.Option == 'c');
        PendingEdit = null;
        // Checking needs no more than reading the file; changing it needs root.
        if (user != "root" && (!check || machine.Files.ContainsKey(path) && Read(path, user).Content is null)) return Fail($"visudo: {path}: Permission denied");
        if (check)
        {
            // The main file brings the ones it includes with it.
            var files = path == SimMachine.SudoersPath ? machine.SudoFiles() : [path];
            if (files.FirstOrDefault(f => !machine.Files.ContainsKey(f)) is { } missing) return Fail($"visudo: unable to open {missing}: No such file or directory");
            // With a mistake in a rule, nothing is said about the files without one.
            var mistakes = string.Concat(files.SelectMany(f => machine.SudoMistakes(f, machine.Files[f].Content)).Select(m => m + "\n"));
            if (mistakes.Length > 0) return new Result("", 1, mistakes);
            var output = new StringBuilder();
            var errors = new StringBuilder();
            foreach (var each in files)
            {
                var (file, bad) = (machine.Files[each], errors.Length);
                // Only the files sudo itself reads are held to their owner and mode.
                if (given is null && (file.Owner != "root" || file.Group != "root")) errors.Append($"{each}: wrong owner (uid, gid) should be (0, 0)\n");
                if (given is null && file.Mode != SimMachine.Octal("440")) errors.Append($"{each}: bad permissions, should be mode 0440\n");
                if (errors.Length == bad) output.Append(each).Append(": parsed OK\n");
            }
            return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
        }
        string? Save(string text)
        {
            if (machine.Files.TryGetValue(path, out var file)) (file.Content, file.Modified) = (text, machine.Now);
            // A new file under /etc/sudoers.d gets 0640 on Rocky 10, which "visudo -c" then complains about.
            else if (machine.Files.ContainsKey(Parent(path))) machine.Put(path, text, "root", "root", path == SimMachine.SudoersPath ? "440" : "640");
            else return "No such file or directory";
            return null;
        }

        var editor = EditorIn("SUDO_EDITOR", "VISUAL", "EDITOR");
        var program = ProgramOf(editor);
        if (program is not (null or "vi" or "vim" or "nano")) return EditedBy(editor!, path, stdin, Save);
        PendingEdit = new(path, machine.Files.GetValueOrDefault(path)?.Content ?? "", text =>
            machine.SudoMistakes(path, text) is [var first, ..] ? $"syntax error at line {first.Line} ({first.Reason}), not saved" : Save(text)) { Nano = program == "nano" };
        return Interactive ? new Result("") : Fail("visudo: there is no terminal to edit in");
    }

    // "echo RULE | sudo EDITOR=tee visudo -f FILE": visudo gives any program its working copy, and checks what comes back.
    private Result EditedBy(string editor, string path, string stdin, Func<string, string?> save)
    {
        var copy = path + ".tmp";
        var before = machine.Files.GetValueOrDefault(path)?.Content ?? "";
        if (!machine.Files.ContainsKey(Parent(path))) return Fail($"visudo: {path}: No such file or directory");
        machine.Put(copy, before, "root", "root", "600");
        var ran = Execute([.. Tokenize(editor).Select(t => t.Text), copy], stdin, "root");
        var text = machine.Files.GetValueOrDefault(copy)?.Content ?? before;
        machine.Files.Remove(copy);
        Result Say(string more, int code) => ran with { Error = ran.Error + more, Code = code };
        if (ran.Code == 127) return Say($"visudo: no editor found (editor path = {editor})\n", 1);
        if (text.Length == 0 && before.Length > 0) return Say($"visudo: zero length temporary file ({copy}), {path} unchanged\n", 1);
        if (machine.SudoMistakes(path, text) is { Count: > 0 } mistakes) return Say(string.Concat(mistakes.Select(m => m + "\n")) + "What now? \n", 1);
        if (text == before && machine.Files.ContainsKey(path)) return Say($"visudo: {copy} unchanged\n", 0);
        return save(text) is { } why ? Say($"visudo: {path}: {why}\n", 1) : ran;
    }

    private Result RhVipw(string command, List<string> args, string user)
    {
        var shadow = args.Contains("-s") || args.Contains("--shadow");
        var path = command == "vigr" || args.Contains("-g") ? shadow ? SimMachine.GshadowPath : SimMachine.GroupPath : shadow ? SimMachine.ShadowPath : SimMachine.PasswdPath;
        PendingEdit = null;
        if (user != "root") return Fail($"{command}: Permission denied.");
        PendingEdit = new(path, machine.Files.GetValueOrDefault(path)?.Content ?? "", text => Write(path, text, "root")) { Nano = ProgramOf(EditorIn("VISUAL", "EDITOR")) == "nano" };
        return new Result("");
    }
}
