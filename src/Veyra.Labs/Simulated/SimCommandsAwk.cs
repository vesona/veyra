using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// awk as people use it on a server: patterns and actions, fields, variables, arrays, sums, print and printf,
/// "if", "?:", "while" and the two kinds of "for". No functions of your own, no getline and no redirection.
/// </summary>
public sealed partial class SimCommands
{
    private const string AwkUnsupported = "awk: the simulated server does not have this part of awk";

    private Result Awk(List<string> args, string stdin, string user)
    {
        var interpreter = new AwkInterpreter();
        try { return RunAwk(interpreter, args, stdin, user); }
        catch (AwkException problem) { return Fail(problem.Message, 2); }
        catch (ArgumentException) { return Fail("awk: regular expression compile failed", 2); }
    }

    private Result RunAwk(AwkInterpreter interpreter, List<string> args, string stdin, string user)
    {
        var i = 0;
        for (; i < args.Count && args[i].Length > 1 && args[i][0] == '-'; i++)
        {
            if (args[i].StartsWith("-F", StringComparison.Ordinal))
                interpreter.Set("FS", args[i].Length > 2 ? args[i][2..] : ++i < args.Count ? args[i] : "");
            else if (args[i] == "-v" && i + 1 < args.Count && args[i + 1].IndexOf('=') is var equals and > 0)
            {
                interpreter.Set(args[i + 1][..equals], args[i + 1][(equals + 1)..]);
                i++;
            }
            else return Fail(AwkUnsupported, 2);
        }
        if (i >= args.Count) return Fail("Usage: mawk [Options] [Program] [file ...]", 2);
        interpreter.Read(args[i]);
        var files = args.Skip(i + 1).ToList();
        var source = new Result("");
        // A program with only BEGIN reads no input at all.
        if (interpreter.ReadsInput)
            source = Input(files, stdin, user, n => $"awk: cannot open {n}", 2);
        var errors = source.Error.Replace(": No such", " (No such").Replace("directory\n", "directory)\n");
        var output = interpreter.Run(Lines(source.Output));
        // What print sent to a file, with > or >>.
        foreach (var (name, (append, text)) in interpreter.Files)
            if (name == "/dev/stderr") errors += text;
            else if (name == "/dev/stdout") output += text;
            else if (Write(Full(name), text.ToString(), user, append) is { } why) return Fail($"awk: cannot open \"{name}\" for output ({why})", 2);
        return new Result(output, interpreter.ExitCode ?? source.Code, errors);
    }

    private sealed class AwkException(string message) : Exception(message);

    private readonly record struct AwkValue(string Text, double Number, bool IsNumber, bool Literal)
    {
        public static AwkValue Of(double number) => new("", number, true, false);
        public static AwkValue Of(bool truth) => Of(truth ? 1 : 0);
        /// <summary>Text from the input, which counts as a number when it looks like one.</summary>
        public static AwkValue Of(string text) => new(text, 0, false, false);
        public static AwkValue Quoted(string text) => new(text, 0, false, true);

        public string AsText => !IsNumber ? Text ?? ""
            : Number == Math.Floor(Number) && Math.Abs(Number) < 1e16 ? ((long)Number).ToString(CultureInfo.InvariantCulture)
            : Number.ToString("g6", CultureInfo.InvariantCulture);

        public bool LooksNumeric => IsNumber || (!Literal && double.TryParse(Text ?? "", NumberStyles.Float, CultureInfo.InvariantCulture, out _));

        public double AsNumber
        {
            get
            {
                if (IsNumber) return Number;
                var match = Regex.Match(Text ?? "", @"\A\s*[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?");
                return match.Success && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0;
            }
        }

        private bool Blank => !IsNumber && !Literal && Text is null;

        /// <summary>A name that nothing has been put in, which is both "" and 0.</summary>
        public static AwkValue Unset => new(null!, 0, false, false);

        public static bool Numbers(AwkValue left, AwkValue right) =>
            (left.LooksNumeric || left.Blank) && (right.LooksNumeric || right.Blank) && !(left.Blank && right.Blank);

        public bool Truth => IsNumber ? Number != 0 : !Literal && LooksNumeric ? AsNumber != 0 : (Text ?? "").Length > 0;
    }

    // A node of the program: what it is, the text it holds, and what stands under it.
    private sealed record AwkNode(string Kind, string Text = "", params AwkNode[] Parts);

    private sealed record AwkRule(string When, AwkNode? Test, AwkNode? Action);

    private sealed class AwkInterpreter
    {
        private const int MostSteps = 200_000, MostOutput = 200_000, MostDepth = 60;
        private readonly Dictionary<string, AwkValue> _variables = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, AwkValue>> _arrays = new(StringComparer.Ordinal);
        private readonly List<AwkRule> _rules = [];
        private readonly StringBuilder _output = new();

        /// <summary>Each file print was sent to: whether it is added to, and the text.</summary>
        public Dictionary<string, (bool Append, StringBuilder Text)> Files { get; } = new(StringComparer.Ordinal);
        private List<(string Kind, string Text)> _tokens = [];
        private string _record = "";
        private List<string> _fields = [];
        private int _at, _steps, _depth, _signs;
        private bool _next, _break, _continue;

        /// <summary>What "exit" asked for, or null.</summary>
        public int? ExitCode { get; private set; }
        private bool _exiting;

        // Whether something has said to leave the statements being run.
        private bool Leaving => _next || _break || _continue || _exiting;

        public bool ReadsInput => _rules.Any(r => r.When != "BEGIN");

        public void Set(string name, string value)
        {
            if (name is "ORS" or "RS" or "NF") throw new AwkException(AwkUnsupported);
            _variables[name] = AwkValue.Of(value.Replace("\\t", "\t").Replace("\\n", "\n"));
        }

        // ---- reading the program -----------------------------------------------------------

        public void Read(string program)
        {
            _tokens = Split(program);
            while (true)
            {
                while (Is(";") || Is("\n")) _at++;
                if (_at >= _tokens.Count) break;
                var when = "";
                AwkNode? test = null;
                if (Peek is ("name", "BEGIN" or "END")) when = _tokens[_at++].Text;
                else if (!Is("{")) test = Expression();
                if (Is(",")) throw new AwkException(AwkUnsupported);
                var action = Is("{") ? Statement() : null;
                if (action is null && (when.Length > 0 || (_at < _tokens.Count && !Is(";") && !Is("\n")))) throw new AwkException("awk: line 1: syntax error");
                _rules.Add(new AwkRule(when, test, action));
            }
            if (_rules.Count == 0) throw new AwkException("awk: line 1: missing program");
        }

        private static List<(string, string)> Split(string program)
        {
            var tokens = new List<(string Kind, string Text)>();
            for (var i = 0; i < program.Length; i++)
            {
                var c = program[i];
                if (c is ' ' or '\t' or '\r') continue;
                if (c == '\\' && i + 1 < program.Length && program[i + 1] == '\n') { i++; continue; }
                if (c == '#')
                {
                    while (i + 1 < program.Length && program[i + 1] != '\n') i++;
                    continue;
                }
                if (c == '"')
                {
                    var text = new StringBuilder();
                    for (i++; i < program.Length && program[i] != '"'; i++)
                    {
                        if (program[i] == '\\' && i + 1 < program.Length)
                        {
                            var escaped = program[++i];
                            text.Append(escaped switch { 'n' => '\n', 't' => '\t', _ => escaped });
                        }
                        else text.Append(program[i]);
                    }
                    if (i >= program.Length) throw new AwkException("awk: line 1: runaway string constant");
                    tokens.Add(("string", text.ToString()));
                }
                else if (c == '/' && !(tokens.Count > 0 && tokens[^1] is ("number" or "string" or "name", _) or (_, ")" or "]")))
                {
                    var start = ++i;
                    while (i < program.Length && program[i] != '/') i += program[i] == '\\' ? 2 : 1;
                    if (i >= program.Length) throw new AwkException("awk: line 1: runaway regular expression");
                    tokens.Add(("regex", program[start..i].Replace("\\/", "/")));
                }
                else if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < program.Length && char.IsAsciiDigit(program[i + 1])))
                {
                    var start = i;
                    while (i + 1 < program.Length && (char.IsAsciiDigit(program[i + 1]) || program[i + 1] == '.')) i++;
                    tokens.Add(("number", program[start..(i + 1)]));
                }
                else if (char.IsAsciiLetter(c) || c == '_')
                {
                    var start = i;
                    while (i + 1 < program.Length && (char.IsAsciiLetterOrDigit(program[i + 1]) || program[i + 1] == '_')) i++;
                    tokens.Add(("name", program[start..(i + 1)]));
                }
                else
                {
                    string[] pairs = ["==", "!=", "<=", ">=", "&&", "||", "!~", "++", "--", "+=", "-=", "*=", "/=", ">>"];
                    var two = i + 1 < program.Length ? program.Substring(i, 2) : "";
                    if (pairs.Contains(two)) { tokens.Add(("sign", two)); i++; }
                    else if ("{}()[];,\n+-*/%<>=!~$|?:".Contains(c)) tokens.Add(("sign", c.ToString()));
                    else throw new AwkException(AwkUnsupported);
                }
            }
            return tokens;
        }

        private (string Kind, string Text) Peek => _at < _tokens.Count ? _tokens[_at] : ("end", "");
        private bool Is(string sign) => Peek.Kind == "sign" && Peek.Text == sign;

        private void Expect(string sign)
        {
            if (!Is(sign)) throw new AwkException("awk: line 1: syntax error");
            _at++;
        }

        private void SkipLines()
        {
            while (Is("\n") || Is(";")) _at++;
        }

        private bool Ends => _at >= _tokens.Count || Is(";") || Is("\n") || Is("}");

        private AwkNode Statement()
        {
            if (++_depth > MostDepth) throw new AwkException(AwkUnsupported);
            try
            {
                if (Is("{"))
                {
                    _at++;
                    var parts = new List<AwkNode>();
                    SkipLines();
                    while (!Is("}"))
                    {
                        if (_at >= _tokens.Count) throw new AwkException("awk: line 1: missing }");
                        parts.Add(Statement());
                        // A "}" ends a statement by itself.
                        if (!Ends && _tokens[_at - 1] is not ("sign", "}")) throw new AwkException("awk: line 1: syntax error");
                        SkipLines();
                    }
                    _at++;
                    return new AwkNode("block", "", [.. parts]);
                }
                var (kind, text) = Peek;
                if (kind == "name" && text is "print" or "printf")
                {
                    _at++;
                    var items = new List<AwkNode>();
                    // printf("...", a) has its list in brackets.
                    var bracketed = Is("(") && Closes(_at) is var close && (close + 1 >= _tokens.Count || _tokens[close + 1].Text is ";" or "\n" or "}" or ">" or ">>");
                    if (bracketed) _at++;
                    while (bracketed ? !Is(")") : !Ends && !Is(">") && !Is(">>") && !Is("|"))
                    {
                        items.Add(Expression(noGreater: !bracketed));
                        if (!Is(",")) break;
                        _at++;
                        SkipLines();
                    }
                    if (bracketed) Expect(")");
                    if (Is("|")) throw new AwkException(AwkUnsupported);
                    var print = new AwkNode(text, "", [.. items]);
                    if (!Is(">") && !Is(">>")) return print;
                    var op = _tokens[_at++].Text;
                    return new AwkNode("to", op, print, Expression(noGreater: true));
                }
                if (kind == "name" && text == "if")
                {
                    _at++;
                    Expect("(");
                    var test = Expression();
                    Expect(")");
                    SkipLines();
                    var then = Statement();
                    var back = _at;
                    SkipLines();
                    if (Peek is not ("name", "else"))
                    {
                        _at = back;
                        return new AwkNode("if", "", test, then);
                    }
                    _at++;
                    SkipLines();
                    return new AwkNode("if", "", test, then, Statement());
                }
                if (kind == "name" && text == "for")
                {
                    _at++;
                    Expect("(");
                    // "for (key in array)", or "for (i = 1; i < NF; i++)".
                    if (_at + 1 >= _tokens.Count || _tokens[_at + 1] is not ("name", "in"))
                    {
                        var first = Expression();
                        Expect(";");
                        var until = Expression();
                        Expect(";");
                        var step = Expression();
                        Expect(")");
                        SkipLines();
                        return new AwkNode("loop", "", first, until, step, Statement());
                    }
                    var key = Name();
                    _at++;
                    var array = Name();
                    Expect(")");
                    SkipLines();
                    return new AwkNode("for", key, new AwkNode("array", array), Statement());
                }
                if (kind == "name" && text == "while")
                {
                    _at++;
                    Expect("(");
                    var test = Expression();
                    Expect(")");
                    SkipLines();
                    var nothing = new AwkNode("number", "0");
                    return new AwkNode("loop", "", nothing, test, nothing, Statement());
                }
                if (kind == "name" && text is "break" or "continue")
                {
                    _at++;
                    return new AwkNode(text);
                }
                if (kind == "name" && text == "exit")
                {
                    _at++;
                    return Ends ? new AwkNode("exit") : new AwkNode("exit", "", Expression());
                }
                if (kind == "name" && text == "delete")
                {
                    _at++;
                    var array = Name();
                    if (!Is("[")) return new AwkNode("delete", array);
                    _at++;
                    var index = Expression();
                    Expect("]");
                    return new AwkNode("delete", array, index);
                }
                if (kind == "name" && text == "next")
                {
                    _at++;
                    return new AwkNode("next");
                }
                if (kind == "name" && text is "do" or "getline" or "function")
                    throw new AwkException(AwkUnsupported);
                return Expression();
            }
            finally { _depth--; }
        }

        // Where the bracket opened at "from" is closed.
        private int Closes(int from)
        {
            var depth = 0;
            for (var i = from; i < _tokens.Count; i++)
                if (_tokens[i] is ("sign", "(")) depth++;
                else if (_tokens[i] is ("sign", ")") && --depth == 0) return i;
            return _tokens.Count;
        }

        private string Name()
        {
            if (Peek.Kind != "name") throw new AwkException("awk: line 1: syntax error");
            return _tokens[_at++].Text;
        }

        private AwkNode Expression(bool noGreater = false)
        {
            if (++_depth > MostDepth) throw new AwkException(AwkUnsupported);
            try
            {
                var left = Level(0, noGreater);
                if (Is("?"))
                {
                    _at++;
                    var yes = Expression(noGreater);
                    Expect(":");
                    return new AwkNode("choose", "", left, yes, Expression(noGreater));
                }
                if (Peek is not ("sign", "=" or "+=" or "-=" or "*=" or "/=")) return left;
                if (left.Kind == "var" && left.Text == "NF") throw new AwkException(AwkUnsupported);
                if (left.Kind is not ("var" or "element" or "field")) throw new AwkException("awk: line 1: syntax error");
                var op = _tokens[_at++].Text;
                return new AwkNode("assign", op, left, Expression(noGreater));
            }
            finally { _depth--; }
        }

        private static readonly string[][] AwkLevels = [["||"], ["&&"], ["~", "!~"], ["==", "!=", "<", "<=", ">", ">="], [], ["+", "-"], ["*", "/", "%"]];

        private AwkNode Level(int level, bool noGreater)
        {
            if (level == AwkLevels.Length) return Unary();
            var left = Level(level + 1, noGreater);
            // Two values side by side are joined.
            if (level == 4)
            {
                while (Peek.Kind is "number" or "string" || (Peek is ("name", var word) && word != "in") || Is("$") || Is("("))
                    left = new AwkNode("join", "", left, Level(level + 1, noGreater));
                return left;
            }
            while (Peek.Kind == "sign" && AwkLevels[level].Contains(Peek.Text) && !(noGreater && Peek.Text == ">"))
            {
                var op = _tokens[_at++].Text;
                SkipLines();
                left = new AwkNode("binary", op, left, Level(level + 1, noGreater));
            }
            // "key in array" binds just looser than ~ and !~.
            while (level == 2 && Peek is ("name", "in"))
            {
                _at++;
                left = new AwkNode("has", Name(), left);
            }
            return left;
        }

        // Signs and $ follow one another without a bracket, so they are counted by themselves.
        private AwkNode Signed(Func<AwkNode> next)
        {
            if (++_signs > MostDepth) throw new AwkException(AwkUnsupported);
            try { return next(); }
            finally { _signs--; }
        }

        private AwkNode Unary()
        {
            if (Is("!") || Is("-")) return new AwkNode("unary", _tokens[_at++].Text, Signed(Unary));
            if (Is("++") || Is("--"))
            {
                var op = _tokens[_at++].Text;
                return new AwkNode("before", op, Signed(Unary));
            }
            var value = Primary();
            if (Is("++") || Is("--")) return new AwkNode("after", _tokens[_at++].Text, value);
            return value;
        }

        private AwkNode Primary()
        {
            var (kind, text) = Peek;
            _at++;
            switch (kind)
            {
                case "number": return new AwkNode("number", text);
                case "string": return new AwkNode("string", text);
                case "regex": return new AwkNode("regex", text);
                case "sign" when text == "$": return new AwkNode("field", "", Signed(Primary));
                case "sign" when text == "(":
                    var inside = Expression();
                    Expect(")");
                    return inside;
                case "name":
                    if (Is("["))
                    {
                        _at++;
                        var index = Expression();
                        Expect("]");
                        return new AwkNode("element", text, index);
                    }
                    if (text is "length" or "toupper" or "tolower" or "substr" or "int" or "index" or "sub" or "gsub" or "split" or "sprintf")
                    {
                        var parts = new List<AwkNode>();
                        if (Is("("))
                        {
                            _at++;
                            while (!Is(")"))
                            {
                                parts.Add(Expression());
                                if (!Is(",")) break;
                                _at++;
                            }
                            Expect(")");
                        }
                        return new AwkNode("call", text, [.. parts]);
                    }
                    // What is not here must say so, not read as an empty variable.
                    if (Is("(") || text is "ORS" or "RS" or "FNR" or "FILENAME" or "SUBSEP" or "RSTART" or "RLENGTH" or "ENVIRON" or "ARGV" or "ARGC"
                        or "match" or "rand" or "srand" or "systime" or "strftime" or "exit" or "getline" or "in" or "break" or "continue")
                        throw new AwkException(AwkUnsupported);
                    return new AwkNode("var", text);
                default: throw new AwkException("awk: line 1: syntax error");
            }
        }

        // ---- running it ---------------------------------------------------------------------

        public string Run(List<string> lines)
        {
            foreach (var rule in _rules.Where(r => r.When == "BEGIN")) Do(rule.Action!);
            var number = 0;
            if (!_exiting && _rules.Any(r => r.When != "BEGIN"))
                foreach (var line in lines)
                {
                    Take(line);
                    _variables["NR"] = AwkValue.Of(++number);
                    _next = false;
                    foreach (var rule in _rules.Where(r => r.When.Length == 0))
                    {
                        if (rule.Test is not null && !Test(rule.Test)) continue;
                        if (rule.Action is null) Write(_record + "\n");
                        else Do(rule.Action);
                        if (_next || _exiting) break;
                    }
                    if (_exiting) break;
                }
            // "exit" still runs END, and an "exit" in END ends there.
            _next = _exiting = false;
            foreach (var rule in _rules.Where(r => r.When == "END")) Do(rule.Action!);
            return _output.ToString();
        }

        private void Write(string text)
        {
            _output.Append(text);
            if (_output.Length > MostOutput) throw new AwkException("awk: the simulated server stops output this long");
        }

        private void Count()
        {
            if (++_steps > MostSteps) throw new AwkException("awk: the simulated server stops a program that runs this long");
        }

        private string Variable(string name, string otherwise) => _variables.TryGetValue(name, out var value) ? value.AsText : otherwise;

        private void Take(string line)
        {
            _record = line;
            var separator = Variable("FS", " ");
            _fields = Fields(line, separator);
            _variables["NF"] = AwkValue.Of(_fields.Count);
        }

        private void Do(AwkNode node)
        {
            Count();
            if (Leaving) return;
            switch (node.Kind)
            {
                case "block":
                    foreach (var part in node.Parts) Do(part);
                    break;
                case "print":
                    Write(node.Parts.Length == 0 ? _record + "\n"
                        : string.Join(Variable("OFS", " "), node.Parts.Select(p => Value(p).AsText)) + "\n");
                    break;
                case "printf":
                    if (node.Parts.Length == 0) throw new AwkException("awk: line 1: no arguments in call to printf");
                    Write(Format(Value(node.Parts[0]).AsText, node.Parts.Skip(1).Select(p => Value(p)).ToList()));
                    break;
                case "to":
                    var name = Value(node.Parts[1]).AsText;
                    var mark = _output.Length;
                    Do(node.Parts[0]);
                    if (!Files.TryGetValue(name, out var file)) Files[name] = file = (node.Text == ">>", new StringBuilder());
                    file.Text.Append(_output, mark, _output.Length - mark);
                    _output.Length = mark;
                    break;
                case "if":
                    if (Test(node.Parts[0])) Do(node.Parts[1]);
                    else if (node.Parts.Length > 2) Do(node.Parts[2]);
                    break;
                case "for":
                    foreach (var key in Array(node.Parts[0].Text).Keys.ToList())
                    {
                        _variables[node.Text] = AwkValue.Of(key);
                        Do(node.Parts[1]);
                        _continue = false;
                        if (_break || _next || _exiting) break;
                    }
                    _break = false;
                    break;
                case "loop":
                    // Count() in Value stops a loop that never ends.
                    for (Value(node.Parts[0]); Test(node.Parts[1]); Value(node.Parts[2]))
                    {
                        Do(node.Parts[3]);
                        _continue = false;
                        if (_break || _next || _exiting) break;
                    }
                    _break = false;
                    break;
                case "break": _break = true; break;
                case "continue": _continue = true; break;
                case "exit":
                    if (node.Parts.Length > 0) ExitCode = (int)Math.Clamp(Value(node.Parts[0]).AsNumber, 0, 255);
                    else ExitCode ??= 0;
                    _exiting = true;
                    break;
                case "delete":
                    if (node.Parts.Length == 0) Array(node.Text).Clear();
                    else Array(node.Text).Remove(Value(node.Parts[0]).AsText);
                    break;
                case "next": _next = true; break;
                default: Value(node); break;
            }
        }

        private static string Format(string format, List<AwkValue> values)
        {
            var next = 0;
            return Regex.Replace(format, @"%(%|(?<flags>[-+ 0#]*)(?<width>\d{0,3})(\.(?<precision>\d{1,2}))?(?<kind>[sdifgc]))|%", m =>
            {
                if (m.Value == "%%") return "%";
                if (!m.Groups["kind"].Success) throw new AwkException(AwkUnsupported);
                var value = next < values.Count ? values[next++] : AwkValue.Of("");
                var precision = m.Groups["precision"].Success ? int.Parse(m.Groups["precision"].Value, CultureInfo.InvariantCulture) : -1;
                var text = m.Groups["kind"].Value switch
                {
                    "s" => precision >= 0 && precision < value.AsText.Length ? value.AsText[..precision] : value.AsText,
                    "d" or "i" => Math.Truncate(value.AsNumber).ToString("0", CultureInfo.InvariantCulture),
                    "f" => value.AsNumber.ToString("F" + (precision < 0 ? 6 : precision).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
                    "c" => value.IsNumber ? ((char)Math.Clamp(value.Number, 0, 0xFFFF)).ToString() : value.AsText.Length > 0 ? value.AsText[..1] : "",
                    _ => value.AsNumber.ToString("g" + (precision < 0 ? 6 : precision).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
                };
                var width = m.Groups["width"].Value.Length > 0 ? int.Parse(m.Groups["width"].Value, CultureInfo.InvariantCulture) : 0;
                var flags = m.Groups["flags"].Value;
                return flags.Contains('-') ? text.PadRight(width) : flags.Contains('0') && m.Groups["kind"].Value != "s" ? text.PadLeft(width, '0') : text.PadLeft(width);
            });
        }

        private Dictionary<string, AwkValue> Array(string name)
        {
            if (!_arrays.TryGetValue(name, out var array)) _arrays[name] = array = new(StringComparer.Ordinal);
            return array;
        }

        private bool Test(AwkNode node) => node.Kind == "regex" ? Matches(_record, node.Text) : Value(node).Truth;

        private static bool Matches(string text, string pattern) =>
            Regex.IsMatch(text, PosixRegex(pattern, extended: true, out _, escapes: true) ?? throw new ArgumentException("pattern"), RegexOptions.None, TimeSpan.FromMilliseconds(100));

        private int Field(AwkNode node)
        {
            var at = (int)Math.Clamp(Value(node.Parts[0]).AsNumber, -1, 10_000);
            return at >= 0 ? at : throw new AwkException("awk: line 1: negative field index");
        }

        private void Store(AwkNode target, AwkValue value)
        {
            if (target.Kind == "field") SetField(Field(target), value.AsText);
            else if (target.Kind == "element") Array(target.Text)[Value(target.Parts[0]).AsText] = value;
            else _variables[target.Text] = value;
        }

        private AwkValue Value(AwkNode node)
        {
            Count();
            switch (node.Kind)
            {
                case "number": return AwkValue.Of(double.TryParse(node.Text, CultureInfo.InvariantCulture, out var n) ? n : 0);
                case "string": return AwkValue.Quoted(node.Text);
                case "regex": return AwkValue.Of(Matches(_record, node.Text));
                case "var": return _variables.TryGetValue(node.Text, out var held) ? held : AwkValue.Unset;
                case "has": return AwkValue.Of(_arrays.TryGetValue(node.Text, out var table) && table.ContainsKey(Value(node.Parts[0]).AsText));
                case "element": return Array(node.Text).TryGetValue(Value(node.Parts[0]).AsText, out var item) ? item : AwkValue.Unset;
                case "field":
                    var at = Field(node);
                    return AwkValue.Of(at == 0 ? _record : at <= _fields.Count ? _fields[at - 1] : "");
                case "join":
                    var joined = Value(node.Parts[0]).AsText + Value(node.Parts[1]).AsText;
                    return joined.Length <= MostOutput ? AwkValue.Quoted(joined) : throw new AwkException("awk: the simulated server stops a text this long");
                case "unary": return node.Text == "!" ? AwkValue.Of(!Test(node.Parts[0])) : AwkValue.Of(-Value(node.Parts[0]).AsNumber);
                case "before" or "after":
                    var old = Value(node.Parts[0]).AsNumber;
                    var changed = old + (node.Text == "++" ? 1 : -1);
                    Store(node.Parts[0], AwkValue.Of(changed));
                    return AwkValue.Of(node.Kind == "before" ? changed : old);
                case "assign":
                    var given = Value(node.Parts[1]);
                    if (node.Text != "=") given = AwkValue.Of(Sum(node.Text[..1], Value(node.Parts[0]).AsNumber, given.AsNumber));
                    Store(node.Parts[0], given);
                    return given;
                case "call": return Call(node);
                case "choose": return Value(node.Parts[Test(node.Parts[0]) ? 1 : 2]);
                default: return Binary(node);
            }
        }

        private static double Sum(string op, double left, double right) => op switch
        {
            "+" => left + right,
            "-" => left - right,
            "*" => left * right,
            _ => right == 0 ? throw new AwkException("awk: division by zero") : op == "/" ? left / right : left % right,
        };

        private AwkValue Binary(AwkNode node)
        {
            if (node.Text == "&&") return AwkValue.Of(Test(node.Parts[0]) && Test(node.Parts[1]));
            if (node.Text == "||") return AwkValue.Of(Test(node.Parts[0]) || Test(node.Parts[1]));
            var left = Value(node.Parts[0]);
            if (node.Text is "~" or "!~")
            {
                var pattern = node.Parts[1].Kind == "regex" ? node.Parts[1].Text : Value(node.Parts[1]).AsText;
                return AwkValue.Of(Matches(left.AsText, pattern) == (node.Text == "~"));
            }
            var right = Value(node.Parts[1]);
            if (node.Text is "+" or "-" or "*" or "/" or "%") return AwkValue.Of(Sum(node.Text, left.AsNumber, right.AsNumber));
            var order = AwkValue.Numbers(left, right) ? left.AsNumber.CompareTo(right.AsNumber) : string.CompareOrdinal(left.AsText, right.AsText);
            return AwkValue.Of(node.Text switch
            {
                "==" => order == 0, "!=" => order != 0, ">=" => order >= 0, "<=" => order <= 0, ">" => order > 0, _ => order < 0,
            });
        }

        // sub, gsub and split take a pattern and a place to put things, which are not values to work out first.
        private AwkValue Substitute(AwkNode node)
        {
            if (node.Parts.Length is < 2 or > 3) throw new AwkException("awk: line 1: syntax error");
            var target = node.Parts.Length > 2 ? node.Parts[2] : new AwkNode("field", "", new AwkNode("number", "0"));
            if (target.Kind is not ("var" or "element" or "field")) throw new AwkException(AwkUnsupported);
            var pattern = Source(node.Parts[0]);
            var with = Value(node.Parts[1]).AsText;
            var made = 0;
            var text = Value(target).AsText;
            var changed = Regex.Replace(text, pattern, m =>
            {
                if (made > 0 && node.Text == "sub") return m.Value;
                made++;
                // "&" stands for what was found, unless it has a backslash before it.
                var put = Regex.Replace(with, @"\\&|&", found => found.Value == "&" ? m.Value : "&");
                if ((long)put.Length * made > MostOutput) throw new AwkException("awk: the simulated server stops a text this long");
                return put;
            }, RegexOptions.None, TimeSpan.FromMilliseconds(100));
            if (made == 0) return AwkValue.Of(0);
            if (target.Kind != "field") Store(target, AwkValue.Of(changed));
            else SetField(Field(target), changed);
            return AwkValue.Of(made);
        }

        private string Source(AwkNode pattern) =>
            PosixRegex(pattern.Kind == "regex" ? pattern.Text : Value(pattern).AsText, extended: true, out _, escapes: true)
            ?? throw new ArgumentException("pattern");

        private void SetField(int at, string text)
        {
            if (at == 0)
            {
                Take(text);
                return;
            }
            while (_fields.Count < at) _fields.Add("");
            _fields[at - 1] = text;
            _record = string.Join(Variable("OFS", " "), _fields);
            _variables["NF"] = AwkValue.Of(_fields.Count);
        }

        private AwkValue SplitInto(AwkNode node)
        {
            if (node.Parts.Length is < 2 or > 3 || node.Parts[1].Kind != "var") throw new AwkException(AwkUnsupported);
            var text = Value(node.Parts[0]).AsText;
            var separator = node.Parts.Length < 3 ? Variable("FS", " ")
                : node.Parts[2].Kind == "regex" ? node.Parts[2].Text : Value(node.Parts[2]).AsText;
            var parts = Fields(text, separator);
            var array = Array(node.Parts[1].Text);
            array.Clear();
            for (var i = 0; i < parts.Count; i++) array[(i + 1).ToString(CultureInfo.InvariantCulture)] = AwkValue.Of(parts[i]);
            return AwkValue.Of(parts.Count);
        }

        private static List<string> Fields(string line, string separator) =>
            separator == " " ? [.. line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)]
            : line.Length == 0 ? []
            : separator.Length == 1 ? [.. line.Split(separator[0])]
            : [.. Regex.Split(line, PosixRegex(separator, true, out _, escapes: true) ?? Regex.Escape(separator), RegexOptions.None, TimeSpan.FromMilliseconds(100))];

        private AwkValue Call(AwkNode node)
        {
            if (node.Text is "sub" or "gsub") return Substitute(node);
            if (node.Text == "split") return SplitInto(node);
            var given = node.Parts.Select(p => Value(p)).ToList();
            var first = given.Count > 0 ? given[0].AsText : _record;
            switch (node.Text)
            {
                case "length":
                    return AwkValue.Of(node.Parts is [{ Kind: "var" } array] && _arrays.TryGetValue(array.Text, out var held) ? held.Count : first.Length);
                case "toupper": return AwkValue.Quoted(first.ToUpperInvariant());
                case "tolower": return AwkValue.Quoted(first.ToLowerInvariant());
                case "sprintf": return AwkValue.Quoted(Format(first, [.. given.Skip(1)]));
                case "int": return AwkValue.Of(Math.Truncate(given.Count > 0 ? given[0].AsNumber : 0));
                case "index": return AwkValue.Of(given.Count > 1 ? first.IndexOf(given[1].AsText, StringComparison.Ordinal) + 1 : 0);
                default:
                    if (given.Count < 2) throw new AwkException("awk: line 1: not enough arguments to substr");
                    var from = (int)Math.Clamp(given[1].AsNumber, 1, first.Length + 1) - 1;
                    var length = given.Count > 2 ? (int)Math.Clamp(given[2].AsNumber, 0, first.Length - from) : first.Length - from;
                    return AwkValue.Quoted(first.Substring(from, length));
            }
        }
    }
}
