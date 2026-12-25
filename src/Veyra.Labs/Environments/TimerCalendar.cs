namespace Veyra.Labs.Environments;

/// <summary>
/// When a systemd OnCalendar= expression runs, so that a timer is judged by its times and not by how they are spelled.
/// Time zones are not converted: a schedule that runs once a day does so in any zone.
/// </summary>
internal static class TimerCalendar
{
    /// <summary>
    /// The days of the week (Monday first) an expression can run on, whether it runs on every date that falls on them,
    /// and the seconds after midnight it runs at.
    /// </summary>
    internal sealed record Schedule(bool[] Days, bool EveryDate, HashSet<int> Times);

    private static readonly string[] Weekdays = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];

    /// <summary>What the expression means, or null when systemd would not understand it.</summary>
    internal static Schedule? Parse(string expression)
    {
        var words = expression.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count == 0) return null;
        var (weekday, date, time) = words[0].ToLowerInvariant() switch
        {
            "minutely" => ("", "*-*-*", "*:*:00"),
            "hourly" => ("", "*-*-*", "*:00:00"),
            "daily" => ("", "*-*-*", "00:00:00"),
            "weekly" => ("Mon", "*-*-*", "00:00:00"),
            "monthly" => ("", "*-*-01", "00:00:00"),
            "quarterly" => ("", "*-01,04,07,10-01", "00:00:00"),
            "semiannually" => ("", "*-01,07-01", "00:00:00"),
            "yearly" or "annually" => ("", "*-01-01", "00:00:00"),
            _ => ((string?)null, "*-*-*", "00:00:00"),
        };
        var used = 1;
        if (weekday is null)
        {
            (weekday, used) = ("", 0);
            if (char.IsAsciiLetter(words[0][0]) && Day(words[0].Split(',', '.', '-')[0]) >= 0) weekday = words[used++];
            if (used < words.Count && !words[used].Contains(':') && (words[used].Contains('-') || words[used].Contains('~'))) date = words[used++];
            if (used < words.Count && words[used].Contains(':')) time = words[used++];
            if (used == 0) return null;
        }
        // Only a time zone may follow.
        if (words.Count - used > 1 || words.Count > used && !char.IsAsciiLetter(words[used][0])) return null;

        var days = Days(weekday);
        var parts = date.Split('-', '~');
        if (parts.Length == 2) parts = ["*", .. parts];
        var clock = time.Split(':');
        if (days is null || parts.Length != 3 || clock.Length is < 2 or > 3) return null;
        var (months, dates) = (Values(parts[1], 1, 12), Values(parts[2], 1, 31));
        var (hours, minutes, seconds) = (Values(clock[0], 0, 23), Values(clock[1], 0, 59), Values(clock.Length == 3 ? clock[2] : "0", 0, 59));
        if (months is null || dates is null || hours is null || minutes is null || seconds is null) return null;
        var everyDate = parts[0] == "*" && months.Count == 12 && dates.Count == 31 && !date.Contains('~');
        var times = (from h in hours from m in minutes from s in seconds select h * 3600 + m * 60 + s).ToHashSet();
        return new(days, everyDate, times);
    }

    /// <summary>"Mon", "monday" and so on, as 0 to 6, or -1.</summary>
    private static int Day(string name) => Array.FindIndex(Weekdays, d => name.Equals(d, StringComparison.OrdinalIgnoreCase)
        || name.Equals(d[..3], StringComparison.OrdinalIgnoreCase));

    private static bool[]? Days(string list)
    {
        var days = new bool[7];
        if (list.Length == 0) Array.Fill(days, true);
        foreach (var part in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split(["..", "-"], StringSplitOptions.None);
            int from = Day(ends[0]), to = Day(ends[^1]);
            if (ends.Length > 2 || from < 0 || to < from) return null;
            for (var day = from; day <= to; day++) days[day] = true;
        }
        return days;
    }

    /// <summary>One field, such as *, 5, 1..5, 0/15 or a list of them.</summary>
    private static HashSet<int>? Values(string field, int low, int high)
    {
        var values = new HashSet<int>();
        foreach (var part in field.Split(','))
        {
            var step = part.Split('/');
            var ends = step[0].Split("..");
            var (from, to, by) = (low, high, 1);
            if (step.Length > 2 || ends.Length > 2 || step.Length == 2 && (!int.TryParse(step[1], out by) || by < 1)) return null;
            if (step[0] != "*")
            {
                if (!int.TryParse(ends[0], out from) || from < low || from > high) return null;
                // "5" is that one value; "5/10" goes on from it to the end.
                to = step.Length == 2 ? high : from;
                if (ends.Length == 2 && (!int.TryParse(ends[1], out to) || to < from || to > high)) return null;
            }
            for (var value = from; value <= to; value += by) values.Add(value);
        }
        return values;
    }

    /// <summary>The settings of a timer unit as systemd reads them: an empty On...= line forgets the ones before it.</summary>
    internal static List<(string Key, string Value)> Settings(string unit)
    {
        var settings = new List<(string Key, string Value)>();
        foreach (var line in unit.Split('\n').Select(l => l.Trim()).Where(l => !l.StartsWith('#') && l.Contains('=')))
        {
            var at = line.IndexOf('=');
            var (key, value) = (line[..at].Trim(), line[(at + 1)..].Trim());
            if (value.Length == 0 && key.StartsWith("On", StringComparison.Ordinal) && key != "OnFailure") settings.RemoveAll(s => s.Key.StartsWith("On", StringComparison.Ordinal));
            else settings.Add((key, value));
        }
        return settings;
    }

    internal static List<Schedule> Schedules(List<(string Key, string Value)> settings) =>
        [.. settings.Where(s => s.Key == "OnCalendar").Select(s => Parse(s.Value)).OfType<Schedule>()];

    /// <summary>Every time it runs on a weekday, leaving out expressions that only name some dates.</summary>
    internal static HashSet<int> On(List<Schedule> schedules, int day) =>
        [.. schedules.Where(s => s.EveryDate && s.Days[day]).SelectMany(s => s.Times)];
}
