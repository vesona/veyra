using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>"crontab": each user's table is kept and checked. Nothing here waits for a time, so no job ever runs.</summary>
public sealed partial class SimCommands
{
    private const string CronNotRun = "(The simulated server keeps this crontab but does not run its jobs.)\n";

    private static string CrontabPath(string user) => $"/var/spool/cron/crontabs/{user}";

    private Result Crontab(List<string> args, string stdin, string user)
    {
        var owner = user;
        if (args is ["-u", var other, .. var after])
        {
            if (user != "root") return Fail("must be privileged to use -u");
            if (!machine.UserExists(other)) return Fail($"crontab:  user `{other}' unknown");
            owner = other;
            args = after;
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
                return InstallCrontab(stdin, "-", owner) is { } bad ? Fail(bad.TrimEnd('\n')) : new Result("", 0, CronNotRun);
            case [var name] when !name.StartsWith('-'):
                var (content, unread) = Read(Full(name), user);
                if (unread is not null) return Fail($"{name}: {unread}");
                return InstallCrontab(content ?? "", name, owner) is { } wrong ? Fail(wrong.TrimEnd('\n')) : new Result("", 0, CronNotRun);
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

    private static string? CronFault(string line, out bool ranOut)
    {
        ranOut = false;
        // Empty lines, comments and settings such as MAILTO=me.
        if (line.Length == 0 || line[0] == '#' || CronSetting().IsMatch(line)) return null;
        var words = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (line[0] == '@')
            return words[0] is not ("@reboot" or "@yearly" or "@annually" or "@monthly" or "@weekly" or "@daily" or "@midnight" or "@hourly") ? "bad time specifier"
                : null;
        (string Name, int From, int To, string[] Words)[] fields =
        [
            ("minute", 0, 59, []), ("hour", 0, 23, []), ("day-of-month", 1, 31, []),
            ("month", 1, 12, ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"]),
            ("day-of-week", 0, 7, ["sun", "mon", "tue", "wed", "thu", "fri", "sat"]),
        ];
        for (var f = 0; f < fields.Length; f++)
        {
            // Reading the last word takes the line end with it, so it counts as the next line.
            ranOut = f >= words.Length - 1;
            if (f >= words.Length || !words[f].Split(',').All(part => CronPart(part, fields[f].From, fields[f].To, fields[f].Words)))
                return $"bad {fields[f].Name}";
        }
        // A line with no command after the times is accepted, as cron accepts it.
        return null;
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

    [GeneratedRegex(@"\A[A-Za-z_]\w*\s*=")]
    private static partial Regex CronSetting();
}
