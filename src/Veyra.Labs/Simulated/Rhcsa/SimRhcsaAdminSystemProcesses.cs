using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>A process of the practice server. It is kept under /run, so a restart ends it.</summary>
internal sealed class Proc
{
    public int Pid, Parent = 1, Nice, Job;
    /// <summary>A signal that reached it while it was paused. It takes effect when the process continues.</summary>
    public int Pending;
    /// <summary>The scheduling policy, and its priority from 1 to 99 when it is a real-time one.</summary>
    public string Policy = "OTHER";
    public int RealTime;
    public string User = "root", Comm = "", Args = "", Tty = "?", Unit = "", State = "S", Script = "";
    public double Cpu;
    /// <summary>Whether it runs in the foreground of the terminal, which only ps and what it is piped to do here.</summary>
    public bool Front;
    public int Kib = 3200;
    public DateTime Started, Ends = DateTime.MaxValue;
}

public sealed partial class SimMachine
{
    internal const string ProcFolder = "/run/veyra/proc/";
    internal const int LoginShell = 2001;

    internal List<Proc> Procs()
    {
        var found = new List<Proc>();
        var now = Now;
        foreach (var (path, file) in Files.Where(f => f.Key.StartsWith(ProcFolder, StringComparison.Ordinal) && !f.Value.IsDirectory).ToList())
        {
            var values = file.Content.Split('\n').Where(l => l.Contains('=')).Select(l => l.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
            string Get(string key) => values.GetValueOrDefault(key, "");
            int Number(string key) => int.TryParse(Get(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;
            DateTime When(string key, DateTime other) => DateTime.TryParse(Get(key), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : other;
            var process = new Proc
            {
                Pid = Number("pid"), Parent = Number("parent"), Nice = Number("nice"), Policy = Get("policy"), RealTime = Number("realtime"), Job = Number("job"), User = Get("user"), Comm = Get("comm"),
                Pending = Number("pending"), Args = Get("args"), Tty = Get("tty"), Unit = Get("unit"), State = Get("state"), Script = Get("script"), Kib = Number("kib"),
                Cpu = double.Parse(Get("cpu"), CultureInfo.InvariantCulture), Started = When("started", now), Ends = When("ends", DateTime.MaxValue),
            };
            if (process.Ends > now) { found.Add(process); continue; }
            Files.Remove(path);
            if (process.Unit.Length > 0 && IsUnitActive(process.Unit)) EndUnit(process.Unit, "success", process.Pid, process.Args);
        }
        return [.. found.OrderBy(p => p.Pid)];
    }

    // One line for each value, so a command typed over several lines is written on one.
    internal void Keep(Proc p) => Put(ProcFolder + p.Pid, string.Create(CultureInfo.InvariantCulture,
        $"pid={p.Pid}\nparent={p.Parent}\nnice={p.Nice}\npolicy={p.Policy}\nrealtime={p.RealTime}\njob={p.Job}\nuser={p.User}\ncomm={p.Comm}\nargs={p.Args.Replace('\n', ' ')}\ntty={p.Tty}\nunit={p.Unit}\nstate={p.State}\npending={p.Pending}\nscript={p.Script}\nkib={p.Kib}\ncpu={p.Cpu}\nstarted={p.Started:s}\nends={p.Ends:s}\n"));

    private int NextPid()
    {
        var pid = int.TryParse(Text("/run/veyra/pid"), out var last) ? last + 7 : 641;
        if (pid == LoginShell) pid += 7;
        Put("/run/veyra/pid", pid.ToString(CultureInfo.InvariantCulture));
        return pid;
    }

    private void BootProcesses()
    {
        Keep(new Proc { Pid = 1, Parent = 0, Comm = "systemd", Args = "/usr/lib/systemd/systemd --switched-root --system --deserialize=31", Kib = 17200, Started = Now });
        Keep(new Proc { Pid = LoginShell, Parent = 1, User = Learner, Comm = "bash", Args = "-bash", Tty = "pts/0", Kib = 5400, Started = Now });
    }

    private static readonly Dictionary<string, string> Daemons = new(StringComparer.Ordinal)
    {
        ["sshd.service"] = "sshd: /usr/sbin/sshd -D [listener] 0 of 10-100 startups", ["crond.service"] = "/usr/sbin/crond -n",
        ["atd.service"] = "/usr/sbin/atd -f", ["chronyd.service"] = "/usr/sbin/chronyd -F 2", ["tuned.service"] = "/usr/bin/python3 -Es /usr/sbin/tuned -l -P",
        ["rsyslog.service"] = "/usr/sbin/rsyslogd -n", ["systemd-journald.service"] = "/usr/lib/systemd/systemd-journald",
        ["firewalld.service"] = "/usr/bin/python3 -sP /usr/sbin/firewalld --nofork --nopid", ["httpd.service"] = "/usr/sbin/httpd -DFOREGROUND",
    };

    /// <summary>What a command would look like as a running process.</summary>
    internal (string Comm, string Args, string Script, double Cpu, int Kib, bool Stays, DateTime Ends) Shape(IReadOnlyList<string> words, string directory)
    {
        var program = words[0];
        var name = program[(program.LastIndexOf('/') + 1)..];
        var path = name is "bash" or "sh" && words.Count > 1 && !words[1].StartsWith('-') ? words[1] : program;
        if (!path.StartsWith('/') && path.Contains('/')) path = directory.TrimEnd('/') + "/" + (path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path);
        else if (!path.StartsWith('/') && Files.ContainsKey("/usr/local/bin/" + path)) path = "/usr/local/bin/" + path;
        var script = Files.TryGetValue(path, out var file) && !file.IsDirectory && file.Link is null && !file.Content.StartsWith(ProgramStart, StringComparison.Ordinal) ? path : "";
        var args = string.Join(' ', words);
        var content = script.Length > 0 ? Text(script) : args;
        var comm = (script.Length > 0 ? script[(script.LastIndexOf('/') + 1)..] : name);
        if (comm.Length > 15) comm = comm[..15];
        var reader = content.StartsWith("#!/", StringComparison.Ordinal) ? content[2..].Split('\n')[0].Trim() : "/bin/bash";
        if (script.Length > 0 && name is not ("bash" or "sh")) args = reader + " " + script + string.Concat(words.Skip(1).Select(w => " " + w));
        var busy = BusyLoop().IsMatch(content) || content.Contains("if=/dev/zero of=/dev/null", StringComparison.Ordinal) || name == "yes"
            || name.EndsWith("sum", StringComparison.Ordinal) && words.Contains("/dev/zero");
        var kib = 3200;
        var hoard = Hoard().Match(content);
        if (hoard.Success)
            kib = int.Parse(hoard.Groups[1].Value, CultureInfo.InvariantCulture) * (hoard.Groups[2].Value switch { "G" => 1048576, "M" => 1024, _ => 1 });
        var held = HoardInPython().Match(content);
        if (held.Success) kib = int.Parse(held.Groups[1].Value, CultureInfo.InvariantCulture) * 1024;
        var ends = DateTime.MaxValue;
        if (name == "sleep" && words.Count > 1 && words[1] != "infinity" && double.TryParse(words[1].TrimEnd('s'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds))
            ends = Now.AddSeconds(Math.Min(seconds, 1e8));
        var stays = busy || hoard.Success || held.Success || name is "sleep" or "yes" || program.StartsWith("/usr/sbin/", StringComparison.Ordinal)
            || name == "tail" && words.Contains("-f") || LongLoop().IsMatch(content);
        return (comm, args, script, busy ? 99.3 : 0, kib, stays, ends);
    }

    internal Proc Spawn(IReadOnlyList<string> words, string user, int nice = 0, string unit = "", string tty = "?", string directory = "/")
    {
        var shape = Shape(words, directory);
        var process = new Proc
        {
            Pid = NextPid(), Parent = tty == "?" ? 1 : LoginShell, User = user, Nice = Math.Clamp(nice, -20, 19), Unit = unit, Tty = tty, Comm = shape.Comm,
            Args = shape.Args, Script = shape.Script, Cpu = shape.Cpu, Kib = shape.Kib, State = shape.Cpu > 0 ? "R" : "S", Started = Now, Ends = shape.Ends,
        };
        Keep(process);
        return process;
    }

    // ---- services -----------------------------------------------------------------------------

    /// <summary>A unit's settings: the file, then its drop-ins, the last of each name winning.</summary>
    internal Dictionary<string, string> UnitSettingsOf(string unit)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        // systemd ignores a setting under the wrong heading, such as Nice= under [Unit].
        foreach (var section in SimCommands.UnitSections)
            foreach (var (key, value) in UnitLinesOf(unit, $"[{section}]"))
                if (SimCommands.BelongsIn(section, key)) settings[key] = value;
        return settings;
    }

    // Only units somebody wrote are judged: the ones that came with the system, and other areas' own, are taken as they are.
    private string? StartingService(string unit)
    {
        // systemd does not wait for a simple service, so what goes wrong there comes out after the start.
        if (!unit.EndsWith(".service", StringComparison.Ordinal) || !Files.ContainsKey(UnitFolder + unit) || IsSimple(unit)) return null;
        var command = CommandsOf(unit)[0];
        if (ExecProblem(unit, command) is not { } problem) return null;
        NoteProblem(unit, command, problem);
        EndUnit(unit, "exit-code", LastPid, command, problem.Status);
        return JobFailed(unit);
    }

    private bool IsSimple(string unit) => UnitSettingsOf(unit).GetValueOrDefault("Type", "simple") is "simple" or "idle" or "";

    private int LastPid => int.TryParse(Text("/run/veyra/pid"), out var pid) ? pid : 0;

    private static string JobFailed(string unit) =>
        $"Job for {unit} failed because the control process exited with error code.\nSee \"systemctl status {unit}\" and \"journalctl -xeu {unit}\" for details.";

    /// <summary>Runs what a started service is there for. Null, or what systemctl says when its program failed.</summary>
    private string? StartedService(string unit)
    {
        var settings = UnitSettingsOf(unit);
        var nice = int.TryParse(settings.GetValueOrDefault("Nice"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var user = settings.GetValueOrDefault("User") is { Length: > 0 } named ? named : "root";
        var command = settings.GetValueOrDefault("ExecStart", "").TrimStart('-', '@', '+', '!');
        if (command.Length == 0) command = Daemons.GetValueOrDefault(unit, "");
        if (command.Length == 0) return null;
        if (Daemons.ContainsKey(unit) && !Files.ContainsKey(UnitFolder + unit))
        {
            var process = Spawn(Daemons[unit].Split(' '), user, nice, unit);
            (process.Args, process.Comm) = (Daemons[unit], unit[..^8]);
            if (process.Comm == "rsyslog") process.Comm = "rsyslogd";
            (process.Kib, process.Script) = (unit == "tuned.service" ? 31200 : 9200, "");
            Keep(process);
            return null;
        }
        var oneshot = settings.GetValueOrDefault("Type") == "oneshot";
        if (Files.ContainsKey(UnitFolder + unit) && IsSimple(unit) && ExecProblem(unit, command) is { } problem)
        {
            NoteProblem(unit, command, problem);
            Note("systemd[1]", $"{unit}: Failed with result 'exit-code'.", 4, unit);
            ServiceEnded(unit, "exit-code", LastPid, command, problem.Status);
            return null;
        }
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // "nice -n 10 PROGRAM" makes way for the program itself, which then has that niceness.
        if (words is ["nice" or "/usr/bin/nice" or "/bin/nice", "-n", var added, _, ..] && int.TryParse(added, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var more))
            (nice, words) = (nice + more, words[3..]);
        if (!oneshot && Files.ContainsKey(UnitFolder + unit) && FolderServerOf(unit) is { } web)
        {
            ServeFolder(unit, user, nice, words, web);
            return null;
        }
        if (!oneshot && Shape(words, "/").Stays)
        {
            var started = Spawn(words, user, nice, unit);
            if (StartNote().Match(Text(started.Script)) is { Success: true } note)
                Put(note.Groups[1].Value, Text(note.Groups[1].Value) + $"start-{Boots} {started.Pid}\n");
            return null;
        }
        // A program that does its work and ends.
        if (OwnTimers.Any(t => t.Name + ".service" == unit) && !Files.ContainsKey(UnitFolder + unit))
        {
            Note("systemd[1]", $"{unit}: Deactivated successfully.", 6, unit);
            ServiceEnded(unit, "success", LastPid, command, "0/SUCCESS");
            return null;
        }
        if (!Files.ContainsKey(UnitFolder + unit)) return null;
        foreach (var each in CommandsOf(unit))
        {
            var code = RunServiceCommand(unit, user, each.TrimStart('-', '@', '+', '!'));
            if (code == 0 || each.StartsWith('-')) continue;
            var status = $"{code}/{ExitName(code)}";
            NoteExit(unit, status);
            if (oneshot) { EndUnit(unit, "exit-code", LastPid, each, status); return JobFailed(unit); }
            Note("systemd[1]", $"{unit}: Failed with result 'exit-code'.", 4, unit);
            ServiceEnded(unit, "exit-code", LastPid, each, status);
            return null;
        }
        if (settings.GetValueOrDefault("RemainAfterExit") is "yes" or "true" or "1" or "on") return null;
        Note("systemd[1]", $"{unit}: Deactivated successfully.", 6, unit);
        ServiceEnded(unit, "success", LastPid, command, "0/SUCCESS");
        return null;
    }

    // Runs one line of a unit, with what it says going to the journal under the unit's name.
    private int RunServiceCommand(string unit, string user, string command)
    {
        if (ServicesInside >= MostServicesInside)
        {
            Note("systemd[1]", "The simulated server stops services that start one another this deep.", 3, unit);
            return 1;
        }
        ServicesInside++;
        try { return RunOneServiceCommand(unit, user, command); }
        finally { ServicesInside--; }
    }

    private int RunOneServiceCommand(string unit, string user, string command)
    {
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var (before, running) = (RunningUnit, Scheduling);
        (RunningUnit, Scheduling) = (unit, true);
        var mask = UnitSettingsOf(unit).GetValueOrDefault("UMask") is { } set ? ParseUmask(set, Octal("022")) : null;
        var shell = new SimCommands(this).Unattended(user, SimCommands.ServicePath, mask);
        // /usr/bin/echo and echo are the same program here.
        var result = shell.Run(SystemPath().Replace(command, ""), user);
        var label = $"{words[0][(words[0].LastIndexOf('/') + 1)..]}[{NextPid()}]";
        foreach (var said in (result.Output + result.Error).Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(20))
        {
            // As systemd reads it, "<3>" in front of a line is its priority.
            var marked = said is ['<', >= '0' and <= '7', '>', ..];
            Note(label, marked ? said[3..] : said, marked ? said[1] - '0' : 6, unit);
        }
        (RunningUnit, Scheduling) = (before, running);
        return result.Code;
    }

    [GeneratedRegex(@"while\s+(:|true)\s*;?\s*do\s*(:|true)?\s*;?\s*done")] private static partial Regex BusyLoop();
    [GeneratedRegex(@"head\s+-c\s*(\d{1,4})([KMG])\s+/dev/zero")] private static partial Regex Hoard();
    [GeneratedRegex(@"b""x"" \* \((\d{1,4}) \* 1024 \* 1024\)")] private static partial Regex HoardInPython();
    [GeneratedRegex(@"boot_id\) \$\$"" >> (\S+)")] private static partial Regex StartNote();
    [GeneratedRegex(@"(?m)(^|;)\s*(while|until)\s|sleep\s+infinity")] private static partial Regex LongLoop();
    [GeneratedRegex(@"\A/(usr/)?s?bin/(?=(echo|bash|sh|date|logger|touch|cp|cat|tee|printf|mkdir|rm|mv|tar|find)\b)")] private static partial Regex SystemPath();
}

public sealed partial class SimCommands
{
    private static readonly string[] RhcsaSignals =
    [
        "0", "HUP", "INT", "QUIT", "ILL", "TRAP", "ABRT", "BUS", "FPE", "KILL", "USR1", "SEGV", "USR2", "PIPE", "ALRM", "TERM", "STKFLT",
        "CHLD", "CONT", "STOP", "TSTP",
    ];

    private static int? SignalNumber(string word)
    {
        if (int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return n <= 64 ? n : null;
        var at = Array.IndexOf(RhcsaSignals, word.ToUpperInvariant().Replace("SIG", "", StringComparison.Ordinal));
        return at > 0 ? at : null;
    }

    /// <summary>Sends a signal. Null, or why it was not allowed.</summary>
    private string? Deliver(Proc process, int signal, string user, StringBuilder notices)
    {
        if (user != "root" && process.User != user) return "Operation not permitted";
        if (signal is 0 or 17 or 28 || process.Pid == 1) return null;
        if (process.Pid == SimMachine.LoginShell) return signal == 9 ? "the simulated server keeps your own shell open; type exit to leave" : null;
        if (process.Unit == "sshd.service") return "the simulated server keeps sshd running, so that you are not locked out";
        if (signal is 19 or 20) { process.State = "T"; machine.Keep(process); return null; }
        if (signal == 18)
        {
            if (process.State != "T") return null;
            var waiting = process.Pending;
            (process.State, process.Pending) = (process.Cpu > 0 ? "R" : "S", 0);
            machine.Keep(process);
            return waiting > 0 ? Deliver(process, waiting, "root", notices) : null;
        }
        var ends = signal is not (21 or 22 or 23);
        // A paused process gets no other signal than KILL until it continues.
        if (ends && signal != 9 && process.State == "T") { process.Pending = signal; machine.Keep(process); return null; }
        // A script says for itself what a signal does to it. KILL cannot be caught.
        if (signal != 9 && process.Script.Length > 0 && Trap(machine.Text(process.Script), signal) is { } handler)
        {
            ends = false;
            if (handler.Length > 0)
            {
                var (before, running) = (machine.RunningUnit, machine.Scheduling);
                (machine.RunningUnit, machine.Scheduling) = (process.Unit, true);
                var exits = Regex.IsMatch(handler, @"(\A|;)\s*exit\b");
                Unattended(process.User).Run(Regex.Replace(handler, @"(\A|;)\s*exit\b[^;]*", ""), process.User);
                (machine.RunningUnit, machine.Scheduling) = (before, running);
                ends = exits;
            }
        }
        if (!ends) return null;
        machine.Files.Remove(SimMachine.ProcFolder + process.Pid);
        if (process.Job > 0)
            notices.Append($"[{process.Job}]+  {(signal == 9 ? "Killed" : "Terminated"),-23} {process.Args}\n");
        if (process.Unit.Length == 0) return null;
        var unit = process.Unit;
        var settings = machine.UnitSettingsOf(unit);
        var clean = signal is 1 or 2 or 13 or 15;
        var name = RhcsaSignals.ElementAtOrDefault(signal) ?? "";
        machine.EndUnit(unit, clean ? "success" : "signal", process.Pid, process.Args, clean ? "0/SUCCESS" : name);
        if (clean) machine.Note("systemd[1]", $"{unit}: Deactivated successfully.", 6, unit);
        else
        {
            machine.Note("systemd[1]", $"{unit}: Main process exited, code=killed, status={signal}/{name}", 5, unit);
            machine.Note("systemd[1]", $"{unit}: Failed with result 'signal'.", 4, unit);
        }
        var restart = settings.GetValueOrDefault("Restart", "no");
        if (restart == "always" || restart is "on-failure" or "on-abnormal" or "on-abort" && !clean) machine.StartUnit(unit);
        return null;
    }

    // "trap 'commands' HUP TERM" in a script: the commands, empty for a signal that is ignored, or null when not caught.
    private static string? Trap(string script, int signal)
    {
        foreach (var line in script.Split('\n').Select(l => l.Trim()))
        {
            var match = Regex.Match(line, @"\Atrap\s+(?:'([^']*)'|""([^""]*)""|(\S+))\s+([A-Z0-9 ]+)\s*(#.*)?\z");
            if (match.Success && match.Groups[4].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(s => SignalNumber(s) == signal))
                return match.Groups[1].Value + match.Groups[2].Value;
        }
        return null;
    }

    // Bash has its own kill, which knows jobs. "sudo kill", xargs and /usr/bin/kill run the program, which knows names of programs.
    private Result RhcsaKill(List<string> args, string user, bool program)
    {
        if (args is ["-l" or "-L", .. var names]) return SignalList(names);
        Result NoSignal(string name) => Fail(program ? $"kill: invalid signal name or number: {name}" : $"bash: kill: {name}: invalid signal specification");
        var signal = 15;
        if (args.Count > 1 && args[0] is "-s" or "-n" or "--signal")
        {
            if (SignalNumber(args[1]) is not { } named) return NoSignal(args[1]);
            (signal, args) = (named, args[2..]);
        }
        else if (args.Count > 0 && args[0].Length > 1 && args[0][0] == '-' && args[0] != "--")
        {
            if (SignalNumber(args[0][1..]) is not { } named) return NoSignal(args[0][1..]);
            (signal, args) = (named, args[1..]);
        }
        if (args is ["--", ..]) args = args[1..];
        if (args.Count == 0) return program ? Fail("kill: not enough arguments") : Fail("kill: usage: kill [-s sigspec | -n signum | -sigspec] pid | jobspec ... or kill -l [sigspec]", 2);
        var errors = new StringBuilder();
        var notices = new StringBuilder();
        void Say(string text) => errors.Append(program ? "kill: " : "bash: kill: ").Append(text).Append('\n');
        foreach (var target in args)
        {
            List<Proc> chosen;
            if (int.TryParse(target, out var pid))
            {
                chosen = machine.Procs().Where(p => p.Pid == pid).ToList();
                if (chosen.Count == 0) { Say(program ? $"sending signal to {pid} failed: No such process" : $"({pid}) - No such process"); continue; }
            }
            else if (program)
            {
                chosen = machine.Procs().Where(p => p.Comm == target).ToList();
                if (chosen.Count == 0) { Say($"cannot find process \"{target}\""); continue; }
            }
            else if (!target.StartsWith('%')) { Say($"{target}: arguments must be process or job IDs"); continue; }
            else if (FindJob(target) is { } job) chosen = [job];
            else { Say($"{target}: no such job"); continue; }
            foreach (var process in chosen)
            {
                // Bash also continues a paused job that it is told to end, but not a process named by its number.
                var wake = target.StartsWith('%') && signal is 1 or 15 && process.State == "T";
                if (Deliver(process, signal, user, notices) is { } why) Say(program ? $"sending signal to {process.Pid} failed: {why}" : $"({process.Pid}) - {why}");
                else if (wake) Deliver(process, 18, user, notices);
            }
        }
        return new Result(notices.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result RhcsaPgrep(string command, List<string> args, string user)
    {
        int signal = 15, count = 0;
        bool full = false, exact = false, list = false, all = false, newest = false, oldest = false, counting = false;
        string[]? owners = null;
        string? pattern = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (command == "pkill" && a.Length > 1 && a[0] == '-' && SignalNumber(a[1..]) is { } given && a[1] != 'u') { signal = given; continue; }
            if (a == "--signal" && i + 1 < args.Count) { if (SignalNumber(args[++i]) is not { } s) return Fail($"{command}: unknown signal"); signal = s; continue; }
            if (a is "-u" or "-U" or "--euid" or "--uid") { if (i + 1 >= args.Count) return Fail($"{command}: option requires an argument -- 'u'", 2); owners = args[++i].Split(','); continue; }
            if (a == "--full") { full = true; continue; }
            if (a.Length > 1 && a[0] == '-')
            {
                foreach (var letter in a[1..])
                    switch (letter)
                    {
                        case 'f': full = true; break;
                        case 'x': exact = true; break;
                        case 'l': list = true; break;
                        case 'a': all = true; break;
                        case 'n': newest = true; break;
                        case 'o': oldest = true; break;
                        case 'c': counting = true; break;
                        default: return Fail($"{command}: invalid option -- '{letter}'", 2);
                    }
                continue;
            }
            if (pattern is not null) return Fail($"{command}: only one pattern can be provided\nTry `{command} --help' for more information.", 2);
            pattern = a;
        }
        if (pattern is null && owners is null) return Fail($"{command}: no matching criteria specified\nTry `{command} --help' for more information.", 2);
        foreach (var owner in owners ?? [])
            if (!machine.UserExists(owner)) return Fail($"{command}: invalid user name: {owner}", 2);
        var match = new Regex(exact ? $@"\A(?:{pattern ?? ""})\z" : pattern ?? "", RegexOptions.None, SimMachine.LongestMatch);
        var found = machine.Procs().Where(p => (owners is null || owners.Contains(p.User)) && (pattern is null || match.IsMatch(full ? p.Args : p.Comm))).ToList();
        if (newest && found.Count > 0) found = [found[^1]];
        if (oldest && found.Count > 0) found = [found[0]];
        count = found.Count;
        if (command == "pgrep")
            return new Result(counting ? $"{count}\n" : Join(found.Select(p => all ? $"{p.Pid} {p.Args}" : list ? $"{p.Pid} {p.Comm}" : $"{p.Pid}")), count > 0 ? 0 : 1);
        var errors = new StringBuilder();
        var notices = new StringBuilder();
        foreach (var process in found)
            if (Deliver(process, signal, user, notices) is { } why) errors.Append($"pkill: killing pid {process.Pid} failed: {why}\n");
        return new Result(notices.ToString(), count > 0 && errors.Length == 0 ? 0 : 1, errors.ToString());
    }

    private Result RhcsaKillall(List<string> args, string user)
    {
        var signal = 15;
        string? owner = null;
        var names = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-u" or "--user" && i + 1 < args.Count) owner = args[++i];
            else if (args[i] is "-s" or "--signal" && i + 1 < args.Count) { if (SignalNumber(args[++i]) is not { } s) return Fail($"killall: {args[i]}: unknown signal"); signal = s; }
            else if (args[i].Length > 1 && args[i][0] == '-')
            {
                if (SignalNumber(args[i][1..]) is not { } s) return Fail($"killall: invalid option -- '{args[i].TrimStart('-')}'");
                signal = s;
            }
            else names.Add(args[i]);
        }
        if (names.Count == 0 && owner is null) return Fail("Usage: killall [OPTION]... [--] NAME...");
        var errors = new StringBuilder();
        var notices = new StringBuilder();
        foreach (var name in names.Count > 0 ? names : [""])
        {
            var found = machine.Procs().Where(p => (owner is null || p.User == owner) && (name.Length == 0 || p.Comm == (name.Length > 15 ? name[..15] : name))).ToList();
            if (found.Count == 0) errors.Append($"{(name.Length > 0 ? name : owner)}: no process found\n");
            foreach (var process in found)
                if (Deliver(process, signal, user, notices) is { } why) errors.Append($"{name}({process.Pid}): {why}\n");
        }
        return new Result(notices.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result RhcsaPidof(List<string> args)
    {
        var names = args.Where(a => !a.StartsWith('-')).Select(a => a.Length > 15 ? a[..15] : a).ToHashSet(StringComparer.Ordinal);
        var pids = machine.Procs().Where(p => names.Contains(p.Comm)).Select(p => p.Pid).OrderDescending().ToList();
        return pids.Count == 0 ? new Result("", 1) : new Result(string.Join(' ', pids) + "\n");
    }
}
