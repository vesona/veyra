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
        /// <summary>g, M, V, R, d or i: the orders that are not one of the flags above.</summary>
        public string Kinds { get; set; } = "";
        /// <summary>c says where the order breaks, and C only answers by its exit code.</summary>
        public char Check { get; set; }
        public bool Merge { get; set; }
        public string? Output { get; set; }
        public char Ends { get; set; } = '\n';
        public string? Separator { get; set; }
        public List<string> Keys { get; } = [];
        public List<string> Files { get; } = [];
    }

    /// <summary>
    /// One -k key. First is the field it starts in, counted from 0, and -1 stands for the whole line. Last is the field
    /// it ends in. From and To are the characters in those two fields; To 0 means the end of the field.
    /// </summary>
    private sealed record SortKey(int First, int Last, bool Numeric, bool Human, bool Fold, bool Reverse, bool Blanks,
        int From = 1, int To = 0, string Kinds = "");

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
            keys.Add(new SortKey(-1, int.MaxValue, request.Numeric, request.Human, request.Fold, request.Reverse, request.Blanks, Kinds: request.Kinds));
        if (keys.Exists(k => (k.Numeric ? 1 : 0) + (k.Human ? 1 : 0) + k.Kinds.Count(c => c is 'g' or 'M' or 'V' or 'R') > 1))
            return Fail("sort: options are incompatible", 2);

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
        var lines = request.Ends == '\n' ? Lines(source.Output) : [.. source.Output.TrimEnd('\0').Split('\0')];
        if (request.Check != '\0')
        {
            var broken = -1;
            for (var i = 1; i < lines.Count && broken < 0; i++)
                if (comparer.Compare(lines[i - 1], lines[i]) is var order && (order > 0 || request.Unique && order == 0)) broken = i;
            return broken < 0 ? new Result("")
                : request.Check == 'C' ? new Result("", 1) : Fail($"sort: {request.Files.FirstOrDefault() ?? "-"}:{broken + 1}: disorder: {lines[broken]}");
        }
        var sorted = request.Merge ? Merged() : lines.Order(comparer).ToList();
        if (request.Unique) sorted = sorted.Where((line, i) => i == 0 || ByKeys(sorted[i - 1], line) != 0).ToList();
        var result = request.Ends == '\n' ? Join(sorted) : string.Concat(sorted.Select(l => l + "\0"));
        if (request.Output is not { } file) return new Result(result);
        return Write(Full(file), result, user) is { } why ? Fail($"sort: open failed: {file}: {why}", 2) : new Result("");

        // -m takes the files as sorted already, so it only ever looks at the first line left of each.
        List<string> Merged()
        {
            var piles = (request.Files.Count == 0 ? ["-"] : request.Files).Select(f => new Queue<string>(Lines(f == "-" ? stdin : Read(Full(f), user).Content ?? ""))).ToList();
            var all = new List<string>();
            while (piles.RemoveAll(p => p.Count == 0) >= 0 && piles.Count > 0) all.Add(piles.MinBy(p => p.Peek(), comparer)!.Dequeue());
            return all;
        }
    }

    private static Result? ReadSortOptions(List<string> args, SortRequest request)
    {
        var options = new GivenOptions();
        if (ReadOptions("sort", args, "bcCdfghiMmnrRsuVz", "kotST", "reverse=r unique=u numeric-sort=n human-numeric-sort=h ignore-case=f key=k field-separator=t "
            + "ignore-leading-blanks=b dictionary-order=d general-numeric-sort=g ignore-nonprinting=i month-sort=M random-sort=R version-sort=V check=c merge=m output=o stable=s "
            + "zero-terminated=z buffer-size=S temporary-directory=T", options, 2) is { } wrong) return wrong;
        request.Files.AddRange(options.Operands);
        foreach (var (letter, value) in options.Given)
            switch (letter)
            {
                case 'r': request.Reverse = true; break;
                case 'n': request.Numeric = true; break;
                case 'u': request.Unique = true; break;
                case 'f': request.Fold = true; break;
                case 'h': request.Human = true; break;
                case 'b': request.Blanks = true; break;
                case 's': request.Stable = true; break;
                case 'm': request.Merge = true; break;
                case 'z': request.Ends = '\0'; break;
                case 'c' or 'C': request.Check = letter; break;
                case 'k': request.Keys.Add(value); break;
                case 't': request.Separator = value; break;
                case 'o': request.Output = value; break;
                case 'g' or 'M' or 'V' or 'R' or 'd' or 'i': request.Kinds += letter; break;
            }
        return request.Check != '\0' && request.Files.Count > 1 ? Fail($"sort: extra operand '{request.Files[1]}' not allowed with -{request.Check}", 2) : null;
    }

    /// <summary>Turns each "-k 2.1,3n" into a <see cref="SortKey"/>.</summary>
    private static Result? ReadSortKeys(SortRequest request, List<SortKey> keys)
    {
        static int FieldNumber(string digits) => int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;

        foreach (var text in request.Keys)
        {
            var match = Regex.Match(text, @"\A(\d+)(?:\.(\d+))?([bdfghiMnrRV]*)(?:,(\d+)(?:\.(\d+))?([bdfghiMnrRV]*))?\z");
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
            key = key with { Kinds = own.Length == 0 ? request.Kinds : string.Concat(own.Where(c => "gMVRdi".Contains(c))) };
            keys.Add(key with { From = from, To = to });
        }
        return null;
    }

    private static int CompareByKey(string x, string y, SortKey key, string? separator)
    {
        var a = key.First < 0 ? x : KeyText(x, key, separator);
        var b = key.First < 0 ? y : KeyText(y, key, separator);
        if (key.Kinds.Contains('d')) (a, b) = (Kept(a, c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '\t'), Kept(b, c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '\t'));
        else if (key.Kinds.Contains('i')) (a, b) = (Kept(a, c => c is >= ' ' and < '\x7f'), Kept(b, c => c is >= ' ' and < '\x7f'));
        var order = key.Kinds.Contains('g') ? GeneralNumber(a).CompareTo(GeneralNumber(b))
            : key.Kinds.Contains('M') ? Month(a).CompareTo(Month(b))
            : key.Kinds.Contains('V') ? CompareVersions(a, b)
            // The same order every time, and equal lines still side by side.
            : key.Kinds.Contains('R') ? string.CompareOrdinal(SimMachine.Sha256(a), SimMachine.Sha256(b))
            : key.Numeric || key.Human ? SortNumber(a, key.Human).CompareTo(SortNumber(b, key.Human))
            : string.Compare(a, b, key.Fold ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return key.Reverse ? -order : order;
    }

    private static string Kept(string text, Func<char, bool> keeps) => string.Concat(text.Where(keeps));

    // -g: what is no number comes first of all.
    private static (int, double) GeneralNumber(string text) =>
        Regex.Match(text, @"\A\s*[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?") is { Success: true } m ? (1, double.Parse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture)) : (0, 0);

    private static int Month(string text) =>
        text.TrimStart() is { Length: >= 3 } word ? Array.IndexOf(["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"], word[..3].ToUpperInvariant()) : -1;

    /// <summary>-V: runs of digits count as numbers, so v1.9 comes before v1.10.</summary>
    private static int CompareVersions(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            // Letters come before other signs, "~" before everything, even the end.
            static int Rank(string text, int at) => at >= text.Length || char.IsAsciiDigit(text[at]) ? 0 : text[at] == '~' ? -1 : char.IsAsciiLetter(text[at]) ? text[at] : text[at] + 256;
            while (i < a.Length && !char.IsAsciiDigit(a[i]) || j < b.Length && !char.IsAsciiDigit(b[j]))
            {
                if (Rank(a, i) - Rank(b, j) is var order and not 0) return order;
                i++;
                j++;
            }
            while (i < a.Length && a[i] == '0') i++;
            while (j < b.Length && b[j] == '0') j++;
            var (from, to) = (i, j);
            while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
            while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
            if (i - from != j - to) return i - from - (j - to);
            if (string.CompareOrdinal(a, from, b, to, i - from) is var digits and not 0) return digits;
        }
        return 0;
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
        var options = new GivenOptions();
        if (ReadOptions("uniq", args, "cdDuiz", "fsw", "count=c repeated=d all-repeated=D unique=u ignore-case=i zero-terminated=z skip-fields=f skip-chars=s check-chars=w", options) is { } wrong) return wrong;
        if (options.Operands.Count > 2) return Missing("uniq", $"extra operand ‘{options.Operands[2]}’");
        if (options.Has('c') && options.Has('D')) return Missing("uniq", "printing all duplicated lines and repeat counts is meaningless");
        int fields = 0, skipped = 0, most = int.MaxValue;
        if (options.Of('f') is { } f && !Whole(f, out fields)) return Fail($"uniq: {f}: invalid number of fields to skip");
        if (options.Of('s') is { } s && !Whole(s, out skipped)) return Fail($"uniq: {s}: invalid number of bytes to skip");
        if (options.Of('w') is { } w && !Whole(w, out most)) return Fail($"uniq: {w}: invalid number of bytes to compare");
        var source = Input([.. options.Operands.Take(1)], stdin, user, n => $"uniq: {n}");
        if (source.Code != 0) return source;

        var end = options.Has('z') ? "\0" : "\n";
        var lines = options.Has('z') ? [.. source.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)] : Lines(source.Output);
        var runs = new List<List<string>>();
        var before = "";
        foreach (var line in lines)
        {
            var part = Compared(line);
            if (runs.Count > 0 && string.Equals(before, part, options.Has('i') ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) runs[^1].Add(line);
            else runs.Add([line]);
            before = part;
        }
        var output = options.Has('D')
            ? string.Concat(runs.Where(r => r.Count > 1).SelectMany(r => r).Select(l => l + end))
            : string.Concat(runs.Where(r => (!options.Has('d') || r.Count > 1) && (!options.Has('u') || r.Count == 1)).Select(r => (options.Has('c') ? $"{r.Count,7} " : "") + r[0] + end));
        if (options.Operands.Count < 2 || options.Operands[1] == "-") return new Result(output);
        return Write(Full(options.Operands[1]), output, user) is { } why ? Fail($"uniq: {options.Operands[1]}: {why}") : new Result("");

        // What is left of a line once the fields, the characters and the rest have been taken off.
        string Compared(string line)
        {
            var at = 0;
            for (var n = 0; n < fields && at < line.Length; n++)
            {
                while (at < line.Length && line[at] is ' ' or '\t') at++;
                while (at < line.Length && line[at] is not (' ' or '\t')) at++;
            }
            at = (int)Math.Min(line.Length, (long)at + skipped);
            return line[at..(int)Math.Min(line.Length, (long)at + most)];
        }
    }
}
