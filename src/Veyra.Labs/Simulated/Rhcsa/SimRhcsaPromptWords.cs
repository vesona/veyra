using System.Globalization;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>Words of the shell that need the prompt itself: "read" waits for a typed line, "set -o noclobber" guards files, and "exec bash" starts again.</summary>
public sealed partial class SimCommands
{
    private bool _noclobber;

    [GeneratedRegex(@"\Aset\s+(?<sign>[-+])(o\s+noclobber|C)\z")]
    private static partial Regex Noclobber();

    [GeneratedRegex(@"\Aexec\s+(/usr/bin/|/bin/)?(bash|sh)(\s+(-l|-i|--login))?\z")]
    private static partial Regex NewShell();

    /// <summary>Answers a line that begins with such a word, and then the rest of the line. Null for any other line.</summary>
    private Result? WordOfThePrompt(string line, string user)
    {
        if (Nesting > 0) return null;
        var mask = ShellText.Mask(line);
        var end = mask.IndexOfAny([';', '&', '|', '<', '>', '(', '{', '\n']);
        var (first, rest) = end < 0 ? (line.Trim(), "") : (line[..end].Trim(), line[end..]);
        if (rest.Length > 0 && !rest.StartsWith(';') && !rest.StartsWith("&&", StringComparison.Ordinal)) return null;
        rest = rest.TrimStart(';', '&').Trim();
        Result Then() => rest.Length > 0 ? Interpret(rest, user) : new Result("");

        if (Noclobber().Match(first) is { Success: true } guard)
        {
            _noclobber = guard.Groups["sign"].Value == "-";
            return Then();
        }
        if (NewShell().IsMatch(first)) return Then();
        if (!Interactive || _feed is not null || FirstWord(first) != "read") return null;
        var words = Tokenize(first).SelectMany(t => Expand(t.Text, user)).Skip(1).ToList();
        if (ReadOptions(words) is not { } options) return null;
        Pending = new(options.Prompt, options.Secret, typed =>
        {
            var read = ReadLine(words, typed + "\n");
            return read.Code == 0 ? Then() : read;
        });
        return new Result("");
    }

    private sealed record ReadHow(string Prompt, bool Secret, bool Raw, int Most, List<string> Names);

    /// <summary>The options of "read", or null when it has one the simulated shell does not know.</summary>
    private static ReadHow? ReadOptions(List<string> args)
    {
        var how = new ReadHow("", false, false, int.MaxValue, []);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].Length < 2 || args[i][0] != '-') return how with { Names = args[i..] };
            if (args[i] == "--") return how with { Names = args[(i + 1)..] };
            for (var at = 1; at < args[i].Length; at++)
            {
                var letter = args[i][at];
                if (letter == 'r') { how = how with { Raw = true }; continue; }
                if (letter == 's') { how = how with { Secret = true }; continue; }
                if (letter == 'e') continue;
                if (letter is not ('p' or 'n' or 'N' or 't')) return null;
                // The value is the rest of the word, or the next one.
                var value = at + 1 < args[i].Length ? args[i][(at + 1)..] : args.ElementAtOrDefault(++i);
                if (value is null) return null;
                if (letter == 'p') how = how with { Prompt = value };
                else if (letter is 'n' or 'N' && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var most)) how = how with { Most = most };
                break;
            }
        }
        return how;
    }
}
