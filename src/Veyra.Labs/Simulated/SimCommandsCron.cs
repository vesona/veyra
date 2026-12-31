using System.Globalization;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// "crontab" and the daemon behind it. Jobs whose time has passed run before the next command, in order, so the
/// files they write and the journal lines they leave are there to be seen.
/// </summary>
public sealed partial class SimCommands
{
    private const string CrontabFolder = "/var/spool/cron/crontabs/";

    // After a long pause only the latest runs are replayed.
    private const int MostMinutesCaughtUp = 24 * 60;
    internal const int MostRunsCaughtUp = 200;

    private static string CrontabPath(string user) => CrontabFolder + user;

    private Result Crontab(List<string> args, string stdin, string user)
    {
        var owner = user;
        // -u may come before or after what to do.
        if (args.IndexOf("-u") is var at and >= 0 && at + 1 < args.Count)
        {
            var other = args[at + 1];
            if (user != "root") return Fail("must be privileged to use -u");
            if (!machine.UserExists(other)) return Fail($"crontab:  user `{other}' unknown");
            owner = other;
            args = [.. args.Take(at), .. args.Skip(at + 2)];
        }
        var path = CrontabPath(owner);
        var held = machine.Files.TryGetValue(path, out var file) ? file.Content : null;
        switch (args)
        {
            case ["-l"]:
                return held is null ? Fail($"no crontab for {owner}") : new Result(held);
            case ["-r"]:
                return machine.Files.Remove(path) ? new Result("") : Fail($"no crontab for {owner}");
            case ["-e"]:
                return Fail("crontab: -e needs a terminal. Write the lines in a file and run: crontab FILE");
            case ["-"]:
            case [] when stdin.Length > 0:
                return InstallCrontab(stdin, "-", owner) is { } bad ? Fail(bad.TrimEnd('\n')) : new Result("");
            case [var name] when !name.StartsWith('-'):
                var (content, unread) = Read(Full(name), user);
                if (unread is not null) return Fail($"{name}: {unread}");
                return InstallCrontab(content ?? "", name, owner) is { } wrong ? Fail(wrong.TrimEnd('\n')) : new Result("");
            default:
                return Fail("usage:\tcrontab [-u user] file\n\tcrontab [ -u user ] { -e | -l | -r }");
        }
    }

    /// <summary>For the editor: saves a table, or says in one line why not.</summary>
    internal string? SaveCrontab(string table, string owner)
    {
        lock (machine.Gate) return InstallCrontab(table, "/tmp/crontab", owner)?.Split('\n')[0];
    }

    /// <summary>Checks a table and keeps it. What is wrong with it, as cron words it, or null.</summary>
    private string? InstallCrontab(string table, string name, string owner)
    {
        var lines = table.TrimEnd('\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
            if (CronFault(lines[i].Trim(), out var ranOut) is { } fault)
                // cron counts from 0, and has read past the end of the line when something is missing from it.
                return $"\"{name}\":{(ranOut ? i + 1 : i)}: {fault}\nerrors in crontab file, can't install.\n";
        machine.Put(CrontabPath(owner), string.Join('\n', lines) + "\n", owner, owner, "600");
        return null;
    }

    private static readonly (string Name, int From, int To, string[] Words)[] CronFields =
    [
        ("minute", 0, 59, []), ("hour", 0, 23, []), ("day-of-month", 1, 31, []),
        ("month", 1, 12, ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"]),
        ("day-of-week", 0, 7, ["sun", "mon", "tue", "wed", "thu", "fri", "sat"]),
    ];

    private static string? CronFault(string line, out bool ranOut)
    {
        ranOut = false;
        // Empty lines, comments and settings such as MAILTO=me.
        if (line.Length == 0 || line[0] == '#' || CronSetting().IsMatch(line)) return null;
        var words = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (line[0] == '@')
            return words[0] is not ("@reboot" or "@yearly" or "@annually" or "@monthly" or "@weekly" or "@daily" or "@midnight" or "@hourly") ? "bad time specifier"
                : null;
        for (var f = 0; f < CronFields.Length; f++)
        {
            // Reading the last word takes the line end with it, so it counts as the next line.
            ranOut = f >= words.Length - 1;
            if (f >= words.Length || !words[f].Split(',').All(part => CronPart(part, CronFields[f].From, CronFields[f].To, CronFields[f].Words)))
                return $"bad {CronFields[f].Name}";
        }
        // A line with no command after the times is accepted, as cron accepts it.
        return null;
    }

    /// <summary>Runs the cron jobs that came due since the last time this was asked.</summary>
    internal void RunDueCron()
    {
        lock (machine.Gate)
        {
            if (machine.IsRhcsa) { machine.RunDue(); return; }
            var now = machine.Now;
            var until = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
            var from = machine.CronRanTo;
            if (until <= from) return;
            // Set first: a job runs commands too, and those must not start cron again.
            machine.CronRanTo = until;
            // A person's own table runs its jobs as that person. The system's tables name the account in each line.
            var tables = machine.Files.Where(f => !f.Value.IsDirectory && (f.Key.StartsWith(CrontabFolder, StringComparison.Ordinal) || IsSystemTable(f.Key, f.Value)))
                .OrderBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => (User: f.Key.StartsWith(CrontabFolder, StringComparison.Ordinal) ? f.Key[CrontabFolder.Length..] : null, f.Value.Content)).ToList();
            if (tables.Count == 0) return;
            if (until - from > TimeSpan.FromMinutes(MostMinutesCaughtUp)) from = until.AddMinutes(-MostMinutesCaughtUp);
            var due = new List<(DateTime At, string User, string Command)>();
            for (var minute = new DateTime(from.Year, from.Month, from.Day, from.Hour, from.Minute, 0).AddMinutes(1); minute <= until; minute = minute.AddMinutes(1))
                foreach (var (user, content) in tables)
                    foreach (var line in content.Split('\n'))
                        if (DueCommand(line.Trim(), minute) is { } command)
                            if (user is not null) due.Add((minute, user, command));
                            else if (command.Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries) is [var named, var run] && machine.UserExists(named))
                                due.AddRange(RunParts(run.Trim()).Select(c => (minute, named, c)));
            foreach (var (at, user, command) in due.TakeLast(MostRunsCaughtUp))
                RunCronJob(at, user, command);
        }
    }

    // /etc/crontab and the files in /etc/cron.d. As cron, not one that others may write, or a file with a dot in its name.
    private static bool IsSystemTable(string path, SimFile file) =>
        (path == "/etc/crontab" || path.StartsWith("/etc/cron.d/", StringComparison.Ordinal) && !path["/etc/cron.d/".Length..].Contains('.'))
        && (file.Mode & SimMachine.Octal("022")) == 0;

    /// <summary>
    /// A line that hands a folder to run-parts becomes one command for each program in it. An empty folder gives none,
    /// so the jobs the system came with leave nothing in the journal until something is put there.
    /// </summary>
    private IEnumerable<string> RunParts(string command)
    {
        if (RunPartsFolder().Match(command) is not { Success: true } parts) return [command];
        var folder = parts.Groups[1].Value + "/";
        // run-parts leaves out a name with a dot, and a file it may not execute.
        return machine.Files.Where(f => f.Key.StartsWith(folder, StringComparison.Ordinal) && !f.Value.IsDirectory && (f.Value.Mode & SimMachine.Octal("100")) != 0
                && f.Key.AsSpan(folder.Length).IndexOfAny('.', '/') < 0)
            .Select(f => f.Key).Order(StringComparer.Ordinal).ToList();
    }

    [GeneratedRegex(@"run-parts (?:--report )?(/etc/cron\.\w+)")]
    private static partial Regex RunPartsFolder();

    private void RunCronJob(DateTime at, string user, string command)
    {
        // An unescaped % ends the command; what follows is its input, one line for each further %.
        var parts = UnescapedPercent().Split(command).Select(p => p.Replace("\\%", "%", StringComparison.Ordinal)).ToList();
        var daemon = $"CRON[{2000 + machine.Journal.Count}]";
        machine.LogAt(at, daemon, $"({user}) CMD ({command})");
        var shell = new SimCommands(machine) { Interactive = false, Cwd = HomeOf(user) };
        var result = shell.Run(parts[0], user, parts.Count > 1 ? string.Join('\n', parts.Skip(1)) + "\n" : "");
        // With no mail program, as on a fresh server, what a job prints is thrown away.
        if (result.Output.Length + result.Error.Length > 0) machine.LogAt(at, daemon, "(CRON) info (No MTA installed, discarding output)");
    }

    /// <summary>The command of a crontab line that is due in this minute, or null.</summary>
    private static string? DueCommand(string line, DateTime at)
    {
        if (line.Length == 0 || line[0] == '#' || CronSetting().IsMatch(line)) return null;
        var words = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        string[] times;
        var skip = 5;
        if (line[0] == '@')
        {
            skip = 1;
            times = words[0] switch
            {
                "@hourly" => ["0", "*", "*", "*", "*"],
                "@daily" or "@midnight" => ["0", "0", "*", "*", "*"],
                "@weekly" => ["0", "0", "*", "*", "0"],
                "@monthly" => ["0", "0", "1", "*", "*"],
                "@yearly" or "@annually" => ["0", "0", "1", "1", "*"],
                _ => [], // @reboot: the server has not restarted.
            };
        }
        else times = words;
        if (times.Length < 5 || words.Length <= skip) return null;
        var day = Due(times[2], at.Day, 2);
        var weekday = Due(times[4], (int)at.DayOfWeek, 4) || (at.DayOfWeek == DayOfWeek.Sunday && Due(times[4], 7, 4));
        // With both days given, either one is enough; that is cron's own rule.
        var dayMatches = times[2][0] != '*' && times[4][0] != '*' ? day || weekday : day && weekday;
        if (!(Due(times[0], at.Minute, 0) && Due(times[1], at.Hour, 1) && dayMatches && Due(times[3], at.Month, 3))) return null;
        // The command is the rest of the line, with its own spacing.
        var rest = line;
        for (var i = 0; i < skip; i++) rest = rest[words[i].Length..].TrimStart();
        return rest;
    }

    private static bool Due(string field, int value, int index)
    {
        var (_, from, to, words) = CronFields[index];
        int Number(string text) => Array.FindIndex(words, w => w.Equals(text, StringComparison.OrdinalIgnoreCase)) is var at and >= 0
            ? at + from : int.Parse(text, CultureInfo.InvariantCulture);
        foreach (var part in field.Split(','))
        {
            var slash = part.Split('/');
            var step = slash.Length > 1 ? int.Parse(slash[1], CultureInfo.InvariantCulture) : 1;
            var ends = slash[0].Split('-');
            var (low, high) = slash[0] == "*" ? (from, to) : (Number(ends[0]), Number(ends[^1]));
            if (slash.Length > 1 && ends.Length == 1 && slash[0] != "*") high = to;
            if (value >= low && value <= high && (value - low) % step == 0) return true;
        }
        return false;
    }

    // "*", "7", "1-5", "mon", each with an optional "/step".
    private static bool CronPart(string part, int from, int to, string[] words)
    {
        var slash = part.Split('/');
        if (slash.Length > 2 || (slash.Length == 2 && !(int.TryParse(slash[1], out var step) && step > 0))) return false;
        if (slash[0] == "*") return true;
        var ends = slash[0].Split('-');
        return ends.Length <= 2 && ends.All(end => words.Contains(end, StringComparer.OrdinalIgnoreCase)
            || (end.Length > 0 && end.All(char.IsAsciiDigit) && int.TryParse(end, out var n) && n >= from && n <= to));
    }

    [GeneratedRegex(@"(?<!\\)%")]
    private static partial Regex UnescapedPercent();

    [GeneratedRegex(@"\A[A-Za-z_]\w*\s*=")]
    private static partial Regex CronSetting();
}
