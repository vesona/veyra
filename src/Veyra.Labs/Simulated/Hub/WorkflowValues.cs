using System.Globalization;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// What stands between ${{ and }}: names such as github.sha, comparisons, and functions. A name that has no value is empty,
/// which is why a misspelled one goes unnoticed until something needs it.
/// </summary>
/// <param name="find">The value of a name such as "github.sha", or null.</param>
/// <param name="went">How everything before went: "success" or "failure".</param>
internal sealed partial class WorkflowValues(Func<string, string?> find, string went)
{
    private static readonly string[] Places = ["github", "env", "vars", "secrets", "needs", "steps", "job", "runner", "inputs", "strategy", "matrix"];
    private static readonly string[] Functions = ["success", "failure", "always", "cancelled", "contains", "startswith", "endswith", "format"];

    [GeneratedRegex(@"\$\{\{(.*?)\}\}", RegexOptions.Singleline)] public static partial Regex Marked();

    /// <summary>A condition without the ${{ }} it may be written in.</summary>
    public static string Bare(string text) => Marked().Match(text) is { Success: true } match && match.Length == text.Length ? match.Groups[1].Value.Trim() : text;

    /// <summary>Text with every ${{ }} filled in.</summary>
    public string Filled(string text) => Marked().Replace(text, m => Shown(Of(m.Groups[1].Value.Trim())));

    /// <summary>Whether a step or job goes ahead. Without a word on how things went, it does only when all went well.</summary>
    public bool Goes(string? condition)
    {
        if (string.IsNullOrWhiteSpace(condition)) return went == "success";
        // "${{ a }} == 'b'" is text with something filled in, and text that is not empty counts as yes.
        if (Marked().IsMatch(condition)) return Filled(condition).Length > 0;
        return (AsksHow().IsMatch(condition) || went == "success") && True(Of(condition));
    }

    /// <summary>What is wrong with an expression, as GitHub says it, or null.</summary>
    public static string? Mistake(string text)
    {
        if (Marked().IsMatch(text)) return null;
        try { new WorkflowValues(_ => null, "success").Of(text); return null; }
        catch (WorkflowProblem wrong) { return wrong.Message; }
    }

    [GeneratedRegex(@"\b(success|failure|always|cancelled)\s*\(", RegexOptions.IgnoreCase)] private static partial Regex AsksHow();
    [GeneratedRegex(@"\G\s*(?:(?<text>'(?:[^']|'')*')|(?<number>-?\d+(?:\.\d+)?)|(?<name>[A-Za-z_][\w-]*(?:\.[A-Za-z_*][\w-]*|\['[^']*'\])*)|(?<sign>==|!=|&&|\|\||<=|>=|[!<>(),]))")] private static partial Regex Word();

    // ---- reading and working out in one go ----------------------------------------------------

    private List<(string Kind, string Text, int At)> _words = [];
    private int _next;
    private string _source = "";

    private object Of(string text)
    {
        (_source, _words, _next) = (text, [], 0);
        var at = 0;
        while (at < text.TrimEnd().Length)
        {
            var match = Word().Match(text, at);
            if (!match.Success)
            {
                var rest = text[at..].TrimStart();
                throw Wrong($"Unexpected symbol: '{rest.Split(' ')[0]}'", text.Length - rest.Length);
            }
            var kind = match.Groups["text"].Success ? "text" : match.Groups["number"].Success ? "number" : match.Groups["name"].Success ? "name" : "sign";
            _words.Add((kind, match.Groups[kind].Value, match.Groups[kind].Index));
            at = match.Index + match.Length;
        }
        if (_words.Count == 0) throw new WorkflowProblem("An expression was expected");
        var value = Either();
        if (_next < _words.Count) throw Wrong($"Unexpected symbol: '{_words[_next].Text}'", _words[_next].At);
        return value;
    }

    private WorkflowProblem Wrong(string what, int at) => new($"{what}. Located at position {at + 1} within expression: {_source}");

    private bool Take(string sign)
    {
        if (_next >= _words.Count || _words[_next] is not ("sign", var text, _) || text != sign) return false;
        _next++;
        return true;
    }

    // "a || b" gives a when a counts as yes, so it also fills in what is missing.
    private object Either()
    {
        var left = Both();
        while (Take("||")) { var right = Both(); left = True(left) ? left : right; }
        return left;
    }

    private object Both()
    {
        var left = Compared();
        while (Take("&&")) { var right = Compared(); left = True(left) ? right : left; }
        return left;
    }

    private object Compared()
    {
        var left = One();
        foreach (var sign in (string[])["==", "!=", "<=", ">=", "<", ">"])
            if (Take(sign))
            {
                var right = One();
                var order = left is string a && right is string b ? string.Compare(a, b, StringComparison.OrdinalIgnoreCase) : (double?)null;
                var (x, y) = (Number(left), Number(right));
                return sign switch
                {
                    "==" => order is null ? x == y : order == 0, "!=" => order is null ? x != y : order != 0,
                    "<" => order is null ? x < y : order < 0, ">" => order is null ? x > y : order > 0, "<=" => order is null ? x <= y : order <= 0, _ => order is null ? x >= y : order >= 0,
                };
            }
        return left;
    }

    private object One()
    {
        if (Take("!")) return !True(One());
        if (Take("("))
        {
            var inside = Either();
            return Take(")") ? inside : throw Wrong("Unexpected end of expression", _source.Length - 1);
        }
        if (_next >= _words.Count) throw Wrong("Unexpected end of expression", Math.Max(_source.Length - 1, 0));
        var (kind, text, at) = _words[_next++];
        if (kind == "text") return text[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (kind == "number") return double.Parse(text, CultureInfo.InvariantCulture);
        if (kind == "sign") throw Wrong($"Unexpected symbol: '{text}'", at);
        if (text is "true" or "false") return text == "true";
        if (text == "null") return "";
        if (Take("(")) return Call(text, at);
        var name = Index().Replace(text, ".$1");
        if (!Places.Contains(name.Split('.')[0])) throw Wrong($"Unrecognized named-value: '{name.Split('.')[0]}'", at);
        return find(name) ?? "";
    }

    [GeneratedRegex(@"\['([^']*)'\]")] private static partial Regex Index();

    private object Call(string name, int at)
    {
        if (!Functions.Contains(name.ToLowerInvariant()))
            throw OtherFunctions().IsMatch(name) ? new WorkflowProblem($"the simulated server does not have {name}()") : Wrong($"Unrecognized function: '{name}'", at);
        var given = new List<string>();
        while (!Take(")"))
        {
            if (given.Count > 0 && !Take(",")) throw Wrong("Unexpected end of expression", _source.Length - 1);
            given.Add(Shown(Either()));
        }
        var least = name.ToLowerInvariant() switch { "contains" or "startswith" or "endswith" => 2, "format" => 1, _ => 0 };
        if (given.Count < least) throw Wrong($"Too few parameters supplied: '{name}'", at);
        return name.ToLowerInvariant() switch
        {
            "success" => went == "success", "failure" => went == "failure", "always" => true, "cancelled" => false,
            "contains" => given[0].Contains(given[1], StringComparison.OrdinalIgnoreCase),
            "startswith" => given[0].StartsWith(given[1], StringComparison.OrdinalIgnoreCase), "endswith" => given[0].EndsWith(given[1], StringComparison.OrdinalIgnoreCase),
            _ => Hole().Replace(given[0], m => given.ElementAtOrDefault(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) + 1) ?? ""),
        };
    }

    [GeneratedRegex(@"\{(\d)\}")] private static partial Regex Hole();
    [GeneratedRegex(@"\A(join|toJSON|fromJSON|hashFiles)\z", RegexOptions.IgnoreCase)] private static partial Regex OtherFunctions();

    private static bool True(object value) => value switch { bool yes => yes, double number => number != 0, string text => text.Length > 0, _ => false };

    private static double Number(object value) => value switch
    {
        bool yes => yes ? 1 : 0, double number => number, string { Length: 0 } => 0,
        string text => double.TryParse(text, CultureInfo.InvariantCulture, out var number) ? number : double.NaN, _ => double.NaN,
    };

    private static string Shown(object value) => value switch { bool yes => yes ? "true" : "false", double number => number.ToString(CultureInfo.InvariantCulture), _ => (string)value };
}
