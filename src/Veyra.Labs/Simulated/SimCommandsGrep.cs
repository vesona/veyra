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
        // Whether -A, -B or -C was given, since "-A0" still draws the line between groups.
        public bool Context { get; set; }
        public List<string> PatternFiles { get; } = [];
        // --include, --exclude and --exclude-dir, which only a search through folders looks at.
        public List<(string Kind, Regex Name)> Names { get; } = [];
        public List<string> Warnings { get; } = [];

        public bool Has(char flag) => Flags.Contains(flag);
    }

    private const string GrepUsage = "Usage: grep [OPTION]... PATTERNS [FILE]...\nTry 'grep --help' for more information.";

    // grep in three steps: read the options, read the files, print the lines that match.
    private Result GrepCommand(List<string> args, string stdin, string user)
    {
        var request = new GrepRequest();
        if (ReadGrepOptions(args, request) is { } wrong) return wrong;
        foreach (var name in request.PatternFiles)
        {
            var (list, why) = name == "-" ? (stdin, null) : Read(Full(name), user);
            if (why is not null) return Fail($"grep: {name}: {why}", 2);
            request.Patterns.AddRange(Lines(list!));
        }

        var tests = new List<Regex>();
        if (CompileGrepPatterns(request, tests) is { } badPattern) return badPattern;

        var errors = new StringBuilder();
        var sources = GrepSources(request, stdin, user, errors);
        var output = new StringBuilder();
        var found = PrintMatches(request, tests, sources, output);

        // grep -q stops at the first match, so an unreadable file after it does not count.
        var code = found && request.Has('q') ? 0 : errors.Length > 0 ? 2 : found ? 0 : 1;
        var warned = string.Concat(request.Warnings.Distinct().Select(w => $"grep: warning: {w}\n"));
        return new Result(output.ToString(), code, warned + (request.Has('s') ? "" : errors.ToString()));
    }

    /// <summary>Fills the request from the arguments, or returns what grep complains of.</summary>
    private static Result? ReadGrepOptions(List<string> args, GrepRequest request)
    {
        // Of -H and -h the last one counts.
        void Flag(char letter)
        {
            if (letter is 'H' or 'h') request.Flags.Remove(letter == 'H' ? 'h' : 'H');
            request.Flags.Add(letter);
        }

        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--") { request.Operands.AddRange(args.Skip(i + 1)); break; }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var (name, value) = a.Contains('=') ? (a[..a.IndexOf('=')], a[(a.IndexOf('=') + 1)..]) : (a, null);
                var letter = GrepLetter(name);
                if (letter == '?') return Fail($"grep: unrecognized option '{a}'\n{GrepUsage}", 2);
                if ("efABCmN".Contains(letter))
                {
                    value ??= i + 1 < args.Count ? args[++i] : null;
                    if (value is null) return Fail($"grep: option '{name}' requires an argument\n{GrepUsage}", 2);
                    if (letter == 'N') request.Names.Add((name, Glob(value.TrimEnd('/'), false)));
                    else if (TakeGrepValue(letter, value, request) is { } wrong) return wrong;
                }
                else if (letter != ' ') Flag(letter);
                continue;
            }
            if (a.Length < 2 || a[0] != '-') { request.Operands.Add(a); continue; }
            // "-3" is short for "-C 3".
            if (a[1..].All(char.IsAsciiDigit))
            {
                if (TakeGrepValue('C', a[1..], request) is { } wrong) return wrong;
                continue;
            }

            // Several short flags may be written together, as in -in.
            for (var j = 1; j < a.Length; j++)
            {
                var o = a[j];
                if (o is 'e' or 'f' or 'A' or 'B' or 'C' or 'm')
                {
                    // These take a value: the rest of this word, or else the next one.
                    var value = j + 1 < a.Length ? a[(j + 1)..] : i + 1 < args.Count ? args[++i] : null;
                    if (value is null) return Fail($"grep: option requires an argument -- '{o}'\n{GrepUsage}", 2);
                    if (TakeGrepValue(o, value, request) is { } wrong) return wrong;
                    break;
                }
                if (!"ivcnrREFwxqlLoHhsPGIyabTZz".Contains(o)) return Fail($"grep: invalid option -- '{o}'\n{GrepUsage}", 2);
                Flag(o == 'R' ? 'r' : o == 'y' ? 'i' : o);
            }
        }
        if (request.PatternFiles.Count > 0) return null;

        // Without -e, the first word that is not an option is the pattern.
        if (request.Patterns.Count == 0)
        {
            if (request.Operands.Count == 0) return Fail(GrepUsage, 2);
            request.Patterns.Add(request.Operands[0]);
            request.Operands.RemoveAt(0);
        }
        return null;
    }

    private static Result? TakeGrepValue(char option, string value, GrepRequest request)
    {
        if (option == 'e') request.Patterns.Add(value);
        else if (option == 'f') request.PatternFiles.Add(value);
        else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            return Fail(option == 'm' ? "grep: invalid max count" : $"grep: {value}: invalid context length argument", 2);
        else if (option == 'm') request.Limit = n;
        else
        {
            request.Context = true;
            if (option is 'A' or 'C') request.After = n;
            if (option is 'B' or 'C') request.Before = n;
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
        "--file" => 'f',
        "--after-context" => 'A',
        "--before-context" => 'B',
        "--context" => 'C',
        "--max-count" => 'm',
        "--perl-regexp" => 'P',
        "--basic-regexp" => 'G',
        "--dereference-recursive" => 'r',
        "--text" or "--line-buffered" or "--initial-tab" => ' ',
        "--include" or "--exclude" or "--exclude-dir" => 'N',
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
                : PosixPattern.Translate(pattern, request.Has('E'), PatternReader.Grep, manyLines: false, out problem, request.Warnings);
            if (source is null) return Fail($"grep: {problem}", 2);
            if (request.Has('x')) source = $@"\A(?:{source})\z";
            else if (request.Has('w')) source = $@"(?<![\w])(?:{source})(?![\w])";
            try { tests.Add(PosixPattern.Build(source, regexOptions)); }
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

        // --include and --exclude choose files, and --exclude-dir folders.
        bool Wanted(string child, bool folder)
        {
            if (folder) return !request.Names.Any(n => n.Kind == "--exclude-dir" && n.Name.IsMatch(child));
            var included = request.Names.Where(n => n.Kind == "--include").ToList();
            return !request.Names.Any(n => n.Kind == "--exclude" && n.Name.IsMatch(child)) && (included.Count == 0 || included.Any(n => n.Name.IsMatch(child)));
        }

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
                    if (machine.Files[child].Link is null && Wanted(child[(child.LastIndexOf('/') + 1)..], machine.Files[child].IsDirectory))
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
        // Files count as one text for "--", so it also stands between the last line of one and the first of the next.
        var before = false;
        foreach (var (name, content) in sources)
        {
            var lines = Lines(content);
            var hits = new HashSet<int>();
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
                if (request.Context && before && n != last + 1) output.Append("--\n");
                (last, before) = (n, true);
                var match = hits.Contains(n);
                // ':' marks a matching line and '-' a line of context.
                var mark = match ? ':' : '-';
                var label = (named ? $"{name}{mark}" : "") + (request.Has('n') ? $"{n + 1}{mark}" : "");
                // -o has nothing to show for a line picked because nothing in it matches.
                if (request.Has('o'))
                {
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
    private static string? PosixRegex(string pattern, bool extended, out string problem, bool escapes = false) =>
        PosixPattern.Translate(pattern, extended, escapes ? PatternReader.Awk : PatternReader.Grep, manyLines: false, out problem);

    // .NET reads Perl's patterns, except "\K", which leaves what came before it out of the match: a look behind.
    private static string PerlRegex(string pattern) =>
        pattern.IndexOf(@"\K", StringComparison.Ordinal) is var at and >= 0 ? $"(?<={pattern[..at]}){pattern[(at + 2)..]}" : pattern;

    // What -o prints: the matches that are not empty, each the longest that starts leftmost, whichever pattern it is from.
    private static IEnumerable<string> Longest(List<Regex> tests, string line)
    {
        for (var at = 0; at < line.Length;)
        {
            var next = tests.Select(t => PosixPattern.FindAll(t, line, at).FirstOrDefault(m => m.Length > 0)).OfType<Match>()
                .OrderBy(m => m.Index).ThenByDescending(m => m.Length).FirstOrDefault();
            if (next is null) yield break;
            yield return next.Value;
            at = next.Index + next.Length;
        }
    }
}
