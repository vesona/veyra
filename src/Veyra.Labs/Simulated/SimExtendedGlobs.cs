using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Bash reads extended patterns such as +([0-9]) on the right of == and != inside [[ ]]. The script interpreter does
/// not, but it has =~, so such a test is handed to it as the regular expression that means the same.
/// </summary>
internal static partial class ExtendedGlobs
{
    public static string Rewrite(string script)
    {
        // The option changes nothing inside [[ ]], where bash reads these patterns with or without it.
        script = Option().Replace(script, "true");
        return script.Contains("[[", StringComparison.Ordinal)
            ? Test().Replace(script, test => Comparison().Replace(test.Value, Compared)) : script;
    }

    private static string Compared(Match m)
    {
        var pattern = m.Groups["pattern"].Value;
        if (!Extended().IsMatch(pattern) || ToRegex(pattern) is not { } regex) return m.Value;
        return $"{(m.Groups["operator"].Value == "!=" ? "! " : "")}{m.Groups["left"].Value} =~ ^{regex}$";
    }

    // Null for what is not turned into a regular expression: !( ), variables and quotes left open.
    private static string? ToRegex(string pattern)
    {
        var regex = new StringBuilder("(");
        var closers = new Stack<string>();
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c is '?' or '*' or '+' or '@' or '!' && i + 1 < pattern.Length && pattern[i + 1] == '(')
            {
                if (c == '!') return null;
                closers.Push(c == '@' ? ")" : ")" + c);
                regex.Append('(');
                i++;
            }
            else if (c == ')' && closers.Count > 0) regex.Append(closers.Pop());
            else if (c == '|' && closers.Count > 0) regex.Append('|');
            else if (c == '*') regex.Append(".*");
            else if (c == '?') regex.Append('.');
            else if (c == '[' && SetEnd(pattern, i) is var end and > 0)
            {
                var set = pattern[i..(end + 1)];
                regex.Append(set.StartsWith("[!", StringComparison.Ordinal) ? "[^" + set[2..] : set);
                i = end;
            }
            else if (c is '"' or '\'')
            {
                var close = pattern.IndexOf(c, i + 1);
                if (close < 0 || (c == '"' && pattern[i..close].Contains('$'))) return null;
                foreach (var literal in pattern[(i + 1)..close]) Literal(literal);
                i = close;
            }
            else if (c == '$') return null;
            else if (c == '\\' && i + 1 < pattern.Length) Literal(pattern[++i]);
            else Literal(c);
        }
        return closers.Count == 0 ? regex.Append(')').ToString() : null;

        void Literal(char c)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '/' or ':' or ',' or '=' or '@' or '%')) regex.Append('\\');
            regex.Append(c);
        }
    }

    // The "]" that closes the set opened here; a class such as [:digit:] has its own.
    private static int SetEnd(string text, int open)
    {
        for (var i = open + 2; i < text.Length; i++)
            if (text[i] == '[' && i + 1 < text.Length && text[i + 1] == ':' && text.IndexOf(":]", i + 2, StringComparison.Ordinal) is var close and > 0) i = close + 1;
            else if (text[i] == ']') return i;
        return -1;
    }

    [GeneratedRegex(@"\bshopt[ \t]+-[su][ \t]+extglob\b")]
    private static partial Regex Option();

    [GeneratedRegex(@"\[\[[ \t].*?[ \t]\]\]")]
    private static partial Regex Test();

    [GeneratedRegex(@"(?<left>""[^""]*""|[^\s""'\[\]!&|()=]+)[ \t]+(?<operator>==|!=|=)[ \t]+(?<pattern>(?:""[^""]*""|'[^']*'|[^\s&])+)(?=[ \t])")]
    private static partial Regex Comparison();

    [GeneratedRegex(@"[?*+@]\(")]
    private static partial Regex Extended();
}
