using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// A function that calls itself for ever. The interpreter does not notice, and would fill the computer's memory where
/// a real bash crashes, so such functions get a first command that ends the script when they are too deep.
/// </summary>
internal static partial class ScriptDepth
{
    private const int Most = 1000;
    private static readonly string Check = $"[ ${{#FUNCNAME[@]}} -lt {Most} ] || {{ echo \"${{FUNCNAME[0]}}: maximum function nesting level exceeded ({Most})\" >&2; exit 139; }}; ";

    /// <summary>The script, with the check in each function when any of them can come back to itself.</summary>
    public static string Watched(string script)
    {
        if (!script.Contains("()", StringComparison.Ordinal) && !script.Contains("function", StringComparison.Ordinal)) return script;
        var mask = ShellText.Mask(script);
        var functions = Function().Matches(mask).Where(m => End(mask, m.Index + m.Length) > 0)
            .Select(m => (Name: m.Groups[1].Value + m.Groups[2].Value, Start: m.Index + m.Length, End: End(mask, m.Index + m.Length))).ToList();
        // A name may also stand in $( ) inside quotes, so the text itself is searched.
        var calls = functions.Select(f => functions.Where(g => Regex.IsMatch(script[f.Start..f.End], $@"(?<![\w$-]){Regex.Escape(g.Name)}(?![\w-])", RegexOptions.CultureInvariant)).Select(g => g.Name).ToList()).ToList();
        bool Returns(int first)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var ahead = new Stack<string>(calls[first]);
            while (ahead.TryPop(out var name))
            {
                if (name == functions[first].Name) return true;
                if (seen.Add(name))
                    for (var i = 0; i < functions.Count; i++)
                        if (functions[i].Name == name) foreach (var next in calls[i]) ahead.Push(next);
            }
            return false;
        }

        for (var i = functions.Count - 1; i >= 0; i--)
            if (Returns(i) && !script.AsSpan(functions[i].Start).TrimStart().StartsWith("[ ${#FUNCNAME[@]} -lt ")) script = script.Insert(functions[i].Start, " " + Check);
        return script;
    }

    /// <summary>What "declare -f" printed, without the check.</summary>
    public static string Unwatched(string functions) => Added().Replace(functions, "");

    // Where the block that was opened just before "from" closes.
    private static int End(string mask, int from)
    {
        var open = 1;
        for (var i = from; i < mask.Length; i++)
            if (mask[i] == '{') open++;
            else if (mask[i] == '}' && --open == 0) return i;
        return -1;
    }

    [GeneratedRegex(@"(?:(?<=^|[\s;&|{}])([^\s;&|(){}$<>=]+)\s*\(\)|\bfunction\s+([^\s;&|(){}$]+)(?:\s*\(\))?)\s*\{(?=\s)", RegexOptions.CultureInvariant)]
    private static partial Regex Function();

    [GeneratedRegex(@"\[ \$\{#FUNCNAME\[@\]\} -lt [0-9]+ \] \|\| \{\s*echo ""[^""]*"" (?:>&2|1>&2);\s*exit 139;?\s*\};?\s*")]
    private static partial Regex Added();
}
