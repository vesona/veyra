using System.Globalization;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>date, and the words for a moment that date -d, touch -d and find -newermt take.</summary>
public sealed partial class SimCommands
{
    private static readonly string[] MonthNames = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
    private static readonly string[] DayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    // The server's own clock at this local time.
    private DateTimeOffset Instant(DateTime local) => new(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), machine.Clock.LocalTimeZone.GetUtcOffset(local));

    private DateTime LocalTime(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, machine.Clock.LocalTimeZone).DateTime;

    /// <summary>
    /// A moment in words, as GNU date reads it: "2026-01-31 10:20", "yesterday", "2 days ago", "next friday 08:00", "@0".
    /// Null when the words make no sense.
    /// </summary>
    private DateTime? ReadTime(string words)
    {
        var text = words.Trim().ToLowerInvariant();
        if (Regex.Match(text, @"\A@(-?[0-9]{1,11})(\.[0-9]*)?\z", RegexOptions.CultureInvariant) is { Success: true } epoch)
            return LocalTime(DateTimeOffset.FromUnixTimeSeconds(long.Parse(epoch.Groups[1].Value, CultureInfo.InvariantCulture)));

        DateTime? day = null;
        TimeSpan? time = null, zone = null;
        (int Day, int Weeks)? weekday = null;
        var steps = new List<(string Unit, int Count)>();
        var at = 0;

        // Takes the next piece of the text when it looks like this.
        Match? Take(string pattern)
        {
            var match = Regex.Match(text[at..], @"\A(?:" + pattern + @")(?![a-z0-9])", RegexOptions.CultureInvariant);
            if (match.Success) at += match.Length;
            return match.Success ? match : null;
        }

        static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);
        bool SetDay(int year, int month, int date)
        {
            if (day is not null || year is < 1 or > 9999 || month is < 1 or > 12 || date < 1 || date > DateTime.DaysInMonth(year, month)) return false;
            day = new DateTime(year, month, date, 0, 0, 0, DateTimeKind.Unspecified);
            return true;
        }

        const string Month = "(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\\.?";
        const string Unit = "(sec|second|min|minute|hour|day|week|fortnight|month|year)s?";
        while (true)
        {
            while (at < text.Length && text[at] is ' ' or '\t' or ',') at++;
            if (at >= text.Length) break;
            if (Take(@"([0-9]{4})-([0-9]{1,2})-([0-9]{1,2})(?:t(?=[0-9]))?") is { } iso)
            {
                if (!SetDay(Number(iso.Groups[1]), Number(iso.Groups[2]), Number(iso.Groups[3]))) return null;
            }
            // The "t" between a date and a time is not the end of a word.
            else if (Regex.Match(text[at..], @"\A([0-9]{4})-([0-9]{1,2})-([0-9]{1,2})t(?=[0-9])", RegexOptions.CultureInvariant) is { Success: true } joined)
            {
                if (!SetDay(Number(joined.Groups[1]), Number(joined.Groups[2]), Number(joined.Groups[3]))) return null;
                at += joined.Length;
            }
            else if (Take(@"([0-9]{1,2}):([0-9]{2})(?::([0-9]{2})(?:\.[0-9]+)?)? ?(am|pm)?z?") is { } clock)
            {
                var (hour, minute, second) = (Number(clock.Groups[1]), Number(clock.Groups[2]), clock.Groups[3].Success ? Number(clock.Groups[3]) : 0);
                if (clock.Groups[4].Success)
                {
                    if (hour is < 1 or > 12) return null;
                    hour = hour % 12 + (clock.Groups[4].Value == "pm" ? 12 : 0);
                }
                if (time is not null || hour > 23 || minute > 59 || second > 59) return null;
                time = new TimeSpan(hour, minute, second);
                if (clock.Value.EndsWith('z')) zone = TimeSpan.Zero;
            }
            else if (Take("([0-9]{1,2}) ?(am|pm)") is { } round)
            {
                if (time is not null || Number(round.Groups[1]) is < 1 or > 12) return null;
                time = TimeSpan.FromHours(Number(round.Groups[1]) % 12 + (round.Groups[2].Value == "pm" ? 12 : 0));
            }
            else if (time is not null && zone is null && Take("([+-])([0-9]{2}):?([0-9]{2})") is { } offset)
                zone = new TimeSpan(Number(offset.Groups[2]), Number(offset.Groups[3]), 0) * (offset.Groups[1].Value == "-" ? -1 : 1);
            else if (Take("utc|gmt|z") is not null) zone = TimeSpan.Zero;
            else if (Take("([0-9]{1,2})/([0-9]{1,2})(?:/([0-9]{4}))?") is { } american)
            {
                if (!SetDay(american.Groups[3].Success ? Number(american.Groups[3]) : machine.Now.Year, Number(american.Groups[1]), Number(american.Groups[2]))) return null;
            }
            else if (Take($"{Month} ([0-9]{{1,2}})(?:,? ([0-9]{{4}}))?(?!:)") is { } named)
            {
                if (!SetDay(named.Groups[3].Success ? Number(named.Groups[3]) : machine.Now.Year, Array.IndexOf(MonthNames, named.Groups[1].Value) + 1, Number(named.Groups[2]))) return null;
            }
            else if (Take($"([0-9]{{1,2}})[ -]{Month}(?:[ -]([0-9]{{4}}))?(?!:)") is { } european)
            {
                if (!SetDay(european.Groups[3].Success ? Number(european.Groups[3]) : machine.Now.Year, Array.IndexOf(MonthNames, european.Groups[2].Value) + 1, Number(european.Groups[1]))) return null;
            }
            else if (Take($"([+-]?) ?([0-9]{{1,6}}) ?{Unit}( ago)?") is { } step)
                steps.Add((step.Groups[3].Value, Number(step.Groups[2]) * (step.Groups[1].Value == "-" ^ step.Groups[4].Success ? -1 : 1)));
            else if (Take($"(next|last|this) {Unit}") is { } near)
                steps.Add((near.Groups[2].Value, near.Groups[1].Value == "next" ? 1 : near.Groups[1].Value == "last" ? -1 : 0));
            else if (Take($"{Unit}( ago)?") is { } single) steps.Add((single.Groups[1].Value, single.Groups[2].Success ? -1 : 1));
            else if (Take("now|today") is not null) continue;
            else if (Take("yesterday") is not null) steps.Add(("day", -1));
            else if (Take("tomorrow") is not null) steps.Add(("day", 1));
            else if (Take("(next |last |this )?(sun|mon|tue|wed|thu|fri|sat)[a-z]*") is { } name)
            {
                if (weekday is not null) return null;
                weekday = (Array.IndexOf(DayNames, name.Groups[2].Value), name.Groups[1].Value == "next " ? 1 : name.Groups[1].Value == "last " ? -1 : 0);
            }
            else if (day is null && Take("([0-9]{4})([0-9]{2})([0-9]{2})") is { } packed)
            {
                if (!SetDay(Number(packed.Groups[1]), Number(packed.Groups[2]), Number(packed.Groups[3]))) return null;
            }
            else if (time is null && Take("([0-9]{2})([0-9]{2})") is { } four)
            {
                if (Number(four.Groups[1]) > 23 || Number(four.Groups[2]) > 59) return null;
                time = new TimeSpan(Number(four.Groups[1]), Number(four.Groups[2]), 0);
            }
            else return null;
        }

        // A day alone means its start. Words such as "tomorrow" keep the time it is now.
        var now = machine.Now;
        var found = day ?? now.Date;
        found += time ?? (day is not null || weekday is not null || text.Length == 0 ? TimeSpan.Zero : now.TimeOfDay);
        if (weekday is { } wanted && day is null)
        {
            var ahead = (wanted.Day - (int)found.DayOfWeek + 7) % 7;
            found = found.AddDays(ahead + 7 * (wanted.Weeks > 0 && ahead > 0 ? 0 : wanted.Weeks));
        }
        try
        {
            foreach (var (unit, count) in steps)
                found = unit switch
                {
                    "year" => Months(found, count * 12),
                    "month" => Months(found, count),
                    "fortnight" => found.AddDays(count * 14.0),
                    "week" => found.AddDays(count * 7.0),
                    "day" => found.AddDays(count),
                    "hour" => found.AddHours(count),
                    "min" or "minute" => found.AddMinutes(count),
                    _ => found.AddSeconds(count),
                };
            return zone is { } given ? LocalTime(new DateTimeOffset(found, given)) : found;
        }
        catch (ArgumentOutOfRangeException)
        {
            // Past the last year there is.
            return null;
        }

        // A month on from 31 January is 31 February, which is 3 March.
        static DateTime Months(DateTime from, int count) =>
            new DateTime(from.Year, from.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(count).AddDays(from.Day - 1) + from.TimeOfDay;
    }

    private Result Date(List<string> args, string user)
    {
        const string Longs = "date=d reference=r set=s utc=u universal=u rfc-email=R";
        // -I and --iso-8601 may have their value joined on, and do without.
        string? iso = null;
        var rest = new List<string>();
        foreach (var word in args)
        {
            if (Regex.Match(word, @"\A(?:-I|--iso-8601=?)(date|hours|minutes|seconds|ns)?\z", RegexOptions.CultureInvariant) is { Success: true } asked)
                iso = asked.Groups[1].Success ? asked.Groups[1].Value : "date";
            else rest.Add(word);
        }
        var options = new GivenOptions();
        if (ReadOptions("date", rest, "uR", "drs", Longs, options) is { } wrong) return wrong;
        var format = options.Operands.Find(o => o.StartsWith('+'));
        if (options.Operands.Count > 1) return Fail($"date: extra operand ‘{options.Operands[1]}’\nTry 'date --help' for more information.");
        if (options.Operands.Count == 1 && format is null) return Fail($"date: invalid date ‘{options.Operands[0]}’");

        var shown = machine.Now;
        if (options.Of('r') is { } file)
        {
            if (!machine.Files.TryGetValue(Follow(Full(file)), out var there)) return Fail($"date: {file}: No such file or directory");
            shown = there.Modified;
        }
        if ((options.Of('s') ?? options.Of('d')) is { } words)
        {
            if (ReadTime(words) is not { } read) return Fail($"date: invalid date ‘{words}’");
            shown = read;
        }
        var utc = options.Has('u');
        var pattern = format?[1..] ?? (options.Has('R') ? "%a, %d %b %Y %H:%M:%S %z" : iso switch
        {
            null => "%a %b %e %T %Z %Y",
            "date" => "%F",
            "hours" => "%FT%H%:z",
            "minutes" => "%FT%H:%M%:z",
            "ns" => "%FT%T,%N%:z",
            _ => "%FT%T%:z",
        });
        var error = "";
        if (options.Has('s'))
        {
            if (user != "root" || !machine.IsRhcsa) error = "date: cannot set date: Operation not permitted\n";
            else machine.SetClock(shown);
        }
        return new Result(TimeText(pattern, Instant(shown), utc) + "\n", error.Length > 0 ? 1 : 0, error);
    }
}
