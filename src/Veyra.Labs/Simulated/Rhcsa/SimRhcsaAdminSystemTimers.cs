using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>A systemd calendar expression, with its dates, so that the next time it comes due can be worked out.</summary>
internal sealed partial class CalendarSpec
{
    private bool[] _days = [true, true, true, true, true, true, true]; // Monday first
    private HashSet<int>? _years;
    private HashSet<int> _months = [], _dates = [], _hours = [], _minutes = [], _seconds = [];

    public string Normal { get; private set; } = "";

    public static CalendarSpec? Parse(string text)
    {
        var words = text.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count == 0) return null;
        var shorthand = words.Count == 1 ? words[0].ToLowerInvariant() switch
        {
            "minutely" => "*-*-* *:*:00", "hourly" => "*-*-* *:00:00", "daily" => "*-*-* 00:00:00", "weekly" => "Mon *-*-* 00:00:00",
            "monthly" => "*-*-01 00:00:00", "quarterly" => "*-01,04,07,10-01 00:00:00", "semiannually" => "*-01,07-01 00:00:00",
            "yearly" or "annually" => "*-01-01 00:00:00", _ => null,
        } : null;
        if (shorthand is not null) words = [.. shorthand.Split(' ')];
        var zone = "";
        if (words.Count > 1 && (words[^1] is "UTC" || words[^1].Contains('/') && !words[^1].Contains(':') && char.IsAsciiLetterUpper(words[^1][0]))) { zone = " " + words[^1]; words.RemoveAt(words.Count - 1); }
        var spec = new CalendarSpec();
        var (weekday, date, time) = ("", "*-*-*", "00:00:00");
        var at = 0;
        if (at < words.Count && char.IsAsciiLetter(words[at][0])) weekday = words[at++];
        var given = at > 0;
        if (at < words.Count && !words[at].Contains(':') && words[at].Contains('-')) { date = words[at++]; given = true; }
        if (at < words.Count && words[at].Contains(':')) { time = words[at++]; given = true; }
        if (!given || at != words.Count) return null;

        var shownDays = "";
        if (weekday.Length > 0)
        {
            spec._days = new bool[7];
            foreach (var part in weekday.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var ends = part.Split(["..", "-"], StringSplitOptions.None);
                int from = Day(ends[0]), to = Day(ends[^1]);
                if (ends.Length > 2 || from < 0 || to < from) return null;
                for (var d = from; d <= to; d++) spec._days[d] = true;
            }
            var on = Enumerable.Range(0, 7).Where(d => spec._days[d]).ToList();
            var names = new[] { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
            shownDays = (on.Count > 2 && on[^1] - on[0] == on.Count - 1 ? $"{names[on[0]]}..{names[on[^1]]}" : string.Join(',', on.Select(d => names[d]))) + " ";
        }
        var dates = date.Split('-');
        if (dates.Length == 2) dates = ["*", .. dates];
        var clock = time.Split(':');
        if (dates.Length != 3 || clock.Length is < 2 or > 3) return null;
        if (clock.Length == 2) clock = [.. clock, "00"];
        if (dates[0] != "*") { if (Values(dates[0], 1970, 2199) is not { } years) return null; spec._years = years; }
        if (Values(dates[1], 1, 12) is not { } months || Values(dates[2], 1, 31) is not { } monthDays
            || Values(clock[0], 0, 23) is not { } hours || Values(clock[1], 0, 59) is not { } minutes || Values(clock[2], 0, 59) is not { } seconds) return null;
        (spec._months, spec._dates, spec._hours, spec._minutes, spec._seconds) = (months, monthDays, hours, minutes, seconds);
        static string Pad(string field) => Digits().Replace(field, m => m.Value.Length == 1 && (m.Index == 0 || field[m.Index - 1] != '/') ? "0" + m.Value : m.Value);
        spec.Normal = $"{shownDays}{dates[0]}-{Pad(dates[1])}-{Pad(dates[2])} {Pad(clock[0])}:{Pad(clock[1])}:{Pad(clock[2])}{zone}";
        return spec;
    }

    private static int Day(string name) => Array.FindIndex(["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"],
        d => name.Equals(d, StringComparison.OrdinalIgnoreCase) || name.Equals(d[..3], StringComparison.OrdinalIgnoreCase));

    private static HashSet<int>? Values(string field, int low, int high)
    {
        var values = new HashSet<int>();
        foreach (var part in field.Split(','))
        {
            var step = part.Split('/');
            var ends = step[0].Split("..");
            var (from, to, by) = (low, high, 1);
            if (step.Length > 2 || ends.Length > 2 || step.Length == 2 && (!int.TryParse(step[1], NumberStyles.None, CultureInfo.InvariantCulture, out by) || by < 1)) return null;
            if (step[0] != "*")
            {
                if (!int.TryParse(ends[0], NumberStyles.None, CultureInfo.InvariantCulture, out from) || from < low || from > high) return null;
                to = step.Length == 2 ? high : from;
                if (ends.Length == 2 && (!int.TryParse(ends[1], NumberStyles.None, CultureInfo.InvariantCulture, out to) || to < from || to > high)) return null;
            }
            for (var value = from; value <= to; value += by) values.Add(value);
        }
        return values;
    }

    public bool OnDate(DateTime day) => _days[((int)day.DayOfWeek + 6) % 7] && (_years?.Contains(day.Year) ?? true) && _months.Contains(day.Month) && _dates.Contains(day.Day);

    public bool InMinute(DateTime minute) => OnDate(minute) && _hours.Contains(minute.Hour) && _minutes.Contains(minute.Minute);

    /// <summary>Every time of day it runs at, in seconds after midnight.</summary>
    public IEnumerable<int> TimesOfDay() => from h in _hours.Order() from m in _minutes.Order() from s in _seconds.Order() select h * 3600 + m * 60 + s;

    public bool EveryDay => _days.All(d => d) && _years is null && _months.Count == 12 && _dates.Count == 31;

    public DateTime? Next(DateTime after)
    {
        var times = TimesOfDay().ToList();
        for (var i = 0; i < 1500; i++)
        {
            var day = after.Date.AddDays(i);
            if (!OnDate(day)) continue;
            foreach (var time in times)
                if (day.AddSeconds(time) > after) return day.AddSeconds(time);
        }
        return null;
    }

    [GeneratedRegex(@"\d+")] private static partial Regex Digits();
}

public sealed partial class SimMachine
{
    private const string TimerState = "/run/veyra/timer/";
    private const string Stamps = "/var/lib/systemd/timers/stamp-";

    internal List<(string Key, string Value)> TimerLinesOf(string unit)
    {
        var text = new StringBuilder(UnitFileOf(unit) is { } path ? Text(path) : "");
        foreach (var drop in Files.Keys.Where(f => f.StartsWith(UnitFolder + unit + ".d/", StringComparison.Ordinal) && f.EndsWith(".conf", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            text.Append('\n').Append(Text(drop));
        // Only what stands under [Timer] sets a timer.
        var inTimer = false;
        return TimerCalendar.Settings(string.Join('\n', text.ToString().Split('\n').Where(l =>
        {
            if (l.TrimStart().StartsWith('[')) inTimer = l.Trim() == "[Timer]";
            return inTimer;
        })));
    }

    internal static TimeSpan? Span(string text)
    {
        var total = TimeSpan.Zero;
        var matches = Regex.Matches(text.Trim(), @"\G\s*(\d{1,6})\s*(ms|seconds?|sec|s|minutes?|min|months?|M|m|hours?|hr|h|days?|d|weeks?|w|years?|y)?");
        var used = 0;
        foreach (Match match in matches)
        {
            var n = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            total += match.Groups[2].Value switch
            {
                "ms" => TimeSpan.FromMilliseconds(n), "m" or "min" or "minute" or "minutes" => TimeSpan.FromMinutes(n),
                "h" or "hr" or "hour" or "hours" => TimeSpan.FromHours(n), "d" or "day" or "days" => TimeSpan.FromDays(n),
                "w" or "week" or "weeks" => TimeSpan.FromDays(7 * n), "M" or "month" or "months" => TimeSpan.FromDays(30.4375 * n),
                "y" or "year" or "years" => TimeSpan.FromDays(365.25 * n), _ => TimeSpan.FromSeconds(n),
            };
            used += match.Length;
        }
        return matches.Count > 0 && used == text.Trim().Length ? total : null;
    }

    internal string TimerTarget(string timer) => UnitSettingsOf(timer).GetValueOrDefault("Unit") is { Length: > 0 } named ? named : timer[..^6] + ".service";

    internal (List<CalendarSpec> Calendar, Dictionary<string, TimeSpan> Monotonic, List<string> Bad) Triggers(string timer)
    {
        var calendar = new List<CalendarSpec>();
        var monotonic = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        var bad = new List<string>();
        foreach (var (key, value) in TimerLinesOf(timer))
            if (key == "OnCalendar") { if (CalendarSpec.Parse(value) is { } spec) calendar.Add(spec); else bad.Add(value); }
            else if (key is "OnBootSec" or "OnStartupSec" or "OnActiveSec" or "OnUnitActiveSec" or "OnUnitInactiveSec")
            {
                if (Span(value) is { } span) monotonic[key] = span;
                else bad.Add(value);
            }
        return (calendar, monotonic, bad);
    }

    private string? StartingTimer(string timer)
    {
        if (UnitFileOf(timer) is null) return null;
        var (calendar, monotonic, bad) = Triggers(timer);
        foreach (var value in bad) Note("systemd[1]", $"{timer}: Failed to parse calendar specification, ignoring: {value}", 4, timer);
        if (calendar.Count == 0 && monotonic.Count == 0)
        {
            Note("systemd[1]", $"{timer}: Timer unit lacks value setting. Refusing.", 3, timer);
            return $"Failed to start {timer}: Unit {timer} has a bad unit file setting.\nSee system logs and 'systemctl status {timer}' for details.";
        }
        var target = TimerTarget(timer);
        return UnitFileOf(target) is null ? $"Failed to start {timer}: Unit {target} not found." : null;
    }

    private void StartedTimer(string timer) => Put(TimerState + timer, Now.ToString("s", CultureInfo.InvariantCulture) + "\n\n");

    private (DateTime Activated, DateTime? Last) TimerTimes(string timer)
    {
        var lines = Text(TimerState + timer).Split('\n');
        DateTime? Read(int i) => i < lines.Length && DateTime.TryParse(lines[i], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
        return (Read(0) ?? Now, Read(1));
    }

    private IEnumerable<string> ActiveTimers() => UnitNamesOnDisk().Where(u => u.EndsWith(".timer", StringComparison.Ordinal) && IsUnitActive(u)).ToList();

    internal DateTime? NextElapse(string timer, DateTime after)
    {
        var (calendar, monotonic, _) = Triggers(timer);
        var (activated, last) = TimerTimes(timer);
        var boot = ReadTime(BootTimeFile, activated);
        var due = calendar.Select(c => c.Next(after)).OfType<DateTime>().ToList();
        foreach (var (key, span) in monotonic)
        {
            var at = key switch
            {
                "OnBootSec" or "OnStartupSec" => boot + span,
                "OnActiveSec" => activated + span,
                _ => last is { } ran ? ran + span : (DateTime?)null,
            };
            if (at is not { } when) continue;
            if (key == "OnUnitActiveSec" || key == "OnUnitInactiveSec") due.Add(when > after ? when : after);
            else if (last is null || last < when) due.Add(when > after ? when : after);
        }
        return due.Count == 0 ? null : due.Min();
    }

    private void RunTimers(DateTime minute)
    {
        foreach (var timer in ActiveTimers())
        {
            var (activated, last) = TimerTimes(timer);
            var end = minute.AddSeconds(59);
            if (end < activated || last is { } done && done >= minute) continue;
            var (calendar, spans, _) = Triggers(timer);
            var due = calendar.Any(c => c.InMinute(minute)) && minute >= activated.AddSeconds(-activated.Second)
                || spans.Count > 0 && calendar.Count == 0 && NextElapse(timer, last ?? activated.AddSeconds(-1)) is { } at && at <= end;
            if (due) Fire(timer, minute);
        }
    }

    private void Fire(string timer, DateTime at)
    {
        var target = TimerTarget(timer);
        var (activated, _) = TimerTimes(timer);
        var stamp = at.ToString("s", CultureInfo.InvariantCulture);
        Put(TimerState + timer, $"{activated:s}\n{stamp}\n");
        if (UnitSettingsOf(timer).GetValueOrDefault("Persistent") is "true" or "yes" or "1") Put(Stamps + timer, stamp);
        if (IsUnitActive(target)) return;
        var described = UnitSettingsOf(target).GetValueOrDefault("Description") ?? target;
        Note("systemd[1]", $"Starting {target} - {described}...", 6, target);
        if (StartUnit(target) is null) SettleOneshots();
    }

    // A Persistent= timer that missed a run while the machine was down catches up once.
    private void CatchUpTimers()
    {
        foreach (var timer in ActiveTimers())
        {
            if (UnitSettingsOf(timer).GetValueOrDefault("Persistent") is not ("true" or "yes" or "1")) continue;
            var stamp = ReadTime(Stamps + timer, DateTime.MaxValue);
            if (stamp != DateTime.MaxValue && Triggers(timer).Calendar.Any(c => c.Next(stamp) is { } missed && missed <= Now)) Fire(timer, Now);
        }
    }
}

public sealed partial class SimCommands
{
    private static string Left(TimeSpan span) => span.TotalSeconds < 60 ? $"{Math.Max(0, (int)span.TotalSeconds)}s"
        : span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes}min" : span.TotalHours < 24 ? $"{(int)span.TotalHours}h" : $"{(int)span.TotalDays} days";

    private string SystemdTime(DateTime at) => at.ToString("ddd yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + ZoneLabel();

    // "systemctl edit": a drop-in beside the unit, written in nano as systemd does where it is installed.
    private Result EditUnit(List<string> names, List<string> args, string user)
    {
        if (names is not [var name]) return Fail("Too few arguments.");
        if (args.Any(a => a is "--full" or "--force" or "--user")) return Fail("systemctl edit: the practice server makes drop-ins only, without options.");
        if (user != "root") return Fail($"Failed to edit {name}: Interactive authentication required.");
        if (machine.UnitFileOf(name) is not { } unit) return Fail($"No files found for {name}.");
        if (!Interactive) return Fail("systemctl edit: standard output is not a terminal.");
        const string Start = "### Anything between here and the comment below will become the contents of the drop-in file\n\n";
        const string End = "\n\n### Edits below this comment will be discarded\n";
        var path = $"{SimMachine.UnitFolder}{name}.d/override.conf";
        var had = machine.Files.GetValueOrDefault(path)?.Content.TrimEnd('\n') ?? "";
        var below = $"\n\n### {unit}\n" + string.Concat(machine.Files[unit].Content.TrimEnd('\n').Split('\n').Select(l => $"# {l}\n"));
        PendingEdit = new(path, $"### Editing {path}\n{Start}{had}{End}{below}", text =>
        {
            var from = text.IndexOf(Start, StringComparison.Ordinal);
            var kept = from < 0 ? text : text[(from + Start.Length)..];
            var to = kept.IndexOf("### Edits below this comment", StringComparison.Ordinal);
            if (to >= 0) kept = kept[..to];
            if (kept.Trim().Length == 0) return $"Editing \"{path}\" canceled: temporary file is empty.";
            machine.Put(path, kept.Trim('\n') + "\n");
            machine.ReloadUnits();
            return null;
        }) { Nano = true };
        return new Result("");
    }

    /// <summary>The parts of systemctl about timers. Null leaves the line to the ordinary systemctl.</summary>
    private Result? SystemdExtras(List<string> args, string user)
    {
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (words.Count == 0) return null;
        var names = words.Skip(1).Select(n => n.Contains('.') ? n : n + ".service").ToList();
        if (words[0] == "edit") return EditUnit(names, args, user);
        if (words[0] == "list-timers")
        {
            var all = args.Contains("--all");
            var rows = machine.UnitNamesOnDisk().Where(u => u.EndsWith(".timer", StringComparison.Ordinal) && (all || machine.IsUnitActive(u)))
                .Select(u => (Unit: u, Next: machine.IsUnitActive(u) ? machine.NextElapse(u, machine.Now) : null,
                    Last: machine.Files.TryGetValue("/run/veyra/timer/" + u, out var state) && state.Content.Split('\n') is [_, var ran, ..] && DateTime.TryParse(ran, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? (DateTime?)at : null))
                .OrderBy(r => r.Next ?? DateTime.MaxValue).ToList();
            var text = new StringBuilder($"{"NEXT",-32} {"LEFT",8} {"LAST",-32} {"PASSED",8} {"UNIT",-24} ACTIVATES\n");
            foreach (var (unit, next, last) in rows)
                text.Append($"{(next is { } n ? SystemdTime(n) : "-"),-32} {(next is { } m ? Left(m - machine.Now) : "-"),8} {(last is { } l ? SystemdTime(l) : "-"),-32} {(last is { } p ? Left(machine.Now - p) : "-"),8} {unit,-24} {machine.TimerTarget(unit)}\n");
            text.Append($"\n{rows.Count} timers listed.\n" + (all ? "" : "Pass --all to see loaded but inactive timers, too.\n"));
            return new Result(text.ToString());
        }
        if (words[0] == "status" && names.Count == 1 && names[0].EndsWith(".timer", StringComparison.Ordinal))
        {
            var name = names[0];
            if (machine.UnitFileOf(name) is not { } path) return null;
            var on = machine.IsUnitActive(name);
            var next = on ? machine.NextElapse(name, machine.Now) : null;
            var text = $"{(on ? "●" : "○")} {name} - {machine.UnitSettingsOf(name).GetValueOrDefault("Description") ?? name}\n"
                + $"     Loaded: loaded ({path}; {(machine.IsUnitEnabled(name) ? "enabled" : "disabled")}; preset: disabled)\n"
                + $"     Active: {(on ? "active (waiting)" : "inactive (dead)")}\n"
                + (on ? $"    Trigger: {(next is { } n ? $"{SystemdTime(n)}; {Left(n - machine.Now)} left" : "n/a")}\n" : "")
                + $"   Triggers: ● {machine.TimerTarget(name)}\n";
            return new Result(text, on ? 0 : 3);
        }
        // A unit with no [Install] section cannot be enabled, whatever systemctl is asked.
        if (words[0] == "enable" && user == "root" && names.Count > 0 && names.All(n => machine.UnitFileOf(n) is { } path
            && path.StartsWith(SimMachine.UnitFolder, StringComparison.Ordinal) && !machine.Text(path).Contains("[Install]", StringComparison.Ordinal)))
        {
            var errors = new StringBuilder("The unit files have no installation config (WantedBy=, RequiredBy=, UpheldBy=,\nAlso=, Alias= settings in the [Install] section, and DefaultInstance= for\ntemplate units). This means they are not meant to be enabled or disabled using systemctl.\n");
            var code = 0;
            if (args.Contains("--now"))
                foreach (var name in names)
                    if (machine.StartUnit(name) is { } why) { errors.Append(why + "\n"); code = 1; }
            return new Result("", code, errors.ToString());
        }
        return null;
    }

    // A process id stands for the unit the process runs in: its service, or the session it was started from.
    private Result RhcsaStatusOfProcess(int pid, string user)
    {
        if (machine.Procs().FirstOrDefault(p => p.Pid == pid) is not { } process)
            return Fail($"PID {pid} doesn't exist or is already gone.");
        if (process.Unit.Length > 0) return RhcsaSystemctl(["status", process.Unit], user);
        var (scope, title) = pid == 1 ? ("init.scope", "System and Service Manager") : ("session-1.scope", $"Session 1 of User {process.User}");
        return new Result($"● {scope} - {title}\n     Loaded: loaded{(pid == 1 ? "" : $" (/run/systemd/transient/{scope}; transient)")}\n  Transient: yes\n     Active: active (running)\n"
            + $"     CGroup: /{scope}\n             └─{pid} {process.Args}\n");
    }

    // The unit file or setting file as systemd puts it together: the main file, then each drop-in.
    private Result CatConfig(List<string> names)
    {
        string[] places = ["/etc/", "/run/", "/usr/local/lib/", "/usr/lib/"];
        var said = new List<string>();
        foreach (var name in names)
        {
            var relative = places.FirstOrDefault(p => name.StartsWith(p, StringComparison.Ordinal)) is { } place ? name[place.Length..] : name;
            var main = name.StartsWith('/') ? name : places.Select(p => p + relative).FirstOrDefault(machine.Files.ContainsKey);
            if (main is not null && machine.Files.ContainsKey(main)) said.Add($"# {main}\n{machine.Text(main)}");
            var dropIns = places.SelectMany(p => machine.Files.Keys.Where(f => f.StartsWith($"{p}{relative}.d/", StringComparison.Ordinal) && f.EndsWith(".conf", StringComparison.Ordinal)))
                .GroupBy(f => f[(f.LastIndexOf('/') + 1)..], StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.First());
            said.AddRange(dropIns.Select(f => $"# {f}\n{machine.Text(f)}"));
        }
        return new Result(string.Join('\n', said.Select(s => s.EndsWith('\n') ? s : s + "\n")));
    }

    private Result Analyze(List<string> args)
    {
        if (args.Where(a => a != "--no-pager").ToList() is ["cat-config", _, ..] asked) return CatConfig([.. asked.Skip(1)]);
        if (args is not ["calendar", _, ..]) return Fail("systemd-analyze: the simulated server only has \"systemd-analyze calendar\" and \"cat-config\".");
        var iterations = 1;
        var given = new List<string>();
        for (var i = 1; i < args.Count; i++)
            if (args[i].StartsWith("--iterations=", StringComparison.Ordinal)) int.TryParse(args[i][13..], out iterations);
            else if (args[i] == "--iterations" && i + 1 < args.Count) int.TryParse(args[++i], out iterations);
            else given.Add(args[i]);
        var text = new StringBuilder();
        foreach (var expression in given)
        {
            if (CalendarSpec.Parse(expression) is not { } spec) return Fail($"Failed to parse calendar specification '{expression}': Invalid argument");
            if (text.Length > 0) text.Append('\n');
            if (spec.Normal != expression) text.Append($"  Original form: {expression}\n");
            text.Append($"Normalized form: {spec.Normal}\n");
            var after = machine.Now;
            for (var n = 0; n < Math.Clamp(iterations, 1, 20); n++)
            {
                if (spec.Next(after) is not { } next) break;
                text.Append(n == 0 ? $"    Next elapse: {SystemdTime(next)}\n" : $"   {$"Iteration #{n + 1}",12}: {SystemdTime(next)}\n");
                text.Append($"       From now: {Left(next - machine.Now)} left\n");
                after = next;
            }
        }
        return new Result(text.ToString());
    }
}
