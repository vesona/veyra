using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>Interprets the subset of shell and Linux tools the simulated server supports.</summary>
public sealed partial class SimCommands(SimMachine start)
{
    private SimMachine machine = start;

    public static readonly string[] Names =
    [
        "cat", "cd", "iptables", "timedatectl", "yes", "find", "truncate", "chage", "chgrp", "chmod", "chown", "clear", "curl", "df", "du", "echo", "exit", "getent", "gpasswd", "grep", "groups", "head",
        "cmp", "cp", "groupadd", "help", "history", "hostname", "id", "journalctl", "ls", "mkdir", "nano", "nft", "passwd", "ping", "printf", "pwd", "rm", "sed",
        "sha256sum", "stat", "sudo", "systemctl", "tail", "tee", "test", "touch", "useradd", "adduser", "addgroup", "deluser", "userdel", "chsh", "visudo", "usermod", "whoami",
        "basename", "dirname", "false", "file", "less", "ln", "more", "mv", "readlink", "rmdir", "true", "type",
        "apt", "apt-get", "command", "diff", "install", "rsync", "su", "tar", "export", "sleep", "unset", "xargs", "seq", "timeout", "expr", "read", "break", "continue", ":", "crontab", "git", "docker", "mktemp", "realpath", "paste", "comm", "umask", "gzip", "gunzip", "zcat", "getfacl", "setfacl", "ulimit",
    ];

    /// <summary>Every command the simulated shell knows, in order, for help and tab completion.</summary>
    public static IReadOnlyList<string> AllNames => UbuntuCommands.Value;

    // Worked out when first asked, since the lists live in several files whose static fields start in no set order.
    private static readonly Lazy<string[]> UbuntuCommands = new(ListUbuntuCommands);
    private static readonly Lazy<string[]> PracticeServerCommands = new(ListPracticeServerCommands);

    private static string[] ListUbuntuCommands() => [.. Names.Concat(TextNames).Concat(SystemNames).Concat(NetworkNames).Distinct().Order(StringComparer.Ordinal)];

    private static string[] ListPracticeServerCommands() => [.. AllNames.Concat(PracticeServerNames).Except(UbuntuOnlyNames).Distinct().Order(StringComparer.Ordinal)];

    // What Ubuntu has and Rocky Linux, and so the practice server, has not.
    private static readonly string[] UbuntuOnlyNames = ["apt", "apt-get", "dpkg", "iptables", "ufw", "netplan", "addgroup", "delgroup", "deluser"];

    /// <summary>Every command one server has, in order.</summary>
    internal static string[] CommandsOn(SimMachine machine) => (machine.IsRhcsa ? PracticeServerCommands : UbuntuCommands).Value;

    /// <summary>Whether a server has a command. A package the learner installs is not looked at.</summary>
    internal static bool Has(SimMachine machine, string command) => machine.Inside is { } box ? box.HasProgram(machine, command) || ContainerInside.InSomeVenv(machine, command) : Array.BinarySearch(CommandsOn(machine), command, StringComparer.Ordinal) >= 0
        || command == "gh" && machine.Files.ContainsKey(SimHub.Program);

    // What only the RHCSA practice server has, so that the Ubuntu server does not offer it.
    internal static IEnumerable<string> PracticeServerNames => RhcsaStorageNames.Concat(RhcsaNetworkNames).Concat(RhcsaBootNames).Concat(RhcsaAdminNames).Concat(RhcsaEverydayNames).Concat(RhcsaMoreNames).Concat(RhcsaGapNames).Concat(["apropos", "mandb", "whatis"]);

    public string Cwd { get; private set; } = $"/home/{SimMachine.Learner}";

    // The current folder as "cd" was told, where that leads through a link.
    private string _cwdAsWritten = "";

    /// <summary>The current folder as pwd and the prompt name it: through the links it was reached by.</summary>
    internal string NamedCwd => _cwdAsWritten.Length > 0 && Follow(Full(_cwdAsWritten)) == Cwd ? _cwdAsWritten : Cwd;

    /// <summary>Whether what a command prints lands on a terminal, as it does for a learner, and not in a check's capture.</summary>
    public bool Interactive { get; init; } = true;

    /// <summary>The terminal's width, for lists and the app's own messages. The terminal keeps it up to date.</summary>
    public int ScreenColumns { get; set; } = 80;

    // Whether the command running now writes to the terminal, and not into a pipe or a file.
    private bool _toTerminal;

    // Where "cd -" goes back to.
    private string _previous = $"/home/{SimMachine.Learner}";

    public sealed record Result(string Output, int Code = 0, string Error = "")
    {
        /// <summary>Both streams of a script in the order they were printed, for when both reach the terminal.</summary>
        internal string? Mixed { get; init; }
    }

    private static Result Fail(string message, int code = 1) => new("", code, message + "\n");

    /// <summary>The exit status of the last pipeline, which $? shows.</summary>
    private int _status;

    /// <summary>Runs a command line with quoting, variables, globs, ';', '&amp;&amp;', '||', pipes and redirection.</summary>
    public Result Run(string line, string user = SimMachine.Learner) => Run(line, user, "");

    private Result Run(string line, string user, string input)
    {
        lock (machine.Gate)
        {
            if (Nesting == 0)
            {
                RunDueCron();
                Spent[0] = 0;
            }
            _exiting = false;
            try
            {
                if (InRecovery && Nesting == 0 && _program is null) return RecoveryLine(line);
                // After "sudo -i", "su -" or ssh, what is typed is run by that user.
                if (Nesting == 0 && user == SimMachine.Learner) user = User;
                if (Nesting == 0 && _program is { } waiting) return waiting(line);
                SyncAccountFiles();
                if (Nesting == 0 && machine.IsRhcsa && Interactive && FirstShell() is { } hello) return After(hello, Answering(line) ?? Interpret(line, User, input));
                return Answering(line) ?? Interpret(line, user, input);
            }
#pragma warning disable CA1031 // Whatever was typed, the learner gets a message and the next prompt.
            catch (Exception fault)
#pragma warning restore CA1031
            {
                _status = 2;
                return Fail(Explain("bash", fault), 2);
            }
        }
    }

    // What the login files printed comes before the answer to the first line.
    private static Result After(Result first, Result then) => new(first.Output + then.Output, then.Code, first.Error + then.Error)
        { Mixed = first.Output + first.Error + (then.Mixed ?? then.Output + then.Error) };

    private static string Explain(string command, Exception fault) => fault switch
    {
        RegexMatchTimeoutException => $"{command}: this pattern takes too long to match on the simulated server",
        ArgumentException => $"{command}: invalid pattern or argument",
        OverflowException => $"{command}: number too large",
        PathTooLongException => $"{command}: File name too long",
        InsufficientExecutionStackException => $"{command}: these folders go too deep for the simulated server",
        _ => $"{command}: the simulated server cannot run this",
    };

    private Result Interpret(string line, string user, string input = "")
    {
        // "sleep 30 & jobs": the first command stays behind as a job, and the rest of the line goes on.
        if (machine.IsRhcsa && Nesting == 0 && ShellText.FirstJob(line) is >= 0 and var cut && StartJob(line[..(cut + 1)], user) is { } started)
        {
            var rest = Interpret(line[(cut + 1)..].Trim(), user);
            return new Result(started.Output + rest.Output, rest.Code, started.Error + rest.Error);
        }
        if (machine.IsRhcsa && (AskSudoFirst(line, user, input) ?? WordOfThePrompt(line, user)) is { } answered) return answered;
        if (FullShell(line, user) is { } full) return full;
        if (IsCompound(line)) return Compound([.. Statements(line)], user, new Outcome(), "bash: syntax error", script: false);

        if (Refused(line) is { } refused) return refused;
        if (machine.IsRhcsa && StartJob(line, user) is { } job) return job;

        var output = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        // Both streams as each command of the line wrote them, so that an error stays where it happened.
        var inOrder = new StringBuilder();
        var tokens = Tokenize(line);
        if (SyntaxError(tokens) is { } bad)
        {
            _status = 2;
            return Fail($"bash: {bad}", 2);
        }
        var start = 0;
        var run = true;
        for (var i = 0; i <= tokens.Count && !_exiting && _jump == Jump.None; i++)
        {
            if (i < tokens.Count && !IsListOperator(tokens[i])) continue;
            if (run && i > start)
            {
                // "! command" turns its answer round.
                var not = tokens[start] is { Operator: false, Quoted: false, Text: "!" };
                var command = tokens.GetRange(not ? start + 1 : start, i - start - (not ? 1 : 0));
                var result = Pipeline(command, user, input);
                // What was piped in waits for the command that reads it: "mkdir -p .ssh && cat >> file" gives it to cat.
                if (!LeavesInput(command)) input = "";
                if (not) result = result with { Code = result.Code == 0 ? 1 : 0 };
                output.Append(result.Output);
                errors.Append(result.Error);
                inOrder.Append(result.Mixed ?? result.Output + result.Error);
                _status = code = result.Code;
            }
            // A skipped command leaves the status alone, so "a && b || c" reads left to right.
            if (i < tokens.Count) run = tokens[i].Text switch { "&&" => code == 0, "||" => code != 0, _ => true };
            start = i + 1;
        }
        return new Result(output.ToString(), code, errors.ToString()) { Mixed = errors.Length > 0 ? inOrder.ToString() : null };
    }

    /// <summary>These never read their input, so the next command of the line gets it, as in "mkdir -p x; cat > x/key".</summary>
    private static bool LeavesInput(List<Token> command) =>
        command.FirstOrDefault(t => t is { Operator: false } && t.Text != "sudo").Text is "[" or "cd" or "chgrp" or "chmod" or "chown" or "echo" or "export" or "false"
            or "install" or "ln" or "mkdir" or "printf" or "restorecon" or "rm" or "set" or "sleep" or "test" or "touch" or "true" or "umask"
        && !command.Any(t => t is { Operator: true, Text: "|" });

    // What stands behind the command that is running now. A real shell has started it too, so ps lists it.
    private IEnumerable<Token> _downThePipe = [];

    private Result Pipeline(List<Token> tokens, string user, string stdin = "")
    {
        var errors = "";
        var result = new Result("");
        var start = 0;
        for (var i = 0; i <= tokens.Count; i++)
        {
            if (i < tokens.Count && tokens[i] is not { Operator: true, Text: "|" }) continue;
            _downThePipe = tokens.Skip(i + 1);
            result = Stage(tokens.GetRange(start, i - start), stdin, user, piped: i < tokens.Count);
            if (result.Mixed is { } mixed) result = result with { Mixed = errors + mixed };
            errors += result.Error;
            stdin = result.Output;
            start = i + 1;
        }
        return result with { Error = errors };
    }

    // How many commands are running one another just now.
    private int _inside;

    // Whether the command being run was named with its folder. That runs the program where the shell has one of its own.
    private bool _byPath;

    // What sudo and xargs start is never part of the shell.
    private List<string> AsProgram(List<string> words) => machine.IsRhcsa && words[0] == "kill" ? ["/usr/bin/kill", .. words.Skip(1)] : words;

    /// <summary>
    /// Runs one command, its words already filled in. sudo, command, nohup, nice, find -exec and others run the rest of
    /// their line by calling this again, so a line of thousands would use up the stack, which ends the whole app.
    /// </summary>
    private Result Execute(List<string> args, string stdin, string user)
    {
        if (_inside > 32 || !System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            return Fail($"{args.FirstOrDefault()}: too many commands inside one another");
        _inside++;
        try { return ExecuteOne(args, stdin, user); }
        finally { _inside--; }
    }

    /// <summary>This switch is where a command's name leads to its code.</summary>
    private Result ExecuteOne(List<string> args, string stdin, string user)
    {
        if (args.Count == 0) return new Result("");
        var command = machine.IsRhcsa ? WithoutFolder(args[0]) : args[0];
        _byPath = command != args[0];
        var rest = args.Skip(1).ToList();
        if (command is "cp" or "mv" or "install" && rest is not ["--help"] && TakePlacing(command, rest, user) is { } misplaced) return misplaced;
        var flags = rest.Where(a => a.StartsWith('-') && a.Length > 1).ToList();
        var operands = rest.Where(a => !a.StartsWith('-') || a.Length == 1).ToList();
        // So does the inside of a container, which has only what its image brought.
        if (machine.Inside is not null && Boxed(ref command, rest, stdin, user) is { } boxed) return boxed;
        // On the open bench, what leaves the machine goes over the bench's network.
        if (machine.Wire is not null && machine.Inside is null && OnBench(command, rest, stdin, user) is { } wired) return wired;
        // The practice server, and Rocky Linux, answer some commands their own way.
        if (machine.IsRhcsa)
        {
            if (command == args[0] && OffPath(command, user)) return Fail($"{command}: command not found", 127);
            if (Rhcsa(command, rest, stdin, user) is { } practice) return practice;
        }
        else if (machine.IsRocky && Rocky(command, rest, user) is { } rocky) return rocky;
        if (UnknownOptions(command, flags) is { } refused) return refused;
        if (rest is ["--help"] && ShortHelp(command) is { } help) return help;

        switch (command)
        {
            // ---- the shell itself ----
            case "sudo": return Sudo(rest, stdin, user);
            case "command" when rest is ["-v" or "-V", .. var asked]: return CommandV(asked, user, rest[0] == "-V");
            case "command": return rest.Count == 0 ? new Result("") : Execute(rest, stdin, user);
            // The practice server runs it as a real shell does: with its arguments, its input and what was exported.
            case "bash" or "sh" or "/bin/sh" or "/bin/bash" when rest.Count > 1 && rest[0] is ['-', not '-', ..] and [.., 'c'] && (machine.IsRhcsa || rest[0] != "-c" || NeedsFullShell(rest[1])):
                return ShellCommand(command, rest[0][1..^1], rest[1], rest[2..], stdin, user);
            case "bash" or "sh" or "/bin/sh" or "/bin/bash" when machine.IsRhcsa && rest.Count == 0 && stdin.Length > 0:
                return ShellCommand(command, "", stdin, [], "", user);
            case "bash" or "sh" or "/bin/sh" or "/bin/bash" when rest is ["-c", var inner]:
                return Child(user).RunScript(inner, user);
            case "bash" or "sh" or "/bin/sh" or "/bin/bash" when rest is [var file, ..] && !file.StartsWith('-'):
                return RunScriptFile(command, file, rest[1..], stdin, user);
            case "help": return Help(operands);
            case "type": return TypeOf(rest, user);
            case "export": return Export(rest);
            case "unset": return Unset(rest);
            case "clear": return new Result("\x1b[H\x1b[2J\x1b[3J");
            case "exit":
                _exiting = true;
                return new Result("", rest.Count > 0 && int.TryParse(rest[0], out var status) ? status & 0xFF : _status);
            case "test" or "[": return Test(rest, user, command);
            case "true" or ":": return new Result("");
            case "break": return LeaveLoop(Jump.Break, command);
            case "continue": return LeaveLoop(Jump.Continue, command);
            case "read": return ReadLine(rest, stdin);
            case "false": return new Result("", 1);
            case "umask": return UbuntuUmask(rest);
            case "gzip" or "gunzip" or "zcat": return Compressor(command, rest, stdin, user);
            case "sleep": return Sleep(rest);
            case "timeout": return Timeout(rest, stdin, user);
            case "expr": return Expr(rest);
            case "xargs": return Xargs(rest, stdin, user);
            case "echo": return Echo(rest);
            case "printf": return Printf(rest);
            // yes never ends on its own. A pipe's reader ends it with SIGPIPE, at a terminal it is Ctrl+C.
            case "yes": return new Result(string.Concat(Enumerable.Repeat((rest.Count > 0 ? string.Join(' ', rest) : "y") + "\n", 2000)), _toTerminal ? 130 : 141);

            // ---- accounts ----
            case "whoami": return new Result(user + "\n");
            case "id": return IdOf(operands.FirstOrDefault() ?? user, flags);
            case "groups": return GroupsCommand(operands, user);
            case "su": return Su(rest, user);
            case "passwd": return Passwd(rest, user);
            case "chage": return Chage(rest, user);
            case "chsh": return Chsh(rest, user);
            case "usermod" or "gpasswd": return Membership(command, rest, user);
            case "useradd": return UserAdd(rest, user);
            case "adduser": return AddUser(rest, user);
            case "groupadd": return GroupAdd(rest, user);
            case "addgroup": return rest.Count(a => !a.StartsWith('-')) == 2 ? AddUser(rest, user) : GroupAdd(rest, user);
            case "deluser": return DelUser(rest, user);
            case "userdel" when !machine.IsRhcsa: return UserDel(rest, user);
            case "visudo": return Visudo(rest, user);
            case "getent": return Getent(operands);

            // ---- files and folders ----
            case "pwd": return new Result((flags.Contains("-P") ? Cwd : NamedCwd) + "\n");
            case "cd": return ChangeDirectory(operands.FirstOrDefault() ?? (rest.Contains("-") ? "-" : "~"), user, physical: flags.Contains("-P"));
            case "ls": return ListAll(operands, flags, user);
            case "find": return Find(rest, user, stdin);
            case "touch":
                var create = !flags.Any(f => f == "--no-create" || (!f.StartsWith("--") && f.Contains('c')));
                return Touch(operands, user, create);
            case "mkdir":
                // -v is handled by Told, and -pv is -p with it.
                List<string> words = [.. rest.Where(a => a is not ("-v" or "--verbose")).Select(a => a is "-pv" or "-vp" ? "-p" : a)];
                return Told(command, flags, operands, () => MakeDirectory(words, user));
            case "rm":
                var force = flags.Any(f => f.Contains('f'));
                var recursive = flags.Any(f => f.Contains('r') || f.Contains('R'));
                return Told(command, flags, operands, () => Remove(operands, user, force, recursive));
            case "rmdir": return RemoveFolder(rest, user);
            case "cp" or "mv" when machine.IsRhcsa && FolderFirst(rest) is { } turned:
                return Execute([command, .. turned], stdin, user);
            case "cp":
                bool Has(string letters, params string[] names) =>
                    flags.Any(f => names.Contains(f) || (!f.StartsWith("--") && f.AsSpan().IndexOfAny(letters) >= 0));
                var links = Has("L", "--dereference") ? false : Has("rRadP", "--recursive", "--archive", "--no-dereference");
                char? link = Has("l", "--link") ? 'l' : Has("s", "--symbolic-link") ? 's' : null;
                var how = new CopyHow(Has("rRa", "--recursive", "--archive"), Has("pa", "--preserve", "--archive"), links, MayReplace(flags, stdin), link, Has("f", "--force"));
                var copied = Told(command, flags, operands, () => Copy(operands, user, how));
                // cp -a takes the SELinux label along; a plain copy gets the one of where it lands.
                if (machine.IsRhcsa && copied.Code == 0 && Has("a", "--archive", "--preserve=all", "--preserve=context")) KeepCopiedLabels(operands);
                return copied;
            case "mv": return Told(command, flags, operands, () => Move(operands, user, MayReplace(flags, stdin)));
            case "ln": return MakeLink(rest, user);
            case "readlink": return ReadLink(rest);
            case "install": return Install(rest, user);
            case "rsync": return Rsync(rest, user);
            case "tar": return Tar(rest, stdin, user);
            case "truncate": return Truncate(rest, user);
            case "chmod": return Chmod(rest, user);
            case "setfacl": return Setfacl(rest, user);
            case "getfacl": return Getfacl(rest, user);
            case "ulimit": return Ulimit(rest, user);
            case "chown" or "chgrp":
                var deep = flags.Any(a => a == "--recursive" || (!a.StartsWith("--", StringComparison.Ordinal) && a.Contains('R')));
                return Chown(command, operands, user, deep, Has("v", "--verbose"), Has("c", "--changes"));
            case "stat": return StatAll(rest, user);
            case "file": return FileKind(operands, user);
            case "basename": return BaseName(rest);
            case "mktemp": return MkTemp(rest, user);
            case "realpath": return RealPath(rest);
            case "paste": return Paste(rest, stdin, user);
            case "comm": return Comm(rest, stdin, user);
            case "dirname": return DirName(operands);
            case "df": return Df(rest);
            case "blkid": return Blkid(rest, user);
            case "findmnt": return Findmnt(rest);
            case "du": return Du(rest, user);

            // ---- reading and changing text ----
            case "cat": return Cat(rest, stdin, user);
            case "less" or "more": return operands.Count == 0 ? new Result(stdin) : Page(command, operands, user);
            case "head" or "tail": return HeadTail(command, rest, stdin, user);
            case "grep": return GrepCommand(rest, stdin, user);
            case "sed": return Sed(rest, stdin, user);
            case "diff": return Diff(rest, stdin, user);
            case "cmp": return Compare(operands, flags, user);
            case "tee": return Tee(operands, stdin, user, append: flags.Contains("-a"));
            case "sha256sum": return Checksums(command, rest, stdin, user, bytes => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));

            // ---- the server: network, services, packages ----
            case "hostname": return Hostname(rest);
            case "ping": return Ping(rest);
            case "traceroute": return Traceroute(rest);
            case "crontab": return Crontab(rest, stdin, user);
            case "git": return Git(rest, user);
            // Only where a team's Git server has been set up.
            case "gh" when machine.Files.ContainsKey(SimHub.Program): return Gh(rest, stdin, user);
            case "docker": return Docker(rest, stdin, user);
            case "vim" or "vi": return Fail($"{command}: {command} is not simulated here. To edit a file, use nano: nano FILE", 127);
            case "curl": return Curl(rest, user);
            case "reboot" or "shutdown": return Fail($"{command}: {NoRestart}");
            case "netplan": return RunNetplan(rest, user);
            case "nft": return Nft(rest, user);
            case "systemctl": return Systemctl(operands, flags, rest, user);
            case "journalctl": return Journalctl(rest, user);
            case "apt" or "apt-get": return Apt(command, rest, user);

            // ---- everything else ----
            default:
                // A path such as ./backup.sh runs a script file.
                if (command.Contains('/') && Script(command, rest, stdin, user) is { } ran) return ran;
                return TextTools(command, rest, stdin, user)
                    ?? SystemTools(command, rest, stdin, user)
                    ?? NetworkTools(command, rest, stdin, user)
                    ?? Unknown(command);
        }
    }

    private Result Unknown(string command)
    {
        if (command is "python3" or "python" or "sh" or "bash")
            return Fail($"{command}: the simulated server cannot run programs by hand. Start the service, then read its journal.", 126);
        if (machine.IsRhcsa && machine.InstalledOnly(command) is { } package) return Fail($"{command}: the {package} package is installed, but the simulated server cannot run {command}", 126);
        // A real server has some of these, so "not found" alone would teach the wrong thing.
        return Fail(NotSimulated.Contains(command)
            ? $"{command}: the simulated server does not have this command"
            : $"{command}: command not found", 127);
    }

    private Result Sudo(List<string> rest, string stdin, string user)
    {
        if (rest is ["-l", ..]) return SudoList(rest[1..], user);
        var runAs = "root";
        while (rest.Count > 0 && rest[0].StartsWith('-'))
        {
            if (rest[0] == "-u" && rest.Count > 1) { runAs = rest[1]; rest.RemoveAt(0); }
            rest.RemoveAt(0);
        }
        if (!machine.UserExists(runAs)) return Fail($"sudo: unknown user {runAs}");
        // Only the learner is in the sudo group.
        if (user is not ("root" or SimMachine.Learner)) return Fail($"{user} is not in the sudoers file.");
        return rest.Count == 0 ? Fail("usage: sudo [-u USER] command") : Execute(AsProgram(rest), stdin, runAs);
    }

    private Result Sleep(List<string> rest)
    {
        if (rest.Count == 0) return Missing("sleep", "missing operand");
        if (rest.Find(a => !SleepTime().IsMatch(a)) is { } odd) return Missing("sleep", $"invalid time interval ‘{odd}’");
        // Nothing here takes time, so there is nothing to wait for. On a copy that is being checked the clock moves on.
        if (machine.SleepMovesClock) machine.Ahead += TimeSpan.FromSeconds(Math.Min(rest.Sum(a => Seconds(a) ?? 0), 86400));
        return new Result("");
    }

    private Result IdOf(string who, List<string> flags)
    {
        if (!machine.UserExists(who)) return Fail($"id: ‘{who}’: no such user");
        if (flags.Contains("-nG") || flags.Contains("-Gn")) return new Result(string.Join(' ', machine.GroupsOf(who)) + "\n");
        if (flags.Contains("-G")) return new Result(string.Join(' ', machine.GroupsOf(who).Select(Id)) + "\n");
        var first = machine.GroupsOf(who).First();
        if (flags.Contains("-u")) return new Result($"{Id(who)}\n");
        if (flags.Contains("-g")) return new Result($"{Id(first)}\n");
        if (flags.Contains("-un")) return new Result($"{who}\n");
        if (flags.Contains("-gn")) return new Result($"{first}\n");
        var groups = string.Join(',', machine.GroupsOf(who).Select(g => $"{Id(g)}({g})"));
        return new Result($"uid={Id(who)}({who}) gid={Id(first)}({first}) groups={groups}\n");
    }

    private Result GroupsCommand(List<string> operands, string user)
    {
        var member = operands.FirstOrDefault() ?? user;
        if (!machine.UserExists(member)) return Fail($"groups: ‘{member}’: no such user");
        // Asked about a name, groups says whose they are.
        return new Result((operands.Count > 0 ? $"{member} : " : "") + string.Join(' ', machine.GroupsOf(member)) + "\n");
    }

    private Result Tee(List<string> targets, string stdin, string user, bool append)
    {
        // As the real one: a file that cannot be written is reported, and the text still goes on.
        var unwritten = new StringBuilder();
        foreach (var target in targets)
            if (Write(Full(target), stdin, user, append) is { } why) unwritten.Append($"tee: {target}: {why}\n");
        return new Result(stdin, unwritten.Length > 0 ? 1 : 0, unwritten.ToString());
    }

    /// <summary>Whether a name is a real command that the simulated server does not have.</summary>
    internal static bool Lacks(string command) => NotSimulated.Contains(command);

    private static readonly HashSet<string> NotSimulated = new(StringComparer.Ordinal)
    {
        "alias", "at", "bg", "dd", "dpkg", "fg", "fold", "htop", "ip6tables", "jobs", "join",
        "lastlog", "mtr", "nohup", "openssl", "perl", "python3", "scp", "shred", "shuf", "source", "split", "ssh", "ssh-copy-id", "ssh-keygen", "sudoedit",
        "systemd-analyze", "tcpdump", "time", "tracepath", "watch", "whereis", "zip", "unzip",
    };

    // ---- paths, reading and writing ----------------------------------------------------------

    /// <summary>A typed path as an absolute one: ~ and names relative to the current folder are filled in.</summary>
    public string Full(string path)
    {
        if (path == "~" || path.StartsWith("~/")) path = Home + path[1..];
        if (!path.StartsWith('/')) path = Cwd.TrimEnd('/') + "/" + path;
        return Resolve(path, followLast: false);
    }

    /// <summary>
    /// An absolute path without "." and "..", with the symbolic links on the way followed as the kernel does it.
    /// The last name is followed only when asked, so rm, mv and ls -l can act on a link itself.
    /// </summary>
    private string Resolve(string path, bool followLast)
    {
        var ahead = new Stack<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse());
        var at = "";
        var hops = 0;
        while (ahead.TryPop(out var part))
        {
            if (part == ".") continue;
            if (part == "..") { at = at.Length == 0 ? "" : at[..at.LastIndexOf('/')]; continue; }
            var next = at + "/" + part;
            if ((followLast || ahead.Count > 0) && hops < 40 && machine.Files.TryGetValue(next, out var file) && file.Link is { } target)
            {
                hops++;
                if (target.StartsWith('/')) at = "";
                foreach (var piece in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse()) ahead.Push(piece);
                continue;
            }
            at = next;
        }
        return at.Length == 0 ? "/" : at;
    }

    private bool Reachable(string path, string user)
    {
        for (var at = Parent(path); ; at = Parent(at))
        {
            if (machine.Files.TryGetValue(at, out var dir) && !machine.Allows(dir, user, 1)) return false;
            if (at == "/") return true;
        }
    }

    private static string Parent(string path) => path.LastIndexOf('/') <= 0 ? "/" : path[..path.LastIndexOf('/')];

    /// <summary>Where a path ends up once its symbolic links are followed. A link to nothing leads to a missing path.</summary>
    public string Follow(string path)
    {
        for (var hops = 0; hops < 40 && machine.Files.TryGetValue(path, out var file) && file.Link is { } target; hops++)
            path = Full(target.StartsWith('/') ? target : Parent(path).TrimEnd('/') + "/" + target);
        return path;
    }

    public (string? Content, string? Error) Read(string path, string user)
    {
        path = Follow(path);
        if (path == "/dev/null") return ("", null);
        if (!machine.Files.TryGetValue(path, out var file)) return (null, "No such file or directory");
        if (file.Link is not null && machine.Files.ContainsKey(Follow(path)) && machine.Files[Follow(path)].Link is not null)
            return (null, "Too many levels of symbolic links");
        if (file.IsDirectory) return (null, "Is a directory");
        if (!Reachable(path, user) || !machine.Allows(file, user, 4)) return (null, "Permission denied");
        return (file.Content, null);
    }

    /// <summary>Returns null on success, otherwise the reason.</summary>
    public string? Write(string path, string content, string user, bool append = false)
    {
        if (path == "/dev/null") return null;
        lock (machine.Gate)
        {
            path = Follow(path);
            if (!machine.IsRhcsa && machine.Inside is null && IsAccountFile(path))
                return "The simulated server writes this file itself. Change accounts with usermod, passwd, chsh or gpasswd, "
                    + "and keep sudo rules in /etc/sudoers.d";
            if (machine.Inside is { } box ? box.ReadOnly(path) : machine.IsRhcsa && machine.MountedWith(path, "ro")) return "Read-only file system";
            if (machine.NoRoom(path, !machine.Files.ContainsKey(path))) return "No space left on device";
            if (machine.Files.TryGetValue(path, out var file))
            {
                if (file.IsDirectory) return "Is a directory";
                if (!Reachable(path, user) || !machine.Allows(file, user, 2)) return "Permission denied";
                if (file.Attributes.Contains('i') || (file.Attributes.Contains('a') && !append)) return "Operation not permitted";
                file.Content = append ? file.Content + content : content;
                if (!append) file.Size = 0;
                file.Modified = machine.Now;
                return null;
            }
            if (!machine.Files.TryGetValue(Parent(path), out var dir)) return "No such file or directory";
            if (!dir.IsDirectory) return "Not a directory";
            if (!Reachable(path, user) || !machine.Allows(dir, user, 2)) return "Permission denied";
            if (dir.Attributes.Contains('i')) return "Operation not permitted";
            // A setgid folder hands its group to what is made inside it.
            var group = (dir.Mode & SimMachine.SetGroupId) != 0 ? dir.Group : machine.IsRhcsa ? machine.PrimaryGroupOf(user) : machine.PrimaryGroup(user);
            var squashed = user == "root" && machine.OnShare(path);
            machine.Files[path] = new SimFile { Content = content, Owner = squashed ? "nobody" : user, Group = squashed ? "nobody" : group, Modified = machine.Now };
            machine.Files[path].Mode = machine.IsRhcsa ? NewMode(user, folder: false) : SimMachine.Octal("666") & ~_mask;
            Inherit(dir, machine.Files[path], SimMachine.Octal("666"));
            return null;
        }
    }

    private Result ReadAll(List<string> paths, string user, string tool, string stdin = "")
    {
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var path in paths)
        {
            var (content, error) = path == "-" ? (stdin, null) : Read(Full(path), user);
            // Full takes the "/" off, but "file/" asks for a folder.
            if (error is null && path.EndsWith('/')) error = "Not a directory";
            if (error is null) output.Append(content);
            else errors.Append($"{tool}: {path}: {error}\n");
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result ChangeDirectory(string target, string user, bool physical = false)
    {
        var back = target == "-";
        if (back) target = _previous;
        // ".." takes away the last name of the folder as it was written, also behind a link.
        var written = WithoutDots(target.StartsWith('/') || target.StartsWith('~') ? target : NamedCwd.TrimEnd('/') + "/" + target);
        var path = Follow(Full(written));
        if (physical || !machine.Files.ContainsKey(path)) (written, path) = ("", Follow(Full(target)));
        if (!machine.Files.TryGetValue(path, out var dir)) return Fail($"bash: cd: {target}: No such file or directory");
        if (!dir.IsDirectory) return Fail($"bash: cd: {target}: Not a directory");
        if (!Reachable(path, user) || !machine.Allows(dir, user, 1)) return Fail($"bash: cd: {target}: Permission denied");
        _previous = NamedCwd;
        (Cwd, _cwdAsWritten) = (path, written.StartsWith('/') ? written : "");
        return new Result(back ? NamedCwd + "\n" : "");
    }

    private static string WithoutDots(string path)
    {
        if (!path.StartsWith('/')) return path;
        var names = new List<string>();
        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (name != "..") { if (name != ".") names.Add(name); }
            else if (names.Count > 0) names.RemoveAt(names.Count - 1);
        return "/" + string.Join('/', names);
    }

    /// <summary>The names in a folder, if this user could list it.</summary>
    public IEnumerable<(string Name, bool IsDirectory)> Listable(string directory, string user)
    {
        var path = Resolve(Full(directory), followLast: true);
        if (!machine.Files.TryGetValue(path, out var folder) || !folder.IsDirectory || !machine.Allows(folder, user, 4) || !Reachable(path, user))
            return [];
        bool IsFolder(string child) => machine.Files.GetValueOrDefault(Resolve(child, followLast: true)) is { IsDirectory: true };
        return Children(path).Select(p => (p[(p.LastIndexOf('/') + 1)..], IsFolder(p)));
    }

    // Keys without a slash at the start hold what stands on disks that are not mounted, which nobody can see.
    public IEnumerable<string> Children(string directory)
    {
        // Every command that walks folders asks this at each level, from inside the level above. Very deep ones would use up
        // the stack, which ends the whole app. This stops first, with an error that is caught.
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        var within = directory == "/" ? "/" : directory + "/";
        return machine.Files.Keys.Where(k => k.Length > within.Length && k.StartsWith(within, StringComparison.Ordinal) && k.IndexOf('/', within.Length) < 0)
            .Order(machine.IsRhcsa ? SimNameOrder.Instance : StringComparer.Ordinal);
    }

    // ---- errors and lines --------------------------------------------------------------------

    private static Result Missing(string command, string what, int code = 1) => Fail($"{command}: {what}\nTry '{command} --help' for more information.", code);

    private static readonly string[] LsLongOptions = ["all", "almost-all", "author", "block-size", "classify", "color", "context", "dereference", "directory", "dired",
        "escape", "file-type", "format", "full-time", "group-directories-first", "help", "hide", "human-readable", "hyperlink", "ignore", "ignore-backups", "indicator-style",
        "inode", "kibibytes", "literal", "no-group", "numeric-uid-gid", "quote-name", "quoting-style", "recursive", "reverse", "show-control-chars", "si", "size", "sort",
        "tabsize", "time", "time-style", "version", "width", "zero"];

    /// <summary>The options GNU coreutils would refuse, for the commands that read their options loosely here.</summary>
    private static Result? UnknownOptions(string command, List<string> flags)
    {
        var known = command switch
        {
            "ls" => "1aAbBcCdDfFgGhHiIklLmnNopqQrRsStTuUvwxXZ",
            "cat" => "AbeEnstTuv",
            "rm" => "dfiIrRv",
            "cp" => "abdfHilLnpPrRstTuvxZ",
            "mv" => "bfinStTuvZ",
            "ln" => "bdfFinLPrsStTv",
            "mkdir" => "mpvZ",
            "touch" => "acdfhmrt",
            "rmdir" => "pv",
            _ => null,
        };
        if (known is null) return null;
        foreach (var flag in flags)
        {
            if (command == "ls" && flag.StartsWith("--", StringComparison.Ordinal) && flag.Length > 2
                && !LsLongOptions.Any(o => o.StartsWith(flag.Split('=')[0][2..], StringComparison.Ordinal)))
                return Fail($"ls: unrecognized option '{flag}'\nTry 'ls --help' for more information.", 2);
            if (flag.StartsWith("--", StringComparison.Ordinal)) continue;
            // mkdir -m takes a value, which may be written against it.
            foreach (var letter in command == "mkdir" && flag.StartsWith("-m", StringComparison.Ordinal) ? "m" : flag[1..])
                if (!known.Contains(letter)) return Missing(command, $"invalid option -- '{letter}'", command == "ls" ? 2 : 1);
        }
        return null;
    }

    private static List<string> Lines(string text) => text.Length == 0 ? [] : (text.EndsWith('\n') ? text[..^1] : text).Split('\n').ToList();
    private static string Join(IEnumerable<string> lines) => string.Concat(lines.Select(l => l + "\n"));

    [GeneratedRegex(@"\A(\d+(\.\d+)?[smhd]?|inf|infinity)\z")] private static partial Regex SleepTime();
}
