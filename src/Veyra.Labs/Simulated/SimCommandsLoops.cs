using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>"while" and "until" at the prompt, with "read", "break" and "continue".</summary>
public sealed partial class SimCommands
{
    /// <summary>A loop that goes on while its condition succeeds, or until it does.</summary>
    /// <param name="Feed">What fills the loop's input: "&lt; file", a command piped into it, or nothing.</param>
    private sealed record Repeat(List<Node> Condition, List<Node> Body, bool Until, string FeedFile, string FeedCommand) : Node;

    private const string LoopStopped = "The simulated server stops a loop this long.";

    private enum Jump { None, Break, Continue }

    private Jump _jump;
    private int _loops;
    // The lines "read" still has to give out, each with its line end if it has one. Null outside a loop that was given any.
    private Queue<string>? _feed;
    // What IFS was set to in front of the command running now, or null.
    private string? _ifs;

    private void RunRepeat(Repeat loop, string user, Outcome outcome, bool script)
    {
        var outer = _feed;
        Dictionary<string, string>? before = null;
        if (loop.FeedCommand.Length > 0)
        {
            var fed = Interpret(loop.FeedCommand, user);
            outcome.Errors.Append(fed.Error);
            _feed = Lines(fed.Output);
            // As in bash, a loop at the end of a pipe runs apart, and what it sets is gone afterwards.
            before = new(_variables, StringComparer.Ordinal);
        }
        else if (loop.FeedFile.Length > 0)
        {
            var name = string.Concat(Tokenize(loop.FeedFile).Where(t => !t.Operator).SelectMany(t => Expand(t.Text, user)));
            var (content, unread) = Read(Full(name), user);
            if (unread is not null)
            {
                outcome.Errors.Append($"bash: {name}: {unread}\n");
                outcome.Code = 1;
                return;
            }
            _feed = Lines(content ?? "");
        }

        var code = 0;
        _loops++;
        try
        {
            while (!outcome.Stop && !_exiting)
            {
                RunNodes(loop.Condition, user, outcome, script, condition: true);
                if (outcome.Stop || _exiting || _jump != Jump.None || (outcome.Code == 0) == loop.Until) break;
                if (++outcome.Rounds > MostRounds || outcome.Output.Length > 200_000)
                {
                    outcome.Errors.Append(LoopStopped + " A real one would go on until you press Ctrl+C.\n");
                    code = 1;
                    outcome.Stop = true;
                    break;
                }
                RunNodes(loop.Body, user, outcome, script);
                code = outcome.Code;
                if (_jump == Jump.Break) break;
                _jump = Jump.None;
            }
        }
        finally
        {
            _jump = Jump.None;
            _loops--;
            _feed = outer;
        }
        outcome.Code = _status = code;
        if (before is null) return;
        _variables.Clear();
        foreach (var (name, value) in before) _variables[name] = value;

        static Queue<string> Lines(string text)
        {
            var lines = text.Split('\n');
            Queue<string> feed = new(lines.SkipLast(1).Select(l => l + "\n"));
            if (lines[^1].Length > 0) feed.Enqueue(lines[^1]);
            return feed;
        }
    }

    private Result LeaveLoop(Jump jump, string command)
    {
        if (_loops == 0) return new Result("", 0, $"bash: {command}: only meaningful in a `for', `while', or `until' loop\n");
        _jump = jump;
        return new Result("");
    }

    /// <summary>"read [-r] [-p PROMPT] NAME ...": one line of the input, split between the names. The last name takes what is left.</summary>
    private Result ReadLine(List<string> args, string stdin)
    {
        if (ReadOptions(args) is not { } options) return Fail("The simulated server has read with -r, -p, -s, -n and -t.", 2);
        var raw = options.Raw;
        args = options.Names;
        var bad = args.FirstOrDefault(a => !VariableName().IsMatch(a));
        if (bad is not null) return Fail($"bash: read: `{bad}': not a valid identifier");

        string? line;
        if (_feed is not null) line = _feed.Count > 0 ? _feed.Dequeue() : null;
        else if (stdin.Length > 0) line = stdin.Split('\n')[0];
        else return Fail("The simulated server cannot wait for typing here. Feed the loop from a file (done < FILE) or a pipe.", 2);

        // A last line without a line end is read too, but read then answers no, so the loop does not see it.
        var ended = line is null || _feed is not null && !line.EndsWith('\n');
        var text = (line ?? "").TrimEnd('\n');
        if (text.Length > options.Most) text = text[..options.Most];
        if (!raw) text = text.Replace("\\", "", StringComparison.Ordinal);
        List<string> names = args.Count > 0 ? args : ["REPLY"];
        var separators = (args.Count > 0 ? _ifs ?? " \t\n" : "").ToCharArray();
        var blanks = separators.Where(char.IsWhiteSpace).ToArray();
        var rest = blanks.Length > 0 ? text.Trim(blanks) : text;
        for (var i = 0; i < names.Count; i++)
        {
            var cut = i < names.Count - 1 && separators.Length > 0 ? rest.IndexOfAny(separators) : -1;
            _variables[names[i]] = cut < 0 ? rest : rest[..cut];
            rest = cut < 0 ? "" : blanks.Length > 0 ? rest[(cut + 1)..].TrimStart(blanks) : rest[(cut + 1)..];
        }
        return new Result("", ended ? 1 : 0);
    }

    [GeneratedRegex(@"\A[A-Za-z_]\w*\z")]
    private static partial Regex VariableName();

    // "cat list | while read line": what comes before the pipe, and the loop after it.
    [GeneratedRegex(@"\A(?<feed>[^|]*(?:\|[^|]*)*?)(?<!\|)\|(?!\|)\s*(?<loop>(?:while|until)\s.*)\z")]
    private static partial Regex PipedLoop();
}
