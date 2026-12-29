using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>What awk stops for: the text goes to the error stream, and the code is what awk ends with.</summary>
internal sealed class AwkFault(string message, int code = 2) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>A piece of an awk program: what it is, the text it holds, the line it stands on and what stands under it.</summary>
internal sealed record AwkNode(string Kind, string Text, int Line, params AwkNode[] Parts)
{
    /// <summary>The number a "number" stands for.</summary>
    public double Number { get; init; }
}

/// <summary>A pattern with its action. A second pattern makes it a range, as in NR==2,NR==4.</summary>
internal sealed record AwkRule(string When, AwkNode? Test, AwkNode? Until, AwkNode? Action);

internal sealed record AwkFunction(string Name, List<string> Parameters, AwkNode Body);

/// <summary>
/// Reads an awk program. Rocky's awk is gawk and Ubuntu's is mawk: they read the same language, but gawk has more
/// functions and the two word their complaints differently.
/// </summary>
internal sealed class AwkProgram(bool gawk, string source, string name = "cmd. line")
{
    private readonly record struct Token(string Kind, string Text, int At, int Line);

    // Each function with the fewest and the most values it takes.
    private static readonly Dictionary<string, (int Least, int Most)> Common = new(StringComparer.Ordinal)
    {
        ["length"] = (0, 1), ["substr"] = (2, 3), ["index"] = (2, 2), ["split"] = (2, 4), ["sub"] = (2, 3), ["gsub"] = (2, 3), ["match"] = (2, 3),
        ["sprintf"] = (1, 99), ["toupper"] = (1, 1), ["tolower"] = (1, 1), ["int"] = (1, 1), ["sqrt"] = (1, 1), ["exp"] = (1, 1), ["log"] = (1, 1),
        ["sin"] = (1, 1), ["cos"] = (1, 1), ["atan2"] = (2, 2), ["rand"] = (0, 0), ["srand"] = (0, 1), ["system"] = (1, 1), ["close"] = (1, 2),
        ["fflush"] = (0, 1), ["systime"] = (0, 0), ["strftime"] = (0, 3), ["mktime"] = (1, 2),
    };

    private static readonly Dictionary<string, (int Least, int Most)> OnlyGawk = new(StringComparer.Ordinal)
    {
        ["gensub"] = (3, 4), ["asort"] = (1, 3), ["asorti"] = (1, 3), ["strtonum"] = (1, 1), ["and"] = (2, 99), ["or"] = (2, 99), ["xor"] = (2, 99),
        ["compl"] = (1, 1), ["lshift"] = (2, 2), ["rshift"] = (2, 2), ["typeof"] = (1, 2), ["isarray"] = (1, 1), ["patsplit"] = (2, 4),
    };

    private static readonly HashSet<string> Words = new(StringComparer.Ordinal)
    {
        "BEGIN", "END", "function", "func", "print", "printf", "if", "else", "while", "for", "do", "break", "continue", "next", "nextfile", "exit",
        "return", "delete", "in", "getline", "switch", "case", "default", "BEGINFILE", "ENDFILE",
    };

    private readonly List<Token> _tokens = [];
    private int _at;
    // Which kind of block is being read, since "return" and "next" are only for some.
    private string _inside = "";

    public List<AwkRule> Rules { get; } = [];
    public Dictionary<string, AwkFunction> Functions { get; } = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = [];

    /// <summary>What gawk puts before a complaint about a line.</summary>
    public string At(int line) => $"awk: {name}:{line}:";

    // ---- complaints -----------------------------------------------------------------------------

    // gawk shows the line and points at the place. mawk names what it stopped at.
    private AwkFault Fault(string what, int at, string? mawk = null)
    {
        if (!gawk) return new AwkFault("awk: line 1: " + (mawk ?? what));
        at = Math.Min(at, source.Length);
        var start = at == 0 ? 0 : source.LastIndexOf('\n', at - 1) + 1;
        var end = source.IndexOf('\n', start);
        var line = source[start..(end < 0 ? source.Length : end)];
        // Stopped by a new line, gawk already counts the next one.
        var number = source.AsSpan(0, start).Count('\n') + (at < source.Length && source[at] == '\n' ? 2 : 1);
        return new AwkFault($"{At(number)} {line}\n{At(number)} {new string(' ', at - start)}^ {what}", 1);
    }

    private AwkFault Unexpected()
    {
        var token = Peek;
        if (token.Kind == "end" || token.Text == "\n")
            return Fault("unexpected newline or end of string", token.At, token.Kind == "end" ? "missing } near end of file" : "syntax error at or near end of line");
        return Fault("syntax error", token.At, $"syntax error at or near {token.Text}");
    }

    // ---- words ----------------------------------------------------------------------------------

    private void Split()
    {
        var line = 1;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var start = i;
            void Add(string kind, string text) => _tokens.Add(new Token(kind, text, start, line));
            if (c is ' ' or '\t' or '\r') continue;
            if (c == '\\' && i + 1 < source.Length && source[i + 1] == '\n') { i++; line++; continue; }
            if (c == '#')
            {
                while (i + 1 < source.Length && source[i + 1] != '\n') i++;
                continue;
            }
            if (c == '\n') { Add("sign", "\n"); line++; continue; }
            if (c == '"')
            {
                for (i++; i < source.Length && source[i] is not ('"' or '\n'); i++) if (source[i] == '\\') i++;
                if (i >= source.Length || source[i] == '\n') throw Fault("unterminated string", start, $"runaway string constant {source[start..Math.Min(source.Length, i)]} ...");
                Add("string", Unescape(source[(start + 1)..i], Warn));
            }
            else if (c == '/' && !AfterValue())
            {
                var set = false;
                for (i++; i < source.Length && source[i] != '\n' && (set || source[i] != '/'); i++)
                    if (source[i] == '\\') i++;
                    else if (source[i] == '[' && !set) { set = true; if (i + 1 < source.Length && source[i + 1] == '^') i++; if (i + 1 < source.Length && source[i + 1] == ']') i++; }
                    else if (source[i] == ']') set = false;
                if (i >= source.Length || source[i] == '\n') throw Fault("unterminated regexp", start + 1, $"runaway regular expression {source[start..Math.Min(source.Length, i)]} ...");
                var pattern = source[(start + 1)..i].Replace("\\/", "/", StringComparison.Ordinal);
                if (PosixPattern.Translate(pattern, extended: true, PatternReader.Awk, manyLines: false, out var problem) is null)
                    throw gawk ? new AwkFault($"{At(line)} error: {problem}: /{pattern}/", 1) : new AwkFault($"awk: line 1: regular expression compile failed\n{pattern}");
                Add("regex", pattern);
            }
            else if (char.IsAsciiDigit(c) || c == '.' && i + 1 < source.Length && char.IsAsciiDigit(source[i + 1]))
            {
                i = NumberEnd(i) - 1;
                Add("number", source[start..(i + 1)]);
            }
            else if (char.IsAsciiLetter(c) || c == '_')
            {
                while (i + 1 < source.Length && (char.IsAsciiLetterOrDigit(source[i + 1]) || source[i + 1] == '_')) i++;
                var name = source[start..(i + 1)];
                Add(Words.Contains(name) ? "word" : Common.ContainsKey(name) || gawk && OnlyGawk.ContainsKey(name) ? "call"
                    : i + 1 < source.Length && source[i + 1] == '(' ? "own" : "name", name == "func" ? "function" : name);
            }
            else
            {
                string[] signs = ["**=", "**", "^=", "==", "!=", "<=", ">=", "&&", "||", "!~", "++", "--", "+=", "-=", "*=", "/=", "%=", ">>", "|&"];
                var sign = signs.FirstOrDefault(s => string.CompareOrdinal(source, i, s, 0, s.Length) == 0 && (gawk || s is not ("**" or "**="))) ?? c.ToString();
                if (sign.Length == 1 && !"{}()[];,+-*/%<>=!~$|?:^".Contains(c)) throw c == '@' && gawk ? Fault("syntax error", start) : Fault("syntax error", start, $"unexpected character '{c}'");
                i += sign.Length - 1;
                Add("sign", sign switch { "**" => "^", "**=" => "^=", _ => sign });
            }
        }
        _tokens.Add(new Token("end", "", source.Length, line));

        // After a value "/" divides. Anywhere else it opens a pattern.
        bool AfterValue() => _tokens.Count > 0 && (_tokens[^1].Kind is "number" or "string" or "regex" or "name" or "call" || _tokens[^1] is { Kind: "sign", Text: ")" or "]" or "$" or "++" or "--" });
        void Warn(char letter)
        {
            if (gawk) Warnings.Add($"{At(line)} warning: escape sequence `\\{letter}' treated as plain `{letter}'");
        }
    }

    // Where the number ends that begins here: 12, 1.5, .5, 1e6 or, in gawk, 0x1F.
    private int NumberEnd(int i)
    {
        if (gawk && source[i] == '0' && i + 2 < source.Length && source[i + 1] is 'x' or 'X' && char.IsAsciiHexDigit(source[i + 2]))
        {
            for (i += 2; i < source.Length && char.IsAsciiHexDigit(source[i]);) i++;
            return i;
        }
        void Digits() { while (i < source.Length && char.IsAsciiDigit(source[i])) i++; }
        Digits();
        if (i < source.Length && source[i] == '.') { i++; Digits(); }
        if (i < source.Length && source[i] is 'e' or 'E')
        {
            var sign = i + 1 < source.Length && source[i + 1] is '+' or '-' ? 1 : 0;
            if (i + 1 + sign < source.Length && char.IsAsciiDigit(source[i + 1 + sign])) { i += 1 + sign; Digits(); }
        }
        return i;
    }

    private static double Numeric(string text)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return text[2..].Aggregate(0.0, (sum, c) => sum * 16 + Convert.ToInt32(c.ToString(), 16));
        if (text.Length > 1 && text[0] == '0' && text.All(c => c is >= '0' and <= '7')) return text.Aggregate(0.0, (sum, c) => sum * 8 + (c - '0'));
        return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>What a string means once its backslashes are read, also for "-v name=value".</summary>
    public static string Unescape(string text, Action<char>? unknown = null)
    {
        if (!text.Contains('\\')) return text;
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 >= text.Length) { result.Append(text[i]); continue; }
            var c = text[++i];
            switch (c)
            {
                case 'n': result.Append('\n'); break;
                case 't': result.Append('\t'); break;
                case 'r': result.Append('\r'); break;
                case 'a': result.Append('\a'); break;
                case 'b': result.Append('\b'); break;
                case 'f': result.Append('\f'); break;
                case 'v': result.Append('\v'); break;
                case '\n': break;
                case '\\' or '"': result.Append(c); break;
                // "\/" is a slash, and "\&" keeps its backslash, which sub and gsub read.
                case '/': result.Append('/'); break;
                case '&': result.Append("\\&"); break;
                case >= '0' and <= '7':
                    var code = 0;
                    var end = i;
                    while (end < text.Length && end - i < 3 && text[end] is >= '0' and <= '7') code = code * 8 + text[end++] - '0';
                    i = end - 1;
                    result.Append((char)code);
                    break;
                default:
                    unknown?.Invoke(c);
                    result.Append(c);
                    break;
            }
        }
        return result.ToString();
    }

    // ---- rules ----------------------------------------------------------------------------------

    public void Read()
    {
        Split();
        for (SkipLines(); Peek.Kind != "end"; SkipLines())
        {
            var start = Peek;
            if (IsWord("function")) { Function(); continue; }
            var when = "";
            AwkNode? test = null, until = null;
            if (start.Kind == "word" && start.Text is "BEGIN" or "END" or "BEGINFILE" or "ENDFILE") when = Take().Text;
            else if (!Is("{"))
            {
                test = Expression();
                if (Is(",")) { _at++; SkipNewLines(); until = Expression(); }
            }
            _inside = when;
            AwkNode? action = null;
            if (Is("{")) action = Block();
            else if (when.Length > 0) throw gawk ? new AwkFault($"{At(start.Line)} {when} blocks must have an action part", 1) : Unexpected();
            else if (Peek.Kind != "end" && !Is(";") && !Is("\n")) throw Unexpected();
            Rules.Add(new AwkRule(when, test, until, action));
        }
    }

    private void Function()
    {
        _at++;
        if (Peek.Kind is not ("name" or "own")) throw Unexpected();
        var name = Take().Text;
        Expect("(");
        var parameters = new List<string>();
        while (Peek.Kind == "name")
        {
            parameters.Add(Take().Text);
            if (!Is(",")) break;
            _at++;
            SkipNewLines();
        }
        Expect(")");
        SkipNewLines();
        if (!Is("{")) throw Unexpected();
        if (Functions.ContainsKey(name)) throw new AwkFault(gawk ? $"{At(Peek.Line)} error: function name `{name}' previously defined" : $"awk: line 1: redefinition of function {name}", gawk ? 1 : 2);
        _inside = "function";
        Functions[name] = new AwkFunction(name, parameters, Block());
    }

    private Token Peek => _tokens[_at];
    private Token Take() => _tokens[_at++];
    private bool Is(string sign) => Peek.Kind == "sign" && Peek.Text == sign;
    private bool IsWord(string word) => Peek.Kind == "word" && Peek.Text == word;
    private AwkNode Node(string kind, string text = "", params AwkNode[] parts) => new(kind, text, Peek.Line, parts);

    private void Expect(string sign)
    {
        if (!Is(sign)) throw Unexpected();
        _at++;
    }

    private void SkipLines() { while (Is("\n") || Is(";")) _at++; }
    private void SkipNewLines() { while (Is("\n")) _at++; }

    // The parser calls itself for everything that nests, so a program of ten thousand brackets has to stop here.
    private static void Deep()
    {
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw new AwkFault("awk: the simulated server cannot read a program nested this deep");
    }

    // ---- statements -----------------------------------------------------------------------------

    private AwkNode Block()
    {
        var node = Node("block");
        Expect("{");
        var parts = new List<AwkNode>();
        for (SkipLines(); !Is("}"); SkipLines())
        {
            if (Peek.Kind == "end") throw Unexpected();
            parts.Add(Statement());
        }
        _at++;
        return node with { Parts = [.. parts] };
    }

    // One statement with what ends it: ";", a new line, or the "}" of the block it is in, which stays.
    private AwkNode Statement()
    {
        Deep();
        if (Is("{")) return Block();
        if (Is(";")) { _at++; return Node("block"); }
        var statement = Peek.Kind == "word" ? Worded() : Expression();
        if (statement.Kind is "if" or "while" or "loop" or "for" or "switch") return statement;
        End();
        return statement;
    }

    private void End()
    {
        if (Is(";") || Is("\n")) _at++;
        else if (!Is("}") && Peek.Kind != "end") throw Unexpected();
    }

    // The statement under "if", "while" and the rest, which may stand on the next line.
    private AwkNode Body()
    {
        SkipNewLines();
        return Statement();
    }

    private AwkNode Condition()
    {
        Expect("(");
        var test = Expression();
        Expect(")");
        return test;
    }

    private AwkNode Worded()
    {
        var word = Peek;
        var node = Node(word.Text);
        switch (word.Text)
        {
            case "print" or "printf": return Print();
            case "getline": return Expression();
            case "if":
                _at++;
                var test = Condition();
                var then = Body();
                var back = _at;
                SkipLines();
                if (IsWord("else"))
                {
                    _at++;
                    return node with { Parts = [test, then, Body()] };
                }
                _at = back;
                return node with { Parts = [test, then] };
            case "while":
                _at++;
                var goes = Condition();
                if (Is(";")) { _at++; return node with { Parts = [goes, Node("block")] }; }
                return node with { Parts = [goes, Body()] };
            case "do":
                _at++;
                var repeated = Body();
                SkipLines();
                if (!IsWord("while")) throw Unexpected();
                _at++;
                return node with { Parts = [repeated, Condition()] };
            case "for": return For();
            case "switch": return Switch();
            case "break" or "continue":
                _at++;
                return node;
            case "next" or "nextfile":
                if (gawk && _inside is "BEGIN" or "END") throw new AwkFault($"{At(word.Line)} error: `{word.Text}' used in {_inside} action", 1);
                _at++;
                return node;
            case "exit" or "return":
                if (word.Text == "return" && _inside != "function") throw Fault("`return' used outside function context", word.At, "return outside function body");
                _at++;
                return Is(";") || Is("\n") || Is("}") || Peek.Kind == "end" ? node : node with { Parts = [Expression()] };
            case "delete":
                _at++;
                var bracketed = Is("(");
                if (bracketed) _at++;
                if (Peek.Kind != "name") throw Unexpected();
                var array = Take().Text;
                node = Is("[") ? node with { Text = array, Parts = [Index()] } : node with { Text = array };
                if (bracketed) Expect(")");
                return node;
            default: throw Unexpected();
        }
    }

    private AwkNode For()
    {
        var node = Node("loop");
        _at++;
        Expect("(");
        // "for (key in array)", or "for (i = 1; i < NF; i++)" with any of the three left out.
        if (Peek.Kind == "name" && _tokens[_at + 1] is { Kind: "word", Text: "in" } && _tokens[Math.Min(_at + 3, _tokens.Count - 1)] is { Kind: "sign", Text: ")" })
        {
            var key = Take().Text;
            _at++;
            if (Peek.Kind != "name") throw Unexpected();
            var array = Take().Text;
            Expect(")");
            return node with { Kind = "for", Text = key, Parts = [Node("name", array), Body()] };
        }
        var parts = new AwkNode[4];
        parts[0] = Is(";") ? Node("block") : Expression();
        Expect(";");
        SkipNewLines();
        parts[1] = Is(";") ? Node("number") with { Number = 1 } : Expression();
        Expect(";");
        SkipNewLines();
        parts[2] = Is(")") ? Node("block") : Expression();
        Expect(")");
        if (Is(";")) { _at++; parts[3] = Node("block"); }
        else parts[3] = Body();
        return node with { Parts = parts };
    }

    private AwkNode Switch()
    {
        var node = Node("switch");
        _at++;
        var parts = new List<AwkNode> { Condition() };
        SkipNewLines();
        Expect("{");
        for (SkipLines(); !Is("}"); SkipLines())
        {
            var arm = Node("case");
            var tests = new List<AwkNode>();
            if (IsWord("default")) { _at++; arm = arm with { Kind = "default" }; }
            else if (IsWord("case")) { _at++; tests.Add(Level(9, false)); }
            else throw Unexpected();
            Expect(":");
            var body = new List<AwkNode>();
            for (SkipLines(); !Is("}") && !IsWord("case") && !IsWord("default"); SkipLines())
            {
                if (Peek.Kind == "end") throw Unexpected();
                body.Add(Statement());
            }
            parts.Add(arm with { Parts = [Node("block", "", [.. body]), .. tests] });
        }
        _at++;
        return node with { Parts = [.. parts] };
    }

    private AwkNode Print()
    {
        var node = Node(Take().Text);
        var items = new List<AwkNode>();
        while (!Is(";") && !Is("\n") && !Is("}") && !Is(">") && !Is(">>") && !Is("|") && Peek.Kind != "end")
        {
            // A list in brackets, as in printf("%s\n", a), is the whole list.
            items.Add(Expression(printing: true, list: items.Count == 0));
            if (!Is(",")) break;
            _at++;
            SkipNewLines();
        }
        if (items is [{ Kind: "list" } all]) items = [.. all.Parts];
        node = node with { Parts = [.. items] };
        if (!Is(">") && !Is(">>") && !Is("|") && !Is("|&")) return node;
        if (Is("|&")) throw new AwkFault("awk: the simulated server does not have |& in awk");
        var how = Take().Text;
        return Node("to", how, node, Level(5, true));
    }

    // ---- expressions ----------------------------------------------------------------------------

    // printing: in a print list ">" sends the output on, and "|" does too unless getline follows.
    // list: "(a, b)" may stand here, for print and before "in".
    private AwkNode Expression(bool printing = false, bool list = false)
    {
        Deep();
        var left = Level(0, printing, list);
        if (Is("?"))
        {
            _at++;
            SkipNewLines();
            var yes = Expression(printing);
            SkipNewLines();
            Expect(":");
            SkipNewLines();
            return Node("choose", "", left, yes, Expression(printing));
        }
        if (Peek is not { Kind: "sign", Text: "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "^=" }) return left;
        // "!x = y" and "a == b = c" give the value to the name nearest to the sign.
        if (left.Kind is "unary" or "binary" or "join" && left.Parts[^1].Kind is "name" or "element" or "field")
            return left with { Parts = [.. left.Parts[..^1], Assign(left.Parts[^1], printing)] };
        return Assign(left, printing);
    }

    private AwkNode Assign(AwkNode left, bool printing)
    {
        if (left.Kind is not ("name" or "element" or "field")) throw Unexpected();
        var how = Take().Text;
        SkipNewLines();
        return Node("assign", how, left, Expression(printing));
    }

    // From the loosest to the tightest. "In", joining, signs and powers have rules of their own.
    private static readonly string[][] Levels = [["||"], ["&&"], ["in"], ["~", "!~"], ["<", "<=", "==", "!=", ">", ">="], ["join"], ["+", "-"], ["*", "/", "%"]];

    private AwkNode Level(int level, bool printing, bool list = false)
    {
        if (level >= Levels.Length) return Signed(list);
        var left = Level(level + 1, printing, list);
        if (Levels[level] is ["in"])
        {
            while (IsWord("in"))
            {
                _at++;
                if (Peek.Kind != "name") throw Unexpected();
                left = Node("has", Take().Text, left.Kind == "list" ? left.Parts : [left]);
            }
            return left;
        }
        if (left.Kind == "list" && !IsWord("in") && !list) throw Unexpected();
        if (Levels[level] is ["join"])
        {
            while (Joins()) left = Node("join", "", left, Level(level + 1, printing));
            return left;
        }
        while (true)
        {
            // "command" | getline takes what has been joined up to here.
            if (level == 4 && Is("|") && _tokens[_at + 1] is { Kind: "word", Text: "getline" })
            {
                _at += 2;
                left = Node("getline", "|", [left, .. Place()]);
                continue;
            }
            if (Peek.Kind != "sign" || !Levels[level].Contains(Peek.Text) || printing && Peek.Text == ">") return left;
            // A division that a pattern cannot be told from, "/=", never gets here as a sign of its own.
            var how = Take().Text;
            if (level < 2) SkipNewLines();
            var right = Level(level + 1, printing);
            if (gawk && how is "/" or "%" && left.Kind == "number" && right is { Kind: "number", Number: 0 })
                throw new AwkFault($"{At(Peek.Line)} error: division by zero attempted{(how == "%" ? " in `%'" : "")}", 1);
            left = Node("binary", how, left, right);
        }
    }

    // Two values side by side are joined.
    private bool Joins() => Peek.Kind is "number" or "string" or "name" or "own" or "call" || Peek is { Kind: "sign", Text: "$" or "(" or "!" or "++" or "--" };


    // -x^2 is -(x^2), and !x ~ y is (!x) ~ y.
    private AwkNode Signed(bool list)
    {
        Deep();
        if (!Is("!") && !Is("-") && !Is("+")) return Power(list);
        var how = Take().Text;
        return Node("unary", how, Signed(false));
    }

    private AwkNode Power(bool list)
    {
        var left = Stepped(list);
        if (!Is("^")) return left;
        _at++;
        Deep();
        return Node("binary", "^", left, Is("-") || Is("+") || Is("!") ? Signed(false) : Power(false));
    }

    // ++x, --x, x++ and x--.
    private AwkNode Stepped(bool list)
    {
        if (Is("++") || Is("--"))
        {
            var sign = Take().Text;
            var changed = Primary(false);
            return changed.Kind is "name" or "element" or "field" ? Node("before", sign, changed) : throw Unexpected();
        }
        var value = Primary(list);
        return value.Kind is "name" or "element" or "field" && (Is("++") || Is("--")) ? Node("after", Take().Text, value) : value;
    }

    private AwkNode[] Place() => Peek.Kind == "name" || Is("$") ? [Primary(false)] : [];

    private AwkNode Primary(bool list)
    {
        Deep();
        var token = Peek;
        switch (token.Kind)
        {
            case "number":
                _at++;
                return Node("number", token.Text) with { Number = gawk || !token.Text.StartsWith('0') ? Numeric(token.Text) : double.Parse(token.Text, NumberStyles.Float, CultureInfo.InvariantCulture) };
            case "string" or "regex":
                _at++;
                return Node(token.Kind, token.Text);
            case "name":
                _at++;
                return Is("[") ? Node("element", token.Text, Index()) : Node("name", token.Text);
            case "own":
                _at += 2;
                return Node("own", token.Text, [.. Values()]);
            case "call": return Call();
            case "word" when token.Text == "getline":
                _at++;
                var place = Place();
                if (!Is("<")) return Node("getline", "", place);
                _at++;
                return Node("getline", "<", [Stepped(false), .. place]);
            case "sign" when token.Text == "$":
                _at++;
                return Node("field", "", Is("-") || Is("+") || Is("!") ? Signed(false) : Is("++") || Is("--") ? Stepped(false) : Primary(false));
            case "sign" when token.Text == "(":
                _at++;
                SkipNewLines();
                var inside = Expression();
                if (!Is(","))
                {
                    SkipNewLines();
                    Expect(")");
                    return Node("group", "", inside);
                }
                var parts = new List<AwkNode> { inside };
                while (Is(","))
                {
                    _at++;
                    SkipNewLines();
                    parts.Add(Expression());
                }
                Expect(")");
                if (!list && !IsWord("in")) throw Unexpected();
                return Node("list", "", [.. parts]);
            default: throw Unexpected();
        }
    }

    private AwkNode Call()
    {
        var token = Take();
        List<AwkNode> parts = [];
        if (Is("(")) { _at++; parts = Values(); }
        else if (token.Text != "length") throw Unexpected();
        var (least, most) = Common.TryGetValue(token.Text, out var sizes) ? sizes : OnlyGawk[token.Text];
        if (parts.Count < least || parts.Count > most)
            throw Fault($"{parts.Count} is invalid as number of arguments for {token.Text}", _tokens[_at - 1].At, $"wrong number of arguments in call to {token.Text}");
        return Node("call", token.Text, [.. parts]);
    }

    private List<AwkNode> Values()
    {
        var parts = new List<AwkNode>();
        SkipNewLines();
        while (!Is(")"))
        {
            parts.Add(Expression());
            SkipNewLines();
            if (!Is(",")) break;
            _at++;
            SkipNewLines();
        }
        Expect(")");
        return parts;
    }

    // What stands in [ ]: a[1,2] joins its parts with SUBSEP.
    private AwkNode Index()
    {
        Expect("[");
        var parts = new List<AwkNode> { Expression() };
        while (Is(","))
        {
            _at++;
            parts.Add(Expression());
        }
        Expect("]");
        return parts.Count == 1 ? parts[0] : Node("index", "", [.. parts]);
    }
}
