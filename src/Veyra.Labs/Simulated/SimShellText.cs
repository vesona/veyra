using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>Looks at shell text without running it: what stands in quotes, and what only the full interpreter reads.</summary>
internal static partial class ShellText
{
    /// <summary>
    /// The text, as long as it was, with "_" for every character that stands in quotes, a comment, a here-document or
    /// $(( )), so that what is left can be searched for operators.
    /// </summary>
    public static string Mask(string text)
    {
        var mask = new StringBuilder(text);
        var ends = new Queue<(string Word, bool Tabs)>();
        void Hide(int from, int to)
        {
            for (var k = from; k < to && k < mask.Length; k++)
                if (mask[k] != '\n') mask[k] = '_';
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\') { Hide(i, i + 2); i++; }
            else if (c == '\'')
            {
                var close = text.IndexOf('\'', i + 1);
                if (close < 0) close = text.Length;
                Hide(i, close + 1);
                i = close;
            }
            else if (c == '"')
            {
                var close = i + 1;
                while (close < text.Length && text[close] != '"') close += text[close] == '\\' ? 2 : 1;
                Hide(i, close + 1);
                i = close;
            }
            else if (c == '#' && (i == 0 || text[i - 1] is ' ' or '\t' or '\n' or ';'))
            {
                var end = text.IndexOf('\n', i);
                if (end < 0) end = text.Length;
                Hide(i, end);
                i = end - 1;
            }
            else if (c == '(' && i + 1 < text.Length && text[i + 1] == '(' && text.IndexOf("))", i + 2, StringComparison.Ordinal) is > 0 and var sum)
            {
                Hide(i, sum + 2);
                i = sum + 1;
            }
            else if (c == '<' && HereEnd().Match(text, i) is { Success: true } here && here.Index == i && (i == 0 || text[i - 1] != '<'))
            {
                ends.Enqueue((here.Groups[3].Value, here.Groups[1].Length > 0));
                i += here.Length - 1;
            }
            else if (c == '\n')
                while (ends.TryDequeue(out var end))
                {
                    // The lines of the here-document, up to the one that ends it.
                    while (i + 1 < text.Length)
                    {
                        var stop = text.IndexOf('\n', i + 1);
                        if (stop < 0) stop = text.Length;
                        var line = text[(i + 1)..stop];
                        Hide(i + 1, stop);
                        i = stop;
                        if ((end.Tabs ? line.TrimStart('\t') : line) == end.Word) break;
                    }
                }
        }
        return mask.ToString();
    }

    /// <summary>
    /// A script's "command &amp;" runs to its end before the next one starts, since nothing on the simulated server runs
    /// beside a script.
    /// </summary>
    public static string WithoutBackground(string script)
    {
        if (!script.Contains('&')) return script;
        var places = Background().Matches(Mask(script)).Select(m => m.Index).ToList();
        if (places.Count == 0) return script;
        var text = new StringBuilder(script);
        foreach (var place in places) text[place] = ';';
        return text.Replace("$!", "2002").ToString();
    }

    /// <summary>
    /// Where the "&amp;" of "sleep 30 &amp; jobs" stands when what is before it is one plain command and more follows, or -1.
    /// </summary>
    public static int FirstJob(string line)
    {
        if (!line.Contains('&')) return -1;
        var mask = Mask(line);
        var found = Background().Match(mask);
        return found.Success && mask[(found.Index + 1)..].Trim().Length > 0 && mask.AsSpan(0, found.Index).IndexOfAny(";|(){}&\n") < 0
            && !Keyword().IsMatch(mask) ? found.Index : -1;
    }

    /// <summary>Where each command of a list such as "a; b && c" begins and ends. Empty for anything that is more than a list.</summary>
    public static List<(int From, int To)> ListedCommands(string line)
    {
        var mask = Mask(line);
        if (Keyword().IsMatch(mask) || Background().IsMatch(mask) || BeyondPrompt(line)) return [];
        var (found, from, open) = (new List<(int From, int To)>(), 0, 0);
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] == '(') open++;
            else if (mask[i] == ')') open--;
            var length = open > 0 ? 0 : mask[i] == ';' ? 1 : i + 1 < mask.Length && mask.AsSpan(i, 2) is "&&" or "||" ? 2 : 0;
            if (length == 0) continue;
            found.Add((from, i));
            from = i + length;
            i = from - 1;
        }
        found.Add((from, mask.Length));
        return found;
    }

    /// <summary>Whether a typed line has something the prompt's own reader does not know, so that the full interpreter reads it.</summary>
    public static bool BeyondPrompt(string line)
    {
        var mask = Mask(line);
        if (Operators().IsMatch(mask) || Background().Matches(mask).Any(m => mask[(m.Index + 1)..].Trim().Length > 0)) return true;
        var open = 0;
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] == '(')
            {
                if (i == 0 || mask[i - 1] is not ('$' or '=')) return true;
                open++;
            }
            else if (mask[i] == ')' && --open < 0) return true;
        }

        // Inside double quotes the shell still fills in variables, so only single quotes hide them.
        return line.Contains("$'", StringComparison.Ordinal) && Regex.IsMatch(DoubleQuoted().Replace(line, "_"), @"(?<!\\)\$'") || Parameters().IsMatch(SingleQuoted().Replace(line, m => m.Value[0] == '\'' ? "''" : m.Value))
            || Tests().IsMatch(line);
    }

    [GeneratedRegex(@"(?<![&><|;])&(?![&>])")]
    private static partial Regex Background();

    // $'..', >|, <>, >&3, 3> and the like, { list; }, {1..9..2} and NAME=~.
    [GeneratedRegex(@">\||<>|<&|>&(?:-|[3-9])|(?:^|\s)[03-9][<>]|(?:^|[|;&]\s*)\{\s|\{-?\w+\.\.-?\w+\.\.-?\d+\}|(?:^|\s)\w+=~|(?:^|[|;&]\s*)\||\b(?:done|fi|esac)\s*(?:[|>]|2>|&>)")]
    private static partial Regex Operators();

    [GeneratedRegex(@"(?<!\\)\$(?:[0-9@*#!-]|\(\(|\[|_\b|RANDOM\b|SECONDS\b|PPID\b|LINENO\b)|(?:^|[\s;&|])IFS=")]
    private static partial Regex Parameters();

    // [ A -a B ], [ A -o B ] and [ A \> B ].
    [GeneratedRegex(@"(?:^|[\s;&|!])(?:\[|test)\s[^;&|]*\s(?:-a|-o|\\[<>(]|['""][<>(]['""])\s")]
    private static partial Regex Tests();

    [GeneratedRegex(@"""(?:\\.|[^""\\])*""|'[^']*'|\\.")]
    private static partial Regex SingleQuoted();

    [GeneratedRegex(@"""(?:\\.|[^""\\])*""")]
    private static partial Regex DoubleQuoted();

    [GeneratedRegex(@"\A\s*(?:if|for|while|until|case|function|select|\[\[)\s")]
    private static partial Regex Keyword();

    [GeneratedRegex(@"<<(-?)[ \t]*(['""\\]?)([\w.-]+)\2")]
    private static partial Regex HereEnd();
}
