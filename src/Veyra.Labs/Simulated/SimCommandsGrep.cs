using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>grep, and the regular expressions it shares with sed and awk.</summary>
public sealed partial class SimCommands
{
    /// <summary>What the words after "grep" asked for. Flags are kept as their short letters.</summary>
    private sealed class GrepRequest
    {
        public HashSet<char> Flags { get; } = [];
        public List<string> Patterns { get; } = [];
        public List<string> Operands { get; } = [];
        public int After { get; set; }
        public int Before { get; set; }
        public int Limit { get; set; } = int.MaxValue;

        public bool Has(char flag) => Flags.Contains(flag);
    }

    private const string GrepUsage = "Usage: grep [OPTION]... PATTERNS [FILE]...\nTry 'grep --help' for more information.";

    // grep in three steps: read the options, read the files, print the lines that match.
    private Result GrepCommand(List<string> args, string stdin, string user)
    {
        var request = new GrepRequest();
        if (ReadGrepOptions(args, request) is { } wrong) return wrong;

        var tests = new List<Regex>();
        if (CompileGrepPatterns(request, tests) is { } badPattern) return badPattern;

        var errors = new StringBuilder();
        var sources = GrepSources(request, stdin, user, errors);
        var output = new StringBuilder();
        var found = PrintMatches(request, tests, sources, output);

        // grep -q stops at the first match, so an unreadable file after it does not count.
        var code = found && request.Has('q') ? 0 : errors.Length > 0 ? 2 : found ? 0 : 1;
        return new Result(output.ToString(), code, request.Has('s') ? "" : errors.ToString());
    }

    /// <summary>Fills the request from the arguments, or returns what grep complains of.</summary>
    private static Result? ReadGrepOptions(List<string> args, GrepRequest request)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--") { request.Operands.AddRange(args.Skip(i + 1)); break; }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var (name, value) = a.Contains('=') ? (a[..a.IndexOf('=')], a[(a.IndexOf('=') + 1)..]) : (a, null);
                var letter = GrepLetter(name);
                if (letter == '?') return Fail($"grep: unrecognized option '{a}'\n{GrepUsage}", 2);
                if (letter == 'e') request.Patterns.Add(value ?? (i + 1 < args.Count ? args[++i] : ""));
                else if (letter != ' ') request.Flags.Add(letter);
                continue;
            }
            if (a.Length < 2 || a[0] != '-') { request.Operands.Add(a); continue; }

            // Several short flags may be written together, as in -in.
            for (var j = 1; j < a.Length; j++)
            {
                var o = a[j];
                if (o is 'e' or 'A' or 'B' or 'C' or 'm')
                {
                    // These take a value: the rest of this word, or else the next one.
                    var value = j + 1 < a.Length ? a[(j + 1)..] : i + 1 < args.Count ? args[++i] : null;
                    if (value is null) return Fail($"grep: option requires an argument -- '{o}'\n{GrepUsage}", 2);
                    if (o == 'e') request.Patterns.Add(value);
                    else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                        return Fail(o == 'm' ? "grep: invalid max count" : $"grep: {value}: invalid context length argument", 2);
                    else if (o == 'A') request.After = n;
                    else if (o == 'B') request.Before = n;
                    else if (o == 'C') request.After = request.Before = n;
                    else request.Limit = n;
                    break;
                }
                if (!"ivcnrREFwxqlLoHhsPGI".Contains(o)) return Fail($"grep: invalid option -- '{o}'\n{GrepUsage}", 2);
                request.Flags.Add(o == 'R' ? 'r' : o);
            }
        }

        // Without -e, the first word that is not an option is the pattern.
        if (request.Patterns.Count == 0)
        {
            if (request.Operands.Count == 0) return Fail(GrepUsage, 2);
            request.Patterns.Add(request.Operands[0]);
            request.Operands.RemoveAt(0);
        }
        return null;
    }

    /// <summary>The short letter a long option stands for: ' ' for one with no effect here, '?' for one grep does not have.</summary>
    private static char GrepLetter(string longName) => longName switch
    {
        "--ignore-case" => 'i',
        "--invert-match" => 'v',
        "--count" => 'c',
        "--line-number" => 'n',
        "--recursive" => 'r',
        "--extended-regexp" => 'E',
        "--fixed-strings" => 'F',
        "--word-regexp" => 'w',
        "--line-regexp" => 'x',
        "--quiet" or "--silent" => 'q',
        "--files-with-matches" => 'l',
        "--files-without-match" => 'L',
        "--only-matching" => 'o',
        "--with-filename" => 'H',
        "--no-filename" => 'h',
        "--no-messages" => 's',
        "--color" or "--colour" => ' ',
        "--regexp" => 'e',
        _ => '?',
    };

    private static Result? CompileGrepPatterns(GrepRequest request, List<Regex> tests)
    {
        var regexOptions = (request.Has('i') ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant;
        // Each pattern may itself hold several, one per line.
        foreach (var pattern in request.Patterns.SelectMany(p => p.Split('\n')))
        {
            var problem = "";
            var source = request.Has('F') ? Regex.Escape(pattern)
                : request.Has('P') ? PerlRegex(pattern)
                : PosixRegex(pattern, extended: request.Has('E'), out problem);
            if (source is null) return Fail($"grep: {problem}", 2);
            if (request.Has('x')) source = $"^(?:{source})$";
            else if (request.Has('w')) source = $@"(?<![\w])(?:{source})(?![\w])";
            try { tests.Add(new Regex(source, regexOptions, TimeSpan.FromMilliseconds(100))); }
            catch (ArgumentException) { return Fail("grep: Invalid regular expression", 2); }
        }
        return null;
    }

    /// <summary>The name and text of everything to search. What cannot be read goes to <paramref name="errors"/>.</summary>
    private List<(string Name, string Content)> GrepSources(GrepRequest request, string stdin, string user, StringBuilder errors)
    {
        var recursive = request.Has('r');
        var operands = request.Operands;
        var sources = new List<(string Name, string Content)>();

        void Add(string name, string path)
        {
            var real = Follow(path);
            if (machine.Files.TryGetValue(real, out var dir) && dir.IsDirectory)
            {
                if (!recursive) { errors.Append($"grep: {name}: Is a directory\n"); return; }
                if (!Reachable(real, user) || !machine.Allows(dir, user, 5)) { errors.Append($"grep: {name}: Permission denied\n"); return; }
                // grep -r with no file searches ".", and leaves "./" off the names it prints.
                var folder = name == "." && operands.Count == 0 ? "" : name.TrimEnd('/') + "/";
                foreach (var child in Children(real).ToList())
                    if (machine.Files[child].Link is null)
                        Add(folder + child[(child.LastIndexOf('/') + 1)..], child);
                return;
            }
            var (content, error) = Read(path, user);
            if (error is null) sources.Add((name, content!));
            else errors.Append($"grep: {name}: {error}\n");
        }

        if (operands.Count == 0 && recursive) Add(".", Full("."));
        else if (operands.Count == 0) sources.Add(("(standard input)", stdin));
        foreach (var name in operands)
        {
            if (name == "-") sources.Add(("(standard input)", stdin));
            else Add(name, Full(name));
        }
        return sources;
    }

    /// <summary>Writes what grep prints for each source, and says whether any line matched.</summary>
    private static bool PrintMatches(GrepRequest request, List<Regex> tests, List<(string Name, string Content)> sources, StringBuilder output)
    {
        var named = (request.Operands.Count > 1 || request.Has('r') || request.Has('H')) && !request.Has('h');
        var inverted = request.Has('v');
        var found = false;
        foreach (var (name, content) in sources)
        {
            var lines = Lines(content);
            var hits = new List<int>();
            for (var n = 0; n < lines.Count && hits.Count < request.Limit; n++)
                if (tests.Any(t => t.IsMatch(lines[n])) != inverted) hits.Add(n);
            found |= hits.Count > 0;

            // These flags print the file's name or a count instead of the lines.
            if (request.Has('q')) continue;
            if (request.Has('l')) { if (hits.Count > 0) output.Append(name).Append('\n'); continue; }
            if (request.Has('L')) { if (hits.Count == 0) output.Append(name).Append('\n'); continue; }
            if (request.Has('c')) { output.Append(named ? name + ":" : "").Append(hits.Count).Append('\n'); continue; }

            // The matching lines, with the lines of context around them.
            var shown = new SortedSet<int>();
            foreach (var hit in hits)
                for (var n = Math.Max(0, hit - request.Before); n <= Math.Min(lines.Count - 1, hit + request.After); n++) shown.Add(n);
            var last = -2;
            foreach (var n in shown)
            {
                // "--" separates groups of lines that are not next to each other.
                if ((request.After > 0 || request.Before > 0) && last >= 0 && n > last + 1) output.Append("--\n");
                last = n;
                var match = hits.Contains(n);
                // ':' marks a matching line and '-' a line of context.
                var mark = match ? ':' : '-';
                var label = (named ? $"{name}{mark}" : "") + (request.Has('n') ? $"{n + 1}{mark}" : "");
                if (request.Has('o') && !inverted)
                {
                    if (!match) continue;
                    foreach (var piece in Longest(tests, lines[n]))
                        output.Append(label).Append(piece).Append('\n');
                }
                else output.Append(label).Append(lines[n]).Append('\n');
            }
        }
        return found;
    }

    /// <summary>
    /// A POSIX basic or extended regular expression, as GNU grep, sed and awk read it, turned into a .NET one.
    /// Returns null, with the reason, when GNU would refuse it.
    /// </summary>
    private static string? PosixRegex(string pattern, bool extended, out string problem, bool escapes = false)
    {
        problem = "";
        var result = new StringBuilder();
        var groups = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            var atStart = result.Length == 0 || result[^1] == '(' || result[^1] == '|' || (result.Length == 1 && result[0] == '^');
            if (c == '[')
            {
                var end = BracketEnd(pattern, i);
                if (end < 0) { problem = "Unmatched [, [^, [:, [., or [="; return null; }
                result.Append(Bracket(pattern[(i + 1)..end], escapes));
                i = end;
                continue;
            }
            if (c == '\\' && i + 1 < pattern.Length)
            {
                var next = pattern[++i];
                // sed and awk read these as a tab and the ends of a line. grep does not.
                if (escapes && next is 't' or 'n' or 'r') { result.Append('\\').Append(next); continue; }
                if (!extended && next is '(' or ')' or '{' or '}' or '|' or '+' or '?')
                {
                    if (next == '(') groups++;
                    if (next == ')' && --groups < 0) { problem = "Unmatched ) or \\)"; return null; }
                    result.Append(next);
                }
                else if (next == '<') result.Append(@"\b(?=\w)");
                else if (next == '>') result.Append(@"\b(?<=\w)");
                else if (next is 'w' or 'W' or 's' or 'S' or 'b' or 'B' || char.IsAsciiDigit(next)) result.Append('\\').Append(next);
                else result.Append(Regex.Escape(next.ToString()));
                continue;
            }
            if (c == '^') { result.Append(extended || atStart ? "^" : @"\^"); continue; }
            if (c == '$') { result.Append(extended || i == pattern.Length - 1 || (!extended && pattern[(i + 1)..].StartsWith("\\)", StringComparison.Ordinal)) ? "$" : @"\$"); continue; }
            if (c == '*') { result.Append(atStart ? @"\*" : "*"); continue; }
            if (extended && c is '+' or '?' && atStart) { result.Append('\\').Append(c); continue; }
            if (extended && c == '(') groups++;
            if (extended && c == ')' && --groups < 0) { problem = "Unmatched ) or \\)"; return null; }
            if (extended && c is '(' or ')' or '|' or '+' or '?' or '{' or '}' or '.') { result.Append(c); continue; }
            result.Append(c == '.' ? "." : Regex.Escape(c.ToString()));
        }
        if (groups > 0) { problem = "Unmatched ( or \\("; return null; }
        return result.ToString();
    }

    // .NET reads Perl's patterns, except "\K", which leaves what came before it out of the match: a look behind.
    private static string PerlRegex(string pattern) =>
        pattern.IndexOf(@"\K", StringComparison.Ordinal) is var at and >= 0 ? $"(?<={pattern[..at]}){pattern[(at + 2)..]}" : pattern;

    private static int BracketEnd(string pattern, int open)
    {
        var i = open + 1;
        if (i < pattern.Length && pattern[i] == '^') i++;
        if (i < pattern.Length && pattern[i] == ']') i++;
        for (; i < pattern.Length; i++)
        {
            if (pattern[i] == '[' && i + 1 < pattern.Length && pattern[i + 1] is ':' or '.' or '=')
            {
                var close = pattern.IndexOf(pattern[i + 1] + "]", i + 2, StringComparison.Ordinal);
                if (close < 0) return -1;
                i = close + 1;
            }
            else if (pattern[i] == ']') return i;
        }
        return -1;
    }

    /// <summary>The inside of a POSIX bracket expression as a .NET character class.</summary>
    private static string Bracket(string inside, bool escapes)
    {
        var text = new StringBuilder("[");
        var i = 0;
        if (inside.StartsWith('^')) { text.Append('^'); i = 1; }
        for (; i < inside.Length; i++)
        {
            if (inside[i] == '[' && i + 1 < inside.Length && inside[i + 1] == ':')
            {
                var close = inside.IndexOf(":]", i + 2, StringComparison.Ordinal);
                text.Append(inside[(i + 2)..close] switch
                {
                    "digit" => "0-9", "alpha" => "A-Za-z", "alnum" => "A-Za-z0-9", "upper" => "A-Z", "lower" => "a-z",
                    "space" => @"\s", "blank" => @" \t", "punct" => @"!-/:-@\[-`{-~", "xdigit" => "0-9A-Fa-f", "print" => @" -~", "graph" => @"!-~",
                    "cntrl" => @"\x00-\x1f\x7f", _ => "",
                });
                i = close + 1;
                continue;
            }
            if (escapes && inside[i] == '\\' && i + 1 < inside.Length && inside[i + 1] is 't' or 'n' or 'r')
            {
                text.Append('\\').Append(inside[++i]);
                continue;
            }
            text.Append(inside[i] is '\\' or '[' or ']' ? "\\" + inside[i] : inside[i] == '^' ? @"\^" : inside[i].ToString());
        }
        return text.Append(']').ToString();
    }

    // GNU grep -o takes the longest match that starts leftmost. .NET takes the first alternative that fits, so try each
    // longer end, saying how much of the line must be left over: that way $ and \b still see the whole line.
    private static IEnumerable<string> Longest(List<Regex> tests, string line)
    {
        for (var at = 0; at < line.Length;)
        {
            var first = tests.Select(t => (Test: t, Match: t.Match(line, at))).Where(x => x.Match.Success && x.Match.Length > 0)
                .OrderBy(x => x.Match.Index).ToList();
            if (first.Count == 0) yield break;
            var start = first[0].Match.Index;
            var end = first.Where(x => x.Match.Index == start).Max(x => start + x.Match.Length);
            // Lines this long are not what the longer search is for.
            if (line.Length <= 500)
                foreach (var test in tests)
                    for (var rest = 0; rest < line.Length - end; rest++)
                    {
                        var whole = new Regex($@"\G(?:{test})(?=[\s\S]{{{rest}}}\z)", test.Options, test.MatchTimeout);
                        if (!whole.IsMatch(line, start)) continue;
                        end = line.Length - rest;
                        break;
                    }
            yield return line[start..end];
            at = end;
        }
    }
}
