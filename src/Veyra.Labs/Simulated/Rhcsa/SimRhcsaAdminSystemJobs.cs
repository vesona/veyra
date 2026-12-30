using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Niceness and the shell's own jobs.</summary>
public sealed partial class SimCommands
{
    // ---- priority ------------------------------------------------------------------------------

    private Result Nice(List<string> args, string stdin, string user)
    {
        var adjust = 10;
        var given = false;
        while (args.Count > 0 && args[0].StartsWith('-') && args[0].Length > 1)
        {
            var a = args[0];
            string value;
            if (a is "-n" or "--adjustment") { if (args.Count < 2) return Fail("nice: option requires an argument -- 'n'", 125); value = args[1]; args = args[2..]; }
            else { value = a.StartsWith("--adjustment=", StringComparison.Ordinal) ? a[13..] : a.StartsWith("-n", StringComparison.Ordinal) ? a[2..] : a[1..]; args = args[1..]; }
            if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out adjust)) return Fail($"nice: invalid adjustment '{value}'", 125);
            given = true;
        }
        if (args.Count == 0) return given ? Fail("nice: a command must be given with an adjustment\nTry 'nice --help' for more information.", 125) : new Result("0\n");
        var result = Execute(args, stdin, user);
        return adjust < 0 && user != "root" ? result with { Error = "nice: cannot set niceness: Permission denied\n" + result.Error } : result;
    }

    private Result Renice(List<string> args, string user)
    {
        int? value = null;
        var relative = false;
        var kind = 'p';
        var targets = new List<(char Kind, string Name)>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-n" or "--priority" or "--relative")
            {
                if (++i >= args.Count || !int.TryParse(args[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return Fail($"renice: invalid priority '{(i < args.Count ? args[i] : "")}'");
                (value, relative) = (n, a == "--relative");
            }
            else if (a is "-p" or "--pid") kind = 'p';
            else if (a is "-u" or "--user") kind = 'u';
            else if (a is "-g" or "--pgrp") kind = 'p';
            else if (value is null && int.TryParse(a, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) value = n;
            else targets.Add((kind, a));
        }
        if (value is null || targets.Count == 0) return Fail("renice: not enough arguments\nTry 'renice --help' for more information.");
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var (type, name) in targets)
        {
            var label = type == 'u' ? "user ID" : "process ID";
            var number = 0;
            List<Proc> found;
            if (type == 'u')
            {
                if (!machine.UserExists(name)) { errors.Append($"renice: unknown user {name}\n"); continue; }
                number = Id(name);
                found = [.. machine.Procs().Where(p => p.User == name)];
            }
            else if (int.TryParse(name, out number)) found = [.. machine.Procs().Where(p => p.Pid == number)];
            else { errors.Append($"renice: bad process ID value: {name}\n"); continue; }
            if (found.Count == 0) { errors.Append($"renice: failed to get priority for {number} ({label}): No such process\n"); continue; }
            var old = found.Min(p => p.Nice);
            var wanted = Math.Clamp(relative ? old + value.Value : value.Value, -20, 19);
            if (user != "root" && found.Any(p => p.User != user)) { errors.Append($"renice: failed to set priority for {number} ({label}): Operation not permitted\n"); continue; }
            if (user != "root" && wanted < old) { errors.Append($"renice: failed to set priority for {number} ({label}): Permission denied\n"); continue; }
            foreach (var process in found) { process.Nice = wanted; machine.Keep(process); }
            output.Append($"{number} ({label}) old priority {old}, new priority {wanted}\n");
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    // "chrt -p PID" shows the policy, "chrt -r -p 10 PID" sets one. Round robin is what chrt takes when none is named.
    private Result Chrt(List<string> args, string user)
    {
        var policy = "RR";
        var numbers = new List<int>();
        var running = false;
        foreach (var a in args)
            if (a is "-p" or "--pid") running = true;
            else if (int.TryParse(a, out var number)) numbers.Add(number);
            else if (ChrtPolicy(a) is { } named) policy = named;
            else return Fail("chrt: the simulated server takes a running process: chrt -p PID, or chrt -r -p 10 PID");
        if (!running || numbers.Count is not (1 or 2)) return Fail("chrt: the simulated server takes a running process: chrt -p PID, or chrt -r -p 10 PID");
        var pid = numbers[^1];
        var process = machine.Procs().FirstOrDefault(p => p.Pid == pid);
        if (numbers.Count == 1)
            return process is null ? Fail($"chrt: failed to get pid {pid}'s policy: No such process")
                : new Result($"pid {pid}'s current scheduling policy: SCHED_{process.Policy}\npid {pid}'s current scheduling priority: {process.RealTime}\n");
        var realTime = policy is "RR" or "FIFO";
        if (realTime ? numbers[0] is < 1 or > 99 : numbers[0] != 0) return Fail($"chrt: unsupported priority value for the policy: {numbers[0]}: see --max for valid range");
        if (process is null) return Fail($"chrt: failed to set pid {pid}'s policy: No such process");
        if (user != "root" && (realTime || process.User != user)) return Fail($"chrt: failed to set pid {pid}'s policy: Operation not permitted");
        (process.Policy, process.RealTime) = (policy, numbers[0]);
        machine.Keep(process);
        return new Result("");
    }

    private static string? ChrtPolicy(string option) => option switch
    {
        "-r" or "--rr" => "RR", "-f" or "--fifo" => "FIFO", "-o" or "--other" => "OTHER", "-b" or "--batch" => "BATCH", "-i" or "--idle" => "IDLE", _ => null,
    };

    // ---- jobs of the shell -----------------------------------------------------------------------

    // The process id of the last command started with "&", which is $!.
    private string _lastJob = "";

    /// <summary>"command &amp;": it goes on by itself. Null when the line is not one.</summary>
    private Result? StartJob(string line, string user)
    {
        if (!line.TrimEnd().EndsWith('&') || line.TrimEnd().EndsWith("&&", StringComparison.Ordinal)) return null;
        var tokens = Tokenize(line);
        if (tokens.Count < 2 || tokens[^1] is not { Operator: true, Text: "&" }) return null;
        tokens.RemoveAt(tokens.Count - 1);
        var words = new List<string>();
        // ">" with the file after it, or "2>&1", which is complete by itself.
        var redirections = new List<Token>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].Operator) { words.AddRange(Expand(tokens[i].Text, user)); continue; }
            if (!IsRedirection(tokens[i])) return Fail("The simulated server starts one plain command in the background: COMMAND &", 2);
            redirections.Add(tokens[i]);
            if (!tokens[i].Text.Contains(">&", StringComparison.Ordinal) && i + 1 < tokens.Count) redirections.Add(tokens[++i]);
        }
        // nohup keeps what the program prints in a file of its own, unless the line already names one.
        var keeps = words.Contains("nohup") && !redirections.Any(r => r.Operator && r.Text is ">" or ">>" or "&>" or "&>>");
        var note = "";
        if (keeps)
        {
            Token[] toNohupOut = [new(">>", true), new("nohup.out", false), new("2>&1", true)];
            redirections.AddRange(toNohupOut);
            tokens.AddRange(toNohupOut);
            note = "nohup: ignoring input and appending output to 'nohup.out'\n";
        }
        var refusedNice = "";
        var (owner, nice, rest) = (user, 0, words);
        while (rest.Count > 0)
        {
            if (rest[0] == "sudo") { owner = "root"; rest = rest[1..]; }
            else if (rest[0] == "nohup") rest = rest[1..];
            else if (rest[0] == "nice")
            {
                rest = rest[1..];
                var adjust = 10;
                if (rest is ["-n", var value, ..] && int.TryParse(value, out var n)) (adjust, rest) = (n, rest[2..]);
                else if (rest.Count > 0 && rest[0].StartsWith('-') && int.TryParse(rest[0][1..], out var m)) (adjust, rest) = (m, rest[1..]);
                if (adjust < 0 && owner != "root") { refusedNice = "nice: cannot set niceness: Permission denied\n"; adjust = 0; }
                nice = Math.Clamp(nice + adjust, -20, 19);
            }
            else break;
        }
        if (rest.Count == 0) return Fail("bash: syntax error near unexpected token `&'", 2);
        var jobs = machine.Procs().Where(p => p.Job > 0).Select(p => p.Job).DefaultIfEmpty(0).Max() + 1;
        var shape = machine.Shape(rest, Cwd);
        if (rest[0].Contains('/') || shape.Script.Length > 0 && rest[0] is not ("bash" or "sh"))
        {
            var path = Follow(Full(shape.Script.Length > 0 ? shape.Script : rest[0]));
            if (!machine.Files.TryGetValue(path, out var file)) return Fail($"bash: {rest[0]}: No such file or directory", 127);
            if (!machine.Allows(file, owner, 1)) return Fail($"bash: {rest[0]}: Permission denied", 126);
        }
        else if (shape.Script.Length == 0 && Program(rest[0], owner) is null) return Fail($"bash: {rest[0]}: command not found", 127);
        if (!shape.Stays)
        {
            // It is over at once, so the line runs as if the "&" were not there.
            var typed = line.TrimEnd()[..^1].TrimEnd();
            _lastJob = "2990";
            var result = Pipeline(tokens, user);
            return new Result($"[{jobs}] 2990\n{result.Output}[{jobs}]+  Done                    {typed}\n", 0, note + result.Error);
        }
        // The shell opens the files of ">" and "2>" before the program starts. ":" does nothing else with them.
        if (redirections.Count > 0 && Pipeline([new Token(":", false), .. redirections], user) is { Code: not 0 } refused) return refused;
        var process = machine.Spawn(rest, owner, nice, tty: "pts/0", directory: Cwd);
        process.Job = jobs;
        if (shape.Script.Length == 0) process.Args = string.Join(' ', rest);
        machine.Keep(process);
        _lastJob = $"{process.Pid}";
        return new Result($"[{jobs}] {process.Pid}\n", 0, note + refusedNice);
    }

    private List<Proc> ShellJobs() => [.. machine.Procs().Where(p => p.Job > 0).OrderBy(p => p.Job)];

    private Proc? FindJob(string spec)
    {
        var jobs = ShellJobs();
        var name = spec.TrimStart('%');
        return name is "" or "%" or "+" ? jobs.LastOrDefault() : name == "-" ? jobs.Count > 1 ? jobs[^2] : jobs.LastOrDefault()
            : int.TryParse(name, out var n) ? jobs.FirstOrDefault(p => p.Job == n) : jobs.FirstOrDefault(p => p.Args.StartsWith(name, StringComparison.Ordinal));
    }

    private Result Jobs(List<string> args)
    {
        var jobs = ShellJobs();
        var text = new StringBuilder();
        for (var i = 0; i < jobs.Count; i++)
        {
            var p = jobs[i];
            var mark = i == jobs.Count - 1 ? '+' : i == jobs.Count - 2 ? '-' : ' ';
            var state = p.State == "T" ? "Stopped" : "Running";
            var tail = p.State == "T" ? "" : " &";
            text.Append(args.Contains("-p") ? $"{p.Pid}\n" : args.Contains("-l") ? $"[{p.Job}]{mark}  {p.Pid} {state,-23} {p.Args}{tail}\n" : $"[{p.Job}]{mark}  {state,-23} {p.Args}{tail}\n");
        }
        return new Result(text.ToString());
    }

    private Result Background(List<string> args)
    {
        var spec = args.FirstOrDefault() ?? "%+";
        if (FindJob(spec) is not { } job) return Fail($"bash: bg: {(args.Count == 0 ? "current" : spec)}: no such job");
        job.State = job.Cpu > 0 ? "R" : "S";
        machine.Keep(job);
        return new Result($"[{job.Job}]+ {job.Args} &\n");
    }

    private Result Disown(List<string> args)
    {
        if (FindJob(args.FirstOrDefault(a => !a.StartsWith('-')) ?? "%+") is not { } job) return Fail("bash: disown: current: no such job");
        job.Job = 0;
        machine.Keep(job);
        return new Result("");
    }
}
