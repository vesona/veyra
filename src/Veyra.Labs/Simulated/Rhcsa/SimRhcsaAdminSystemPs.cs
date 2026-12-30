using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>ps, top, uptime and free of the practice server.</summary>
public sealed partial class SimCommands
{
    private const int TotalKib = 3_927_040;

    private static double MemShare(Proc p) => Math.Round(p.Kib * 100.0 / TotalKib, 1);

    private static string One(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    private static string Stat(Proc p) => p.State + (p.Nice > 0 ? "N" : p.Nice < 0 ? "<" : "") + (p.Pid == 1 || p.Unit.Length > 0 ? "s" : "") + (p.Front ? "+" : "");

    private string CpuTime(Proc p)
    {
        var used = TimeSpan.FromSeconds(Math.Max(0, (machine.Now - p.Started).TotalSeconds) * p.Cpu / 100);
        return used.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    }

    // The column of one field of "ps -o": its header, whether it is right aligned, and its value.
    private (string Header, bool Right, Func<Proc, string> Value)? Column(string field) => field.ToLowerInvariant() switch
    {
        "pid" => ("PID", true, p => $"{p.Pid}"),
        "ppid" => ("PPID", true, p => $"{p.Parent}"),
        "user" or "euser" => ("USER", false, p => p.User),
        "uid" or "euid" => ("UID", true, p => $"{Id(p.User)}"),
        "group" => ("GROUP", false, p => p.User),
        // The nice value does not count for a real-time process, so ps leaves it out.
        "ni" or "nice" => ("NI", true, p => p.RealTime > 0 ? "-" : $"{p.Nice}"),
        "pri" => ("PRI", true, p => $"{(p.RealTime > 0 ? 40 + p.RealTime : 19 - p.Nice)}"),
        "cls" or "class" or "policy" => ("CLS", true, p => p.Policy switch { "FIFO" => "FF", "RR" => "RR", "BATCH" => "B", "IDLE" => "IDL", _ => "TS" }),
        "rtprio" => ("RTPRIO", true, p => p.RealTime > 0 ? $"{p.RealTime}" : "-"),
        "stat" => ("STAT", false, Stat),
        "s" or "state" => ("S", false, p => p.State),
        "%cpu" or "pcpu" => ("%CPU", true, p => One(p.State == "T" ? 0 : p.Cpu)),
        "%mem" or "pmem" => ("%MEM", true, p => One(MemShare(p))),
        "vsz" or "vsize" => ("VSZ", true, p => $"{p.Kib * 3}"),
        "rss" or "rssize" => ("RSS", true, p => $"{p.Kib}"),
        "tty" or "tname" or "tt" => ("TTY", false, p => p.Tty),
        "time" or "cputime" => ("TIME", true, CpuTime),
        "start" or "stime" or "start_time" => ("START", true, p => p.Started.ToString("HH:mm", CultureInfo.InvariantCulture)),
        "comm" or "ucmd" or "ucomm" => ("COMMAND", false, p => p.Comm),
        "cmd" => ("CMD", false, p => p.Args),
        "args" or "command" => ("COMMAND", false, p => p.Args),
        "lstart" => ("STARTED", true, p => p.Started.ToString("ddd MMM ", CultureInfo.InvariantCulture) + $"{p.Started.Day,2}" + p.Started.ToString(" HH:mm:ss yyyy", CultureInfo.InvariantCulture)),
        "etime" => ("ELAPSED", true, p => Elapsed(p) is var gone && gone.TotalDays >= 1 ? $"{(int)gone.TotalDays}-{gone:hh\\:mm\\:ss}" : gone.ToString(gone.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture)),
        "etimes" => ("ELAPSED", true, p => $"{(long)Elapsed(p).TotalSeconds}"),
        "context" => ("CONTEXT", false, machine.ProcessContext),
        "label" => ("LABEL", false, machine.ProcessContext),
        "pgid" or "pgrp" or "tgid" or "sid" or "sess" => (field.ToUpperInvariant(), true, p => $"{p.Pid}"),
        "lwp" or "tid" or "spid" => (field.ToUpperInvariant(), true, p => $"{p.Pid}"),
        "nlwp" or "thcount" => (field.ToUpperInvariant() is "NLWP" ? "NLWP" : "THCNT", true, _ => "1"),
        "psr" => ("PSR", true, p => $"{p.Pid % 2}"),
        "wchan" => ("WCHAN", false, _ => "-"),
        "unit" => ("UNIT", false, p => p.Unit.Length > 0 ? p.Unit : "-"),
        _ => null,
    };

    private TimeSpan Elapsed(Proc p) => machine.Now > p.Started ? machine.Now - p.Started : TimeSpan.Zero;

    // The programs that read what ps writes run beside it, as in "ps aux | grep sshd".
    private List<Proc> DownThePipe(string user, Proc ps)
    {
        var found = new List<Proc>();
        var words = new List<string>();
        var file = false;
        foreach (var token in _downThePipe.Append(new Token("|", true)))
        {
            // The word behind ">" is a file.
            if (!token.Operator && !file) words.Add(token.Text);
            file = token.Operator && token.Text != "|";
            if (token is not { Operator: true, Text: "|" } || words.Count == 0) continue;
            if (_aliases.TryGetValue(words[0], out var alias)) words[0] = alias;
            if (!ShellBuiltins.Contains(words[0]))
                found.Add(new Proc { Pid = ps.Pid + found.Count + 1, Parent = ps.Parent, User = user, Comm = words[0].Split(' ')[0], Args = string.Join(' ', words), Tty = ps.Tty, Started = ps.Started, Kib = 2400, Front = true });
            words.Clear();
        }
        return found;
    }

    private Result RhcsaPs(List<string> args, string user)
    {
        bool every = false, fullFormat = false, longFormat = false, userFormat = false, bsdAll = false, bsdNoTty = false, headers = true, labels = false, threads = false;
        string? fields = null, sort = null;
        List<string>? pids = null, users = null, commands = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            string? Next() => i + 1 < args.Count ? args[++i] : null;
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var parts = a.Split('=', 2);
                var value = parts.Length > 1 ? parts[1] : null;
                switch (parts[0])
                {
                    case "--sort": sort = value ?? Next(); break;
                    case "--format": fields = value ?? Next(); break;
                    case "--pid": pids = [.. (value ?? Next() ?? "").Split(',')]; break;
                    case "--user": users = [.. (value ?? Next() ?? "").Split(',')]; break;
                    case "--no-headers" or "--no-header": headers = false; break;
                    default: return Fail($"error: unsupported option (the simulated ps does not have {parts[0]})");
                }
                continue;
            }
            var dashed = a.StartsWith('-');
            var letters = dashed ? a[1..] : a;
            if (!dashed && letters.Length > 0 && letters.All(c => char.IsAsciiDigit(c) || c == ',')) { pids = [.. letters.Split(',')]; continue; }
            for (var j = 0; j < letters.Length; j++)
            {
                var c = letters[j];
                string? Value() => j + 1 < letters.Length ? letters[(j + 1)..] : Next();
                if (c == 'o' || c == 'O' && dashed)
                {
                    var value = Value();
                    if (value is null) return Fail("error: format specification must follow -o");
                    fields = fields is null ? value : fields + "," + value;
                    break;
                }
                if (c == 'p') { var value = Value(); if (value is null) return Fail("error: list of process IDs must follow p"); pids = [.. value.Split(',', ' ')]; break; }
                if (c == 'C' && dashed) { var value = Value(); if (value is null) return Fail("error: list of command names must follow -C"); commands = [.. value.Split(',')]; break; }
                if (c is 'u' or 'U' && dashed) { var value = Value(); if (value is null) return Fail("error: list of users must follow -u"); users = [.. value.Split(',')]; break; }
                if (c == 'e' && dashed || c == 'A') every = true;
                else if (c == 'f' && dashed) fullFormat = true;
                else if (c is 'Z' or 'M') labels = true;
                else if (c is 'L' or 'T' && dashed) threads = true;
                else if (c == 'l') longFormat = true;
                else if (c == 'a' && !dashed) bsdAll = true;
                else if (c == 'x') bsdNoTty = true;
                else if (c == 'u' && !dashed) userFormat = true;
                else if (c is 'w' or 'h') headers &= c != 'h';
                else if (c == 'k' && !dashed) { sort = Value(); break; }
                else return Fail($"error: unsupported SysV option (the simulated ps does not have {(dashed ? "-" : "")}{c})");
            }
        }
        var self = new Proc
        {
            Pid = 2990, Parent = SimMachine.LoginShell, User = user, Comm = "ps", Args = "ps" + string.Concat(args.Select(x => " " + x)), Tty = "pts/0",
            State = "R", Started = machine.Now, Kib = 3600, Front = true,
        };
        List<Proc> all = [.. machine.Procs(), self, .. DownThePipe(user, self)];
        IEnumerable<Proc> chosen = all;
        var selected = pids is not null || users is not null || commands is not null;
        if (selected) chosen = all.Where(p => (pids?.Contains($"{p.Pid}") ?? false) || (users?.Contains(p.User) ?? false) || (commands?.Contains(p.Comm) ?? false));
        else if (!every && !(bsdAll && bsdNoTty))
            chosen = all.Where(p => bsdAll ? p.Tty != "?" : bsdNoTty ? p.User == user : p.Tty != "?" && (p.User == user || p.Pid == SimMachine.LoginShell));
        var rows = chosen.ToList();
        if (sort is not null)
        {
            var keys = sort.Split(',');
            IOrderedEnumerable<Proc>? ordered = null;
            foreach (var key in keys)
            {
                var descending = key.StartsWith('-');
                var name = key.TrimStart('-', '+');
                if (Column(name) is not { } column) return Fail($"error: unknown sort specifier");
                Func<Proc, object> by = name.ToLowerInvariant() switch
                {
                    "%cpu" or "pcpu" => p => p.State == "T" ? 0 : p.Cpu,
                    "%mem" or "pmem" or "rss" or "vsz" => p => (double)p.Kib,
                    "pid" => p => (double)p.Pid,
                    "ppid" => p => (double)p.Parent,
                    "ni" or "nice" => p => (double)p.Nice,
                    "pri" => p => (double)-p.Nice,
                    _ => p => column.Value(p),
                };
                ordered = ordered is null ? descending ? rows.OrderByDescending(by) : rows.OrderBy(by)
                    : descending ? ordered.ThenByDescending(by) : ordered.ThenBy(by);
            }
            if (ordered is not null) rows = [.. ordered];
        }

        List<(string Header, bool Right, Func<Proc, string> Value)> columns = [];
        List<int> least = [];
        if (fields is not null)
            foreach (var spec in fields.Split(',', ' ').Where(f => f.Length > 0))
            {
                var parts = spec.Split('=', 2);
                if (Column(parts[0]) is not { } column) return Fail($"error: unknown user-defined format specifier \"{parts[0]}\"");
                columns.Add((parts.Length > 1 ? parts[1] : column.Header, column.Right, column.Value));
                least.Add(LeastWidth(parts[0]));
            }
        else
        {
            string[] names = userFormat ? ["user", "pid", "%cpu", "%mem", "vsz", "rss", "tty", "stat", "start", "time", "command"]
                : longFormat ? ["f", "s", "uid", "pid", "ppid", "%cpu", "pri", "ni", "addr", "wchan", "tty", "time", "comm"]
                : fullFormat ? ["user", "pid", "ppid", "%cpu", "start", "tty", "time", "cmd"]
                : bsdAll || bsdNoTty ? ["pid", "tty", "stat", "time", "command"] : ["pid", "tty", "time", "comm"];
            if (threads) names = [.. names.SelectMany<string, string>(n => n == "pid" ? ["pid", "lwp"] : [n])];
            if (labels) names = ["label", .. names];
            // "ps aux" writes the time a program has used as minutes and seconds, "ps -ef" with the hours.
            var minutes = userFormat || bsdAll || bsdNoTty;
            foreach (var name in names)
            {
                var column = name switch
                {
                    "f" => ("F", true, p => p.User == "root" ? "4" : "0"),
                    "addr" => ("ADDR SZ", true, p => $"- {p.Kib * 3 / 4,5}"),
                    "wchan" => ("WCHAN", false, p => p.State == "R" ? "-" : p.Comm switch { "bash" => "do_wai", "sleep" => "hrtime", _ => "do_epo" }),
                    _ => Column(name)!.Value,
                };
                if (fullFormat && name == "user") column.Header = "UID";
                if ((fullFormat || longFormat) && !userFormat && name == "%cpu") column = ("C", true, p => $"{(int)p.Cpu}");
                if (fullFormat && name == "start") column.Header = "STIME";
                if (longFormat && !userFormat && name == "pri") column = ("PRI", true, p => $"{(p.RealTime > 0 ? 59 - p.RealTime : 80 + p.Nice)}");
                if (longFormat && fullFormat && name == "comm") column.Value = p => p.Args;
                if (name is "comm" or "command" && column.Header != "CMD" && !userFormat && !bsdAll && !bsdNoTty) column.Header = "CMD";
                if (minutes && name == "time") column.Value = p => CpuTime(p).Split(':') is [var h, var m, var sec] ? $"{int.Parse(h, CultureInfo.InvariantCulture) * 60 + int.Parse(m, CultureInfo.InvariantCulture)}:{sec}" : "0:00";
                columns.Add(column);
                least.Add(name == "%cpu" && column.Header == "C" ? 2 : name == "wchan" ? 6 : name == "comm" ? 0 : name == "time" && minutes ? 6 : LeastWidth(name));
            }
        }
        var table = rows.Select(p => columns.Select(c => c.Value(p)).ToList()).ToList();
        var shown = headers && columns.Any(c => c.Header.Length > 0);
        var widths = columns.Select((c, i) => Math.Max(Math.Max(shown ? c.Header.Length : 0, least[i]), table.Select(r => r[i].Length).DefaultIfEmpty(0).Max())).ToList();
        var text = new StringBuilder();
        // A label may be wider than its column. It then takes the empty places of the columns after it.
        for (var i = 0; i < columns.Count; i++) if (columns[i].Header == "LABEL" && fields is null) widths[i] = 31;
        void Line(List<string> cells)
        {
            var over = 0;
            text.AppendJoin(' ', cells.Select((cell, i) =>
            {
                var free = widths[i] - cell.Length - over;
                over = Math.Max(0, -free);
                return columns[i].Right ? cell.PadLeft(cell.Length + Math.Max(0, free)) : i == cells.Count - 1 ? cell : cell.PadRight(cell.Length + Math.Max(0, free));
            })).Append('\n');
        }
        if (shown) Line([.. columns.Select(c => c.Header)]);
        foreach (var row in table) Line(row);
        return new Result(text.ToString(), rows.Count == 0 && selected ? 1 : 0);
    }

    // The width ps keeps for a column, however short what is in it.
    private static int LeastWidth(string field) => field.ToLowerInvariant() switch
    {
        "pid" or "ppid" or "sid" or "pgid" or "tgid" => 7, "user" or "ruser" or "euser" or "tty" or "tt" or "time" => 8, "vsz" => 6, "rss" or "uid" or "start" or "stime" => 5,
        "%cpu" or "pcpu" or "%mem" or "pmem" or "stat" => 4, "ni" or "nice" or "pri" => 3, "comm" => 15, "etime" => 11, "lwp" or "tid" or "spid" or "etimes" => 7,
        "lstart" => 24, "label" or "context" => 31, _ => 0,
    };

    private (double One, double Five) RhcsaLoad()
    {
        var busy = machine.Procs().Where(p => p.State != "T").Sum(p => p.Cpu) / 100;
        return (Math.Round(busy + 0.02, 2), Math.Round(busy * 0.9 + 0.01, 2));
    }

    private string UpLine()
    {
        var up = machine.Now - machine.ReadTime("/run/veyra/boot-time", machine.Now);
        var since = up.TotalHours >= 1 ? $"{(int)up.TotalHours}:{up.Minutes:00}" : $"{Math.Max(0, up.Minutes)} min";
        var (one, five) = RhcsaLoad();
        return $"{machine.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} up {since},  1 user,  load average: {one.ToString("0.00", CultureInfo.InvariantCulture)}, {five.ToString("0.00", CultureInfo.InvariantCulture)}, {(five / 2).ToString("0.00", CultureInfo.InvariantCulture)}";
    }

    private Result RhcsaUptime(List<string> args) => args.Count == 0 ? new Result(" " + UpLine() + "\n")
        : args is ["-s" or "--since"] ? new Result(machine.ReadTime("/run/veyra/boot-time", machine.Now).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "\n")
        : args is ["-p" or "--pretty"] ? new Result($"up {(int)(machine.Now - machine.ReadTime("/run/veyra/boot-time", machine.Now)).TotalMinutes} minutes\n")
        : Fail($"uptime: invalid option -- '{args[0].TrimStart('-')}'");

    /// <summary>The memory and swap in KiB, for free and top.</summary>
    private (int Used, int Free, int Cache, long Swap) MemoryNow()
    {
        var used = Math.Min(420_000 + machine.Procs().Sum(p => p.Kib), TotalKib - 90_000);
        const int cache = 610_000;
        var disks = machine.ReadDisks();
        // The first page of a swap area is its header.
        var swap = machine.ActiveSwap().Sum(d => Math.Max(0, machine.SwapBytes(disks, d) - 4096)) / 1024;
        return (used, Math.Max(60_000, TotalKib - used - cache), cache, swap);
    }

    private Result RhcsaFree(List<string> args)
    {
        if (args.FirstOrDefault(a => a is not ("-h" or "--human" or "-m" or "--mebi" or "-g" or "--gibi" or "-k" or "--kibi")) is { } bad)
            return Fail($"free: invalid option -- '{bad.TrimStart('-')}'");
        string Size(long kib) => args.LastOrDefault() switch
        {
            "-h" or "--human" => kib == 0 ? "0B" : kib >= 1048576 ? One(kib / 1048576.0) + "Gi" : $"{kib / 1024}Mi",
            "-m" or "--mebi" => $"{kib / 1024}",
            "-g" or "--gibi" => $"{kib / 1048576}",
            _ => $"{kib}",
        };
        var (used, free, cache, swap) = MemoryNow();
        return new Result("               total        used        free      shared  buff/cache   available\n"
            + $"Mem:    {Size(TotalKib),12}{Size(used),12}{Size(free),12}{Size(9_200),12}{Size(cache),12}{Size(TotalKib - used),12}\n"
            + $"Swap:   {Size(swap),12}{Size(0),12}{Size(swap),12}\n");
    }

    private Result RhcsaTop(List<string> args, string user)
    {
        var order = "%CPU";
        string? owner = null;
        var batch = false;
        var times = 1;
        List<int>? only = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.StartsWith("-o", StringComparison.Ordinal)) order = (a.Length > 2 ? a[2..] : i + 1 < args.Count ? args[++i] : "").TrimStart('+', '-');
            else if (a.StartsWith("-u", StringComparison.Ordinal)) owner = a.Length > 2 ? a[2..] : i + 1 < args.Count ? args[++i] : "";
            else if (a.StartsWith("-p", StringComparison.Ordinal)) only = [.. (a.Length > 2 ? a[2..] : i + 1 < args.Count ? args[++i] : "").Split(',').Select(n => int.TryParse(n, out var v) ? v : -1)];
            else if (a.StartsWith("-n", StringComparison.Ordinal) || a.StartsWith("-d", StringComparison.Ordinal)) 
            {
                var given = a.Length > 2 ? a[2..] : i + 1 < args.Count ? args[++i] : "";
                if (a[1] == 'n' && int.TryParse(given, out var asked)) times = Math.Clamp(asked, 1, 20);
            }
            // The letters without a value may stand in front of the number of times: -bn2.
            else if (System.Text.RegularExpressions.Regex.Match(a, @"\A-[bcHiS]+(?:n(\d*))?\z") is { Success: true } joined)
            {
                batch |= a.Contains('b');
                if (a.EndsWith('n')) i++;
                times = int.TryParse(joined.Groups[1].Value.Length > 0 ? joined.Groups[1].Value : a.EndsWith('n') && i < args.Count ? args[i] : "", out var asked) ? Math.Clamp(asked, 1, 20) : times;
            }
            else return Fail($"top: unknown option '{a}'");
        }
        if (order is not ("%CPU" or "%MEM" or "PID" or "TIME+" or "NI" or "RES")) return Fail($"top: unrecognized field name '{order}'");
        var processes = machine.Procs();
        var rows = processes.Where(p => (owner is null || p.User == owner) && (only is null || only.Contains(p.Pid)));
        rows = order switch
        {
            "%MEM" or "RES" => rows.OrderByDescending(p => p.Kib),
            "PID" => rows.OrderByDescending(p => p.Pid),
            "NI" => rows.OrderByDescending(p => p.Nice),
            _ => rows.OrderByDescending(p => p.State == "T" ? 0 : p.Cpu).ThenBy(p => p.Pid),
        };
        var memory = MemoryNow();
        string Mib(long kib) => One(kib / 1024.0).PadLeft(8);
        var busy = Math.Min(100, processes.Where(p => p.State != "T").Sum(p => p.Cpu));
        var nice = Math.Min(100, processes.Where(p => p.State != "T" && p.Nice > 0).Sum(p => p.Cpu));
        var stopped = processes.Count(p => p.State == "T");
        var running = processes.Count(p => p.State == "R");
        var text = new StringBuilder($"top - {UpLine()}\n");
        // top counts itself, as the one that is running.
        text.Append($"Tasks: {processes.Count + 1,3} total, {running + 1,3} running, {processes.Count - stopped - running,3} sleeping, {stopped,3} stopped,   0 zombie\n");
        text.Append($"%Cpu(s): {One(busy - nice),4} us,  0.3 sy, {One(nice),4} ni, {One(Math.Max(0, 99.7 - busy)),4} id,  0.0 wa,  0.0 hi,  0.0 si,  0.0 st\n");
        text.Append($"MiB Mem : {Mib(TotalKib)} total, {Mib(memory.Free)} free, {Mib(memory.Used)} used, {Mib(memory.Cache)} buff/cache\n");
        text.Append($"MiB Swap: {Mib(memory.Swap)} total, {Mib(memory.Swap)} free, {Mib(0)} used. {Mib(TotalKib - memory.Used)} avail Mem\n\n");
        text.Append("    PID USER      PR  NI    VIRT    RES    SHR S  %CPU  %MEM     TIME+ COMMAND\n");
        foreach (var p in rows.Take(batch ? 100 : 17))
        {
            var time = TimeSpan.FromSeconds(Math.Max(0, (machine.Now - p.Started).TotalSeconds) * p.Cpu / 100);
            var owned = p.User.Length > 8 ? p.User[..7] + "+" : p.User;
            text.Append($"{p.Pid,7} {owned,-8} {(p.RealTime > 0 ? -1 - p.RealTime : 20 + p.Nice),3} {p.Nice,3} {p.Kib * 3,7} {p.Kib,6} {Math.Min(p.Kib, 2800),6} {p.State} {One(p.State == "T" ? 0 : p.Cpu),5} {One(MemShare(p)),5} {$"{(int)time.TotalMinutes}:{time.Seconds:00}.00",9} {p.Comm}\n");
        }
        return new Result(string.Join('\n', Enumerable.Repeat(text.ToString(), batch ? times : 1)), 0, batch || !_toTerminal ? "" : "top: the simulated server shows one screen and returns. On a real server press q to leave, P or M to sort, k to kill, r to renice.\n");
    }
}
