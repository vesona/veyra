using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>The smaller text tools: head, tail, cat, wc, cut, tr, nl, column and seq.</summary>
public sealed partial class SimCommands
{
    private static readonly string[] TextNames = ["awk", "column", "cut", "find", "jq", "nl", "rev", "sort", "sqlite3", "tac", "tr", "uniq", "wc", "seq"];

    private Result? TextTools(string command, List<string> args, string stdin, string user) => command switch
    {
        "wc" => Wc(args, stdin, user),
        "sort" => Sort(args, stdin, user),
        "uniq" => Uniq(args, stdin, user),
        "cut" => Cut(args, stdin, user),
        "tr" => Tr(args, stdin),
        "find" => Find(args, user, stdin),
        "awk" => Awk(args, stdin, user),
        "jq" => Jq(args, stdin, user),
        "sqlite3" => Sqlite(args, stdin, user),
        "nl" => Nl(args, stdin, user),
        "tac" => Filter(args, stdin, user, n => $"tac: failed to open '{n}' for reading", l => l.AsEnumerable().Reverse()),
        "rev" => Filter(args, stdin, user, n => $"rev: cannot open {n}", l => l.Select(s => new string(s.Reverse().ToArray()))),
        "column" => Column(args, stdin, user),
        "seq" => Seq(args),
        _ => null,
    };

    private static Result BadOption(string tool, char option, int code = 1) =>
        Fail($"{tool}: invalid option -- '{option}'\nTry '{tool} --help' for more information.", code);

    /// <summary>The text of every named file ('-' or none means standard input), with one error line per unreadable file.</summary>
    private Result Input(List<string> files, string stdin, string user, Func<string, string> prefix, int failCode = 1)
    {
        if (files.Count == 0) return new Result(stdin);
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var name in files)
        {
            var (content, error) = name == "-" ? (stdin, null) : Read(Full(name), user);
            if (error is null) output.Append(content);
            else errors.Append($"{prefix(name)}: {error}\n");
        }
        return new Result(output.ToString(), errors.Length > 0 ? failCode : 0, errors.ToString());
    }

    private Result Filter(List<string> files, string stdin, string user, Func<string, string> prefix, Func<List<string>, IEnumerable<string>> change)
    {
        var source = Input(files, stdin, user, prefix);
        return source with { Output = Join(change(Lines(source.Output))) };
    }

    // ---- reading ----------------------------------------------------------------------------

    private Result HeadTail(string command, List<string> args, string stdin, string user)
    {
        var head = command == "head";
        var spec = "10";
        var bytes = false;
        bool? headers = null;
        var files = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-n" or "-c" or "--lines" or "--bytes")
            {
                if (i + 1 >= args.Count) return Fail($"{command}: option requires an argument -- '{(a is "-c" or "--bytes" ? 'c' : 'n')}'\nTry '{command} --help' for more information.");
                bytes = a is "-c" or "--bytes";
                spec = args[++i];
            }
            else if (a.StartsWith("--lines=", StringComparison.Ordinal)) spec = a[8..];
            else if (a.StartsWith("--bytes=", StringComparison.Ordinal)) (bytes, spec) = (true, a[8..]);
            else if (a is "-q" or "--quiet" or "--silent") headers = false;
            else if (a is "-v" or "--verbose") headers = true;
            // Following a file never ends on a real server; here it shows what is there now.
            else if (!head && a is "-f" or "-F" or "--follow") continue;
            else if (a.StartsWith("-n", StringComparison.Ordinal) || a.StartsWith("-c", StringComparison.Ordinal)) { bytes = a[1] == 'c'; spec = a[2..]; }
            else if (a.Length > 1 && a[0] == '-' && char.IsAsciiDigit(a[1])) spec = a[1..];
            else if (a.Length > 1 && a[0] == '-') return Fail($"{command}: invalid option -- '{a[1]}'\nTry '{command} --help' for more information.");
            else files.Add(a);
        }
        var sign = spec.Length > 0 && spec[0] is '+' or '-' ? spec[0] : ' ';
        if (!int.TryParse(sign == ' ' ? spec : spec[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            return Fail($"{command}: invalid number of {(bytes ? "bytes" : "lines")}: ‘{spec}’");
        IEnumerable<T> Take<T>(IReadOnlyCollection<T> all) =>
            head ? sign == '-' ? all.SkipLast(count) : all.Take(count)
                 : sign == '+' ? all.Skip(Math.Max(0, count - 1)) : all.TakeLast(count);
        string Cut(string text)
        {
            if (bytes) return Encoding.UTF8.GetString(Take(Encoding.UTF8.GetBytes(text)).ToArray());
            var lines = Lines(text);
            var kept = Join(Take(lines));
            // A last line with no newline keeps having none.
            return !text.EndsWith('\n') && kept.Length > 0 && (head ? Take(lines).Count() == lines.Count : true) ? kept[..^1] : kept;
        }
        if (files.Count == 0) return new Result(Cut(stdin));
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var titled = headers ?? files.Count > 1;
        foreach (var name in files)
        {
            var (content, error) = name == "-" ? (stdin, null) : Read(Full(name), user);
            if (error is not null)
            {
                errors.Append(error == "Is a directory" ? $"{command}: error reading '{name}': Is a directory\n" : $"{command}: cannot open '{name}' for reading: {error}\n");
                continue;
            }
            if (titled) output.Append(output.Length > 0 ? "\n" : "").Append($"==> {(name == "-" ? "standard input" : name)} <==\n");
            output.Append(Cut(content!));
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result Cat(List<string> args, string stdin, string user)
    {
        bool number = false, nonBlank = false, ends = false, tabs = false, squeeze = false, show = false;
        var files = new List<string>();
        foreach (var a in args)
        {
            if (a.Length > 1 && a[0] == '-' && a[1] != '-')
            {
                foreach (var c in a[1..])
                    switch (c)
                    {
                        case 'n': number = true; break;
                        case 'b': nonBlank = true; break;
                        case 'E': ends = true; break;
                        case 'T': tabs = true; break;
                        case 's': squeeze = true; break;
                        case 'v': show = true; break;
                        case 'A': (show, ends, tabs) = (true, true, true); break;
                        case 'e': (show, ends) = (true, true); break;
                        case 't': (show, tabs) = (true, true); break;
                        case 'u': break;
                        default: return Fail($"cat: invalid option -- '{c}'\nTry 'cat --help' for more information.");
                    }
            }
            else if (a is "--number") number = true;
            else if (a is "--number-nonblank") nonBlank = true;
            else if (a is "--show-all") (show, ends, tabs) = (true, true, true);
            else if (a is "--squeeze-blank") squeeze = true;
            else files.Add(a);
        }
        var source = files.Count == 0 ? new Result(stdin) : ReadAll(files.Select(f => f).ToList(), user, "cat", stdin);
        if (!(number || nonBlank || ends || tabs || squeeze || show)) return source;
        var text = new StringBuilder();
        var counter = 0;
        var blank = false;
        var content = source.Output;
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var last = i == lines.Length - 1;
            if (last && lines[i].Length == 0) break;
            var line = lines[i];
            if (squeeze && line.Length == 0 && blank) continue;
            blank = line.Length == 0;
            if (show) line = string.Concat(line.Select(c => c < ' ' && c != '\t' ? "^" + (char)(c + 64) : c == '\x7f' ? "^?" : c.ToString()));
            if (tabs) line = line.Replace("\t", "^I");
            if (nonBlank ? line.Length > 0 : number) text.Append($"{++counter,6}\t");
            text.Append(line);
            if (!last) text.Append(ends ? "$\n" : "\n");
        }
        return source with { Output = text.ToString() };
    }

    // Set while a command's input is a file, as in "wc < f": wc then knows its size before it counts.
    private bool _inputIsFile;

    private Result Wc(List<string> args, string stdin, string user)
    {
        var options = new GivenOptions();
        if (ReadOptions("wc", args, "lwcmL", "", "lines=l words=w bytes=c chars=m max-line-length=L", options) is { } wrong) return wrong;
        var chosen = options.Given.Select(o => o.Letter).ToHashSet();
        var files = options.Operands;
        var folders = false;
        if (chosen.Count == 0) chosen.UnionWith("lwc");
        var columns = "lwmcL".Where(chosen.Contains).ToList();
        int[] Count(string text) => columns.Select(c => c switch
        {
            'l' => text.Count(x => x == '\n'),
            'w' => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length,
            'm' => text.EnumerateRunes().Count(),
            'c' => Encoding.UTF8.GetByteCount(text),
            _ => Lines(text).Select(l => l.Length).DefaultIfEmpty().Max(),
        }).ToArray();

        var rows = new List<(int[] Counts, string Name)>();
        var errors = new StringBuilder();
        long size = 0;
        foreach (var name in files.Count == 0 ? ["-"] : files)
        {
            var (content, error) = name == "-" ? (stdin, null) : Read(Full(name), user);
            if (error is not null) errors.Append($"wc: {name}: {error}\n");
            // A folder is counted all the same, as nothing.
            if (error == "Is a directory") { folders = true; rows.Add((new int[columns.Count], name)); }
            if (error is not null) continue;
            size += Encoding.UTF8.GetByteCount(content!);
            rows.Add((Count(content!), files.Count == 0 ? "" : name));
        }
        var width = columns.Count == 1 && files.Count <= 1 ? 1
            : folders || (files.Count == 0 || files.Contains("-")) && !_inputIsFile ? 7 : size.ToString(CultureInfo.InvariantCulture).Length;
        if (files.Count > 1)
            rows.Add((columns.Select((c, i) => c == 'L' ? rows.Select(r => r.Counts[i]).DefaultIfEmpty().Max() : rows.Sum(r => r.Counts[i])).ToArray(), "total"));
        var output = Join(rows.Select(r => string.Join(' ', r.Counts.Select(n => n.ToString(CultureInfo.InvariantCulture).PadLeft(width))) + (r.Name == "" ? "" : " " + r.Name)));
        return new Result(output, errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    // ---- cutting and translating ---------------------------------------------------------------

    private Result Cut(List<string> args, string stdin, string user)
    {
        const string Help = "\nTry 'cut --help' for more information.";
        var options = new GivenOptions();
        // O and C stand for the two long options that have no letter.
        if (ReadOptions("cut", args, "snzC", "dfcbO", "delimiter=d fields=f characters=c bytes=b only-delimited=s zero-terminated=z output-delimiter=O complement=C", options) is { } wrong) return wrong;
        var lists = options.Given.Where(o => o.Letter is 'f' or 'c' or 'b').ToList();
        if (lists.Count > 1) return Fail("cut: only one type of list may be specified" + Help);
        if (lists.Count == 0) return Fail("cut: you must specify a list of bytes, characters, or fields" + Help);
        var (mode, list) = lists[0];
        var delimiter = options.Of('d');
        if (delimiter is not null && mode != 'f') return Fail("cut: an input delimiter may be specified only when operating on fields" + Help);
        if (options.Has('s') && mode != 'f') return Fail("cut: suppressing non-delimited lines makes sense\n\tonly when operating on fields" + Help);
        if (delimiter is { Length: > 1 }) return Fail("cut: the delimiter must be a single character" + Help);
        var ranges = new List<(int From, int To)>();
        foreach (var part in list.Split([',', ' ']))
        {
            var m = Regex.Match(part, @"\A(\d*)(-?)(\d*)\z");
            if (!m.Success || (m.Groups[1].Value == "" && m.Groups[3].Value == ""))
                return Fail($"cut: invalid {(mode == 'f' ? "field value" : "byte or character position")} ‘{part}’{Help}");
            int Value(string v, int fallback) => v == "" ? fallback : int.TryParse(v, out var n) ? n : int.MaxValue;
            var from = Value(m.Groups[1].Value, 1);
            var to = m.Groups[2].Value == "" ? from : Value(m.Groups[3].Value, int.MaxValue);
            if (from == 0) return Fail($"cut: {(mode == 'f' ? "fields are" : "byte/character positions are")} numbered from 1{Help}");
            if (to < from) return Fail("cut: invalid decreasing range" + Help);
            ranges.Add((from, to));
        }
        bool Wanted(int n) => ranges.Any(r => n >= r.From && n <= r.To) != options.Has('C');
        var split = delimiter is null ? '\t' : delimiter.Length == 0 ? '\0' : delimiter[0];
        var between = options.Of('O');
        var end = options.Has('z') ? '\0' : '\n';
        var source = Input(options.Operands, stdin, user, n => $"cut: {n}");
        var lines = end == '\n' ? Lines(source.Output) : [.. source.Output.TrimEnd('\0').Split('\0')];
        var picked = mode != 'f'
            ? lines.Select(Letters)
            : lines.Where(l => !options.Has('s') || l.Contains(split))
                .Select(l => !l.Contains(split) ? l : string.Join(between ?? split.ToString(), l.Split(split).Where((_, i) => Wanted(i + 1))));
        return source with { Output = string.Concat(picked.Select(l => l + end)) };

        // --output-delimiter stands between the ranges that were asked for, not between the letters.
        string Letters(string line)
        {
            var text = new StringBuilder();
            for (var i = 0; i < line.Length; i++)
            {
                if (!Wanted(i + 1)) continue;
                var starts = !options.Has('C') && ranges.Exists(r => r.From == i + 1) && !ranges.Exists(r => r.From < i + 1 && r.To >= i + 1);
                if (between is not null && text.Length > 0 && (starts || !Wanted(i))) text.Append(between);
                text.Append(line[i]);
            }
            return text.ToString();
        }
    }

    private static Result Tr(List<string> args, string stdin)
    {
        const string Help = "\nTry 'tr --help' for more information.";
        var options = new GivenOptions();
        if (ReadOptions("tr", args, "dscCt", "", "delete=d squeeze-repeats=s complement=c truncate-set1=t", options, stops: true) is { } wrong) return wrong;
        var (delete, squeeze, complement) = (options.Has('d'), options.Has('s'), options.Has('c') || options.Has('C'));
        var sets = options.Operands;
        if (sets.Count == 0) return Fail("tr: missing operand" + Help);
        if (sets.Count == 1 && delete == squeeze)
            return Fail($"tr: missing operand after ‘{sets[0]}’\nTwo strings must be given when {(delete ? "both deleting and squeezing repeats" : "translating")}.{Help}");
        if (sets.Count > 2 || (sets.Count == 2 && delete && !squeeze)) return Fail($"tr: extra operand ‘{sets[^1]}’{Help}");
        if (sets.Select(TrBackwards).FirstOrDefault(r => r is not null) is { } backwards)
            return Fail($"tr: range-endpoints of '{backwards}' are in reverse collating sequence order");
        var from = TrSet(sets[0]);
        // "[x*]" fills the second set up to the length of the first, and "[x*3]" is xxx.
        var to = sets.Count > 1 ? Regex.Replace(sets[1], @"\[(\\?.)\*(\d*)\]", m => string.Concat(Enumerable.Repeat(m.Groups[1].Value,
            m.Groups[2].Value.Length > 0 && Whole(m.Groups[2].Value, out var times) && times > 0 ? Math.Min(times, 1000) : Math.Max(0, from.Length - TrSet(sets[1].Remove(m.Index, m.Length)).Length)))) : "";
        to = TrSet(to);
        if (options.Has('t') && to.Length < from.Length && to.Length > 0) from = from[..to.Length];
        bool First(char c) => from.Contains(c) != complement;
        IEnumerable<char> text = stdin;
        if (delete) text = text.Where(c => !First(c));
        else if (sets.Count > 1)
        {
            if (to.Length == 0) return Fail("tr: when not truncating set1, string2 must be non-empty");
            text = text.Select(c => !First(c) ? c : complement ? to[^1] : to[Math.Min(from.LastIndexOf(c), to.Length - 1)]);
        }
        if (!squeeze) return new Result(new string(text.ToArray()));
        var squeezed = new StringBuilder();
        var repeats = sets.Count > 1 ? to : from;
        var negate = sets.Count == 1 && complement;
        foreach (var c in text)
            if (squeezed.Length == 0 || squeezed[^1] != c || repeats.Contains(c) == negate) squeezed.Append(c);
        return new Result(squeezed.ToString());
    }

    // A range such as z-a, or null when there is none.
    private static string? TrBackwards(string set) =>
        Regex.Matches(Regex.Replace(set, @"\[:\w+:\]|\\.", "\n"), "([a-zA-Z0-9])-([a-zA-Z0-9])").FirstOrDefault(m => m.Groups[1].Value[0] > m.Groups[2].Value[0])?.Value;

    /// <summary>Expands the ranges, classes and escapes of a tr set.</summary>
    private static string TrSet(string set)
    {
        var ascii = Enumerable.Range(0, 128).Select(i => (char)i).ToList();
        set = Regex.Replace(set, @"\[=(.)=\]", "$1");
        set = Regex.Replace(set, @"\[:(upper|lower|digit|alpha|alnum|space|punct|blank|cntrl|xdigit|graph|print):\]", m => new string(ascii.Where(c => m.Groups[1].Value switch
        {
            "upper" => char.IsAsciiLetterUpper(c),
            "lower" => char.IsAsciiLetterLower(c),
            "digit" => char.IsAsciiDigit(c),
            "alpha" => char.IsAsciiLetter(c),
            "alnum" => char.IsAsciiLetterOrDigit(c),
            "space" => c is ' ' or >= '\t' and <= '\r',
            "blank" => c is ' ' or '\t',
            "cntrl" => char.IsControl(c),
            "xdigit" => char.IsAsciiHexDigit(c),
            "graph" => c is > ' ' and < '\x7f',
            "print" => c is >= ' ' and < '\x7f',
            _ => char.IsPunctuation(c) || char.IsSymbol(c),
        }).ToArray()).Replace("\\", "\\\\").Replace("-", "\\-"));
        var chars = new List<(char Value, bool Escaped)>();
        for (var i = 0; i < set.Length; i++)
        {
            if (set[i] != '\\' || i + 1 >= set.Length) { chars.Add((set[i], false)); continue; }
            var c = set[++i];
            // \101 is a character by its number in octal.
            var end = i;
            while (end < set.Length && end - i < 3 && set[end] is >= '0' and <= '7') end++;
            if (end > i)
            {
                chars.Add(((char)(Convert.ToInt32(set[i..end], 8) & 0xFF), true));
                i = end - 1;
                continue;
            }
            chars.Add((c switch { 'n' => '\n', 't' => '\t', 'r' => '\r', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'v' => '\v', _ => c }, true));
        }
        var result = new StringBuilder();
        for (var i = 0; i < chars.Count; i++)
        {
            if (i + 2 < chars.Count && chars[i + 1] == ('-', false) && chars[i + 2].Value >= chars[i].Value)
            {
                for (int c = chars[i].Value; c <= chars[i + 2].Value; c++) result.Append((char)c);
                i += 2;
            }
            else result.Append(chars[i].Value);
        }
        return result.ToString();
    }

    // ---- laying out and counting ---------------------------------------------------------------

    private Result Nl(List<string> args, string stdin, string user)
    {
        var options = new GivenOptions();
        if (ReadOptions("nl", args, "p", "bdfhilnsvw", "body-numbering=b section-delimiter=d footer-numbering=f header-numbering=h line-increment=i join-blank-lines=l number-format=n no-renumber=p "
            + "number-separator=s starting-line-number=v number-width=w", options) is { } wrong) return wrong;
        var style = options.Of('b') ?? "t";
        if (style is not ("a" or "t" or "n") && !style.StartsWith('p')) return Missing("nl", $"invalid body numbering style: ‘{style}’");
        var format = options.Of('n') ?? "rn";
        if (format is not ("ln" or "rn" or "rz")) return Missing("nl", $"invalid line numbering format: ‘{format}’");
        int width = 6, step = 1, number = 1;
        if (options.Of('w') is { } w && (!Whole(w, out width) || width is 0 or > 1000)) return Fail($"nl: invalid line number field width: ‘{w}’");
        if (options.Of('i') is { } by && !int.TryParse(by, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out step)) return Fail($"nl: invalid line number increment: ‘{by}’");
        if (options.Of('v') is { } from && !int.TryParse(from, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)) return Fail($"nl: invalid starting line number: ‘{from}’");
        var separator = options.Of('s') ?? "\t";
        var pattern = style[0] == 'p' ? PosixPattern.Compile(style[1..], false, PatternReader.Grep, out _) : null;
        return Filter(options.Operands, stdin, user, n => $"nl: {n}", lines => lines.Select(line =>
        {
            if (!(style[0] switch { 'a' => true, 't' => line.Length > 0, 'p' => pattern?.IsMatch(line) == true, _ => false }))
                return new string(' ', width + separator.Length) + line;
            var shown = number.ToString(CultureInfo.InvariantCulture);
            number = unchecked(number + step);
            return (format switch { "ln" => shown.PadRight(width), "rz" => shown.PadLeft(width, '0'), _ => shown.PadLeft(width) }) + separator + line;
        }).ToList());
    }

    private Result Column(List<string> args, string stdin, string user)
    {
        var options = new GivenOptions();
        if (ReadOptions("column", args, "txenL", "sNocR", "table=t separator=s output-separator=o table-columns=N output-width=c table-right=R fillrows=x", options) is { } wrong) return wrong;
        var separators = options.Of('s');
        var source = Input(options.Operands, stdin, user, n => $"column: {n}");
        var lines = Lines(source.Output).Where(l => l.Trim().Length > 0).ToList();
        if (options.Has('t'))
        {
            var rows = lines.Select(l => separators is null
                ? l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
                : l.Split(separators.ToCharArray())).ToList();
            if (options.Of('N') is { } names) rows.Insert(0, names.Split(','));
            var widths = Enumerable.Range(0, rows.Select(r => r.Length).DefaultIfEmpty().Max())
                .Select(c => rows.Max(r => c < r.Length ? r[c].Length : 0)).ToList();
            var right = (options.Of('R') ?? "").Split(',').Select(n => Whole(n, out var number) ? number - 1 : -1).ToHashSet();
            var gap = options.Of('o') ?? "  ";
            // Every row gets all the columns, so a short one is filled up to where the last begins.
            return source with { Output = Join(rows.Select(r => string.Join(gap, widths.Select((width, c) => (Text: c < r.Length ? r[c] : "", width, c))
                .Select(v => right.Contains(v.c) ? v.Text.PadLeft(v.width) : v.c == widths.Count - 1 ? v.Text : v.Text.PadRight(v.width))))) };
        }
        if (lines.Count == 0) return source with { Output = "" };
        // Without -t the lines fill the screen downwards, or 80 columns in a file, padded with tabs.
        var width = (lines.Max(l => l.Length) / 8 + 1) * 8;
        var across = Math.Max(1, (_toTerminal ? ScreenColumns : 80) / width);
        var down = (lines.Count + across - 1) / across;
        return source with
        {
            Output = Join(Enumerable.Range(0, down).Select(row =>
            {
                var cells = lines.Where((_, i) => i % down == row).ToList();
                return string.Concat(cells.Select((v, c) => c == cells.Count - 1 ? v : v + new string('\t', (width - v.Length + 7) / 8)));
            })),
        };
    }

    private Result Seq(List<string> args)
    {
        const string failMessage = "\nTry 'seq --help' for more information.";

        if (args.Count == 0) return Fail($"seq: missing operand{failMessage}");

        if (args.Count > 3) return Fail($"seq: extra operand ‘{args[3]}’{failMessage}");

        var numbers = new List<long>();
        foreach (var arg in args)
        {
            if (!long.TryParse(arg, NumberStyles.AllowLeadingWhite | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
            {
                return Fail($"seq: invalid floating point argument: ‘{arg}’{failMessage}");
            }
            numbers.Add(number);
        }

        if (args.Count == 1) return Seq(numbers[0]);
        if (args.Count == 2) return Seq(numbers[0], numbers[1]);
        if (numbers[1] == 0) return Fail($"seq: invalid Zero increment value: ‘{args[1]}’{failMessage}");
        return Seq(numbers[0], numbers[1], numbers[2]);
    }

    private Result Seq(long last) => Seq(1, 1, last);
    private Result Seq(long start, long last) => Seq(start, 1, last);
    private Result Seq(long start, long step, long last)
    {
        // Int128, so that the distance between two huge numbers cannot wrap around.
        var gap = (Int128)last - start;
        // A step that points away from the last number prints nothing.
        var count = gap != 0 && (gap > 0) != (step > 0) ? 0 : gap / step + 1;
        if (count > 10000)
            return Missing("seq", "too many numbers");

        var result = new StringBuilder();
        var number = (Int128)start;
        for (var i = 0; i < count; i++)
        {
            result.Append(CultureInfo.InvariantCulture, $"{number}\n");
            number += step;
        }
        return new Result(result.ToString());
    }
}
