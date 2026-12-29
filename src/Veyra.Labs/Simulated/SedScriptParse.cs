using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>Reading a sed script, with GNU sed's own words for what is wrong and where.</summary>
internal sealed partial class SedScript
{
    private sealed class Wrong(string what) : Exception(what);

    private string _script = "";
    private int _i;
    private bool _extended;

    /// <summary>Reads the scripts given with -e or -f, one below the other. Returns what is wrong, or null.</summary>
    public string? Parse(List<string> scripts, bool extended)
    {
        _script = string.Join('\n', scripts);
        _extended = extended;
        if (_script.StartsWith("#n\n", StringComparison.Ordinal) || _script == "#n") Quiet = true;
        try
        {
            ReadSteps();
            return null;
        }
        catch (Wrong wrong)
        {
            // Which -e it was in, and how far into that one.
            int number = 0, start = 0;
            while (number < scripts.Count - 1 && _i > start + scripts[number].Length) start += scripts[number++].Length + 1;
            return wrong.Message.StartsWith('*') ? $"-e expression #{number + 1}, char 0: {wrong.Message[1..]}".Replace("-e expression #1, char 0: can't", "can't")
                : $"-e expression #{number + 1}, char {Math.Min(_i, _script.Length) - start}: {wrong.Message}";
        }
    }

    private bool More => _i < _script.Length;

    private void Blanks() { while (More && _script[_i] is ' ' or '\t') _i++; }

    private void ReadSteps()
    {
        var open = new Stack<int>();
        var labels = new Dictionary<string, int>(StringComparer.Ordinal);
        var jumps = new List<(Step Step, string Label)>();
        while (true)
        {
            while (More && (char.IsWhiteSpace(_script[_i]) || _script[_i] == ';')) _i++;
            if (!More) break;
            if (_script[_i] == '#')
            {
                while (More && _script[_i] != '\n') _i++;
                continue;
            }
            var step = new Step { From = ReadAddress() };
            if (step.From is not null)
            {
                Blanks();
                if (More && _script[_i] == ',')
                {
                    _i++;
                    Blanks();
                    step.To = ReadAddress(second: true) ?? throw Fault("unexpected `,'", past: true);
                }
                // Line 0 only opens a range that a pattern ends.
                if (step.From is { Kind: 'n', Line: 0 } && step.To is not { Kind: '/' }) throw Fault("invalid usage of line address 0", past: true);
            }
            Blanks();
            while (More && _script[_i] == '!') { step.Negated = true; _i++; Blanks(); }
            if (!More) throw Fault("missing command");
            step.Command = _script[_i++];
            switch (step.Command)
            {
                case '{': open.Push(_steps.Count); break;
                case '}':
                    if (open.Count == 0) throw Fault("unexpected `}'");
                    if (step.From is not null) throw Fault("} doesn't want any addresses");
                    _steps[open.Pop()].Target = _steps.Count;
                    EndCommand();
                    break;
                case '=' or 'd' or 'D' or 'F' or 'g' or 'G' or 'h' or 'H' or 'n' or 'N' or 'p' or 'P' or 'x' or 'z': EndCommand(); break;
                case 'q' or 'Q' or 'l' or 'L':
                    if (step.Command is 'q' or 'Q' && step.To is not null) throw Fault("command only uses one address");
                    Blanks();
                    if (ReadNumber() is { } number) step.Number = number;
                    EndCommand();
                    break;
                case ':':
                    if (step.From is not null) throw Fault(": doesn't want any addresses");
                    var name = ReadLabel();
                    if (name.Length == 0) throw Fault("\":\" lacks a label");
                    labels[name] = _steps.Count;
                    break;
                case 'b' or 't' or 'T': jumps.Add((step, ReadLabel())); break;
                case 'a' or 'i' or 'c': step.Text = ReadText(); break;
                case 'r' or 'w' or 'R' or 'W':
                    step.Text = ReadName();
                    if (step.Text.Length == 0) throw Fault("missing filename in r/R/w/W commands");
                    if (step.Command is 'w' && step.Text != "/dev/stdout") Written.TryAdd(step.Text, new StringBuilder());
                    if (step.Command is 'R' or 'W') throw Fault($"the simulated server does not have `{step.Command}'");
                    break;
                case 's': ReadSubstitute(step); break;
                case 'y': ReadSwap(step); break;
                default: throw Fault($"unknown command: `{step.Command}'");
            }
            _steps.Add(step);
        }
        if (open.Count > 0) { _i = 0; throw Fault("unmatched `{'"); }
        foreach (var (step, label) in jumps)
            step.Target = label.Length == 0 ? _steps.Count : labels.TryGetValue(label, out var to) ? to
                : throw new Wrong($"*can't find label for jump to `{label}'");
        // An empty pattern stands for the one before it, so there has to be one.
        bool Named(Address? a) => a?.Pattern is not null;
        bool Unnamed(Address? a) => a is { Again: true };
        if (_steps.Exists(s => (s.Command == 's' && s.Find is null) || Unnamed(s.From) || Unnamed(s.To))
            && !_steps.Exists(s => s.Find is not null || Named(s.From) || Named(s.To)))
        {
            _i = 0;
            throw Fault("no previous regular expression");
        }
    }

    // GNU counts the character it stopped at, which for some faults is the one after.
    private Wrong Fault(string what, bool past = false)
    {
        if (past && More) _i++;
        return new Wrong(what);
    }

    // Only a new command, a "}" or a comment may follow.
    private void EndCommand()
    {
        Blanks();
        if (!More || _script[_i] is '}' or '#') return;
        if (_script[_i++] is not (';' or '\n')) throw Fault("extra characters after command");
    }

    private int? ReadNumber()
    {
        var start = _i;
        while (More && char.IsAsciiDigit(_script[_i])) _i++;
        return start == _i ? null : int.TryParse(_script[start.._i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
    }

    private Address? ReadAddress(bool second = false)
    {
        if (!More) return null;
        if (_script[_i] == '$') { _i++; return new Address('$'); }
        if (char.IsAsciiDigit(_script[_i]))
        {
            var line = ReadNumber()!.Value;
            if (!More || _script[_i] != '~' || second) return new Address('n', line);
            _i++;
            return new Address('~', line, ReadNumber() ?? 0);
        }
        if (second && _script[_i] is '+' or '~')
        {
            var kind = _script[_i++];
            return new Address(kind, Step: ReadNumber() ?? throw Fault("expected number", past: true));
        }
        if (_script[_i] is not ('/' or '\\')) return null;
        if (_script[_i++] == '\\')
        {
            if (!More) throw Fault("unexpected `,'");
            _i++;
        }
        var delimiter = _script[_i - 1];
        var pattern = Until(delimiter, true) ?? throw Fault("unterminated address regex");
        bool anyCase = false, manyLines = false;
        while (More && _script[_i] is 'I' or 'M')
            if (_script[_i++] == 'I') anyCase = true;
            else manyLines = true;
        return pattern.Length == 0 ? new Address('/', Again: true) : new Address('/', Pattern: Compile(pattern, anyCase, manyLines));
    }

    private Regex Compile(string pattern, bool anyCase, bool manyLines) =>
        PosixPattern.Compile(pattern, _extended, PatternReader.Sed, out var problem, anyCase, manyLines) ?? throw new Wrong(problem);

    // Reads up to the next delimiter that has no backslash before it, also in brackets, as GNU does.
    private string? Until(char delimiter, bool pattern)
    {
        var text = new StringBuilder();
        while (More)
        {
            var c = _script[_i++];
            if (c == delimiter) return text.ToString();
            if (c == '\n' && pattern) return null;
            if (c == '\\' && More)
            {
                var next = _script[_i++];
                // An escaped delimiter loses its backslash, and then means what the bare character does: s|a\|b|X| looks for "a|b".
                if (next != delimiter) text.Append(c);
                c = next;
            }
            text.Append(c);
        }
        return null;
    }

    private void ReadSubstitute(Step step)
    {
        if (!More || _script[_i] is '\n' or '\\') throw Fault("unterminated `s' command");
        var delimiter = _script[_i++];
        if (Until(delimiter, true) is not { } find || Until(delimiter, false) is not { } with) throw Fault("unterminated `s' command");
        bool anyCase = false, manyLines = false;
        for (var reading = true; reading && More;)
        {
            var flag = _script[_i++];
            switch (flag)
            {
                case 'g':
                    if (step.Global) throw Fault("multiple `g' options to `s' command");
                    step.Global = true;
                    break;
                case 'p':
                    if (step.Print) throw Fault("multiple `p' options to `s' command");
                    step.Print = true;
                    break;
                case 'i' or 'I': anyCase = true; break;
                case 'm' or 'M': manyLines = true; break;
                case >= '0' and <= '9':
                    _i--;
                    if (step.Number >= 0) throw Fault("multiple number options to `s' command", past: true);
                    step.Number = ReadNumber()!.Value;
                    if (step.Number == 0) throw Fault("number option to `s' command may not be zero");
                    break;
                case 'w':
                    step.Text = ReadName();
                    if (step.Text.Length == 0) throw Fault("missing filename in r/R/w/W commands");
                    if (step.Text != "/dev/stdout") Written.TryAdd(step.Text, new StringBuilder());
                    reading = false;
                    break;
                case '}' or '#': _i--; reading = false; break;
                case ';' or '\n': reading = false; break;
                case ' ' or '\t' or '\r': break;
                default: throw Fault("unknown option to `s'");
            }
        }
        // An empty pattern stands for the last one used, so there is nothing to compile.
        if (find.Length > 0) step.Find = Compile(find, anyCase, manyLines);
        step.With = ReadPieces(with);
        var groups = step.Find?.GetGroupNumbers().Length - 1 ?? 9;
        if (step.With.Where(p => p.Group > groups).Select(p => (int?)p.Group).FirstOrDefault() is { } missing)
            throw Fault($"invalid reference \\{missing} on `s' command's RHS");
    }

    // The replacement: & is the match, \1 to \9 are groups, and \U, \L, \u, \l and \E change the case.
    private static List<Piece> ReadPieces(string text)
    {
        var pieces = new List<Piece>();
        var plain = new StringBuilder();
        void Flush()
        {
            if (plain.Length > 0) pieces.Add(new Piece(plain.ToString()));
            plain.Clear();
        }
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '&') { Flush(); pieces.Add(new Piece("", 0)); continue; }
            if (text[i] != '\\' || i + 1 >= text.Length) { plain.Append(text[i]); continue; }
            var next = text[++i];
            if (char.IsAsciiDigit(next)) { Flush(); pieces.Add(new Piece("", next - '0')); }
            else if (next is 'U' or 'L' or 'u' or 'l' or 'E') { Flush(); pieces.Add(new Piece("", Case: next)); }
            else plain.Append(Escape(next, text, ref i));
        }
        Flush();
        return pieces;
    }

    // What a letter after a backslash stands for in text: \n, \t and the like, \x41 and \o101.
    private static string Escape(char letter, string text, ref int i)
    {
        int Code(int most, int radix, ref int at)
        {
            var start = at + 1;
            var end = start;
            while (end < text.Length && end - start < most && char.IsAsciiHexDigit(text[end]) && Convert.ToInt32(text[end].ToString(), 16) < radix) end++;
            if (end == start) return -1;
            at = end - 1;
            return (int)text[start..end].Aggregate(0L, (sum, c) => sum * radix + Convert.ToInt32(c.ToString(), 16));
        }
        switch (letter)
        {
            case 'n': return "\n";
            case 't': return "\t";
            case 'r': return "\r";
            case 'f': return "\f";
            case 'v': return "\v";
            case 'a': return "\a";
            case 'x' or 'o' or 'd':
                var code = Code(letter == 'x' ? 2 : 3, letter == 'x' ? 16 : letter == 'o' ? 8 : 10, ref i);
                return code < 0 ? letter.ToString() : ((char)(code & 0xFF)).ToString();
            default: return letter.ToString();
        }
    }

    private void ReadSwap(Step step)
    {
        if (!More) throw Fault("unterminated `y' command");
        var delimiter = _script[_i++];
        if (Until(delimiter, false) is not { } from || Until(delimiter, false) is not { } to) throw Fault("unterminated `y' command");
        static string Letters(string text)
        {
            var result = new StringBuilder();
            for (var i = 0; i < text.Length; i++) result.Append(text[i] == '\\' && i + 1 < text.Length ? text[++i] == 'n' ? "\n" : text[i] == '\\' ? "\\" : text[i] == 't' ? "\t" : "\\" + text[i] : text[i]);
            return result.ToString();
        }
        (from, to) = (Letters(from), Letters(to));
        if (from.Length != to.Length) throw Fault("strings for `y' command are different lengths");
        step.Text = string.Concat(from.Select((c, n) => $"{c}{to[n]}"));
        EndCommand();
    }

    private string ReadLabel()
    {
        Blanks();
        var start = _i;
        while (More && !char.IsWhiteSpace(_script[_i]) && _script[_i] != ';') _i++;
        return _script[start.._i];
    }

    // A file's name runs to the end of the line.
    private string ReadName()
    {
        Blanks();
        var end = _script.IndexOf('\n', _i);
        if (end < 0) end = _script.Length;
        var name = _script[_i..end];
        _i = end;
        return name;
    }

    // "a text" on one line, or "a\" with the text below it. A backslash at the end of a line carries the text on.
    private string ReadText()
    {
        Blanks();
        if (!More) throw Fault("expected \\ after `a', `c' or `i'");
        if (_script[_i] == '\\')
        {
            _i++;
            Blanks();
            if (More && _script[_i] == '\n') _i++;
            else if (!More) return "";
        }
        var text = new StringBuilder();
        while (More && _script[_i] != '\n')
        {
            var c = _script[_i++];
            if (c == '\\' && More)
            {
                var at = 0;
                var next = _script[_i++];
                if (next is 'x' or 'o' or 'd') { at = _i - 1; text.Append(Escape(next, _script, ref at)); _i = at + 1; }
                else text.Append(Escape(next, "", ref at));
            }
            else text.Append(c);
        }
        return text.Append('\n').ToString();
    }
}
