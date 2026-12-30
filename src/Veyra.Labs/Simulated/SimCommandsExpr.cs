using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>expr and timeout, which older scripts use for sums and to stop a command that takes too long.</summary>
public sealed partial class SimCommands
{
    /// <summary>"expr 1 + 2": each operand and operator is a word of its own.</summary>
    private static Result Expr(List<string> words)
    {
        if (words.Count > 0 && words[0] == "--") words = words.Skip(1).ToList();
        if (words.Count == 0) return Fail("expr: missing operand\nTry 'expr --help' for more information.", 2);
        var at = 0;
        string? problem = null;
        var value = Either(0);
        if (problem is null && at < words.Count) problem = $"syntax error: unexpected argument ‘{words[at]}’";
        return problem is not null ? Fail($"expr: {problem}", 2) : new Result(value + "\n", value.Length == 0 || IsZero(value) ? 1 : 0);

        static bool IsZero(string text) => BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && number.IsZero;
        bool Next(params string[] operators) => problem is null && at < words.Count && operators.Contains(words[at]);
        string Wrong(string what) { problem ??= what; return ""; }

        string Either(int deep)
        {
            var left = Both(deep);
            while (Next("|"))
            {
                at++;
                var right = Both(deep);
                if (left.Length == 0 || IsZero(left)) left = right.Length == 0 ? "0" : right;
            }
            return left;
        }

        string Both(int deep)
        {
            var left = Compared(deep);
            while (Next("&"))
            {
                at++;
                var right = Compared(deep);
                if (left.Length == 0 || IsZero(left) || right.Length == 0 || IsZero(right)) left = "0";
            }
            return left;
        }

        string Compared(int deep)
        {
            var left = Sum(deep);
            while (Next("<", "<=", "=", "==", "!=", ">=", ">"))
            {
                var by = words[at++];
                var right = Sum(deep);
                var order = Number(left) is { } a && Number(right) is { } b ? a.CompareTo(b) : string.CompareOrdinal(left, right);
                left = by switch { "<" => order < 0, "<=" => order <= 0, "=" or "==" => order == 0, "!=" => order != 0, ">=" => order >= 0, _ => order > 0 } ? "1" : "0";
            }
            return left;
        }

        string Sum(int deep)
        {
            var left = Product(deep);
            while (Next("+", "-")) left = Work(left, words[at++], Product(deep));
            return left;
        }

        string Product(int deep)
        {
            var left = Matched(deep);
            while (Next("*", "/", "%")) left = Work(left, words[at++], Matched(deep));
            return left;
        }

        string Work(string left, string by, string right)
        {
            if (problem is not null) return "";
            if (Number(left) is not { } a || Number(right) is not { } b) return Wrong("non-integer argument");
            if (by is "/" or "%" && b.IsZero) return Wrong("division by zero");
            if (left.Length + right.Length > 5000) return Wrong("the simulated server stops a number this long");
            return (by switch { "+" => a + b, "-" => a - b, "*" => a * b, "/" => BigInteger.Divide(a, b), _ => BigInteger.Remainder(a, b) }).ToString(CultureInfo.InvariantCulture);
        }

        // "TEXT : PATTERN" gives what \( \) found, or how many characters matched from the start.
        string Matched(int deep)
        {
            var left = Word(deep);
            while (Next(":")) { at++; left = Match(left, Word(deep)); }
            return left;
        }

        string Match(string text, string pattern)
        {
            if (problem is not null) return "";
            if (PosixPattern.Compile(pattern.StartsWith('^') ? pattern : "^" + pattern, false, PatternReader.Grep, out var wrong) is not { } regex) return Wrong(wrong);
            var found = PosixPattern.Find(regex, text, 0);
            return regex.GetGroupNumbers().Length > 1 ? found.Success ? found.Groups[1].Value : "" : (found.Success ? found.Length : 0).ToString(CultureInfo.InvariantCulture);
        }

        string Word(int deep)
        {
            if (problem is not null) return "";
            if (at >= words.Count) return Wrong($"syntax error: missing argument after ‘{words[^1]}’");
            var word = words[at++];
            // No learner nests this deep, and a real expr has no such limit.
            if (deep > 200) return Wrong("too deeply nested for the simulated server");
            if (word == "(")
            {
                var inner = Either(deep + 1);
                if (problem is null && (at >= words.Count || words[at++] != ")")) return Wrong(at >= words.Count ? $"syntax error: expecting ')' after ‘{words[^1]}’" : $"syntax error: expecting ')' instead of ‘{words[at - 1]}’");
                return inner;
            }
            if (word is ")") return Wrong("syntax error: unexpected ')'");
            if (word == "+" && at < words.Count) return words[at++];
            if (word == "length" && at < words.Count) return Word(deep + 1).Length.ToString(CultureInfo.InvariantCulture);
            if (word == "index" && at + 1 < words.Count) return (Word(deep + 1).IndexOfAny([.. Word(deep + 1)]) + 1).ToString(CultureInfo.InvariantCulture);
            if (word == "match" && at + 1 < words.Count) return Match(Word(deep + 1), Word(deep + 1));
            if (word == "substr" && at + 2 < words.Count)
            {
                var text = Word(deep + 1);
                var (from, length) = (Number(Word(deep + 1)), Number(Word(deep + 1)));
                if (from is not { } start || length is not { } count || start < 1 || count < 1 || start > text.Length) return "";
                return text.Substring((int)start - 1, (int)BigInteger.Min(count, text.Length - (int)start + 1));
            }
            return word;
        }

        static BigInteger? Number(string text) => Regex.IsMatch(text, @"\A-?[0-9]+\z", RegexOptions.CultureInvariant) ? BigInteger.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>"timeout 5 COMMAND". Time only passes for sleep here, so it stops that, and a script that would never end.</summary>
    private Result Timeout(List<string> args, string stdin, string user)
    {
        const string Try = "\nTry 'timeout --help' for more information.";
        var options = new GivenOptions();
        if (ReadOptions("timeout", args, "v", "sk", "signal=s kill-after=k verbose=v preserve-status=p foreground=f", options, 125, stops: true) is { } wrong) return wrong;
        if (options.Operands.Count < 2) return Fail(Try[1..], 125);
        if (Seconds(options.Operands[0]) is not { } most) return Fail($"timeout: invalid time interval ‘{options.Operands[0]}’{Try}", 125);
        var command = options.Operands.Skip(1).ToList();
        if (most > 0 && command[0] == "sleep" && command.Skip(1).Sum(w => Seconds(w) ?? 0) > most) return new Result("", 124);
        var result = Execute(command, stdin, user);
        if (Math.Max(result.Error.LastIndexOf(SimScriptHost.StoppedLine, StringComparison.Ordinal), result.Error.LastIndexOf(LoopStopped, StringComparison.Ordinal)) is >= 0 and var end) return new Result(result.Output, 124, result.Error[..end]);
        return result.Code == 127 && result.Error.Contains("command not found", StringComparison.Ordinal)
            ? Fail($"timeout: failed to run command ‘{command[0]}’: No such file or directory", 127) : result;
    }

    private static double? Seconds(string text)
    {
        var match = Regex.Match(text, @"\A([0-9]*\.?[0-9]+)([smhd]?)\z", RegexOptions.CultureInvariant);
        if (!match.Success) return text == "infinity" ? double.MaxValue : null;
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * (match.Groups[2].Value switch { "m" => 60, "h" => 3600, "d" => 86400, _ => 1 });
    }
}
