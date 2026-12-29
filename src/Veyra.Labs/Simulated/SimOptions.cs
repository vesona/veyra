using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Reads a command's options as GNU programs do, and lays out numbers and checksums for the text tools.</summary>
public sealed partial class SimCommands
{
    /// <summary>What the words behind a command asked for: each option by its letter, in order, and the rest.</summary>
    private sealed class GivenOptions
    {
        public List<(char Letter, string Value)> Given { get; } = [];
        public List<string> Operands { get; } = [];
        public bool Has(char letter) => Given.Exists(o => o.Letter == letter);
        /// <summary>The value the option was given last, or null.</summary>
        public string? Of(char letter) => Given.FindLast(o => o.Letter == letter) is { Letter: not '\0' } found ? found.Value : null;
    }

    /// <summary>
    /// Reads short options (-ab, -k2, -k 2) and long ones (--key=2, --key 2, --rev for --reverse). Returns the complaint
    /// GNU has about them, or null.
    /// </summary>
    /// <param name="plain">The letters that stand alone.</param>
    /// <param name="valued">The letters that take a value.</param>
    /// <param name="longs">Each long name with its letter, as in "reverse=r key=k".</param>
    /// <param name="stops">Whether the first word that is no option ends them, as for xargs.</param>
    private static Result? ReadOptions(string command, List<string> args, string plain, string valued, string longs, GivenOptions read, int code = 1, bool stops = false)
    {
        var names = longs.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => (Name: n[..^2], Letter: n[^1])).ToList();
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i];
            if (word == "--") { read.Operands.AddRange(args.Skip(i + 1)); break; }
            if (word.Length < 2 || word[0] != '-')
            {
                if (stops) { read.Operands.AddRange(args.Skip(i)); break; }
                read.Operands.Add(word);
                continue;
            }
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = word.IndexOf('=', StringComparison.Ordinal);
                var name = equals < 0 ? word[2..] : word[2..equals];
                var fits = names.FindAll(n => n.Name == name);
                if (fits.Count == 0) fits = names.FindAll(n => n.Name.StartsWith(name, StringComparison.Ordinal));
                if (fits.Count == 0) return Missing(command, $"unrecognized option '{word}'", code);
                if (fits.Select(f => f.Letter).Distinct().Count() > 1)
                    return Missing(command, $"option '{word}' is ambiguous; possibilities:{string.Concat(fits.Select(f => $" '--{f.Name}'"))}", code);
                var letter = fits[0].Letter;
                var takes = valued.Contains(letter);
                if (!takes && equals >= 0) return Missing(command, $"option '--{fits[0].Name}' doesn't allow an argument", code);
                if (takes && equals < 0 && i + 1 >= args.Count) return Missing(command, $"option '--{fits[0].Name}' requires an argument", code);
                read.Given.Add((letter, !takes ? "" : equals >= 0 ? word[(equals + 1)..] : args[++i]));
                continue;
            }
            for (var j = 1; j < word.Length; j++)
            {
                if (plain.Contains(word[j])) { read.Given.Add((word[j], "")); continue; }
                if (!valued.Contains(word[j])) return BadOption(command, word[j], code);
                if (j + 1 >= word.Length && i + 1 >= args.Count) return Missing(command, $"option requires an argument -- '{word[j]}'", code);
                read.Given.Add((word[j], j + 1 < word.Length ? word[(j + 1)..] : args[++i]));
                break;
            }
        }
        return null;
    }

    private static bool Whole(string? text, out int number) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) || (number = int.MaxValue) > 0 && text is { Length: > 9 } && text.All(char.IsAsciiDigit);

    /// <summary>sha256sum, md5sum and the like: a line for each file, or with -c a check of the files a list names.</summary>
    private Result Checksums(string command, List<string> args, string stdin, string user, Func<byte[], string> digest)
    {
        var options = new GivenOptions();
        if (ReadOptions(command, args, "cbtwzqsi", "", "check=c binary=b text=t warn=w quiet=q status=s ignore-missing=i zero=z", options) is { } wrong) return wrong;
        var names = options.Operands.Count == 0 ? ["-"] : options.Operands;
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var failed = false;
        string? Sum(string name)
        {
            var (content, error) = name == "-" ? (stdin, null) : Read(Full(name), user);
            if (error is null) return digest(Encoding.UTF8.GetBytes(content!));
            errors.Append($"{command}: {name}: {error}\n");
            failed = true;
            return null;
        }
        if (!options.Has('c'))
        {
            foreach (var name in names)
                if (Sum(name) is { } sum) output.Append($"{sum}  {name}\n");
            return new Result(output.ToString(), failed ? 1 : 0, errors.ToString());
        }
        foreach (var list in names)
        {
            var (content, error) = list == "-" ? (stdin, null) : Read(Full(list), user);
            if (error is not null) { errors.Append($"{command}: {list}: {error}\n"); failed = true; continue; }
            int lines = 0, unread = 0, bad = 0, odd = 0, wide = digest([]).Length;
            foreach (var line in Lines(content!))
            {
                // The sum, a blank, and a blank or "*" in front of the name.
                if (line.Length < wide + 3 || !line[..wide].All(char.IsAsciiHexDigit) || line[wide] != ' ') { odd++; continue; }
                lines++;
                var name = line[(wide + 2)..];
                if (options.Has('i') && !machine.Files.ContainsKey(Follow(Full(name)))) continue;
                var sum = Sum(name);
                var right = string.Equals(sum, line[..wide], StringComparison.OrdinalIgnoreCase);
                if (sum is null) unread++;
                else if (!right) bad++;
                if (!options.Has('s') && !(right && options.Has('q'))) output.Append($"{name}: {(sum is null ? "FAILED open or read" : right ? "OK" : "FAILED")}\n");
            }
            failed |= unread + bad > 0 || lines == 0;
            if (lines == 0) { errors.Append($"{command}: {(list == "-" ? "'standard input'" : list)}: no properly formatted checksum lines found\n"); continue; }
            if (options.Has('s')) continue;
            if (odd > 0) errors.Append($"{command}: WARNING: {odd} line{(odd == 1 ? " is" : "s are")} improperly formatted\n");
            if (unread > 0) errors.Append($"{command}: WARNING: {unread} listed file{(unread == 1 ? "" : "s")} could not be read\n");
            if (bad > 0) errors.Append($"{command}: WARNING: {bad} computed checksum{(bad == 1 ? "" : "s")} did NOT match\n");
        }
        return new Result(output.ToString(), failed ? 1 : 0, errors.ToString());
    }
}
