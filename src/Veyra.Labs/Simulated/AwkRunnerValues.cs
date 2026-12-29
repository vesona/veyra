using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>printf ran out of values: where the format asked for the one that is missing, and the text before it.</summary>
internal sealed class AwkMissing(int at, string before) : Exception
{
    public int At { get; } = at;
    public string Before { get; } = before;
}

/// <summary>The other half of a running awk: names, fields, expressions and functions.</summary>
internal sealed partial class AwkRunner
{
    private readonly List<AwkValue> _fields = [AwkValue.Input("")];
    private readonly Dictionary<string, Regex> _patterns = new(StringComparer.Ordinal);
    // Which variable says how a record is split: FS, or gawk's FPAT or FIELDWIDTHS when that was set last.
    private string _splitBy = "FS";
    private ulong _random = 1;
    private double _seed;

    // ---- names ----------------------------------------------------------------------------------

    private AwkCell Global(string name)
    {
        if (!_globals.TryGetValue(name, out var cell)) _globals[name] = cell = new AwkCell();
        return cell;
    }

    private AwkCell Cell(string name) => _locals is not null && _locals.TryGetValue(name, out var local) ? local : Global(name);

    private string Text(AwkValue value) => value.ToText(Variable("CONVFMT"), _gawk);

    private string Variable(string name) => _globals.TryGetValue(name, out var cell) ? cell.Value.ToText("%.6g", _gawk) : "";

    private double Number(string name) => Global(name).Value.ToNumber();

    private Dictionary<string, AwkValue> Array(AwkCell cell, string name)
    {
        if (cell.Array is not null) return cell.Array;
        if (!cell.Value.IsUnset)
            throw Fatal(_locals?.ContainsKey(name) == true ? $"attempt to use scalar parameter `{name}' as an array" : $"attempt to use scalar `{name}' as an array", $"line 1: illegal reference to scalar {name}");
        return cell.Array = cell.Caller is { } caller ? Array(caller, name) : new Dictionary<string, AwkValue>(StringComparer.Ordinal);
    }

    private Dictionary<string, AwkValue> Array(AwkNode node) => node.Kind is "name" ? Array(Cell(node.Text), node.Text)
        : throw Fatal("an array is needed here", "line 1: syntax error");

    private void Assign(string name, AwkValue value)
    {
        var cell = Cell(name);
        if (cell.Array is not null) throw Fatal($"attempt to use array `{name}' in a scalar context", $"line 1: illegal reference to array {name}");
        cell.Value = value;
        if (name == "NF") Resize(value.ToNumber());
        else if (name == "FS" || _gawk && name is "FPAT" or "FIELDWIDTHS") _splitBy = name;
        else if (name == "IGNORECASE") _patterns.Clear();
    }

    private AwkValue Store(AwkNode place, AwkValue value)
    {
        switch (place.Kind)
        {
            case "name":
                Assign(place.Text, value);
                break;
            case "element":
                var key = Key(place.Parts[0]);
                Array(Cell(place.Text), place.Text)[key] = value;
                break;
            case "field":
                StoreField(FieldNumber(place), value);
                break;
            default: throw Fatal("this cannot be given a value", "line 1: syntax error");
        }
        return value;
    }

    private string Key(AwkNode node) =>
        node.Kind == "index" ? string.Join(Variable("SUBSEP"), node.Parts.Select(p => Text(Eval(p)))) : Text(Eval(node));

    // ---- fields ---------------------------------------------------------------------------------

    private void SetRecord(string record)
    {
        _fields.Clear();
        _fields.Add(AwkValue.Input(record));
        foreach (var field in Fields(record)) _fields.Add(AwkValue.Input(field));
        Global("NF").Value = AwkValue.Of(_fields.Count - 1);
    }

    private IEnumerable<string> Fields(string record)
    {
        if (_splitBy == "FPAT") return PosixPattern.FindAll(Pattern(Variable("FPAT")), record).Select(m => m.Value);
        if (_splitBy == "FIELDWIDTHS")
        {
            var at = 0;
            var pieces = new List<string>();
            foreach (var width in Variable("FIELDWIDTHS").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (at >= record.Length || !int.TryParse(width, NumberStyles.None, CultureInfo.InvariantCulture, out var size)) break;
                pieces.Add(record.Substring(at, Math.Min(size, record.Length - at)));
                at += size;
            }
            return pieces;
        }
        var separator = Variable("FS");
        // In paragraphs a new line ends a field too, whatever FS is.
        if (separator != " " && record.Contains('\n') && Variable("RS").Length == 0)
            separator = $"({(separator.Length == 1 && separator != "\\" ? "[" + separator + "]" : separator)})|\n";
        return Pieces(record, separator);
    }

    private List<string> Pieces(string text, string separator, List<string>? between = null)
    {
        if (text.Length == 0) return [];
        if (separator == " ") return [.. text.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries)];
        if (separator.Length == 0) return [.. text.Select(c => c.ToString())];
        if (separator.Length == 1 && separator != "\\" && !IgnoresCase)
        {
            var plain = text.Split(separator[0]);
            for (var i = 1; i < plain.Length; i++) between?.Add(separator);
            return [.. plain];
        }
        var pieces = new List<string>();
        var from = 0;
        foreach (var match in PosixPattern.FindAll(Pattern(separator), text))
        {
            if (match.Length == 0) continue;
            pieces.Add(text[from..match.Index]);
            between?.Add(match.Value);
            from = match.Index + match.Length;
        }
        pieces.Add(text[from..]);
        return pieces;
    }

    private int FieldNumber(AwkNode node)
    {
        var number = Eval(node.Parts[0]).ToNumber();
        if (number < 0) throw Fatal($"attempt to access field {Math.Truncate(number).ToString(CultureInfo.InvariantCulture)}", $"run time error: negative field index ${Math.Truncate(number).ToString(CultureInfo.InvariantCulture)}\n\tFILENAME=\"{Variable("FILENAME")}\" FNR={Variable("FNR")} NR={Variable("NR")}");
        if (!(number <= MostFields)) throw new AwkFault("awk: the simulated server does not have this many fields");
        return (int)number;
    }

    private AwkValue Field(int number) => number < _fields.Count ? _fields[number] : AwkValue.Input("");

    private void StoreField(int number, AwkValue value)
    {
        if (number == 0) { SetRecord(Text(value)); return; }
        while (_fields.Count <= number) _fields.Add(AwkValue.Input(""));
        _fields[number] = value.IsNumber ? value : AwkValue.Input(Text(value));
        Join();
    }

    private void Resize(double count)
    {
        if (count < 0) throw Fatal("NF set to negative value", "run time error: negative value assigned to NF");
        if (!(count <= MostFields)) throw new AwkFault("awk: the simulated server does not have this many fields");
        while (_fields.Count - 1 > count) _fields.RemoveAt(_fields.Count - 1);
        while (_fields.Count - 1 < Math.Floor(count)) _fields.Add(AwkValue.Input(""));
        Join();
    }

    // After a field changes the record is its fields again, with OFS between them.
    private void Join()
    {
        Global("NF").Value = AwkValue.Of(_fields.Count - 1);
        _fields[0] = AwkValue.Input(string.Join(Variable("OFS"), _fields.Skip(1).Select(Text)));
    }

    // ---- expressions ----------------------------------------------------------------------------

    private bool IgnoresCase => _gawk && _globals.TryGetValue("IGNORECASE", out var cell) && cell.Value.Truth;

    private Regex Pattern(string text)
    {
        if (_patterns.TryGetValue(text, out var pattern)) return pattern;
        // Patterns made anew for each line would otherwise pile up.
        if (_patterns.Count > 500) _patterns.Clear();
        return _patterns[text] = PosixPattern.Compile(text, extended: true, PatternReader.Awk, out var problem, IgnoresCase)
            ?? throw Fatal($"invalid regexp: {problem}: /{text}/", $"regular expression compile failed ({problem.ToLowerInvariant()})\n{text}");
    }

    private Regex Pattern(AwkNode node) => Pattern(node.Kind == "regex" ? node.Text : Text(Eval(node)));

    private bool Truth(AwkNode node) => Eval(node).Truth;

    private AwkValue Eval(AwkNode node)
    {
        Step(node);
        var parts = node.Parts;
        switch (node.Kind)
        {
            case "number": return AwkValue.Of(node.Number);
            case "string": return AwkValue.Of(node.Text);
            case "regex": return AwkValue.Of(Pattern(node.Text).IsMatch(Text(Field(0))));
            case "group": return Eval(parts[0]);
            case "name":
                var cell = Cell(node.Text);
                return cell.Array is null ? cell.Value : throw Fatal($"attempt to use array `{node.Text}' in a scalar context", $"line 1: illegal reference to array {node.Text}");
            case "element":
                var array = Array(Cell(node.Text), node.Text);
                var key = Key(parts[0]);
                // Only looking at an element makes it.
                if (!array.TryGetValue(key, out var held)) array[key] = held;
                return held;
            case "field": return Field(FieldNumber(node));
            case "has": return AwkValue.Of(Array(Cell(node.Text), node.Text).ContainsKey(string.Join(Variable("SUBSEP"), parts.Select(p => Text(Eval(p))))));
            case "join":
                var joined = Text(Eval(parts[0])) + Text(Eval(parts[1]));
                // Long text takes longer to copy, so it counts for more.
                _steps += joined.Length / 500;
                return joined.Length <= MostOutput ? AwkValue.Of(joined) : throw new AwkFault("awk: the simulated server stops text this long");
            case "choose": return Eval(Truth(parts[0]) ? parts[1] : parts[2]);
            case "unary":
                return node.Text switch { "!" => AwkValue.Of(!Truth(parts[0])), "-" => AwkValue.Of(-Eval(parts[0]).ToNumber()), _ => AwkValue.Of(Eval(parts[0]).ToNumber()) };
            case "binary": return Binary(node);
            case "assign":
                var value = Eval(parts[1]);
                if (node.Text != "=") value = AwkValue.Of(Sum(node.Text, Eval(parts[0]).ToNumber(), value.ToNumber()));
                return Store(parts[0], value);
            case "before" or "after":
                var old = Eval(parts[0]).ToNumber();
                var changed = Store(parts[0], AwkValue.Of(node.Text == "++" ? old + 1 : old - 1));
                return node.Kind == "before" ? changed : AwkValue.Of(old);
            case "getline": return GetLine(node);
            case "own": return Own(node);
            case "call": return Call(node);
            // An empty part of "for (;;)".
            case "block": return default;
            default: throw Fatal("the simulated server does not have this part of awk", "line 1: syntax error");
        }
    }

    private AwkValue Binary(AwkNode node)
    {
        var (left, right) = (node.Parts[0], node.Parts[1]);
        switch (node.Text)
        {
            case "&&": return AwkValue.Of(Truth(left) && Truth(right));
            case "||": return AwkValue.Of(Truth(left) || Truth(right));
            case "~": return AwkValue.Of(Text(Eval(left)) is var text && Pattern(right).IsMatch(text));
            case "!~": return AwkValue.Of(!(Text(Eval(left)) is var other && Pattern(right).IsMatch(other)));
        }
        var (a, b) = (Eval(left), Eval(right));
        if (node.Text is not ("<" or "<=" or "==" or "!=" or ">" or ">=")) return AwkValue.Of(Sum(node.Text, a.ToNumber(), b.ToNumber()));
        var order = AwkValue.AsNumbers(a, b) ? a.ToNumber().CompareTo(b.ToNumber()) : string.CompareOrdinal(Text(a), Text(b));
        return AwkValue.Of(node.Text switch { "<" => order < 0, "<=" => order <= 0, "==" => order == 0, "!=" => order != 0, ">" => order > 0, _ => order >= 0 });
    }

    private double Sum(string how, double a, double b)
    {
        if (_gawk && b == 0 && how[0] is '/' or '%') throw Fatal("division by zero attempted" + (how == "/" ? "" : $" in `{how}'"), "division by zero");
        return how[0] switch { '+' => a + b, '-' => a - b, '*' => a * b, '/' => a / b, '%' => Math.IEEERemainder(a, b) is var _ ? a % b : 0, _ => Math.Pow(a, b) };
    }

    private AwkValue Own(AwkNode node)
    {
        if (!_program.Functions.TryGetValue(node.Text, out var function)) throw Fatal($"function `{node.Text}' not defined", $"line 1: function {node.Text} never defined");
        if (node.Parts.Length > function.Parameters.Count) throw Fatal($"function `{node.Text}' called with more arguments than declared", $"line 1: too many arguments in call to {node.Text}");
        var given = new Dictionary<string, AwkCell>(StringComparer.Ordinal);
        for (var i = 0; i < function.Parameters.Count; i++)
        {
            var cell = given[function.Parameters[i]] = new AwkCell();
            if (i >= node.Parts.Length) continue;
            // An array is handed over itself, and so is a name that is nothing yet and may become one.
            if (node.Parts[i].Kind == "name" && Cell(node.Parts[i].Text) is { } passed && (passed.Array is not null || passed.Value.IsUnset))
                (cell.Array, cell.Caller) = (passed.Array, passed);
            else cell.Value = Eval(node.Parts[i]);
        }
        var outer = _locals;
        _locals = given;
        _returned = default;
        try
        {
            if (Do(function.Body) is var flow and (Flow.Next or Flow.NextFile or Flow.Exit)) throw new Leave(flow);
        }
        finally { _locals = outer; }
        var returned = _returned;
        _returned = default;
        return returned;
    }

    // ---- functions awk has ----------------------------------------------------------------------

    private AwkValue Call(AwkNode node)
    {
        var parts = node.Parts;
        string Words(int i) => Text(Eval(parts[i]));
        double Amount(int i) => Eval(parts[i]).ToNumber();
        switch (node.Text)
        {
            case "length":
                if (parts.Length == 0) return AwkValue.Of(Text(Field(0)).Length);
                return AwkValue.Of(parts[0].Kind == "name" && Cell(parts[0].Text).Array is { } counted ? counted.Count : Length(Words(0)));
            case "substr": return AwkValue.Of(Part(Words(0), Amount(1), parts.Length > 2 ? Amount(2) : null));
            case "index": return AwkValue.Of(Words(0).IndexOf(Words(1), StringComparison.Ordinal) + 1);
            case "toupper": return AwkValue.Of(Words(0).ToUpperInvariant());
            case "tolower": return AwkValue.Of(Words(0).ToLowerInvariant());
            case "sprintf": return AwkValue.Of(Formatted(Words(0), [.. parts.Skip(1).Select(Eval)]));
            case "int": return AwkValue.Of(Math.Truncate(Amount(0)));
            case "sqrt": return AwkValue.Of(Checked("sqrt", Amount(0), Math.Sqrt));
            case "log": return AwkValue.Of(Checked("log", Amount(0), Math.Log));
            case "exp": return AwkValue.Of(Math.Exp(Amount(0)));
            case "sin": return AwkValue.Of(Math.Sin(Amount(0)));
            case "cos": return AwkValue.Of(Math.Cos(Amount(0)));
            case "atan2": return AwkValue.Of(Math.Atan2(Amount(0), Amount(1)));
            case "rand":
                // The same numbers in every run until srand is called, as in the real one.
                _random = _random * 6364136223846793005 + 1442695040888963407;
                return AwkValue.Of((_random >> 11) / (double)(1UL << 53));
            case "srand":
                var before = _seed;
                _seed = parts.Length > 0 ? Amount(0) : _world.Now;
                _random = (ulong)(long)Math.Clamp(_seed, -9e18, 9e18) ^ 0x9E3779B97F4A7C15;
                return AwkValue.Of(before);
            case "systime": return AwkValue.Of(_world.Now);
            case "strftime":
                return AwkValue.Of(_world.Time(parts.Length > 0 ? Words(0) : "%a %b %e %H:%M:%S %Z %Y", parts.Length > 1 ? (long)Math.Clamp(Amount(1), -6e10, 2.5e11) : _world.Now, parts.Length > 2 && Truth(parts[2])));
            case "mktime": return AwkValue.Of(MakeTime(Words(0)));
            case "split" or "patsplit": return Split(node);
            case "match": return Match(node);
            case "sub" or "gsub":
                var place = parts.Length > 2 ? parts[2] : new AwkNode("field", "", node.Line, new AwkNode("number", "0", node.Line));
                var made = Replace(Pattern(parts[0]), Words(1), Text(Eval(place)), node.Text == "gsub" ? 0 : 1, groups: false, out var times);
                if (times > 0 && place.Kind is "name" or "element" or "field") Store(place, AwkValue.Of(made));
                return AwkValue.Of(times);
            case "gensub":
                var how = Words(2);
                var which = how.StartsWith('g') || how.StartsWith('G') ? 0 : Math.Max(1, (int)Math.Clamp(AwkValue.Input(how).ToNumber(), 1, int.MaxValue));
                return AwkValue.Of(Replace(Pattern(parts[0]), Words(1), parts.Length > 3 ? Words(3) : Text(Field(0)), which, groups: true, out _));
            case "system":
                var command = Words(0);
                return AwkValue.Of(command.Length == 0 ? 0 : Shell(command, ""));
            case "close": return AwkValue.Of(Close(Words(0)));
            case "fflush":
                Flush();
                return AwkValue.Of(0);
            case "asort" or "asorti":
                var from = Array(parts[0]);
                var sorted = node.Text == "asorti" ? from.Keys.Order(StringComparer.Ordinal).Select(AwkValue.Of).ToList() : [.. from.Values.Order(Comparer<AwkValue>.Create(Order))];
                var to = parts.Length > 1 ? Array(parts[1]) : from;
                to.Clear();
                for (var i = 0; i < sorted.Count; i++) to[(i + 1).ToString(CultureInfo.InvariantCulture)] = sorted[i];
                return AwkValue.Of(sorted.Count);
            case "strtonum":
                var number = Eval(parts[0]);
                return AwkValue.Of(number.IsNumber ? number.ToNumber() : FromText(Text(number).Trim()));
            case "and": return Bits((a, b) => a & b);
            case "or": return Bits((a, b) => a | b);
            case "xor": return Bits((a, b) => a ^ b);
            case "compl": return AwkValue.Of(~Whole(Amount(0)) & (1UL << 53) - 1);
            case "lshift": return AwkValue.Of(Whole(Amount(0)) << (int)Math.Clamp(Amount(1), 0, 63));
            case "rshift": return AwkValue.Of(Whole(Amount(0)) >> (int)Math.Clamp(Amount(1), 0, 63));
            case "isarray": return AwkValue.Of(parts[0].Kind == "name" && Cell(parts[0].Text).Array is not null);
            default:
                return AwkValue.Of(parts[0].Kind == "name" && Cell(parts[0].Text).Array is not null ? "array" : parts[0].Kind == "regex" ? "regexp" : Eval(parts[0]).Type);
        }

        AwkValue Bits(Func<ulong, ulong, ulong> join) => AwkValue.Of(parts.Skip(1).Aggregate(Whole(Eval(parts[0]).ToNumber()), (sum, p) => join(sum, Whole(Eval(p).ToNumber()))));
        static ulong Whole(double value) => (ulong)Math.Clamp(value, 0, 9e18);
        // mawk counts bytes and gawk characters.
        int Length(string text) => _gawk ? text.Length : Encoding.UTF8.GetByteCount(text);
        double Checked(string name, double value, Func<double, double> work)
        {
            if (value >= 0 || !_gawk) return work(value);
            Errors.Append($"{_program.At(_line)} warning: {name}: {(name == "sqrt" ? "called with" : "received")} negative argument {AwkValue.Of(value).ToText("%.6g", true)}\n");
            return -double.NaN;
        }
    }

    private static double FromText(string text)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return text[2..].TakeWhile(char.IsAsciiHexDigit).Aggregate(0.0, (sum, c) => sum * 16 + Convert.ToInt32(c.ToString(), 16));
        if (text.Length > 1 && text[0] == '0' && text.All(char.IsAsciiDigit)) return text.TakeWhile(c => c < '8').Aggregate(0.0, (sum, c) => sum * 8 + (c - '0'));
        return AwkValue.Input(text).ToNumber();
    }

    // gawk starts at the first letter when told to start before it, and mawk leaves out the letters that are not there.
    private string Part(string text, double start, double? length)
    {
        if (double.IsNaN(start) || length is double.NaN) return "";
        double first, end;
        if (_gawk)
        {
            first = Math.Max(1, Math.Truncate(start));
            end = length is { } many ? first + Math.Truncate(many) : double.PositiveInfinity;
        }
        else
        {
            first = Math.Max(1, Math.Round(start));
            end = length is { } many ? Math.Round(start + many) : double.PositiveInfinity;
        }
        end = Math.Min(end, text.Length + 1);
        return first >= end ? "" : text[((int)first - 1)..((int)end - 1)];
    }

    private double MakeTime(string words)
    {
        var parts = words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => AwkValue.Input(w).ToNumber()).ToList();
        if (parts.Count < 6 || parts[0] is < 1 or > 9000 || parts.Skip(1).Any(p => Math.Abs(p) > 100_000)) return -1;
        // A month of 13 or a day of 0 counts on into the next or the last, as in C.
        var at = new DateTime((int)parts[0], 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths((int)parts[1] - 1).AddDays(parts[2] - 1).AddHours(parts[3]).AddMinutes(parts[4]).AddSeconds(parts[5]);
        return Math.Floor((at - DateTime.UnixEpoch - _world.Zone).TotalSeconds);
    }

    private AwkValue Split(AwkNode node)
    {
        var parts = node.Parts;
        var text = Text(Eval(parts[0]));
        var between = new List<string>();
        var pattern = parts.Length > 2 ? parts[2].Kind == "regex" ? parts[2].Text : Text(Eval(parts[2])) : node.Text == "patsplit" ? Variable("FPAT") : Variable("FS");
        // A pattern of one character written between slashes is still a pattern: / / is one blank.
        var pieces = node.Text == "patsplit" ? [.. PosixPattern.FindAll(Pattern(pattern), text).Select(m => m.Value)]
            : Pieces(text, parts.Length > 2 && parts[2].Kind == "regex" && pattern.Length == 1 ? $"({pattern})" : pattern, between);
        var array = Array(parts[1]);
        array.Clear();
        for (var i = 0; i < pieces.Count; i++) array[(i + 1).ToString(CultureInfo.InvariantCulture)] = AwkValue.Input(pieces[i]);
        if (parts.Length > 3)
        {
            var separators = Array(parts[3]);
            separators.Clear();
            for (var i = 0; i < between.Count; i++) separators[(i + 1).ToString(CultureInfo.InvariantCulture)] = AwkValue.Of(between[i]);
        }
        return AwkValue.Of(pieces.Count);
    }

    private AwkValue Match(AwkNode node)
    {
        var text = Text(Eval(node.Parts[0]));
        var match = PosixPattern.Find(Pattern(node.Parts[1]), text, 0);
        Assign("RSTART", AwkValue.Of(match.Success ? match.Index + 1 : 0));
        Assign("RLENGTH", AwkValue.Of(match.Success ? match.Length : -1));
        if (node.Parts.Length > 2)
        {
            var array = Array(node.Parts[2]);
            array.Clear();
            for (var i = 0; match.Success && i < match.Groups.Count; i++)
            {
                if (!match.Groups[i].Success) continue;
                array[$"{i}"] = AwkValue.Input(match.Groups[i].Value);
                array[$"{i}{Variable("SUBSEP")}start"] = AwkValue.Of(match.Groups[i].Index + 1);
                array[$"{i}{Variable("SUBSEP")}length"] = AwkValue.Of(match.Groups[i].Length);
            }
        }
        return AwkValue.Of(match.Success ? match.Index + 1 : 0);
    }

    // sub, gsub and gensub. "&" is what matched and "\&" the sign itself; gensub also knows \0 to \9.
    private static string Replace(Regex pattern, string with, string text, int which, bool groups, out int times)
    {
        times = 0;
        var result = new StringBuilder();
        int from = 0, seen = 0;
        foreach (var match in PosixPattern.FindAll(pattern, text))
        {
            if (++seen < which) continue;
            result.Append(text, from, match.Index - from);
            for (var i = 0; i < with.Length; i++)
            {
                if (with[i] == '&') result.Append(match.Value);
                else if (with[i] == '\\' && i + 1 < with.Length && (with[i + 1] is '&' or '\\' || groups && char.IsAsciiDigit(with[i + 1])))
                    result.Append(char.IsAsciiDigit(with[++i]) ? match.Groups[with[i] - '0'].Value : with[i].ToString());
                else result.Append(with[i]);
            }
            from = match.Index + match.Length;
            times++;
            if (result.Length > MostOutput) throw new AwkFault("awk: the simulated server stops text this long");
            if (which > 0) break;
        }
        return result.Append(text, from, text.Length - from).ToString();
    }

    // ---- printf ---------------------------------------------------------------------------------

    /// <summary>Text written by a printf format.</summary>
    public static string Format(string format, List<AwkValue> values, string numbers, bool gawk)
    {
        var result = new StringBuilder();
        var next = 0;
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%') { result.Append(format[i]); continue; }
            var start = i++;
            var flags = "";
            while (i < format.Length && format[i] is '-' or '+' or ' ' or '#' or '0' or '\'') flags += format[i++];
            AwkValue Take() => next < values.Count ? values[next++] : throw new AwkMissing(start, result.ToString());
            int Size()
            {
                if (i < format.Length && format[i] == '*') { i++; return (int)Math.Clamp(Take().ToNumber(), -9999, 9999); }
                var number = 0;
                while (i < format.Length && char.IsAsciiDigit(format[i])) number = Math.Min(9999, number * 10 + format[i++] - '0');
                return number;
            }
            var width = Size();
            if (width < 0) (width, flags) = (-width, flags + "-");
            var precision = -1;
            if (i < format.Length && format[i] == '.') { i++; precision = Size(); }
            while (i < format.Length && format[i] is 'l' or 'h' or 'L') i++;
            if (i >= format.Length) { result.Append(format, start, format.Length - start); break; }
            var kind = format[i];
            switch (kind)
            {
                case '%': result.Append('%'); break;
                case 's':
                    var text = Take().ToText(numbers, gawk);
                    result.Append(CFormat.Pad(precision >= 0 && precision < text.Length ? text[..precision] : text, flags.Contains('-') ? "-" : "", width));
                    break;
                case 'c':
                    var letter = Take();
                    result.Append(CFormat.Pad(letter.LooksNumeric ? Letter(letter.ToNumber()) : letter.ToText(numbers, gawk) is { Length: > 0 } word ? word[..1] : "\0", flags.Contains('-') ? "-" : "", width));
                    break;
                case 'd' or 'i' or 'u' or 'o' or 'x' or 'X':
                    var number = Take().ToNumber();
                    if (!double.IsFinite(number)) result.Append(CFormat.Pad(AwkValue.Of(number).ToText(numbers, gawk), flags.Contains('-') ? "-" : "", width));
                    // C has no negative number in these: -1 is the largest number of 64 bits.
                    else if (kind is not ('d' or 'i') && number <= -1) result.Append(CFormat.Whole(new BigInteger(Math.Truncate(number)) + (BigInteger.One << 64), kind, flags, width, precision));
                    else result.Append(CFormat.Whole(new BigInteger(Math.Truncate(number)), kind, flags, width, precision));
                    break;
                case 'e' or 'E' or 'f' or 'F' or 'g' or 'G':
                    result.Append(CFormat.Real(Take().ToNumber(), kind, flags, width, precision));
                    break;
                default: result.Append(format, start, i - start + 1); break;
            }
            if (result.Length > MostOutput) throw new AwkFault("awk: the simulated server stops output this long");
        }
        return result.ToString();

        static string Letter(double code) => code is >= 0 and < 0x110000 and not (>= 0xD800 and < 0xE000) ? char.ConvertFromUtf32((int)code) : "\uFFFD";
    }
}
