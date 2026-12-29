using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>sed with the commands people type: s, d, p, q, a, i and c, with line, $ and pattern addresses.</summary>
public sealed partial class SimCommands
{
    private sealed record SedAddress(int Line, bool Last, Regex? Pattern, bool Again = false, int? Plus = null);

    private sealed class SedStep
    {
        public SedAddress? From, To;
        public bool Negated, Inside, Global, Print;
        public char Command;
        public Regex? Find;
        public string Replacement = "";
        public int Nth = 1;
        // For "{": where its "}" stands.
        public int End;
        // For "addr,+N": the lines still to take.
        public int Left;
        // "a\" with no text only ends a last line that has no new line.
        public bool Ends;
    }

    private Result Sed(List<string> args, string stdin, string user)
    {
        bool quiet = false, extended = false, inPlace = false;
        var scripts = new List<string>();
        var files = new List<string>();
        string? backup = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-n" or "--quiet" or "--silent") quiet = true;
            else if (a is "-E" or "-r" or "--regexp-extended") extended = true;
            else if (a.StartsWith("-i", StringComparison.Ordinal)) { inPlace = true; backup = a.Length > 2 ? a[2..] : null; }
            else if (a == "-e" && i + 1 < args.Count) scripts.Add(args[++i]);
            else if (a is "-ne" or "-nE") { quiet = true; if (a == "-nE") extended = true; else if (i + 1 < args.Count) scripts.Add(args[++i]); }
            else if (a.Length > 1 && a[0] == '-') return Fail($"sed: invalid option -- '{a.TrimStart('-')[..1]}'");
            else files.Add(a);
        }
        if (scripts.Count == 0)
        {
            if (files.Count == 0) return Fail("sed: no script given");
            scripts.Add(files[0]);
            files.RemoveAt(0);
        }

        var (steps, problem) = SedParse(string.Join('\n', scripts), extended);
        if (problem is not null) return Fail($"sed: -e expression #1, {problem}");

        if (files.Count == 0) return new Result(SedRun(steps, stdin, quiet));
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        // Line numbers and $ run on across the files, unless each is edited where it is.
        var all = new StringBuilder();
        foreach (var name in files)
        {
            var path = Full(name);
            var (content, error) = Read(path, user);
            if (error is not null) { errors.Append($"sed: can't read {name}: {error}\n"); code = 2; continue; }
            if (!inPlace)
            {
                // A file with no new line at its end still ends its last line before the next file begins.
                if (all.Length > 0 && all[^1] != '\n') all.Append('\n');
                all.Append(content);
                continue;
            }
            var edited = SedRun(steps, content!, quiet);
            // sed -i renames a new file over the old one, which a sticky folder such as /tmp allows only the owner.
            if (Stuck(path, user))
                return Fail(backup is null ? $"sed: cannot rename {(name.LastIndexOf('/') is var slash and >= 0 ? name[..slash] : ".")}/sed{SimMachine.Sha256(path)[..6]}: Operation not permitted"
                    : $"sed: cannot rename {name}: Operation not permitted", 4);
            if (backup is not null && Write(path + backup, content!, user) is { } no) return Fail($"sed: cannot rename {name}: {no}", 4);
            if (Write(path, edited, user) is { } why) return Fail($"sed: couldn't edit {name}: {why}", 4);
        }
        if (!inPlace) output.Append(SedRun(steps, all.ToString(), quiet));
        return new Result(output.ToString(), code, errors.ToString());
    }

    private static string SedRun(List<SedStep> steps, string text, bool quiet)
    {
        var lines = Lines(text);
        var output = new StringBuilder();
        // A last line with no new line at its end is written back that way, unless something follows it.
        var unterminated = text.Length > 0 && text[^1] != '\n';
        // The pattern an empty one stands for: the last that was used.
        Regex? used = null;
        // "0,/x/" is a range that is already open before the first line.
        foreach (var step in steps) (step.Inside, step.Left) = (step.From is { Line: 0, Last: false, Pattern: null, Again: false }, 0);
        for (var n = 0; n < lines.Count; n++)
        {
            var line = lines[n];
            // What "a" adds comes out after the line, even when the line itself is not printed.
            var after = new StringBuilder();
            bool deleted = false, quit = false;
            for (var at = 0; at < steps.Count; at++)
            {
                var step = steps[at];
                if (step.Command == '}') continue;
                if (SedSelects(step, line, n + 1, n == lines.Count - 1, ref used) == step.Negated)
                {
                    if (step.Command == '{') at = step.End;
                    continue;
                }
                switch (step.Command)
                {
                    case 'd': deleted = true; break;
                    case 'p': output.Append(line).Append('\n'); break;
                    case 'i': output.Append(step.Replacement).Append('\n'); break;
                    case 'a':
                        if (step.Ends) unterminated = false;
                        else after.Append(step.Replacement).Append('\n');
                        break;
                    case 'c':
                        // A range is replaced once, at its last line.
                        deleted = true;
                        if (step.To is null || step.Negated || !step.Inside) output.Append(step.Replacement).Append('\n');
                        break;
                    case 'q': quit = true; break;
                    case 's':
                        var seen = 0;
                        var changed = false;
                        var find = used = step.Find ?? used;
                        if (find is null) break;
                        line = find.Replace(line, m =>
                        {
                            seen++;
                            if (seen < step.Nth || (seen > step.Nth && !step.Global)) return m.Value;
                            changed = true;
                            return m.Result(step.Replacement);
                        });
                        if (changed && step.Print) output.Append(line).Append('\n');
                        break;
                }
                if (deleted || quit) break;
            }
            var printed = !deleted && !quiet;
            if (printed) output.Append(line).Append('\n');
            output.Append(after);
            if (printed && unterminated && n == lines.Count - 1 && after.Length == 0) output.Length--;
            if (quit) break;
        }
        return output.ToString();
    }

    private static bool SedSelects(SedStep step, string line, int number, bool last, ref Regex? used)
    {
        var latest = used;
        bool Is(SedAddress a)
        {
            if (a.Pattern is not null || a.Again) return (latest = a.Pattern ?? latest)?.IsMatch(line) ?? false;
            return a.Last ? last : a.Line == number;
        }
        var selected = Selects(step);
        used = latest;
        return selected;

        bool Selects(SedStep step)
        {
            if (step.From is null) return true;
            if (step.To is null) return Is(step.From);
            // "addr,+2" takes the two lines that follow.
            if (step.To.Plus is { } more)
            {
                if (step.Left > 0) { step.Left--; return true; }
                if (!Is(step.From)) return false;
                step.Left = more;
                return true;
            }
            if (step.Inside)
            {
                // A range ends on the line that matches its second address, or at once if that line number has gone by.
                if (step.To is { Pattern: null, Again: false, Last: false } to && number >= to.Line) step.Inside = false;
                else if (Is(step.To)) step.Inside = false;
                return true;
            }
            if (!Is(step.From)) return false;
            step.Inside = !(step.To is { Pattern: null, Again: false, Last: false } end && end.Line <= number);
            return true;
        }
    }

    private static (List<SedStep> Steps, string? Problem) SedParse(string script, bool extended)
    {
        var steps = new List<SedStep>();
        var open = new Stack<SedStep>();
        var i = 0;
        string At(string what) => $"char {i.ToString(CultureInfo.InvariantCulture)}: {what}";
        void Spaces() { while (i < script.Length && script[i] is ' ' or '\t') i++; }

        // Reads up to the next delimiter that has no backslash before it, leaving i after it.
        string? Until(char delimiter)
        {
            var text = new StringBuilder();
            while (i < script.Length)
            {
                var c = script[i++];
                if (c == delimiter) return text.ToString();
                if (c == '\\' && i < script.Length)
                {
                    if (script[i] != delimiter) text.Append(c);
                    c = script[i++];
                }
                text.Append(c);
            }
            return null;
        }

        Regex? Compile(string pattern, bool anyCase)
        {
            try
            {
                return PosixRegex(pattern, extended, out _, escapes: true) is { } source
                    ? new Regex(source, anyCase ? RegexOptions.IgnoreCase : RegexOptions.None, TimeSpan.FromMilliseconds(100)) : null;
            }
            catch (ArgumentException) { return null; }
        }

        SedAddress? Address()
        {
            if (i >= script.Length) return null;
            if (script[i] == '$') { i++; return new(0, true, null); }
            if (char.IsAsciiDigit(script[i]))
            {
                var start = i;
                while (i < script.Length && char.IsAsciiDigit(script[i])) i++;
                return int.TryParse(script[start..i], NumberStyles.None, CultureInfo.InvariantCulture, out var line) ? new(line, false, null) : null;
            }
            // An address may choose its own mark, written after a backslash, as in \|/srv/data|d.
            var mark = '/';
            if (script[i] == '\\' && i + 1 < script.Length) mark = script[++i];
            else if (script[i] != '/') return null;
            i++;
            if (Until(mark) is not { } pattern) return null;
            if (pattern.Length == 0) return new(0, false, null, Again: true);
            return Compile(pattern, false) is { } regex ? new(0, false, regex) : null;
        }

        while (true)
        {
            while (i < script.Length && script[i] is ' ' or '\t' or ';' or '\n') i++;
            if (i >= script.Length) break;
            var step = new SedStep { From = Address() };
            if (step.From is not null && i < script.Length && script[i] == ',')
            {
                i++;
                if (i < script.Length && script[i] == '+')
                {
                    var start = ++i;
                    while (i < script.Length && char.IsAsciiDigit(script[i])) i++;
                    step.To = int.TryParse(script[start..i], NumberStyles.None, CultureInfo.InvariantCulture, out var more) ? new(0, false, null, Plus: more) : null;
                }
                else step.To = Address();
                if (step.To is null) return (steps, At("unexpected `,'"));
            }
            // Line 0 only opens a range that a pattern ends.
            if (step.From is { Line: 0, Last: false, Pattern: null, Again: false, Plus: null } && !(step.To is { } ends && (ends.Pattern is not null || ends.Again)))
            {
                if (i < script.Length) i++;
                return (steps, At("invalid usage of line address 0"));
            }
            Spaces();
            if (i < script.Length && script[i] == '!') { step.Negated = true; i++; Spaces(); }
            if (i >= script.Length) return (steps, At("missing command"));
            step.Command = script[i++];
            if (step.Command == '{')
            {
                open.Push(step);
                steps.Add(step);
                continue;
            }
            if (step.Command == '}')
            {
                if (step.From is not null || !open.TryPop(out var block)) return (steps, At("unexpected `}'"));
                block.End = steps.Count;
            }
            if (step.Command == 's')
            {
                if (i >= script.Length || script[i] is '\n' or '\\') return (steps, At("unterminated `s' command"));
                var delimiter = script[i++];
                if (Until(delimiter) is not { } find || Until(delimiter) is not { } with) return (steps, At("unterminated `s' command"));
                var anyCase = false;
                while (i < script.Length && script[i] is not (';' or '\n' or ' ' or '}'))
                {
                    var flag = script[i++];
                    if (flag == 'g') step.Global = true;
                    else if (flag == 'p') step.Print = true;
                    else if (flag is 'i' or 'I') anyCase = true;
                    else if (flag is >= '1' and <= '9') step.Nth = flag - '0';
                    else return (steps, At("unknown option to `s'"));
                }
                // An empty pattern stands for the last one used, so there is nothing to compile.
                if (find.Length > 0)
                {
                    if (Compile(find, anyCase) is not { } regex) return (steps, At("Unmatched ( or \\("));
                    step.Find = regex;
                }
                step.Replacement = SedReplacement(with);
            }
            else if (step.Command is 'a' or 'i' or 'c')
            {
                // "a text", or "a\" with the text on the next line. The text runs to the end of the line.
                Spaces();
                var slashed = i < script.Length && script[i] == '\\';
                if (slashed)
                {
                    i++;
                    if (i < script.Length && script[i] == '\n') { i++; Spaces(); }
                }
                if (i >= script.Length && slashed && step.Command == 'a')
                {
                    step.Ends = true;
                    steps.Add(step);
                    continue;
                }
                if (i >= script.Length) return (steps, At("expected \\ after a, c or i"));
                // A backslash at the end of a line carries the text on, and \n and \t are read as GNU sed reads them.
                var added = new StringBuilder();
                while (i < script.Length && script[i] != '\n')
                {
                    var c = script[i++];
                    if (c == '\\' && i < script.Length) c = script[i++] switch { 'n' => '\n', 't' => '\t', var other => other };
                    added.Append(c);
                }
                step.Replacement = added.ToString();
                steps.Add(step);
                continue;
            }
            else if (step.Command is not ('d' or 'p' or 'q' or '}'))
                return (steps, At($"unknown command: `{step.Command}'"));
            Spaces();
            if (i < script.Length && script[i] is not (';' or '\n' or '}')) return (steps, At("extra characters after command"));
            steps.Add(step);
        }
        if (open.Count > 0) return (steps, At("unmatched `{'"));
        bool Empty(SedStep s) => (s.Command == 's' && s.Find is null) || s.From is { Again: true } || s.To is { Again: true };
        if (steps.Any(Empty) && !steps.Any(s => s.Find is not null || s.From?.Pattern is not null || s.To?.Pattern is not null))
        {
            i = 0;
            return (steps, At("no previous regular expression"));
        }
        return (steps, null);
    }

    /// <summary>
    /// A sed replacement as a .NET one: &amp; is the match, \1 to \9 are groups, and \n, \t, \&amp; and \\ are a new line, a tab,
    /// an ampersand and a backslash, as GNU sed reads them.
    /// </summary>
    private static string SedReplacement(string text)
    {
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                var next = text[++i];
                result.Append(next switch
                {
                    'n' => "\n",
                    't' => "\t",
                    // Braced, so a digit after it is not read as part of the number.
                    >= '1' and <= '9' => "${" + next + "}",
                    '$' => "$$",
                    _ => next.ToString(),
                });
            }
            else result.Append(c switch { '&' => "${0}", '$' => "$$", _ => c.ToString() });
        }
        return result.ToString();
    }
}
