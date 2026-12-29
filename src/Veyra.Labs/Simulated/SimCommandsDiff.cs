using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>diff: files and folders, in the plain, unified (-u) and context (-c) forms.</summary>
public sealed partial class SimCommands
{
    // Lines From to To (not included) of the left file became the lines of the right one.
    private readonly record struct DiffChange(int FromA, int ToA, int FromB, int ToB);

    private const string DiffLongs = "brief=q report-identical-files=s recursive=r new-file=N ignore-case=i ignore-space-change=b ignore-all-space=w ignore-blank-lines=B "
        + "unified=u context=c text=a ignore-trailing-space=Z";

    private Result Diff(List<string> args, string stdin, string user)
    {
        const string Try = "\ndiff: Try 'diff --help' for more information.";
        // "-u" and "-U 3" ask for the same form. Colours are for a terminal, which this output is not read as.
        var words = args.Where(a => a != "--color" && !a.StartsWith("--color=", StringComparison.Ordinal))
            .Select(a => a.StartsWith("--unified=", StringComparison.Ordinal) ? "-U" + a[10..] : a.StartsWith("--context=", StringComparison.Ordinal) ? "-C" + a[10..] : a).ToList();
        var options = new GivenOptions();
        if (ReadOptions("diff", words, "qsrNibwBucaZ", "UC", DiffLongs, options, 2) is { } wrong)
            return wrong with { Error = wrong.Error.Replace("\nTry ", "\ndiff: Try ", StringComparison.Ordinal) };
        if (options.Operands.Count < 2) return Fail($"diff: missing operand after '{(args.Count == 0 ? "diff" : args[^1])}'{Try}", 2);
        if (options.Operands.Count > 2) return Fail($"diff: extra operand '{options.Operands[2]}'{Try}", 2);
        if ((options.Of('U') ?? options.Of('C')) is { } around && !int.TryParse(around, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return Fail($"diff: invalid context length '{around}'{Try}", 2);

        var (left, right) = (options.Operands[0], options.Operands[1]);
        bool Folder(string name) => name != "-" && machine.Files.TryGetValue(Follow(Full(name)), out var file) && file.IsDirectory;
        var missing = new[] { left, right }.Where(n => n is not ("-" or "/dev/null") && !machine.Files.ContainsKey(Follow(Full(n)))).ToList();
        if (missing.Count > 0 && !(options.Has('N') && missing.Count == 1)) return Fail(string.Join('\n', missing.Select(n => $"diff: {n}: No such file or directory")), 2);
        if (Folder(left) && Folder(right)) return DiffFolders(left, right, "diff " + string.Join(' ', args.Where(a => a.Length > 1 && a[0] == '-').Append("")).TrimStart(), options, user);
        // A file against a folder is compared with the file of that name in it.
        if (Folder(left)) left = left.TrimEnd('/') + "/" + right[(right.LastIndexOf('/') + 1)..];
        else if (Folder(right)) right = right.TrimEnd('/') + "/" + left[(left.LastIndexOf('/') + 1)..];
        return DiffFiles(left, right, stdin, options, user);
    }

    private Result DiffFolders(string left, string right, string command, GivenOptions options, string user)
    {
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        (left, right) = (left.TrimEnd('/'), right.TrimEnd('/'));
        var (inLeft, inRight) = (Names(left), Names(right));
        foreach (var name in inLeft.Union(inRight).Order(StringComparer.Ordinal))
        {
            var (one, other) = ($"{left}/{name}", $"{right}/{name}");
            if (!inLeft.Contains(name) || !inRight.Contains(name))
            {
                var alone = inLeft.Contains(name) ? left : right;
                if (options.Has('N') && !machine.Files[Follow(Full($"{alone}/{name}"))].IsDirectory) Add(DiffFiles(one, other, "", options, user), headed: true);
                else if (!options.Has('N')) Add(new Result($"Only in {alone}: {name}\n", 1), headed: false);
                continue;
            }
            var (first, second) = (machine.Files.GetValueOrDefault(Follow(Full(one))), machine.Files.GetValueOrDefault(Follow(Full(other))));
            if (first is null || second is null) continue;
            if (first.IsDirectory && second.IsDirectory)
                Add(options.Has('r') ? DiffFolders(one, other, command, options, user) : new Result($"Common subdirectories: {one} and {other}\n"), headed: false);
            else if (first.IsDirectory != second.IsDirectory)
                Add(new Result($"File {one} is a {Kind(first)} while file {other} is a {Kind(second)}\n", 1), headed: false);
            else Add(DiffFiles(one, other, "", options, user), headed: !options.Has('q'));

            void Add(Result result, bool headed)
            {
                if (headed && result.Code == 1) output.Append($"{command}{one} {other}\n");
                output.Append(result.Output);
                errors.Append(result.Error);
                code = Math.Max(code, result.Code);
            }
        }
        return new Result(output.ToString(), code, errors.ToString());

        HashSet<string> Names(string folder) => Children(Follow(Full(folder))).Select(c => c[(c.LastIndexOf('/') + 1)..]).ToHashSet(StringComparer.Ordinal);
        static string Kind(SimFile file) => file.IsDirectory ? "directory" : file.Content.Length == 0 ? "regular empty file" : "regular file";
    }

    private Result DiffFiles(string left, string right, string stdin, GivenOptions options, string user)
    {
        const string NoEnd = "\\ No newline at end of file\n";
        var texts = new string[2];
        var errors = new StringBuilder();
        for (var side = 0; side < 2; side++)
        {
            var name = side == 0 ? left : right;
            var absent = name != "-" && options.Has('N') && !machine.Files.ContainsKey(Follow(Full(name)));
            var (content, why) = name == "-" ? (stdin, null) : absent ? ("", null) : Read(Full(name), user);
            if (why is not null) errors.Append($"diff: {name}: {why}\n");
            texts[side] = content ?? "";
        }
        if (errors.Length > 0) return new Result("", 2, errors.ToString());
        if (texts[0] == texts[1]) return new Result(options.Has('s') ? $"Files {left} and {right} are identical\n" : "");
        if (options.Has('q') && !"ibwBZ".Any(options.Has)) return new Result($"Files {left} and {right} differ\n", 1);
        if (texts.Any(t => t.Contains('\0')) && !options.Has('a')) return new Result($"Binary files {left} and {right} differ\n", 1);

        var (a, b) = (Lines(texts[0]), Lines(texts[1]));
        if (Changes(a, b, texts, options) is not { } changes) return Fail("diff: these files are too large for the simulated server", 2);
        if (changes.Count == 0) return new Result(options.Has('s') ? $"Files {left} and {right} are identical\n" : "");
        if (options.Has('q')) return new Result($"Files {left} and {right} differ\n", 1);

        var output = new StringBuilder();
        void Show(string mark, int side, int from, int to)
        {
            var lines = side == 0 ? a : b;
            for (var i = from; i < to; i++) output.Append(mark).Append(lines[i]).Append(i == lines.Count - 1 && !texts[side].EndsWith('\n') ? "\n" + NoEnd : "\n");
        }

        var unified = options.Has('u') || options.Has('U');
        if (!unified && !options.Has('c') && !options.Has('C'))
        {
            foreach (var change in changes)
            {
                var (removed, added) = (change.ToA > change.FromA, change.ToB > change.FromB);
                output.Append(removed ? Span(change.FromA + 1, change.ToA) : Span(change.FromA, change.FromA))
                    .Append(removed && added ? 'c' : removed ? 'd' : 'a')
                    .Append(added ? Span(change.FromB + 1, change.ToB) : Span(change.FromB, change.FromB)).Append('\n');
                Show("< ", 0, change.FromA, change.ToA);
                if (removed && added) output.Append("---\n");
                Show("> ", 1, change.FromB, change.ToB);
            }
            return new Result(output.ToString(), 1);
        }

        var around = int.TryParse(options.Of('U') ?? options.Of('C'), NumberStyles.None, CultureInfo.InvariantCulture, out var asked) ? Math.Min(asked, 1_000_000) : 3;
        output.Append($"{(unified ? "---" : "***")} {left}\t{Changed(left)}\n{(unified ? "+++" : "---")} {right}\t{Changed(right)}\n");
        for (var i = 0; i < changes.Count;)
        {
            // Changes whose surroundings touch are shown together.
            var last = i;
            while (last + 1 < changes.Count && changes[last + 1].FromA - changes[last].ToA <= 2 * around) last++;
            var before = Math.Min(around, changes[i].FromA);
            var after = Math.Min(around, a.Count - changes[last].ToA);
            var (fromA, toA, fromB, toB) = (changes[i].FromA - before, changes[last].ToA + after, changes[i].FromB - before, changes[last].ToB + after);
            var group = changes[i..(last + 1)];
            if (unified)
            {
                static string Range(int from, int to) => to - from == 1 ? $"{to}" : $"{(to == from ? from : from + 1)},{to - from}";
                output.Append($"@@ -{Range(fromA, toA)} +{Range(fromB, toB)} @@\n");
                var at = fromA;
                foreach (var change in group)
                {
                    Show(" ", 0, at, change.FromA);
                    Show("-", 0, change.FromA, change.ToA);
                    Show("+", 1, change.FromB, change.ToB);
                    at = change.ToA;
                }
                Show(" ", 0, at, toA);
            }
            else
            {
                output.Append($"***************\n*** {Range(fromA, toA)} ****\n");
                Half(0, fromA, toA, group.Select(c => (c.FromA, c.ToA, c.ToB > c.FromB ? "! " : "- ")).ToList());
                output.Append($"--- {Range(fromB, toB)} ----\n");
                Half(1, fromB, toB, group.Select(c => (c.FromB, c.ToB, c.ToA > c.FromA ? "! " : "+ ")).ToList());

                static string Range(int from, int to) => to - from <= 1 ? $"{to}" : $"{from + 1},{to}";
                // One side is only printed when something on it changed.
                void Half(int side, int from, int to, List<(int From, int To, string Mark)> parts)
                {
                    if (parts.All(p => p.From == p.To)) return;
                    foreach (var part in parts)
                    {
                        Show("  ", side, from, part.From);
                        Show(part.Mark, side, part.From, part.To);
                        from = part.To;
                    }
                    Show("  ", side, from, to);
                }
            }
            i = last + 1;
        }
        return new Result(output.ToString(), 1);

        static string Span(int from, int to) => from == to ? from.ToString(CultureInfo.InvariantCulture) : string.Create(CultureInfo.InvariantCulture, $"{from},{to}");
        string Changed(string name) => TimeText("%F %T.000000000 %z",
            name != "-" && machine.Files.TryGetValue(Follow(Full(name)), out var file) ? Instant(file.Modified) : name == "-" ? Instant(machine.Now) : DateTimeOffset.UnixEpoch, false);
    }

    // What changed between the two, from the longest run of lines they share; null when they are too long to compare.
    private static List<DiffChange>? Changes(List<string> left, List<string> right, string[] texts, GivenOptions options)
    {
        const long MostCells = 4_000_000;
        string Key(string line)
        {
            if (options.Has('w')) line = Regex.Replace(line, @"\s+", "");
            else if (options.Has('b')) line = Regex.Replace(line.TrimEnd(), @"\s+", " ");
            else if (options.Has('Z')) line = line.TrimEnd();
            return options.Has('i') ? line.ToLowerInvariant() : line;
        }
        var (a, b) = (left.Select(Key).ToList(), right.Select(Key).ToList());
        // A last line without its line end is not the same as one with it, unless blanks do not count.
        if (!"wbZ".Any(options.Has))
        {
            if (a.Count > 0 && !texts[0].EndsWith('\n')) a[^1] += "\0";
            if (b.Count > 0 && !texts[1].EndsWith('\n')) b[^1] += "\0";
        }

        // Equal lines at both ends need no table.
        var start = 0;
        while (start < a.Count && start < b.Count && a[start] == b[start]) start++;
        var (endA, endB) = (a.Count, b.Count);
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) (endA, endB) = (endA - 1, endB - 1);
        if ((long)(endA - start + 1) * (endB - start + 1) > MostCells) return null;
        var common = new int[endA - start + 1, endB - start + 1];
        for (var i = endA - 1; i >= start; i--)
            for (var j = endB - 1; j >= start; j--)
                common[i - start, j - start] = a[i] == b[j] ? common[i - start + 1, j - start + 1] + 1 : Math.Max(common[i - start + 1, j - start], common[i - start, j - start + 1]);

        var changes = new List<DiffChange>();
        for (int i = start, j = start; i < endA || j < endB;)
        {
            if (i < endA && j < endB && a[i] == b[j]) { i++; j++; continue; }
            var (fromA, fromB) = (i, j);
            while ((i < endA || j < endB) && !(i < endA && j < endB && a[i] == b[j]))
                if (j >= endB || (i < endA && common[i - start + 1, j - start] >= common[i - start, j - start + 1])) i++;
                else j++;
            // As diff does, a block that could be shown lower down is.
            while (j == fromB && i < a.Count && i < endA && a[fromA] == a[i] && j < b.Count && b[j] == a[i]) (fromA, i, fromB, j) = (fromA + 1, i + 1, fromB + 1, j + 1);
            while (i == fromA && j < b.Count && j < endB && b[fromB] == b[j] && i < a.Count && a[i] == b[j]) (fromA, i, fromB, j) = (fromA + 1, i + 1, fromB + 1, j + 1);
            var blank = options.Has('B') && left[fromA..i].Concat(right[fromB..j]).All(l => l.Length == 0);
            if (!blank) changes.Add(new DiffChange(fromA, i, fromB, j));
        }
        return changes;
    }
}
