using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>Which program reads a regular expression. They differ in what a backslash means.</summary>
internal enum PatternReader { Grep, Sed, Awk }

/// <summary>Turns a POSIX regular expression, basic or extended, as the GNU tools read it, into a .NET one.</summary>
internal static class PosixPattern
{
    private static readonly TimeSpan MostTime = TimeSpan.FromMilliseconds(100);

    /// <summary>The .NET pattern, or null with the reason GNU gives for refusing it.</summary>
    /// <param name="warnings">What GNU grep warns of and goes on, such as a backslash that means nothing.</param>
    public static string? Translate(string pattern, bool extended, PatternReader reader, bool manyLines, out string problem, List<string>? warnings = null)
    {
        problem = "";
        var result = new StringBuilder();
        // Where the last thing that "*" could repeat begins, or -1 when there is none, as after "(" or "|".
        var atom = -1;
        var repeated = false;
        var open = new Stack<int>();
        var groups = 0;
        var closed = new HashSet<int>();
        var numbers = new Stack<int>();
        void Add(string text) { atom = result.Length; repeated = false; result.Append(text); }
        void Literal(char c) => Add(Regex.Escape(c.ToString()) is var plain && c is ']' or '}' ? "\\" + c : plain);
        void Anchor(string text) { atom = -1; result.Append(text); }

        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '[')
            {
                var end = BracketEnd(pattern, i, reader);
                if (end < 0) { problem = reader == PatternReader.Sed ? "unterminated address regex" : "Unmatched [, [^, [:, [., or [="; return null; }
                if (Bracket(pattern[(i + 1)..end], reader) is not { } set) { problem = "Invalid range end"; return null; }
                Add(set);
                i = end;
                continue;
            }
            // What the character does, whether it is written with a backslash (basic) or without (extended).
            var role = ' ';
            if (c == '\\')
            {
                if (i + 1 >= pattern.Length) { problem = "Trailing backslash"; return null; }
                var next = pattern[++i];
                if (!extended && next is '(' or ')' or '{' or '|' or '+' or '?') role = next;
                else if (next is >= '1' and <= '9' && reader != PatternReader.Awk)
                {
                    if (!closed.Contains(next - '0')) { problem = reader == PatternReader.Sed ? "Invalid back reference" : "Invalid back reference"; return null; }
                    Add($"(?:\\{next})");
                    continue;
                }
                else
                {
                    switch (next)
                    {
                        case '<': Anchor(@"\b(?=\w)"); break;
                        case '>': Anchor(@"\b(?<=\w)"); break;
                        case 'b' when reader != PatternReader.Awk: Anchor(@"\b"); break;
                        case 'y' when reader == PatternReader.Awk: Anchor(@"\b"); break;
                        case 'B': Anchor(@"\B"); break;
                        case '`': Anchor(@"\A"); break;
                        case '\'': Anchor(@"\z"); break;
                        case 'w' or 'W' or 's' or 'S': Add("\\" + next); break;
                        case 'n' or 't' or 'r' or 'f' or 'v' or 'a' when reader != PatternReader.Grep: Add("\\" + next); break;
                        case 'x' when reader != PatternReader.Grep && Digits(pattern, i + 1, 2, 16) is { Length: > 0 } hex:
                            Literal((char)Convert.ToInt32(hex, 16));
                            i += hex.Length;
                            break;
                        case 'o' when reader == PatternReader.Sed && Digits(pattern, i + 1, 3, 8) is { Length: > 0 } octal:
                            Literal((char)Convert.ToInt32(octal, 8));
                            i += octal.Length;
                            break;
                        case 'd' when reader == PatternReader.Sed && Digits(pattern, i + 1, 3, 10) is { Length: 3 } number:
                            Literal((char)int.Parse(number, CultureInfo.InvariantCulture));
                            i += 3;
                            break;
                        default:
                            if (char.IsAsciiLetterOrDigit(next) || next is ' ' or '"' or '%' or ',' or ':' or ';' or '#' or '@' or '!' or '&' or '=' or '~' or '-' or '_')
                                warnings?.Add($"stray \\ before {(next == ' ' ? "white space" : next)}");
                            Literal(next);
                            break;
                    }
                    continue;
                }
            }
            else if (extended ? c is '(' or ')' or '{' or '|' or '+' or '?' or '*' : c == '*') role = c;
            else if (c == '^' && (extended || result.Length == 0 || atom < 0 && !repeated && EndsOpen(result)))
            {
                Anchor(manyLines ? "(?m:^)" : @"\A");
                continue;
            }
            else if (c == '$' && (extended || i == pattern.Length - 1 || pattern[(i + 1)..].StartsWith(@"\)", StringComparison.Ordinal) || pattern[(i + 1)..].StartsWith(@"\|", StringComparison.Ordinal)))
            {
                Anchor(manyLines ? @"(?=\n|\z)" : @"\z");
                continue;
            }
            else if (c == '.') { Add(reader == PatternReader.Grep ? "." : @"[\s\S]"); continue; }
            else { Literal(c); continue; }

            switch (role)
            {
                case '(':
                    open.Push(result.Length);
                    numbers.Push(++groups);
                    result.Append('(');
                    atom = -1;
                    break;
                case ')':
                    if (open.Count == 0) { problem = @"Unmatched ) or \)"; return null; }
                    result.Append(')');
                    atom = open.Pop();
                    repeated = false;
                    closed.Add(numbers.Pop());
                    break;
                case '|':
                    result.Append('|');
                    atom = -1;
                    break;
                default:
                    var times = role switch { '*' => "*", '+' => "+", '?' => "?", _ => "" };
                    if (role == '{')
                    {
                        var close = pattern.IndexOf(extended ? "}" : @"\}", i + 1, StringComparison.Ordinal);
                        var inside = close < 0 ? "" : pattern[(i + 1)..close];
                        var interval = Regex.Match(inside, @"\A(\d*)(,?)(\d*)\z");
                        if (close < 0 || !interval.Success || inside.Length == 0)
                        {
                            // An extended pattern takes a "{" that opens no count as the letter.
                            if (extended && (atom < 0 || close < 0 || !interval.Success)) { Literal('{'); break; }
                            problem = close < 0 ? @"Unmatched { or \{"[..11] : @"Invalid content of \{\}";
                            if (close < 0) problem = @"Unmatched \{";
                            return null;
                        }
                        var least = interval.Groups[1].Value.Length > 0 ? interval.Groups[1].Value : "0";
                        var most = interval.Groups[2].Value.Length == 0 ? least : interval.Groups[3].Value;
                        if (least.Length > 5 || most.Length > 5 || int.Parse(least, CultureInfo.InvariantCulture) > 32767) { problem = "Regular expression too big"; return null; }
                        if (most.Length > 0 && int.Parse(most, CultureInfo.InvariantCulture) < int.Parse(least, CultureInfo.InvariantCulture)) { problem = @"Invalid content of \{\}"; return null; }
                        times = interval.Groups[2].Value.Length == 0 ? $"{{{least}}}" : $"{{{least},{most}}}";
                        i = close + (extended ? 0 : 1);
                    }
                    if (atom < 0)
                    {
                        // Nothing stands before it to repeat: a basic pattern means the star itself, and an extended one leaves it out.
                        if (!extended && role == '*') { Literal('*'); break; }
                        if (!extended || role == '{') { if (reader == PatternReader.Sed || role == '{') { problem = "Invalid preceding regular expression"; return null; } Literal(role); break; }
                        if (reader == PatternReader.Sed) { problem = "Invalid preceding regular expression"; return null; }
                        warnings?.Add($"{role} at start of expression");
                        break;
                    }
                    // "a*?" is a star and then a question mark here, and never .NET's reluctant star.
                    if (repeated)
                    {
                        result.Insert(atom, "(?:");
                        result.Append(')');
                    }
                    result.Append(times);
                    repeated = true;
                    break;
            }
        }
        if (open.Count > 0) { problem = @"Unmatched ( or \("; return null; }
        return result.ToString();
    }

    /// <summary>A regex ready to use, or null with the reason.</summary>
    public static Regex? Compile(string pattern, bool extended, PatternReader reader, out string problem, bool anyCase = false, bool manyLines = false)
    {
        if (Translate(pattern, extended, reader, manyLines, out problem) is not { } source) return null;
        try { return Build(source, RegexOptions.CultureInvariant | (anyCase ? RegexOptions.IgnoreCase : RegexOptions.None)); }
        catch (ArgumentException) { problem = "Invalid regular expression"; return null; }
    }

    /// <summary>
    /// A regex from its .NET text. A repeated group, as in (a+|b)*, can take .NET's usual matcher forever, so such a pattern
    /// gets the one that reads the text once, unless it looks around or back, which that one cannot.
    /// </summary>
    public static Regex Build(string source, RegexOptions options)
    {
        if (source.Contains(")*", StringComparison.Ordinal) || source.Contains(")+", StringComparison.Ordinal) || source.Contains("){", StringComparison.Ordinal))
            try { return new Regex(source, options | RegexOptions.NonBacktracking, MostTime); }
            catch (NotSupportedException) { }
        return new Regex(source, options, MostTime);
    }

    /// <summary>
    /// The first match at or after a place. Where a pattern has a choice, POSIX takes the longest one and .NET the
    /// first one that fits, so a longer end is looked for as well.
    /// </summary>
    public static Match Find(Regex pattern, string text, int from)
    {
        var match = pattern.Match(text, from);
        var source = pattern.ToString();
        if (!match.Success || !source.Contains('|') || text.Length > 2000) return match;
        var options = pattern.Options & ~RegexOptions.NonBacktracking;
        for (var end = match.Index + match.Length; end < text.Length; end = match.Index + match.Length)
        {
            // Asks for an end so near the end of the text that it lies behind the one already found.
            var longer = new Regex($@"\G(?:{source})(?![\s\S]{{{text.Length - end}}})", options, MostTime).Match(text, match.Index);
            if (!longer.Success) break;
            match = longer;
        }
        return match;
    }

    /// <summary>Every match in turn, moving on by one where a match is empty, as sed's "g" and awk's gsub do.</summary>
    public static IEnumerable<Match> FindAll(Regex pattern, string text, int start = 0)
    {
        var last = -1;
        for (var from = start; from <= text.Length;)
        {
            var match = Find(pattern, text, from);
            if (!match.Success) yield break;
            // An empty match right behind the one before it does not count.
            if (match.Length > 0 || match.Index != last) yield return match;
            last = match.Index + match.Length;
            from = match.Length > 0 ? last : last + 1;
        }
    }

    private static bool EndsOpen(StringBuilder result) => result.Length > 0 && result[^1] is '(' or '|' && (result.Length < 2 || result[^2] != '\\');

    private static string Digits(string text, int from, int most, int radix)
    {
        var end = from;
        while (end < text.Length && end - from < most && char.IsAsciiHexDigit(text[end]) && Convert.ToInt32(text[end].ToString(), 16) < radix) end++;
        return text[from..end];
    }

    /// <summary>Where the "]" of the bracket opened at a place stands, or -1.</summary>
    public static int BracketEnd(string pattern, int open, PatternReader reader)
    {
        var i = open + 1;
        if (i < pattern.Length && pattern[i] == '^') i++;
        if (i < pattern.Length && pattern[i] == ']') i++;
        for (; i < pattern.Length; i++)
        {
            if (reader == PatternReader.Awk && pattern[i] == '\\') { i++; continue; }
            if (pattern[i] == '[' && i + 1 < pattern.Length && pattern[i + 1] is ':' or '.' or '=')
            {
                var close = pattern.IndexOf(pattern[i + 1] + "]", i + 2, StringComparison.Ordinal);
                if (close < 0) return -1;
                i = close + 1;
            }
            else if (pattern[i] == ']') return i;
        }
        return -1;
    }

    // The inside of a bracket expression as a .NET character class, or null when a range runs backwards.
    private static string? Bracket(string inside, PatternReader reader)
    {
        var text = new StringBuilder("[");
        var i = 0;
        if (inside.StartsWith('^')) { text.Append('^'); i = 1; }
        // A single character at a place, and the place behind it.
        (char Value, int Next) One(int at)
        {
            var c = inside[at];
            if (c == '[' && at + 1 < inside.Length && inside[at + 1] is '.' or '=' && at + 2 < inside.Length)
                return (inside[at + 2], Math.Min(inside.Length, at + 5));
            if (c != '\\' || at + 1 >= inside.Length || reader == PatternReader.Grep) return (c, at + 1);
            char? special = inside[at + 1] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', 'f' => '\f', 'v' => '\v', _ => null };
            if (special is { } known) return (known, at + 2);
            // sed keeps the backslash as a member of the set; awk reads it as in a string.
            return reader == PatternReader.Awk ? (inside[at + 1], at + 2) : (c, at + 1);
        }
        while (i < inside.Length)
        {
            if (inside[i] == '[' && i + 1 < inside.Length && inside[i + 1] == ':')
            {
                var close = inside.IndexOf(":]", i + 2, StringComparison.Ordinal);
                text.Append(inside[(i + 2)..close] switch
                {
                    "digit" => "0-9", "alpha" => "A-Za-z", "alnum" => "A-Za-z0-9", "upper" => "A-Z", "lower" => "a-z",
                    "space" => @" \t\n\r\f\v", "blank" => @" \t", "punct" => @"!-/:-@\[-`{-~", "xdigit" => "0-9A-Fa-f", "print" => " -~", "graph" => "!-~",
                    "cntrl" => @"\x00-\x1f\x7f", _ => "",
                });
                i = close + 2;
                continue;
            }
            var (first, next) = One(i);
            if (next + 1 < inside.Length && inside[next] == '-')
            {
                var (last, after) = One(next + 1);
                if (last < first) return null;
                text.Append(Member(first)).Append('-').Append(Member(last));
                i = after;
                continue;
            }
            text.Append(Member(first));
            i = next;
        }
        return text.Append(']').ToString();
    }

    private static string Member(char c) => char.IsAsciiLetterOrDigit(c) || c > 127 ? c.ToString() : $"\\x{(int)c:x2}";
}
