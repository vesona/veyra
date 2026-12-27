using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>sort and uniq.</summary>
public sealed partial class SimCommands
{
    /// <summary>How sort was asked to order lines, for the whole line.</summary>
    private sealed class SortRequest
    {
        public bool Reverse { get; set; }
        public bool Numeric { get; set; }
        public bool Human { get; set; }
        public bool Fold { get; set; }
        public bool Blanks { get; set; }
        public bool Unique { get; set; }
        public bool Stable { get; set; }
        public string? Separator { get; set; }
        public List<string> Keys { get; } = [];
        public List<string> Files { get; } = [];
    }

    /// <summary>
    /// One -k key. First is the field it starts in, counted from 0, and -1 stands for the whole line. Last is the field
    /// it ends in. From and To are the characters in those two fields; To 0 means the end of the field.
    /// </summary>
    private sealed record SortKey(int First, int Last, bool Numeric, bool Human, bool Fold, bool Reverse, bool Blanks,
        int From = 1, int To = 0);

    private Result Sort(List<string> args, string stdin, string user)
    {
        var request = new SortRequest();
        if (ReadSortOptions(args, request) is { } wrong) return wrong;
        if (request.Separator is { Length: > 1 } separator && separator != "\\0") return Fail($"sort: multi-character tab ‘{separator}’", 2);
        var keys = new List<SortKey>();
        if (ReadSortKeys(request, keys) is { } badKey) return badKey;
        var source = Input(request.Files, stdin, user, n => $"sort: cannot read: {n}", 2);
        if (source.Code != 0) return source with { Output = "" };

        // Without -k the whole line is the one key.
        if (keys.Count == 0)
            keys.Add(new SortKey(-1, int.MaxValue, request.Numeric, request.Human, request.Fold, request.Reverse, request.Blanks));

        int ByKeys(string x, string y)
        {
            foreach (var key in keys)
            {
                var order = CompareByKey(x, y, key, request.Separator);
                if (order != 0) return order;
            }
            return 0;
        }

        // When the keys tie, the whole lines decide, unless -u keeps only one of them or -s keeps their order.
        var comparer = Comparer<string>.Create((x, y) =>
        {
            var order = ByKeys(x, y);
            if (order != 0 || request.Unique || request.Stable) return order;
            return request.Reverse ? -string.CompareOrdinal(x, y) : string.CompareOrdinal(x, y);
        });
        var sorted = Lines(source.Output).Order(comparer).ToList();
        if (request.Unique) sorted = sorted.Where((line, i) => i == 0 || ByKeys(sorted[i - 1], line) != 0).ToList();
        return new Result(Join(sorted));
    }

    private static Result? ReadSortOptions(List<string> args, SortRequest request)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] != '-') { request.Files.Add(a); continue; }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                switch (a)
                {
                    case "--reverse": request.Reverse = true; continue;
                    case "--unique": request.Unique = true; continue;
                    case "--numeric-sort": request.Numeric = true; continue;
                    case "--human-numeric-sort": request.Human = true; continue;
                    case "--ignore-case": request.Fold = true; continue;
                }
                if (a.StartsWith("--key=", StringComparison.Ordinal)) { request.Keys.Add(a[6..]); continue; }
                if (a.StartsWith("--field-separator=", StringComparison.Ordinal)) { request.Separator = a[18..]; continue; }
                return Fail($"sort: unrecognized option '{a}'\nTry 'sort --help' for more information.", 2);
            }
            for (var j = 1; j < a.Length; j++)
            {
                if (a[j] == 'r') request.Reverse = true;
                else if (a[j] == 'n') request.Numeric = true;
                else if (a[j] == 'u') request.Unique = true;
                else if (a[j] == 'f') request.Fold = true;
                else if (a[j] == 'h') request.Human = true;
                else if (a[j] == 'b') request.Blanks = true;
                else if (a[j] == 's') request.Stable = true;
                else if (a[j] is 't' or 'k')
                {
                    var value = j + 1 < a.Length ? a[(j + 1)..] : i + 1 < args.Count ? args[++i] : null;
                    if (value is null) return Fail($"sort: option requires an argument -- '{a[j]}'\nTry 'sort --help' for more information.", 2);
                    if (a[j] == 't') request.Separator = value;
                    else request.Keys.Add(value);
                    break;
                }
                else return BadOption("sort", a[j], 2);
            }
        }
        return null;
    }

    /// <summary>Turns each "-k 2.1,3n" into a <see cref="SortKey"/>.</summary>
    private static Result? ReadSortKeys(SortRequest request, List<SortKey> keys)
    {
        static int FieldNumber(string digits) => int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;

        foreach (var text in request.Keys)
        {
            var match = Regex.Match(text, @"\A(\d+)(?:\.(\d+))?([bfhnr]*)(?:,(\d+)(?:\.(\d+))?([bfhnr]*))?\z");
            if (!match.Success) return Fail($"sort: invalid number at field start: invalid count at start of ‘{text}’", 2);
            var first = FieldNumber(match.Groups[1].Value);
            if (first < 1) return Fail($"sort: field number is zero: invalid field specification ‘{text}’", 2);
            var last = match.Groups[4].Success ? FieldNumber(match.Groups[4].Value) : int.MaxValue;
            var from = match.Groups[2].Success ? FieldNumber(match.Groups[2].Value) : 1;
            var to = match.Groups[5].Success ? FieldNumber(match.Groups[5].Value) : 0;
            if (from < 1) return Fail($"sort: character offset is zero: invalid field specification ‘{text}’", 2);

            // A key with modifiers of its own ignores the global ones, as GNU sort does.
            var own = match.Groups[3].Value + match.Groups[6].Value;
            var key = own.Length == 0
                ? new SortKey(first - 1, last, request.Numeric, request.Human, request.Fold, request.Reverse, request.Blanks)
                : new SortKey(first - 1, last, own.Contains('n'), own.Contains('h'), own.Contains('f'), own.Contains('r'), own.Contains('b'));
            keys.Add(key with { From = from, To = to });
        }
        return null;
    }

    private static int CompareByKey(string x, string y, SortKey key, string? separator)
    {
        var a = key.First < 0 ? x : KeyText(x, key, separator);
        var b = key.First < 0 ? y : KeyText(y, key, separator);
        var order = key.Numeric || key.Human ? SortNumber(a, key.Human).CompareTo(SortNumber(b, key.Human))
            : string.Compare(a, b, key.Fold ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return key.Reverse ? -order : order;
    }

    /// <summary>The part of a line that a -k key covers.</summary>
    private static string KeyText(string line, SortKey key, string? separator)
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

    /// <summary>
    /// The number a line or key starts with. With -h, as GNU sort does it: the sign and the suffix (K, M, G) decide
    /// first, the number only between equals.
    /// </summary>
    private static (int Unit, double Value) SortNumber(string text, bool human)
    {
        var m = Regex.Match(text, @"\A\s*(-?(?:\d+(?:\.\d*)?|\.\d+))([kKMGTPE]?)");
        if (!m.Success) return (0, 0);
        var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var suffix = m.Groups[2].Value;
        var unit = !human || suffix.Length == 0 || n == 0 ? 0 : "KMGTPE".IndexOf(char.ToUpperInvariant(suffix[0])) + 1;
        return (Math.Sign(n) * unit, n);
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
