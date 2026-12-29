using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// What bash does with a line before it runs on the practice server: asking for more when a command is not finished
/// (the "> " prompt), and history expansion such as "!!" and "!$".
/// </summary>
internal static partial class BashInput
{
    /// <summary>Whether bash would ask for another line: an open quote, here-document, block, or a trailing | &amp;&amp; \.</summary>
    public static bool Unfinished(string text)
    {
        var (bare, quote, heredoc) = Scan(text);
        if (quote != '\0' || heredoc) return true;
        if (TrailingBackslash(text)) return true;
        var trimmed = bare.TrimEnd();
        if (trimmed.EndsWith('|') || trimmed.EndsWith("&&", StringComparison.Ordinal)) return true;
        var open = 0;
        foreach (Match match in BlockWord().Matches(bare))
            open += match.Groups[1].Value is "fi" or "done" or "esac" or "}" ? -1 : 1;
        // An open bracket waits too, but in a case the ")" of a pattern closes nothing.
        return open > 0 || (!CaseWord().IsMatch(bare) && bare.Count(c => c == '(') > bare.Count(c => c == ')'));
    }

    /// <summary>The lines typed so far with the next one, joined the way bash keeps them.</summary>
    public static string Join(string before, string next)
    {
        var (bare, quote, heredoc) = Scan(before);
        if (quote != '\0' || heredoc || HereStart().IsMatch(bare) || CaseWord().IsMatch(bare))
            return before + "\n" + next;
        if (TrailingBackslash(before)) return before[..^1] + next;
        var end = before.TrimEnd();
        return JoinsWithSpace().IsMatch(end) ? $"{end} {next}" : $"{end}; {next}";
    }

    /// <summary>Whether the text has a here-document, which only the full shell can read.</summary>
    public static bool HasHereDocument(string text) => HereStart().IsMatch(Scan(text).Bare);

    private static bool TrailingBackslash(string text)
    {
        var count = 0;
        while (count < text.Length && text[text.Length - 1 - count] == '\\') count++;
        return count % 2 == 1;
    }

    // The text with what stands in quotes, comments and here-documents blanked, the quote left open, and whether a
    // here-document still waits for its last line.
    private static (string Bare, char Quote, bool HereDocument) Scan(string text)
    {
        var bare = new System.Text.StringBuilder();
        var waiting = new Queue<(string End, bool Tabs)>();
        var quote = '\0';
        var lines = text.Split('\n');
        foreach (var line in lines)
        {
            if (waiting.Count > 0)
            {
                var (last, tabs) = waiting.Peek();
                if ((tabs ? line.TrimStart('\t') : line) == last) waiting.Dequeue();
                continue;
            }
            var start = bare.Length;
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (quote != '\0')
                {
                    if (c == '\\' && quote == '"') i++;
                    else if (c == quote) quote = '\0';
                    bare.Append('_');
                }
                else if (c is '\'' or '"') { quote = c; bare.Append('_'); }
                else if (c == '(' && line[i..].StartsWith("((", StringComparison.Ordinal) && line.IndexOf("))", i, StringComparison.Ordinal) is > 0 and var end)
                {
                    // << in a sum moves bits; it starts no here-document.
                    bare.Append('_', end + 2 - i);
                    i = end + 1;
                }
                else if (c == '\\') { i++; bare.Append("__"); }
                else if (c == '#' && (i == 0 || line[i - 1] is ' ' or '\t' or ';')) break;
                else bare.Append(c);
            }
            // The end word may be quoted, so it is read from the line as typed.
            foreach (Match match in HereStart().Matches(bare.ToString(start, bare.Length - start)))
                if (HereEnd().Match(line, Math.Min(match.Index, line.Length)) is { Success: true } named)
                    waiting.Enqueue((named.Groups[3].Value, named.Groups[1].Value == "-"));
            bare.Append('\n');
        }
        if (bare.Length > 0) bare.Length--;
        return (bare.ToString(), quote, waiting.Count > 0);
    }

    /// <summary>
    /// Replaces "!!", "!$", "!*", "!12", "!-2" and "!name" with what was typed before. Returns null with the word that
    /// was not found.
    /// </summary>
    public static (string? Line, string Missing) Expand(string line, IReadOnlyList<string> history)
    {
        var missing = "";
        var expanded = Event().Replace(line, match =>
        {
            // Inside single quotes, after a backslash, or in a comment such as "#!/bin/bash", "!" is only a letter.
            // In [!a], ${!name} and $! it is part of the shell.
            if (!match.Groups["event"].Success || missing.Length > 0) return match.Value;
            var name = match.Groups["event"].Value;
            var found = name switch
            {
                "!" or "$" or "*" => history.Count > 0 ? history[^1] : null,
                _ when int.TryParse(name, out var number) => number < 0
                    ? (history.Count + number >= 0 ? history[history.Count + number] : null)
                    : (number >= 1 && number <= history.Count ? history[number - 1] : null),
                _ => history.LastOrDefault(h => h.StartsWith(name, StringComparison.Ordinal)),
            };
            if (found is null) { missing = match.Value; return match.Value; }
            if (name is not ("$" or "*")) return found;
            var words = Word().Matches(found).Select(w => w.Value).ToList();
            return name == "$" ? words.LastOrDefault() ?? "" : string.Join(' ', words.Skip(1));
        });
        return missing.Length > 0 ? (null, missing) : (expanded, "");
    }

    [GeneratedRegex(@"\bcase\s")]
    private static partial Regex CaseWord();

    [GeneratedRegex(@"(?<=(?:^|[;&|\n(){]|\b(?:then|do|else)\b|\bfunction\s+\w+)\s*)(if|for|while|until|case|\{|\}|fi|done|esac)(?=$|[\s;])")]
    private static partial Regex BlockWord();

    [GeneratedRegex(@"(?<!<)<<(?!<)")]
    private static partial Regex HereStart();

    [GeneratedRegex(@"<<(-?)\s*(['""\\]?)([\w.-]+)\2")]
    private static partial Regex HereEnd();

    [GeneratedRegex(@"(?:\||&&|;|\{|\(|\bthen|\bdo|\belse)$")]
    private static partial Regex JoinsWithSpace();

    [GeneratedRegex(@"'[^']*'|\\.|(?<![^\s;])#[^\n]*|(?<![\[{$])!(?<event>!|\$|\*|-?\d+|[A-Za-z_./][\w./-]*)")]
    private static partial Regex Event();

    [GeneratedRegex(@"(?:'[^']*'|""(?:\\.|[^""\\])*""|\\.|[^\s'""\\])+")]
    private static partial Regex Word();
}
