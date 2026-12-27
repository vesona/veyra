using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>find, and the name patterns it matches.</summary>
public sealed partial class SimCommands
{
    private sealed record Found(string Path, string Shown, string Name, SimFile File, int Depth);

    /// <summary>
    /// find with its expression read as GNU find does: tests and actions joined by -a (or nothing), -o, ! and
    /// parentheses, left to right. Without an action, what matches is printed.
    /// </summary>
    private Result Find(List<string> args, string user)
    {
        var starts = args.TakeWhile(a => !(a.StartsWith('-') && a.Length > 1) && a is not ("!" or "(" or ")")).ToList();
        var words = args.Skip(starts.Count).ToList();
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var maxDepth = int.MaxValue;
        var minDepth = 0;
        var hasAction = false;
        var depthFirst = false;
        var batches = new List<(List<string> Command, List<string> Paths)>();
        var at = 0;
        string? problem = null;

        Func<Found, bool>? Expression()
        {
            var left = AndChain();
            while (left is not null && at < words.Count && words[at] is "-o" or "-or")
            {
                at++;
                var right = AndChain();
                if (right is null) return null;
                var (l, r) = (left, right);
                left = f => l(f) || r(f);
            }
            return left;
        }
        Func<Found, bool>? AndChain()
        {
            var left = Unary();
            while (left is not null && at < words.Count && words[at] is not ("-o" or "-or" or ")"))
            {
                if (words[at] is "-a" or "-and") at++;
                var right = Unary();
                if (right is null) return null;
                var (l, r) = (left, right);
                left = f => l(f) && r(f);
            }
            return left;
        }
        Func<Found, bool>? Unary()
        {
            if (at >= words.Count) { problem ??= $"find: expected an expression after '{words[^1]}'"; return null; }
            if (words[at] is "!" or "-not")
            {
                at++;
                var inner = Unary();
                return inner is null ? null : f => !inner(f);
            }
            if (words[at] == "(")
            {
                at++;
                var inner = Expression();
                if (inner is null) return null;
                if (at >= words.Count || words[at] != ")") { problem ??= "find: invalid expression; I was expecting to find a ')' somewhere but did not see one."; return null; }
                at++;
                return inner;
            }
            return Primary();
        }
        string? Value(string option)
        {
            if (at + 1 >= words.Count) { problem ??= $"find: missing argument to `{option}'"; return null; }
            at += 2;
            return words[at - 1];
        }
        Func<Found, bool>? Primary()
        {
            var option = words[at];
            if (!option.StartsWith('-')) { problem ??= $"find: paths must precede expression: `{option}'"; return null; }
            switch (option)
            {
                case "-print": at++; hasAction = true; return f => { output.Append(f.Shown).Append('\n'); return true; };
                case "-print0": at++; hasAction = true; return f => { output.Append(f.Shown).Append('\0'); return true; };
                case "-true": at++; return _ => true;
                case "-false": at++; return _ => false;
                case "-depth": at++; depthFirst = true; return _ => true;
                case "-empty": at++; return f => f.File.IsDirectory ? !Children(f.Path).Any() : f.File.Link is null && f.File.Content.Length == 0;
                case "-readable" or "-writable" or "-executable":
                    at++;
                    var bit = option == "-readable" ? 4 : option == "-writable" ? 2 : 1;
                    return f => machine.Allows(f.File, user, bit) && (bit != 1 || f.File.IsDirectory || (f.File.Mode & 0b001_001_001) != 0);
                case "-delete":
                    at++;
                    hasAction = depthFirst = true;
                    return f =>
                    {
                        if (f.Depth == 0 && f.Shown == ".") return true;
                        var why = f.File.IsDirectory && f.File.Link is null && Children(f.Path).Any() ? "Directory not empty"
                            : !machine.Allows(machine.Files[Parent(f.Path)], user, 2) ? "Permission denied"
                            : f.File.IsDirectory && f.File.Link is null && (f.Path == "/" || Mount(f.Path) == f.Path) ? "Device or resource busy" : null;
                        if (why is not null) { errors.Append($"find: cannot delete ‘{f.Shown}’: {why}\n"); return false; }
                        machine.Files.Remove(f.Path);
                        return true;
                    };
                case "-exec" or "-execdir" or "-ok":
                {
                    var end = words.FindIndex(at + 1, w => w is ";" or "+");
                    if (end < 0 || end == at + 1 || (words[end] == "+" && words[end - 1] != "{}")) { problem ??= $"find: missing argument to `{option}'"; return null; }
                    if (option == "-ok") { problem ??= "find: the simulated server cannot ask questions; use -exec"; return null; }
                    var command = words.GetRange(at + 1, end - at - 1);
                    var batched = words[end] == "+";
                    at = end + 1;
                    hasAction = true;
                    if (batched)
                    {
                        var batch = (command[..^1], new List<string>());
                        batches.Add(batch);
                        return f => { batch.Item2.Add(f.Shown); return true; };
                    }
                    return f =>
                    {
                        var result = Execute(command.Select(w => w.Replace("{}", f.Shown, StringComparison.Ordinal)).ToList(), "", user);
                        output.Append(result.Output);
                        errors.Append(result.Error);
                        return result.Code == 0;
                    };
                }
            }
            if (option is not ("-maxdepth" or "-mindepth" or "-name" or "-iname" or "-path" or "-wholename" or "-ipath" or "-type" or "-user" or "-group"
                or "-perm" or "-size" or "-mtime" or "-mmin" or "-atime" or "-amin" or "-ctime" or "-cmin" or "-newer"))
            {
                problem ??= $"find: unknown predicate `{option}'";
                return null;
            }
            var value = Value(option);
            if (value is null) return null;
            switch (option)
            {
                case "-maxdepth" or "-mindepth":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var depth))
                    {
                        problem ??= $"find: Expected a positive decimal integer argument to {option}, but got ‘{value}’";
                        return null;
                    }
                    if (option == "-maxdepth") maxDepth = depth; else minDepth = depth;
                    return _ => true;
                case "-name" or "-iname" or "-path" or "-wholename" or "-ipath":
                {
                    var glob = Glob(value, option is "-iname" or "-ipath");
                    return option is "-name" or "-iname" ? f => glob.IsMatch(f.Name) : f => glob.IsMatch(f.Shown);
                }
                case "-type":
                    if (value is not ("f" or "d" or "l")) { problem ??= $"find: Unknown argument to -type: {value}"; return null; }
                    return f => value == "l" ? f.File.Link is not null : f.File.Link is null && f.File.IsDirectory == (value == "d");
                case "-user" or "-group":
                {
                    var owner = option == "-user";
                    if (owner ? !machine.UserExists(value) : !machine.GroupExists(value))
                    {
                        problem ??= owner ? $"find: ‘{value}’ is not the name of a known user" : $"find: ‘{value}’ is not the name of an existing group";
                        return null;
                    }
                    return f => (owner ? f.File.Owner : f.File.Group) == value;
                }
                case "-perm":
                {
                    var kind = value.Length > 0 && value[0] is '-' or '/' ? value[0] : ' ';
                    var digits = kind == ' ' ? value : value[1..];
                    // "-o+w" and its like name the bits by letter.
                    if (SymbolicBits(digits) is { } named) digits = Convert.ToString(named, 8);
                    if (!Regex.IsMatch(digits, @"\A[0-7]{1,4}\z")) { problem ??= $"find: invalid mode ‘{value}’"; return null; }
                    var mode = SimMachine.Octal(digits);
                    return f => kind == '-' ? (f.File.Mode & mode) == mode : kind == '/' ? mode == 0 || (f.File.Mode & mode) != 0 : (f.File.Mode & 0xFFF) == mode;
                }
                case "-size":
                {
                    var m = Regex.Match(value, @"\A([+-]?)(\d+)([cwbkMG]?)\z");
                    if (!m.Success)
                    {
                        problem ??= Regex.IsMatch(value, @"\A[+-]?\d+.\z") ? $"find: invalid -size type `{value[^1]}'" : $"find: invalid argument `{value}' to `-size'";
                        return null;
                    }
                    var unit = m.Groups[3].Value switch { "c" => 1L, "w" => 2L, "k" => 1024L, "M" => 1L << 20, "G" => 1L << 30, _ => 512L };
                    var count = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    return f =>
                    {
                        var units = (Bytes(f.File) + unit - 1) / unit;
                        return m.Groups[1].Value switch { "+" => units > count, "-" => units < count, _ => units == count };
                    };
                }
                case "-mtime" or "-mmin" or "-atime" or "-amin" or "-ctime" or "-cmin" or "-newer":
                    problem ??= $"find: {option} is not supported on the simulated server";
                    return null;
                default:
                    problem ??= $"find: unknown predicate `{option}'";
                    return null;
            }
        }

        var test = words.Count == 0 ? (_ => true) : Expression();
        if (problem is null && at < words.Count) problem = words[at] == ")" ? "find: invalid expression; you have too many ')'" : $"find: paths must precede expression: `{words[at]}'";
        if (test is null || problem is not null) return Fail(problem ?? "find: invalid expression");
        var print = !hasAction;

        void Walk(string path, string shown, int depth)
        {
            var file = machine.Files[path];
            var name = shown.TrimEnd('/');
            name = name.Length == 0 ? "/" : name[(name.LastIndexOf('/') + 1)..];
            var found = new Found(path, shown, name, file, depth);
            bool Visit()
            {
                if (depth < minDepth || !test(found)) return false;
                if (print) output.Append(shown).Append('\n');
                return true;
            }
            if (!depthFirst) Visit();
            if (file.IsDirectory && file.Link is null && depth < maxDepth)
            {
                if (!machine.Allows(file, user, 4) || !machine.Allows(file, user, 1)) errors.Append($"find: ‘{shown}’: Permission denied\n");
                else
                    foreach (var child in Children(path).ToList())
                        if (machine.Files.ContainsKey(child))
                            Walk(child, (shown == "/" ? "" : shown.TrimEnd('/')) + "/" + child[(child.LastIndexOf('/') + 1)..], depth + 1);
            }
            if (depthFirst) Visit();
        }
        foreach (var start in starts.Count == 0 ? ["."] : starts)
        {
            var path = Full(start);
            if (!machine.Files.ContainsKey(path)) errors.Append($"find: ‘{start}’: No such file or directory\n");
            else if (!Reachable(path, user)) errors.Append($"find: ‘{start}’: Permission denied\n");
            else Walk(path, start, 0);
        }
        var batchFailed = false;
        foreach (var (command, paths) in batches.Where(b => b.Paths.Count > 0))
        {
            var result = Execute([.. command, .. paths], "", user);
            output.Append(result.Output);
            errors.Append(result.Error);
            batchFailed |= result.Code != 0;
        }
        // A command run with "-exec ... +" that fails makes find fail too.
        return new Result(output.ToString(), errors.Length > 0 || batchFailed ? 1 : 0, errors.ToString());
    }

    private static Regex Glob(string pattern, bool ignoreCase)
    {
        var expression = new StringBuilder(@"\A");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            // A "]" right after the opening bracket belongs to the set; a "[" that is never closed is itself.
            var close = c == '[' && i + 2 < pattern.Length ? pattern.IndexOf(']', i + 2) : -1;
            if (close > 0)
            {
                var set = pattern[(i + 1)..close];
                var negated = set[0] is '!' or '^';
                expression.Append(negated ? "[^" : "[").Append(set[(negated ? 1 : 0)..].Replace(@"\", @"\\").Replace("[", @"\[")).Append(']');
                i = close;
            }
            else expression.Append(c == '*' ? ".*" : c == '?' ? "." : Regex.Escape(c.ToString()));
        }
        return new(expression.Append(@"\z").ToString(),
            (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.Singleline, TimeSpan.FromMilliseconds(100));
    }
}
