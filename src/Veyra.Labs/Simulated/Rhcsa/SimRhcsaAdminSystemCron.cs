using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

// What runs later: cron, anacron's folders and at.
public sealed partial class SimMachine
{
    internal const string CronSpool = "/var/spool/cron/";
    internal const string AtSpool = "/var/spool/at/";
    internal const string AtDone = "/var/lib/veyralab/at-done";

    private void SetUpSchedules()
    {
        MakeFolder("/var/spool/cron", mode: "700");
        MakeFolder("/var/spool/at", "daemon", "daemon", "700");
        foreach (var name in new[] { "hourly", "daily", "weekly", "monthly" }) MakeFolder("/etc/cron." + name);
        MakeFolder("/etc/cron.d");
        Put("/etc/crontab", "SHELL=/bin/bash\nPATH=/sbin:/bin:/usr/sbin:/usr/bin\nMAILTO=root\n\n# For details see man 4 crontabs\n\n# Example of job definition:\n"
            + "# .---------------- minute (0 - 59)\n# |  .------------- hour (0 - 23)\n# |  |  .---------- day of month (1 - 31)\n# |  |  |  .------- month (1 - 12) OR jan,feb,mar,apr ...\n"
            + "# |  |  |  |  .---- day of week (0 - 6) (Sunday=0 or 7) OR sun,mon,tue,wed,thu,fri,sat\n# |  |  |  |  |\n# *  *  *  *  * user-name  command to be executed\n");
        Put("/etc/cron.d/0hourly", "# Run the hourly jobs\nSHELL=/bin/bash\nPATH=/sbin:/bin:/usr/sbin:/usr/bin\nMAILTO=root\n01 * * * * root run-parts /etc/cron.hourly\n");
        Put("/etc/cron.deny", "");
        Put("/etc/at.deny", "");
        Put("/etc/anacrontab", "SHELL=/bin/sh\nPATH=/sbin:/bin:/usr/sbin:/usr/bin\nMAILTO=root\nRANDOM_DELAY=45\nSTART_HOURS_RANGE=3-22\n\n#period in days   delay in minutes   job-identifier   command\n"
            + "1\t5\tcron.daily\t\tnice run-parts /etc/cron.daily\n7\t25\tcron.weekly\t\tnice run-parts /etc/cron.weekly\n@monthly 45\tcron.monthly\t\tnice run-parts /etc/cron.monthly\n");
    }

    private void BootSchedules()
    {
        if (IsUnitActive("crond.service"))
            foreach (var (user, line, settings) in CronJobs())
                if (line.StartsWith("@reboot", StringComparison.Ordinal)) RunJob(Now, user, line[7..].Trim(), settings);
        RunAtJobs(Now);
        CatchUpTimers();
    }

    /// <summary>Every job line of every table, with the account it runs as: the users' own, /etc/crontab and /etc/cron.d.</summary>
    internal IEnumerable<(string User, string Line)> CronLines() => CronJobs().Select(j => (j.User, j.Line));

    // Each job with the variables its table sets above it, as they are written: cron expands nothing in them.
    private IEnumerable<(string User, string Line, Dictionary<string, string> Settings)> CronJobs()
    {
        var tables = Files.Where(f => !f.Value.IsDirectory && (f.Key.StartsWith(CronSpool, StringComparison.Ordinal) || f.Key == "/etc/crontab"
            || f.Key.StartsWith("/etc/cron.d/", StringComparison.Ordinal))).OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
        foreach (var (path, file) in tables)
        {
            var own = path.StartsWith(CronSpool, StringComparison.Ordinal);
            // cron refuses a system table that others may write.
            if (!own && (file.Mode & 0b000_010_010) != 0) continue;
            var settings = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in file.Content.Split('\n').Select(l => l.Trim()))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                if (CronSetting().Match(line) is { Success: true } set)
                {
                    var value = set.Groups[2].Value.Trim();
                    settings = new(settings, StringComparer.Ordinal) { [set.Groups[1].Value] = value is ['"', .., '"'] or ['\'', .., '\''] ? value[1..^1] : value };
                    continue;
                }
                if (own) { yield return (path[CronSpool.Length..], line, settings); continue; }
                var words = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                var at = line.StartsWith('@') ? 1 : 5;
                if (words.Length <= at + 1) continue;
                var rest = line;
                for (var i = 0; i < at; i++) rest = rest[words[i].Length..].TrimStart();
                yield return (words[at], string.Join(' ', words[..at]) + " " + rest[words[at].Length..].TrimStart(), settings);
            }
        }
    }

    [GeneratedRegex(@"\A([A-Za-z_]\w*)\s*=(.*)\z")]
    private static partial Regex CronSetting();

    internal void RunJob(DateTime at, string user, string command, Dictionary<string, string>? settings = null)
    {
        var source = $"CROND[{3000 + Journal.Count % 900}]";
        if (!UserExists(user)) { Note("(CRON)", $"ERROR (getpwnam() failed - user unknown: {user})", 3, "crond.service"); return; }
        LogAt(at, source, $"({user}) CMD ({command})");
        var parts = Regex.Split(command, @"(?<!\\)%").Select(p => p.Replace("\\%", "%", StringComparison.Ordinal)).ToList();
        var said = Unattended(user, parts[0].Trim(), parts.Count > 1 ? string.Join('\n', parts.Skip(1)) + "\n" : "", settings ?? []);
        foreach (var line in said.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(20))
            LogAt(at, source, $"({user}) CMDOUT ({(line.StartsWith("bash: ", StringComparison.Ordinal) ? "/bin/sh: line 1: " + line[6..] : line)})");
        LogAt(at, source, $"({user}) CMDEND ({command})");
    }

    /// <summary>Runs a command nobody is watching, and returns what it printed. A program that does not end stays running.</summary>
    /// <remarks>A job of cron comes with its table's settings and cron's short path; one of at has the path of whoever gave it.</remarks>
    private string Unattended(string user, string command, string stdin, Dictionary<string, string>? settings = null)
    {
        SimCommands Shell() => settings is null ? new SimCommands(this).Unattended(user)
            : new SimCommands(this).Unattended(user, settings.GetValueOrDefault("PATH", SimCommands.CronPath)).With(settings);
        var (running, unit) = (Scheduling, RunningUnit);
        (Scheduling, RunningUnit) = (true, "");
        try
        {
            if (command.StartsWith("run-parts ", StringComparison.Ordinal))
            {
                var folder = command[10..].Trim().TrimEnd('/') + "/";
                var output = new StringBuilder();
                foreach (var (path, file) in Files.Where(f => f.Key.StartsWith(folder, StringComparison.Ordinal) && !f.Value.IsDirectory && (f.Value.Mode & 0b001_000_000) != 0)
                    .OrderBy(f => f.Key, StringComparer.Ordinal).ToList())
                    output.Append(Shell().Run(path, user).Output);
                return output.ToString();
            }
            var words = command.TrimEnd('&').Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w != "nohup" && !w.StartsWith('>') && !w.StartsWith("2>", StringComparison.Ordinal)).ToList();
            var nice = 0;
            if (words is ["nice", "-n", var value, ..] && int.TryParse(value, out var n)) (nice, words) = (n, words[3..]);
            else if (words is ["nice" or "/usr/bin/nice", ..]) (nice, words) = (10, words[1..]);
            if (words.Count > 0 && !command.Contains(';') && !command.Contains("&&", StringComparison.Ordinal) && Shape(words, "/").Stays)
            {
                Spawn(words, user, nice);
                return "";
            }
            var result = Shell().Run(command.TrimEnd().TrimEnd('&'), user);
            return result.Output + result.Error;
        }
        finally { (Scheduling, RunningUnit) = (running, unit); }
    }

    /// <param name="Folder">Where it was queued. It starts there, and ends at once when its user may not enter.</param>
    internal sealed record AtJob(int Id, string User, DateTime At, string Commands, string Folder);

    internal List<AtJob> AtJobs() => [.. Files.Where(f => f.Key.StartsWith(AtSpool, StringComparison.Ordinal) && !f.Value.IsDirectory)
        .Select(f => f.Value.Content.Split('\n', 3) is [var user, var at, var commands] && int.TryParse(f.Key[AtSpool.Length..], out var id)
            && DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when) ? new AtJob(id, user.Split('\t')[0], when, commands, user.Split('\t') is [_, var folder] ? folder : HomeDirOf(user)) : null)
        .OfType<AtJob>().OrderBy(j => j.Id)];

    internal void RunAtJobs(DateTime now)
    {
        if (!IsUnitActive("atd.service")) return;
        foreach (var job in AtJobs().Where(j => j.At <= now))
        {
            Files.Remove(AtSpool + job.Id);
            Note($"atd[{4000 + job.Id}]", $"Starting job {job.Id} (a{job.Id:00000}) for user '{job.User}' ({(job.User == "root" ? 0 : 1000)})", 6, "atd.service");
            if (!CanReach(job.Folder + "/.", job.User)) continue;
            Put(AtDone, Text(AtDone) + $"{job.User}\t{job.At:HH:mm}\t{job.Commands.Replace('\n', ' ')}\n", "root", "root", "600");
            foreach (var line in job.Commands.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Unattended(job.User, line, "");
        }
    }

    /// <summary>"at" and "crontab" share one rule: an allow file names who may; without one, a deny file names who may not.</summary>
    internal bool MaySchedule(string user, string tool)
    {
        if (user == "root") return true;
        bool Listed(string path) => Text(path).Split('\n').Any(l => l.Trim() == user);
        return Files.ContainsKey($"/etc/{tool}.allow") ? Listed($"/etc/{tool}.allow") : Files.ContainsKey($"/etc/{tool}.deny") && !Listed($"/etc/{tool}.deny");
    }

    /// <summary>The time to replay from, so that after a long pause only the newest runs of cron and the timers are made.</summary>
    private DateTime StartOfNewestRuns(DateTime from, DateTime until, List<DateTime> cronRuns)
    {
        var runs = new List<DateTime>(cronRuns);
        foreach (var (calendar, spans, _) in ActiveTimers().Select(Triggers))
            for (var minute = until; minute > from; minute = minute.AddMinutes(-1))
                if (calendar.Any(c => c.InMinute(minute)) || Repeats(spans, until - minute)) runs.Add(minute);
        if (runs.Count <= SimCommands.MostRunsCaughtUp) return from;
        runs.Sort();
        return runs[^SimCommands.MostRunsCaughtUp].AddMinutes(-1);
    }

    // Whether a timer that runs again and again after a span has a run this long before the last one.
    private static bool Repeats(Dictionary<string, TimeSpan> spans, TimeSpan before) =>
        spans.TryGetValue("OnUnitActiveSec", out var span) && (int)before.TotalMinutes % Math.Max(1, (int)span.TotalMinutes) == 0;

    /// <summary>Runs everything that came due since the last command: cron, at and timers.</summary>
    internal void RunDue()
    {
        if (Scheduling) return;
        var now = Now;
        var until = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
        var from = ReadTime(RanTo, now);
        from = new DateTime(from.Year, from.Month, from.Day, from.Hour, from.Minute, 0);
        if (until > from)
        {
            Put(RanTo, until.ToString("s", CultureInfo.InvariantCulture));
            // After a long pause only the last day is replayed.
            if (until - from > TimeSpan.FromDays(1)) from = until.AddDays(-1);
            var cron = IsUnitActive("crond.service") ? CronJobs().ToList() : [];
            var due = new List<(DateTime At, string User, string Command, Dictionary<string, string> Settings)>();
            for (var minute = from.AddMinutes(1); minute <= until; minute = minute.AddMinutes(1))
                foreach (var (user, line, settings) in cron)
                    if (SimCommands.CronDue(line, minute) is { } command) due.Add((minute, user, command, settings));
            from = StartOfNewestRuns(from, until, [.. due.Select(job => job.At)]);
            var jobs = due.ToLookup(job => job.At);
            for (var minute = from.AddMinutes(1); minute <= until; minute = minute.AddMinutes(1))
            {
                _replayed = minute;
                try
                {
                    foreach (var job in jobs[minute]) RunJob(job.At, job.User, job.Command, job.Settings);
                    // anacron runs the daily folder in the small hours. The weekly and monthly ones are never run here.
                    if (cron.Count > 0 && minute is { Hour: 3, Minute: 5 }) Unattended("root", "run-parts /etc/cron.daily", "");
                    RunTimers(minute);
                    RunAtJobs(minute);
                }
                finally { _replayed = null; }
            }
        }
        RunAtJobs(now);
        Syslog();
    }
}

public sealed partial class SimCommands
{
    /// <summary>The command of a crontab line due in this minute, or null.</summary>
    internal static string? CronDue(string line, DateTime minute) => DueCommand(line, minute);

    internal static bool CronField(string field, int value, int index) => Due(field, value, index);

    internal static bool CronReads(string line) => CronFault(line, out _) is null;

    private Result RhcsaCrontab(List<string> args, string stdin, string user)
    {
        var owner = user;
        // "-lu NAME" is "-l -u NAME".
        args = [.. args.SelectMany<string, string>(a => a.Length == 3 && a[0] == '-' && a[2] == 'u' && "leri".Contains(a[1]) ? [a[..2], "-u"] : [a])];
        if (args.IndexOf("-u") is var at and >= 0 && at + 1 < args.Count)
        {
            var other = args[at + 1];
            if (user != "root") return Fail("must be privileged to use -u");
            if (!machine.UserExists(other)) return Fail($"crontab:  user `{other}' unknown");
            owner = other;
            args = [.. args.Take(at), .. args.Skip(at + 2)];
        }
        if (args is ["-T", var tested])
        {
            var (text, unread) = Read(Full(tested), user);
            if (unread is not null) return Fail($"{tested}: {unread}");
            return CronErrors(text ?? "", tested) is { } faults ? Fail(faults) : new Result("No syntax issues were found in the crontab file.\n");
        }
        if (!machine.MaySchedule(user, "cron"))
            return Fail($"You ({user}) are not allowed to use this program (crontab)\nSee crontab(1) for more information");
        var path = SimMachine.CronSpool + owner;
        var held = machine.Files.TryGetValue(path, out var file) ? file.Content : null;
        switch (args)
        {
            case ["-l"]:
                return held is null ? Fail($"no crontab for {owner}") : new Result(held);
            case ["-r"]:
                if (held is null) return Fail($"no crontab for {owner}");
                // The copy goes to whoever types the command: root keeps one for each person.
                var folder = HomeOf(user) + "/.cache/crontab";
                var copy = owner == user ? "crontab.bak" : $"crontab.{owner}.bak";
                machine.MakeFolder(folder, user, user, "700");
                machine.Put($"{folder}/{copy}", held, user, user, "600");
                machine.Files.Remove(path);
                return new Result($"Backup of {owner}'s previous crontab saved to {folder}/{copy}\n");
            case ["-e"]:
                return Fail("crontab: -e needs a terminal. Write the lines in a file and run: crontab FILE");
            case ["-"]:
            case [] when stdin.Length > 0:
                return SaveRhcsaCrontab(stdin, "-", owner) is { } bad ? Fail(bad) : new Result("");
            case [var name] when !name.StartsWith('-'):
                var (content, missing) = Read(Full(name), user);
                if (missing is not null) return Fail($"{name}: {missing}");
                return SaveRhcsaCrontab(content ?? "", name, owner) is { } wrong ? Fail(wrong) : new Result("");
            default:
                return Fail("crontab: usage error: unrecognized option\nUsage:\n crontab [options] file\n crontab -l | -r | -e | -T file");
        }
    }

    private static string? CronErrors(string table, string name)
    {
        var lines = table.TrimEnd('\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var words = lines[i].Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var timesOnly = words.Length == 5 && (char.IsAsciiDigit(words[0][0]) || words[0][0] == '*') || words is [['@', ..]];
            if ((CronFault(lines[i].Trim(), out _) ?? (timesOnly ? "bad command" : null)) is not { } fault) continue;
            // crontab names the line before when the wrong part is a word that ends its line, as in "* * * * date".
            var wrong = Array.IndexOf(["bad minute", "bad hour", "bad day-of-month", "bad month", "bad day-of-week"], fault);
            var early = wrong >= 0 && wrong == words.Length - 1 && char.IsAsciiLetter(words[wrong][0]) && lines[i].EndsWith(words[wrong], StringComparison.Ordinal);
            return $"\"{name}\":{(early ? i : i + 1)}: {fault}\nInvalid crontab file, can't install.";
        }
        return null;
    }

    private string? SaveRhcsaCrontab(string table, string name, string owner)
    {
        if (CronErrors(table, name) is { } faults) return faults;
        machine.Put(SimMachine.CronSpool + owner, table.TrimEnd('\n') + "\n", owner, owner, "600");
        return null;
    }

    // ---- at ----------------------------------------------------------------------------------

    private Result At(List<string> args, string stdin, string user)
    {
        string? fromFile = null, stamp = null;
        var words = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "-f" && i + 1 < args.Count) fromFile = args[++i];
            else if (args[i] == "-t" && i + 1 < args.Count) stamp = args[++i];
            else if (args[i] == "-l") return Atq(user);
            else if (args[i] is "-d" or "-r") return Atrm(args[(i + 1)..], user);
            else if (args[i] == "-c")
            {
                var shown = new StringBuilder();
                foreach (var word in args[(i + 1)..])
                {
                    var job = machine.AtJobs().FirstOrDefault(j => $"{j.Id}" == word && (user == "root" || j.User == user));
                    if (job is null) return Fail($"Cannot find jobid {word}");
                    shown.Append($"#!/bin/sh\n# atrun uid={(job.User == "root" ? 0 : 1000)} gid={(job.User == "root" ? 0 : 1000)}\numask 22\nHOME={HomeOf(job.User)}; export HOME\nPATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin; export PATH\ncd {job.Folder.Replace(" ", "\\ ", StringComparison.Ordinal)} || {{\n\t echo 'Execution directory inaccessible' >&2\n\t exit 1\n}}\n{job.Commands}");
                }
                return new Result(shown.ToString());
            }
            else if (args[i] is "-m" or "-M" or "-v" or "-q") { if (args[i] == "-q") i++; }
            else if (args[i].StartsWith('-') && args[i].Length > 1) return Fail($"at: invalid option -- '{args[i].TrimStart('-')}'");
            else words.Add(args[i]);
        }
        if (!machine.MaySchedule(user, "at")) return Fail("You do not have permission to use at.");
        var (when, why) = stamp is not null ? Stamped(stamp) : AtTime(string.Join(' ', words), machine.Now);
        if (when is not { } due) return Fail(why);
        if (due < machine.Now.AddSeconds(-59)) return Fail("at: refusing to create job destined in the past");
        var commands = stdin;
        if (fromFile is not null)
        {
            var (content, unread) = Read(Full(fromFile), user);
            if (unread is not null) return Fail($"Cannot open input file {fromFile}: {unread}");
            commands = content ?? "";
        }
        else if (commands.Length == 0)
            return Fail("at: the commands come from a pipe here (echo \"COMMAND\" | at TIME), from -f FILE, or typed after \"at TIME\" and ended with Ctrl+D.");
        return new Result("", 0, "warning: commands will be executed using /bin/sh\n" + Queue(due, commands, user));
    }

    private string Queue(DateTime due, string commands, string user)
    {
        const string counter = "/var/lib/veyralab/at-number";
        var id = (int.TryParse(machine.Text(counter), out var last) ? last : 0) + 1;
        machine.Put(counter, id.ToString(CultureInfo.InvariantCulture));
        machine.Put(SimMachine.AtSpool + id, $"{user}\t{Cwd}\n{due:s}\n{commands.TrimEnd('\n')}\n", "root", "root", "600");
        var note = machine.IsUnitActive("atd.service") ? "" : "Can't open /run/atd.pid to signal atd. No atd running?\n";
        return $"job {id} at {due.ToString("ddd MMM ", CultureInfo.InvariantCulture)}{due.Day,2} {due.ToString("HH:mm:ss yyyy", CultureInfo.InvariantCulture)}\n" + note;
    }

    private static (DateTime?, string) Stamped(string stamp)
    {
        var digits = stamp.Split('.')[0];
        return DateTime.TryParseExact(digits, ["yyyyMMddHHmm", "yyMMddHHmm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? (at, "") : (null, "Garbled time");
    }

    /// <summary>"23:00", "4pm + 3 days", "midnight tomorrow", "now + 5 minutes", "10:00 2027-01-20".</summary>
    internal static (DateTime?, string) AtTime(string text, DateTime now)
    {
        text = text.Trim().ToLowerInvariant();
        const string garbled = "syntax error. Last token seen: \nGarbled time";
        if (text.Length == 0) return (null, "Garbled time");
        var offset = TimeSpan.Zero;
        var months = 0;
        var plus = Regex.Match(text, @"\s*\+\s*(\d{1,5})\s*(minutes?|mins?|hours?|days?|weeks?|months?|years?)\s*\z");
        if (plus.Success)
        {
            var n = int.Parse(plus.Groups[1].Value, CultureInfo.InvariantCulture);
            var unit = plus.Groups[2].Value;
            if (unit.StartsWith("min", StringComparison.Ordinal)) offset = TimeSpan.FromMinutes(n);
            else if (unit.StartsWith('h')) offset = TimeSpan.FromHours(n);
            else if (unit.StartsWith('d')) offset = TimeSpan.FromDays(n);
            else if (unit.StartsWith('w')) offset = TimeSpan.FromDays(7 * n);
            else months = unit.StartsWith('y') ? 12 * n : n;
            text = text[..plus.Index].Trim();
        }
        DateTime? day = null;
        var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
        var date = Regex.Match(text, @"\s*(today|tomorrow|\d{4}-\d{2}-\d{2}|(sun|mon|tue|wed|thu|fri|sat)[a-z]*|(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\s+\d{1,2}(\s+\d{4})?)\z");
        if (date.Success)
        {
            var word = date.Groups[1].Value;
            if (word == "today") day = now.Date;
            else if (word == "tomorrow") day = now.Date.AddDays(1);
            else if (char.IsAsciiDigit(word[0]))
            {
                if (!DateTime.TryParseExact(word, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact)) return (null, garbled);
                day = exact;
            }
            else if (date.Groups[3].Success)
            {
                var parts = word.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var month = Array.IndexOf(new[] { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" }, parts[0][..3]) + 1;
                var year = parts.Length > 2 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : now.Year;
                var number = int.Parse(parts[1], CultureInfo.InvariantCulture);
                if (number < 1 || number > DateTime.DaysInMonth(year, month)) return (null, garbled);
                day = new DateTime(year, month, number);
                if (parts.Length == 2 && day < now.Date) day = day.Value.AddYears(1);
            }
            else
            {
                var wanted = Array.IndexOf(new[] { "sun", "mon", "tue", "wed", "thu", "fri", "sat" }, word[..3]);
                var ahead = (wanted - (int)now.DayOfWeek + 7) % 7;
                day = now.Date.AddDays(ahead == 0 ? 7 : ahead);
            }
            text = text[..date.Index].Trim();
        }
        DateTime at;
        if (text is "now" or "") { if (text.Length == 0 && day is null) return (null, "Garbled time"); at = day is { } d ? d + (minute - minute.Date) : minute; }
        else
        {
            TimeSpan clock;
            if (text == "midnight") clock = TimeSpan.Zero;
            else if (text == "noon") clock = TimeSpan.FromHours(12);
            else if (text == "teatime") clock = TimeSpan.FromHours(16);
            else
            {
                var time = Regex.Match(text, @"\A(\d{1,2})(?::?(\d{2}))?\s*(am|pm)?\z");
                if (!time.Success) return (null, garbled);
                var hour = int.Parse(time.Groups[1].Value, CultureInfo.InvariantCulture);
                var minutes = time.Groups[2].Success ? int.Parse(time.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                var half = time.Groups[3].Value;
                if (half.Length > 0 && hour is < 1 or > 12 || hour > 23) return (null, $"Problem in hours specification. Last token seen: {text}\nGarbled time");
                if (minutes > 59) return (null, $"Problem in minutes specification. Last token seen: {text}\nGarbled time");
                if (half.Length > 0) hour = hour % 12 + (half == "pm" ? 12 : 0);
                clock = new TimeSpan(hour, minutes, 0);
            }
            at = (day ?? now.Date) + clock;
            if (day is null && at <= now) at = at.AddDays(1);
        }
        return (at.Add(offset).AddMonths(months), "");
    }

    private Result Atq(string user)
    {
        if (!machine.MaySchedule(user, "at")) return Fail("You do not have permission to use atq.");
        return new Result(Join(machine.AtJobs().Where(j => user == "root" || j.User == user)
            .Select(j => $"{j.Id}\t{j.At.ToString("ddd MMM ", CultureInfo.InvariantCulture)}{j.At.Day,2} {j.At.ToString("HH:mm:ss yyyy", CultureInfo.InvariantCulture)} a {j.User}")));
    }

    private Result Atrm(List<string> ids, string user)
    {
        if (!machine.MaySchedule(user, "at")) return Fail("You do not have permission to use atrm.");
        if (ids.Count == 0) return Fail("usage: atrm at_job_id ...");
        var errors = new StringBuilder();
        foreach (var id in ids)
        {
            var job = machine.AtJobs().FirstOrDefault(j => $"{j.Id}" == id && (user == "root" || j.User == user));
            if (job is null) errors.Append($"Cannot find jobid {id}\n");
            else machine.Files.Remove(SimMachine.AtSpool + job.Id);
        }
        return new Result("", errors.Length > 0 ? 1 : 0, errors.ToString());
    }
}
