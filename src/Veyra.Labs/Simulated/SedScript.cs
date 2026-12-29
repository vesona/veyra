using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>A sed script, read once and then run over text, as GNU sed 4.9 does it.</summary>
internal sealed partial class SedScript
{
    private const int MostSteps = 500_000, MostText = 1_000_000;

    // A range that starts at a line number runs once, so it is over for good when it has ended.
    private enum Range { Closed, Open, Over }

    /// <summary>Where a command applies: a line number, the last line, a pattern, or a step such as 1~2.</summary>
    /// <param name="Again">An empty pattern, which stands for the last one used.</param>
    private sealed record Address(char Kind, int Line = 0, int Step = 0, Regex? Pattern = null, bool Again = false);

    private sealed class Step
    {
        public Address? From, To;
        public bool Negated;
        public char Command;
        public string Text = "";
        public int Number = -1;
        // For "{", "b", "t" and "T": the step to go on with.
        public int Target;
        public Regex? Find;
        public bool Global, Print;
        public List<Piece> With = [];
        // How a range stands while the script runs, and the line it ends at when that is known.
        public Range State;
        public int EndsAt;
    }

    /// <summary>A part of what "s" puts in: plain text, a group (0 is the whole match), or a change of case.</summary>
    private readonly record struct Piece(string Text, int Group = -1, char Case = ' ');

    private readonly List<Step> _steps = [];
    private Regex? _used;
    private int _taken;

    public bool Quiet { get; set; }
    public required Func<string, string?> ReadFile { get; init; }

    /// <summary>What "w" wrote, by the file's name.</summary>
    public Dictionary<string, StringBuilder> Written { get; } = new(StringComparer.Ordinal);

    /// <summary>What "q" or "Q" gave as the exit status.</summary>
    public int? ExitCode { get; private set; }
    public bool Quitting { get; private set; }
    public string Problem { get; private set; } = "";

    // ---- running ------------------------------------------------------------------------------

    // Text on its way out. A last line that had no new line gets one only when more follows.
    private sealed class Out
    {
        public readonly StringBuilder Text = new();
        private bool _owed;

        public void Line(string text, bool ended = true)
        {
            Raw(text);
            if (ended) Text.Append('\n');
            else _owed = true;
        }

        public void Raw(string text)
        {
            if (_owed) Text.Append('\n');
            _owed = false;
            Text.Append(text);
        }
    }

    private string _hold = "";
    // Whether the held text ends in a new line: only the last line of a file can lack it.
    private bool _holdEnded = true;

    /// <summary>Runs the script over the files as one text and returns what it prints. The hold space lasts between calls.</summary>
    public string Run(List<string> files)
    {
        var lines = new List<(string Text, bool Ended)>();
        foreach (var file in files)
        {
            var parts = file.Split('\n');
            for (var i = 0; i < parts.Length; i++)
                if (i < parts.Length - 1 || parts[i].Length > 0) lines.Add((parts[i], i < parts.Length - 1));
        }
        // Only the very last line can go without its new line.
        for (var i = 0; i < lines.Count - 1; i++) lines[i] = (lines[i].Text, true);
        foreach (var step in _steps) (step.State, step.EndsAt) = (step.From is { Kind: 'n', Line: 0 } ? Range.Open : Range.Closed, 0);

        var output = new Out();
        var after = new List<Action>();
        var at = -1;
        var space = "";
        var ended = true;
        var again = false;

        bool Next()
        {
            foreach (var late in after) late();
            after.Clear();
            if (at + 1 >= lines.Count) return false;
            (space, ended) = lines[++at];
            return true;
        }

        while (!Quitting && Problem.Length == 0)
        {
            if (!again && !Next()) break;
            again = false;
            var substituted = false;
            var print = !Quiet;
            for (var i = 0; i < _steps.Count; i++)
            {
                // A long line takes longer to work on, so it counts for more.
                _taken += 1 + space.Length / 200;
                if (_taken > MostSteps || space.Length + _hold.Length > MostText || output.Text.Length > MostText)
                {
                    Problem = "sed: the simulated server stops a script that runs this long\n";
                    return output.Text.ToString();
                }
                var step = _steps[i];
                if (step.Command is '}' or ':') continue;
                if (Selects(step, space, at + 1, at == lines.Count - 1) == step.Negated)
                {
                    if (step.Command == '{') i = step.Target;
                    continue;
                }
                var stop = false;
                switch (step.Command)
                {
                    case '{': break;
                    case '=': output.Line((at + 1).ToString(CultureInfo.InvariantCulture)); break;
                    case 'a': after.Add(() => output.Raw(step.Text)); break;
                    case 'i': output.Raw(step.Text); break;
                    case 'c':
                        // A range is replaced once, at its last line.
                        if (step.To is null || step.Negated || step.State != Range.Open) output.Raw(step.Text);
                        (print, stop) = (false, true);
                        break;
                    case 'd': (print, stop) = (false, true); break;
                    case 'D':
                        (print, stop) = (false, true);
                        if (space.IndexOf('\n', StringComparison.Ordinal) is var cut and >= 0) (space, again) = (space[(cut + 1)..], true);
                        break;
                    case 'e' or 'F': output.Line("-"); break;
                    case 'g': (space, ended) = (_hold, _holdEnded); break;
                    case 'G': (space, ended) = (space + "\n" + _hold, _holdEnded); break;
                    case 'h': (_hold, _holdEnded) = (space, ended); break;
                    case 'H': (_hold, _holdEnded) = (_hold + "\n" + space, ended); break;
                    case 'x': (space, _hold, ended, _holdEnded) = (_hold, space, _holdEnded, ended); break;
                    case 'l': output.Line(Listed(space, step.Number)); break;
                    case 'n':
                        // With no line left, sed ends here and prints what it holds, once.
                        if (at == lines.Count - 1) { stop = true; break; }
                        if (!Quiet) output.Line(space, ended);
                        Next();
                        break;
                    case 'N':
                        if (at == lines.Count - 1) { stop = true; break; }
                        var before = space;
                        Next();
                        space = before + "\n" + space;
                        break;
                    case 'p': output.Line(space, ended); break;
                    case 'P':
                        var end = space.IndexOf('\n', StringComparison.Ordinal);
                        output.Line(end < 0 ? space : space[..end], end >= 0 || ended);
                        break;
                    case 'q' or 'Q':
                        if (step.Command == 'Q') print = false;
                        ExitCode = Math.Max(0, step.Number) & 0xFF;
                        Quitting = stop = ended = true;
                        break;
                    case 'r': after.Add(() => { if (ReadFile(step.Text) is { Length: > 0 } text) output.Raw(text); }); break;
                    case 'w': WriteTo(step.Text, space, output); break;
                    case 's':
                        if (Substitute(step, ref space) is var changed && Problem.Length > 0) return output.Text.ToString();
                        if (!changed) break;
                        substituted = true;
                        if (step.Print) output.Line(space, ended);
                        if (step.Text.Length > 0) WriteTo(step.Text, space, output);
                        break;
                    case 'y': space = string.Concat(space.Select(c => Swap(step.Text, c))); break;
                    case 'z': space = ""; break;
                    case 'b': i = step.Target; break;
                    case 't': if (substituted) { substituted = false; i = step.Target; } break;
                    case 'T': if (!substituted) i = step.Target; substituted = false; break;
                }
                if (stop) break;
            }
            if (print && !again) output.Line(space, ended);
        }
        foreach (var late in after) late();
        return output.Text.ToString();
    }

    // The letters of "y" stand in pairs, from and to, so only an even place counts as a letter to change.
    private static char Swap(string pairs, char c)
    {
        for (var n = 0; n < pairs.Length; n += 2) if (pairs[n] == c) return pairs[n + 1];
        return c;
    }

    private void WriteTo(string file, string line, Out output)
    {
        if (file == "/dev/stdout") output.Line(line);
        else if (Written.TryGetValue(file, out var text)) text.Append(line).Append('\n');
    }

    private bool Selects(Step step, string line, int number, bool last)
    {
        if (step.From is not { } from) return true;
        if (step.To is not { } to) return Is(from);
        var numbered = from.Kind == 'n';
        if (step.State == Range.Open)
        {
            var end = to.Kind == 'n' ? to.Line : step.EndsAt;
            var counted = to.Kind is 'n' or '+' or '~';
            if (counted ? number >= end : Is(to)) step.State = Range.Over;
            // "2,4" is over once line 4 is gone, but "2,+2" still takes the line that finds that out.
            return to.Kind != 'n' || number <= end;
        }
        // Commands such as n and N can step over the first line, and the range then starts at the next one.
        if (numbered ? step.State == Range.Over || number < from.Line : !Is(from)) return false;
        step.EndsAt = to.Kind switch
        {
            'n' => to.Line,
            '+' => number + to.Step,
            '~' when to.Step > 0 => (number + to.Step - 1) / to.Step * to.Step,
            _ => number,
        };
        // A range that would end on this line or before it is this line alone.
        var alone = to.Kind is 'n' or '+' or '~' && step.EndsAt <= number || to.Kind == '$' && last;
        step.State = alone ? Range.Over : Range.Open;
        return !alone || step.EndsAt == number || !numbered || number == from.Line;

        bool Is(Address a) => a.Kind switch
        {
            '$' => last,
            '~' => a.Step <= 0 ? number == a.Line : number >= a.Line && (number - a.Line) % a.Step == 0,
            '/' => (_used = a.Pattern ?? _used) is { } pattern && pattern.IsMatch(line),
            _ => a.Line == number,
        };
    }

    private bool Substitute(Step step, ref string space)
    {
        var find = _used = step.Find ?? _used;
        if (find is null) return false;
        var result = new StringBuilder();
        int seen = 0, from = 0;
        var changed = false;
        var nth = Math.Max(1, step.Number);
        foreach (var match in PosixPattern.FindAll(find, space))
        {
            if (++seen < nth) continue;
            result.Append(space, from, match.Index - from);
            Fill(step.With, match, result);
            from = match.Index + match.Length;
            changed = true;
            if (result.Length > MostText) { Problem = "sed: the simulated server stops a line this long\n"; return false; }
            if (!step.Global) break;
        }
        if (!changed) return false;
        space = result.Append(space, from, space.Length - from).ToString();
        return true;
    }

    // Puts the replacement together. \U and \L last until \E, and \u and \l change one letter.
    private static void Fill(List<Piece> pieces, Match match, StringBuilder result)
    {
        char lasting = ' ', once = ' ';
        foreach (var piece in pieces)
        {
            if (piece.Case != ' ')
            {
                if (piece.Case is 'u' or 'l') once = piece.Case;
                else (lasting, once) = (piece.Case == 'E' ? ' ' : piece.Case, piece.Case == 'E' ? once : ' ');
                continue;
            }
            var text = piece.Group < 0 ? piece.Text : match.Groups[piece.Group].Value;
            if (text.Length == 0) continue;
            if (lasting == 'U') text = text.ToUpperInvariant();
            else if (lasting == 'L') text = text.ToLowerInvariant();
            if (once != ' ') text = (once == 'u' ? char.ToUpperInvariant(text[0]) : char.ToLowerInvariant(text[0])) + text[1..];
            once = ' ';
            result.Append(text);
        }
    }

    // What "l" shows: the line with its hidden characters written out, folded at 70 columns.
    private static string Listed(string line, int width)
    {
        var most = width < 0 ? 69 : width <= 1 ? int.MaxValue : width - 1;
        var result = new StringBuilder();
        var column = 0;
        foreach (var octet in Encoding.UTF8.GetBytes(line))
        {
            var shown = octet switch
            {
                (byte)'\\' => @"\\", 7 => @"\a", 8 => @"\b", 12 => @"\f", 10 => @"\n", 13 => @"\r", 9 => @"\t", 11 => @"\v",
                < 32 or > 126 => "\\" + Convert.ToString(octet, 8).PadLeft(3, '0'),
                _ => ((char)octet).ToString(),
            };
            if (column + shown.Length > most) { result.Append("\\\n"); column = 0; }
            result.Append(shown);
            column += shown.Length;
        }
        return result.Append('$').ToString();
    }
}
