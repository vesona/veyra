using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>Commands the shell answers itself: echo, printf, type and command -v.</summary>
public sealed partial class SimCommands
{
    private static readonly string[] ShellBuiltins = ["cd", "command", "echo", "exit", "export", "false", "help", "history", "kill", "printf", "pwd", "test", "true", "type", "unset"];

    /// <summary>"command -v": where each name is, and nothing for one that is not there.</summary>
    private Result CommandV(List<string> names, string user, bool wordy)
    {
        var output = new StringBuilder();
        var found = false;
        foreach (var name in names)
        {
            var at = ShellBuiltins.Contains(name) ? name : Program(name, user);
            if (at is null) continue;
            found = true;
            output.Append(!wordy ? at : at == name ? $"{name} is a shell builtin" : $"{name} is {at}").Append('\n');
        }
        return new Result(output.ToString(), found ? 0 : 1);
    }

    private Result TypeOf(List<string> args, string user)
    {
        var terse = args.Remove("-t");
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var name in args)
        {
            if (machine.IsRhcsa && Nesting == 0 && _aliases.TryGetValue(name, out var alias))
                output.Append(terse ? "alias\n" : $"{name} is aliased to `{alias}'\n");
            else if (ShellBuiltins.Contains(name)) output.Append(terse ? "builtin\n" : $"{name} is a shell builtin\n");
            else if (Program(name, user) is { } path) output.Append(terse ? "file\n" : $"{name} is {path}\n");
            else if (!terse) errors.Append($"bash: type: {name}: not found\n");
        }
        var missing = args.Count(a => !ShellBuiltins.Contains(a) && !(machine.IsRhcsa && _aliases.ContainsKey(a)) && Program(a, user) is null);
        return new Result(output.ToString(), args.Count > 0 && missing == 0 ? 0 : 1, errors.ToString());
    }

    // ---- echo and printf ---------------------------------------------------------------------

    private static Result Echo(List<string> args)
    {
        bool newline = true, escapes = false;
        var start = 0;
        // Only leading words made of n, e and E are options; anything else is printed.
        for (; start < args.Count && args[start].Length > 1 && args[start][0] == '-' && args[start][1..].All(c => c is 'n' or 'e' or 'E'); start++)
            foreach (var c in args[start][1..])
                if (c == 'n') newline = false;
                else escapes = c == 'e';
        var text = string.Join(' ', args.Skip(start));
        if (escapes)
        {
            var stop = text.IndexOf("\\c", StringComparison.Ordinal);
            if (stop >= 0) { text = text[..stop]; newline = false; }
            text = Unescape(text);
        }
        return new Result(text + (newline ? "\n" : ""));
    }

    /// <param name="printfB">printf %b reads \101 as well as \0101; echo -e only reads \0101.</param>
    private static string Unescape(string text, bool printfB = false)
    {
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 >= text.Length) result.Append(text[i]);
            else i = Escape(text, i, inFormat: false, printfB, result);
        }
        return result.ToString();
    }

    /// <summary>Writes what the escape at this backslash means, and says where the escape ends.</summary>
    private static int Escape(string text, int backslash, bool inFormat, bool printfB, StringBuilder result)
    {
        var at = backslash + 1;
        var c = text[at];
        if (c == 'x' && at + 1 < text.Length && char.IsAsciiHexDigit(text[at + 1]))
        {
            var digits = at + 2 < text.Length && char.IsAsciiHexDigit(text[at + 2]) ? 2 : 1;
            result.Append((char)Convert.ToInt32(text.Substring(at + 1, digits), 16));
            return at + digits;
        }
        if (c == '0' && !inFormat || (inFormat || printfB) && c is >= '0' and <= '7')
        {
            // Up to three digits. In echo -e and %b a leading 0 does not count as one of them.
            var from = c == '0' && !inFormat ? at + 1 : at;
            var to = from;
            while (to < text.Length && to < from + 3 && text[to] is >= '0' and <= '7') to++;
            result.Append(to > from ? (char)(Convert.ToInt32(text[from..to], 8) & 0xFF) : '\0');
            return to - 1;
        }
        result.Append(c switch { 'n' => "\n", 't' => "\t", 'r' => "\r", '\\' => "\\", 'a' => "\a", 'e' => "\x1b", _ => "\\" + c });
        return at;
    }

    private static Result Printf(List<string> args)
    {
        if (args.Count == 0) return Fail("printf: usage: printf [-v var] format [arguments]", 2);
        var format = args[0];
        var values = args.Skip(1).ToList();
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var used = 0;
        // The format is used again until every argument has been printed.
        do
        {
            var took = 0;
            for (var i = 0; i < format.Length; i++)
            {
                if (format[i] == '\\' && i + 1 < format.Length)
                {
                    i = Escape(format, i, inFormat: true, printfB: false, output);
                    continue;
                }
                if (format[i] != '%') { output.Append(format[i]); continue; }
                var spec = Regex.Match(format[(i + 1)..], @"\A([-0 +]*)(\d*)(\.\d*)?([sdibcxXof%])");
                if (!spec.Success) { output.Append('%'); continue; }
                i += spec.Length;
                var conversion = spec.Groups[4].Value[0];
                if (conversion == '%') { output.Append('%'); continue; }
                var value = used < values.Count ? values[used] : null;
                if (value is not null) { used++; took++; }
                string text;
                if (conversion is 'd' or 'i' or 'x' or 'X' or 'o')
                {
                    if (!long.TryParse(value ?? "0", NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                    {
                        errors.Append($"bash: printf: {value}: invalid number\n");
                        number = 0;
                    }
                    text = conversion switch
                    {
                        'x' => number.ToString("x", CultureInfo.InvariantCulture),
                        'X' => number.ToString("X", CultureInfo.InvariantCulture),
                        'o' => Convert.ToString(number, 8),
                        _ => number.ToString(CultureInfo.InvariantCulture),
                    };
                    if (spec.Groups[1].Value.Contains('0') && !spec.Groups[1].Value.Contains('-') && int.TryParse(spec.Groups[2].Value, out var zeros))
                        text = text.StartsWith('-') ? "-" + text[1..].PadLeft(Math.Max(0, zeros - 1), '0') : text.PadLeft(zeros, '0');
                }
                else if (conversion == 'f')
                {
                    if (!double.TryParse(value ?? "0", NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
                    {
                        errors.Append($"bash: printf: {value}: invalid number\n");
                        real = 0;
                    }
                    var places = spec.Groups[3].Success ? int.Parse("0" + spec.Groups[3].Value[1..], CultureInfo.InvariantCulture) : 6;
                    text = real.ToString("F" + Math.Min(places, 20), CultureInfo.InvariantCulture);
                }
                else if (conversion == 'c') text = value is { Length: > 0 } ? value[..1] : "";
                else
                {
                    text = conversion == 'b' ? Unescape(value ?? "", printfB: true) : value ?? "";
                    if (spec.Groups[3].Success && int.TryParse("0" + spec.Groups[3].Value[1..], out var precision) && precision < text.Length) text = text[..precision];
                }
                if (int.TryParse(spec.Groups[2].Value, out var width))
                    text = spec.Groups[1].Value.Contains('-') ? text.PadRight(width) : text.PadLeft(width);
                output.Append(text);
            }
            if (took == 0) break;
        }
        while (used < values.Count);
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }
}
