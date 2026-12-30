using System.Text.RegularExpressions;

namespace Veyra.Labs.Environments;

/// <summary>
/// What the reader of YAML does not take, since it goes line by line: texts after "|" and "&gt;", and lists over several lines.
/// Compose files and pipeline files have both.
/// </summary>
internal static partial class YamlBlocks
{
    /// <summary>
    /// The text with every block replaced by "\u0001" and its number in the list. Line numbers stay as they were.
    /// </summary>
    public static string SetAside(string text, List<string> blocks)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (BlockStart().Match(lines[i]) is { Success: true } block)
            {
                var (own, body, last) = (lines[i].Length - lines[i].TrimStart().Length, new List<string>(), i);
                for (var j = i + 1; j < lines.Count && (lines[j].Trim().Length == 0 || lines[j].Length - lines[j].TrimStart().Length > own); j++) { body.Add(lines[j]); lines[j] = ""; last = j; }
                var margin = body.Where(b => b.Trim().Length > 0).Select(b => b.Length - b.TrimStart().Length).DefaultIfEmpty(0).Min();
                var plain = body.Select(b => b.Length > margin ? b[margin..] : "").ToList();
                blocks.Add((block.Groups[2].Value[0] == '|' ? string.Join('\n', plain) : string.Join(' ', plain)).TrimEnd() + (block.Groups[2].Value.EndsWith('-') ? "" : "\n"));
                lines[i] = $"{block.Groups[1].Value} \u0001{blocks.Count - 1}";
                i = last;
                continue;
            }
            for (var j = i + 1; j < lines.Count && Open(lines[i]) > 0 && lines[i].TrimStart() is not ['#', ..]; j++) { lines[i] += " " + lines[j].Trim(); lines[j] = ""; }
        }
        return string.Join('\n', lines);

        static int Open(string line)
        {
            var bare = QuotedText().Replace(line, "");
            if (!FlowStart().IsMatch(bare)) return 0;
            return bare.Count(c => c is '[' or '{') - bare.Count(c => c is ']' or '}');
        }
    }

    [GeneratedRegex(@"\A(.*:)\s+([|>][-+]?)\s*\z")]
    private static partial Regex BlockStart();

    [GeneratedRegex("""'[^']*'|"[^"]*"|\$\{[^}]*\}|\s#.*$""")]
    private static partial Regex QuotedText();

    [GeneratedRegex(@"(:\s|-\s|\A\s*)[\[{]")]
    private static partial Regex FlowStart();
}
