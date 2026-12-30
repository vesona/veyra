using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>xargs.</summary>
public sealed partial class SimCommands
{
    /// <summary>"xargs COMMAND": the command once or more often, with the words of its input added.</summary>
    private Result Xargs(List<string> args, string stdin, string user)
    {
        var options = new GivenOptions();
        // "-i" is an old way to write "-I {}".
        if (ReadOptions("xargs", [.. args.Select((a, i) => a == "-i" && args.Take(i).All(b => b.StartsWith('-')) ? "-I{}" : a)], "0rtpx", "adEILnPs", "null=0 no-run-if-empty=r verbose=t interactive=p exit=x arg-file=a "
            + "delimiter=d eof=E replace=I max-lines=L max-args=n max-procs=P max-chars=s", options, stops: true) is { } wrong) return wrong;
        if (options.Has('p')) return Fail("xargs: failed to open /dev/tty for reading: No such file or directory");
        foreach (var letter in "nLPs")
            if (options.Of(letter) is { } amount && (!Whole(amount, out var many) || many == 0 && letter != 'P')) return Missing("xargs", $"{(Whole(amount, out _) ? $"value {amount} for -{letter} option should be >= 1" : $"invalid number \"{amount}\" for -{letter} option")}");
        var input = stdin;
        if (options.Of('a') is { } file)
        {
            var (content, error) = Read(Full(file), user);
            if (error is not null) return Fail($"xargs: Cannot open input file '{file}': {error}");
            input = content!;
        }
        char? delimiter = options.Has('0') ? '\0' : options.Of('d') switch { null => null, "\\n" => '\n', "\\t" => '\t', "\\0" => '\0', { Length: 1 } one => one[0], _ => '?' };
        if (delimiter == '?' && options.Of('d') != "?") return Fail($"xargs: Invalid input delimiter specification {options.Of('d')}: the delimiter must be either a single character or an escape sequence starting with \\.");
        var place = options.Of('I');

        // The words of each line. With -I a line is one thing, put wherever the mark stands.
        var lines = new List<List<string>>();
        if (delimiter is { } by)
        {
            var pieces = input.Split(by);
            lines.AddRange((pieces[^1].Length == 0 ? pieces[..^1] : pieces).Select(p => new List<string> { p }));
        }
        else if (XargsWords(input, whole: place is not null, lines) is { } unread) return unread;

        var command = options.Operands.Count > 0 ? options.Operands : ["echo"];
        var words = lines.SelectMany(l => l).ToList();
        if (words.Count > 5000) return Fail("xargs: the simulated server stops at 5000 words");
        if (words.Count == 0 && (options.Has('r') || place is not null)) return new Result("");
        IEnumerable<List<string>> batches = place is not null ? words.Select(w => new List<string> { w })
            : options.Of('L') is { } group && Whole(group, out var tall) ? lines.Chunk(tall).Select(c => c.SelectMany(l => l).ToList())
            : options.Of('n') is { } each && Whole(each, out var wide) && words.Count > 0 ? words.Chunk(wide).Select(c => c.ToList()) : [words];

        var output = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        foreach (var batch in batches)
        {
            List<string> line = place is null ? [.. command, .. batch] : [command[0], .. command.Skip(1).Select(a => a.Replace(place, batch[0], StringComparison.Ordinal))];
            if (options.Has('t')) errors.Append(string.Join(' ', line)).Append('\n');
            var result = Execute(AsProgram(line), "", user);
            // The command is started by xargs itself, which has its own words for one that is not there.
            if (result.Code == 127 && result.Error.Contains("command not found", StringComparison.Ordinal))
                return new Result(output.ToString(), 127, errors + $"xargs: {line[0]}: No such file or directory\n");
            output.Append(result.Output);
            errors.Append(result.Error);
            if (result.Code == 255) return new Result(output.ToString(), 124, errors + $"xargs: {line[0]}: exited with status 255; aborting\n");
            // xargs answers 123 when a command it ran failed.
            if (result.Code != 0) code = 123;
        }
        return new Result(output.ToString(), code, errors.ToString());
    }

    // Blanks part the words, and quotes and backslashes keep them together, also here.
    private static Result? XargsWords(string input, bool whole, List<List<string>> lines)
    {
        foreach (var text in Lines(input))
        {
            var words = new List<string>();
            var word = new StringBuilder();
            var begun = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c is '\'' or '"')
                {
                    var end = text.IndexOf(c, i + 1);
                    if (end < 0) return Fail($"xargs: unmatched {(c == '"' ? "double" : "single")} quote; by default quotes are special to xargs unless you use the -0 option");
                    word.Append(text, i + 1, end - i - 1);
                    (i, begun) = (end, true);
                }
                else if (c == '\\' && i + 1 < text.Length) { word.Append(text[++i]); begun = true; }
                else if (c is ' ' or '\t' && (!whole || !begun))
                {
                    if (begun) words.Add(word.ToString());
                    word.Clear();
                    begun = false;
                }
                else { word.Append(c); begun = true; }
            }
            if (begun) words.Add(word.ToString());
            if (words.Count > 0) lines.Add(words);
        }
        return null;
    }
}
