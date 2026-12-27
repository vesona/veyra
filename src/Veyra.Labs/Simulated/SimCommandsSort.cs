using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>sort and uniq.</summary>
public sealed partial class SimCommands
{
    private sealed record SortKey(int First, int Last, bool Numeric, bool Human, bool Fold, bool Reverse, bool Blanks,
        int From = 1, int To = 0);

    private Result Sort(List<string> args, string stdin, string user)
    {
        bool reverse = false, numeric = false, unique = false, fold = false, human = false, blanks = false, stable = false;
        string? separator = null;
        var keys = new List<string>();
        var files = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] != '-') { files.Add(a); continue; }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                switch (a)
                {
                    case "--reverse": reverse = true; continue;
                    case "--unique": unique = true; continue;
                    case "--numeric-sort": numeric = true; continue;
                    case "--human-numeric-sort": human = true; continue;
                    case "--ignore-case": fold = true; continue;
                }
                if (a.StartsWith("--key=", StringComparison.Ordinal)) { keys.Add(a[6..]); continue; }
                if (a.StartsWith("--field-separator=", StringComparison.Ordinal)) { separator = a[18..]; continue; }
                return Fail($"sort: unrecognized option '{a}'\nTry 'sort --help' for more information.", 2);
            }
            for (var j = 1; j < a.Length; j++)
            {
                if (a[j] == 'r') reverse = true;
                else if (a[j] == 'n') numeric = true;
                else if (a[j] == 'u') unique = true;
                else if (a[j] == 'f') fold = true;
                else if (a[j] == 'h') human = true;
                else if (a[j] == 'b') blanks = true;
                else if (a[j] == 's') stable = true;
                else if (a[j] is 't' or 'k')
                {
                    var value = j + 1 < a.Length ? a[(j + 1)..] : i + 1 < args.Count ? args[++i] : null;
                    if (value is null) return Fail($"sort: option requires an argument -- '{a[j]}'\nTry 'sort --help' for more information.", 2);
                    if (a[j] == 't') separator = value; else keys.Add(value);
                    break;
                }
                else return BadOption("sort", a[j], 2);
            }
        }
        if (separator is { Length: > 1 } && separator != "\\0") return Fail($"sort: multi-character tab ‘{separator}’", 2);
        var parsed = new List<SortKey>();
        foreach (var key in keys)
        {
            var match = Regex.Match(key, @"\A(\d+)(?:\.(\d+))?([bfhnr]*)(?:,(\d+)(?:\.(\d+))?([bfhnr]*))?\z");
            if (!match.Success) return Fail($"sort: invalid number at field start: invalid count at start of ‘{key}’", 2);
            static int FieldNumber(string digits) => int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
            var first = FieldNumber(match.Groups[1].Value);
            if (first < 1) return Fail($"sort: field number is zero: invalid field specification ‘{key}’", 2);
            var last = match.Groups[4].Success ? FieldNumber(match.Groups[4].Value) : int.MaxValue;
            var from = match.Groups[2].Success ? FieldNumber(match.Groups[2].Value) : 1;
            var to = match.Groups[5].Success ? FieldNumber(match.Groups[5].Value) : 0;
            if (from < 1) return Fail($"sort: character offset is zero: invalid field specification ‘{key}’", 2);
            var modifiers = match.Groups[3].Value + match.Groups[6].Value;
            // A key with modifiers of its own ignores the global ones, as GNU sort does.
            parsed.Add(modifiers.Length == 0
                ? new SortKey(first - 1, last, numeric, human, fold, reverse, blanks)
                : new SortKey(first - 1, last, modifiers.Contains('n'), modifiers.Contains('h'), modifiers.Contains('f'), modifiers.Contains('r'), modifiers.Contains('b')));
            parsed[^1] = parsed[^1] with { From = from, To = to };
        }
        var source = Input(files, stdin, user, n => $"sort: cannot read: {n}", 2);
        if (source.Code != 0) return source with { Output = "" };

        string Field(string line, SortKey key)
        {
            var fields = separator is null ? Regex.Matches(line, @"\s*\S+").Select(m => m.Value).ToArray() : line.Split(separator);
            // Where each field begins in the line, so that a key can start or end part way into one.
            var starts = new int[fields.Length + 1];
            for (var f = 0; f < fields.Length; f++) starts[f + 1] = starts[f] + fields[f].Length + (separator?.Length ?? 0);
            int Within(int field, int characters)
            {
                var at = starts[field];
                if (key.Blanks) while (at < line.Length && char.IsWhiteSpace(line[at])) at++;
                return (int)Math.Min(line.Length, (long)at + characters);
            }
            var begin = key.First < fields.Length ? Within(key.First, key.From - 1) : line.Length;
            var end = key.Last > fields.Length ? line.Length
                : key.To > 0 ? Within(key.Last - 1, key.To)
                : Math.Min(line.Length, starts[key.Last - 1] + fields[key.Last - 1].Length);
            var text = end > begin ? line[begin..end] : "";
            return key.Blanks || separator is null && (key.Numeric || key.Human) ? text.TrimStart() : text;
        }
        // As GNU sort -h does it: the sign and the suffix decide first, the number only between equals.
        static (int Unit, double Value) Number(string text, bool human)
        {
            var m = Regex.Match(text, @"\A\s*(-?(?:\d+(?:\.\d*)?|\.\d+))([kKMGTPE]?)");
            if (!m.Success) return (0, 0);
            var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var suffix = m.Groups[2].Value;
            var unit = !human || suffix.Length == 0 || n == 0 ? 0 : "KMGTPE".IndexOf(char.ToUpperInvariant(suffix[0])) + 1;
            return (Math.Sign(n) * unit, n);
        }
        int Compare(string x, string y, SortKey key)
        {
            var (a, b) = (Field(x, key), Field(y, key));
            var c = key.Numeric || key.Human ? Number(a, key.Human).CompareTo(Number(b, key.Human))
                : string.Compare(a, b, key.Fold ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            return key.Reverse ? -c : c;
        }
        var all = parsed.Count > 0 ? parsed : [new SortKey(0, int.MaxValue, numeric, human, fold, reverse, blanks) with { First = -1 }];
        int ByKeys(string x, string y)
        {
            foreach (var key in all)
            {
                var c = key.First < 0
                    ? (key.Numeric || key.Human ? Number(x, key.Human).CompareTo(Number(y, key.Human)) : string.Compare(x, y, key.Fold ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) * (key.Reverse ? -1 : 1)
                    : Compare(x, y, key);
                if (c != 0) return c;
            }
            return 0;
        }
        // When the keys tie, the whole lines decide, unless -u keeps only one of them.
        var comparer = Comparer<string>.Create((x, y) =>
        {
            var c = ByKeys(x, y);
            return c != 0 || unique || stable ? c : reverse ? -string.CompareOrdinal(x, y) : string.CompareOrdinal(x, y);
        });
        var sorted = Lines(source.Output).Order(comparer).ToList();
        if (unique) sorted = sorted.Where((l, i) => i == 0 || ByKeys(sorted[i - 1], l) != 0).ToList();
        return new Result(Join(sorted));
    }

    private Result Uniq(List<string> args, string stdin, string user)
    {
        bool count = false, repeated = false, single = false, ignore = false;
        var files = new List<string>();
        foreach (var a in args)
        {
            if (a.Length < 2 || a[0] != '-') { files.Add(a); continue; }
            if (a == "--count") { count = true; continue; }
            foreach (var o in a[1..])
            {
                if (o == 'c') count = true;
                else if (o == 'd') repeated = true;
                else if (o == 'u') single = true;
                else if (o == 'i') ignore = true;
                else return BadOption("uniq", o);
            }
        }
        if (files.Count > 1) return Fail("uniq: writing to an output file is not supported here");
        var source = Input(files, stdin, user, n => $"uniq: {n}");
        var runs = new List<(string Line, int Count)>();
        foreach (var line in Lines(source.Output))
        {
            if (runs.Count > 0 && string.Equals(runs[^1].Line, line, ignore ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                runs[^1] = (runs[^1].Line, runs[^1].Count + 1);
            else runs.Add((line, 1));
        }
        return source with
        {
            Output = Join(runs.Where(r => (!repeated || r.Count > 1) && (!single || r.Count == 1))
                .Select(r => count ? $"{r.Count,7} {r.Line}" : r.Line)),
        };
    }
}
