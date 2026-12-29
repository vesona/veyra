using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>find, and the name patterns it matches.</summary>
public sealed partial class SimCommands
{
    private Result Find(List<string> args, string user) => new FindRun(this, machine, user).Run(args);

    /// <summary>One file or folder find has come to. Shown is its path as find prints it.</summary>
    private sealed record Found(string Path, string Shown, string Name, SimFile File, int Depth);

    /// <summary>
    /// One run of find. The words after the starting folders are an expression, read as GNU find reads it: tests and
    /// actions joined by -a (or nothing), -o, ! and parentheses, left to right. Without an action, what matches is
    /// printed. The expression is read once into a single function, which is then asked about every file.
    /// </summary>
    private sealed partial class FindRun(SimCommands shell, SimMachine machine, string user)
    {
        private readonly StringBuilder _output = new();
        private readonly StringBuilder _errors = new();

        // The commands of "-exec ... +", each with the paths it has gathered so far.
        private readonly List<(List<string> Command, List<string> Paths)> _batches = [];

        private List<string> _words = [];

        // The word being read.
        private int _at;

        // The first thing wrong with the expression.
        private string? _problem;

        private int _minDepth;
        private int _maxDepth = int.MaxValue;
        private bool _hasAction;
        private bool _depthFirst;

        // -xdev: do not look inside what is mounted below the starting folder.
        private bool _oneFileSystem;

        public Result Run(List<string> args)
        {
            var starts = args.TakeWhile(a => !(a.StartsWith('-') && a.Length > 1) && a is not ("!" or "(" or ")")).ToList();
            _words = args.Skip(starts.Count).ToList();

            var test = _words.Count == 0 ? (_ => true) : Expression();
            if (_problem is null && _at < _words.Count)
                _problem = _words[_at] == ")" ? "find: invalid expression; you have too many ')'" : $"find: paths must precede expression: `{_words[_at]}'";
            if (test is null || _problem is not null) return Fail(_problem ?? "find: invalid expression");

            var print = !_hasAction;
            foreach (var start in starts.Count == 0 ? ["."] : starts)
            {
                var path = shell.Full(start);
                if (!machine.Files.ContainsKey(path)) _errors.Append($"find: ‘{start}’: No such file or directory\n");
                else if (!shell.Reachable(path, user)) _errors.Append($"find: ‘{start}’: Permission denied\n");
                else Walk(path, start, 0, test, print);
            }

            var batchFailed = false;
            foreach (var (command, paths) in _batches.Where(b => b.Paths.Count > 0))
                batchFailed |= Execute([.. command, .. paths]) != 0;

            // A command run with "-exec ... +" that fails makes find fail too.
            return new Result(_output.ToString(), _errors.Length > 0 || batchFailed ? 1 : 0, _errors.ToString());
        }

        private void Walk(string path, string shown, int depth, Func<Found, bool> test, bool print)
        {
            var file = machine.Files[path];
            var name = shown.TrimEnd('/');
            name = name.Length == 0 ? "/" : name[(name.LastIndexOf('/') + 1)..];
            var found = new Found(path, shown, name, file, depth);

            void Visit()
            {
                if (depth >= _minDepth && test(found) && print) _output.Append(shown).Append('\n');
            }

            if (!_depthFirst) Visit();
            var otherFileSystem = _oneFileSystem && depth > 0 && machine.Mounted().Any(m => m.Folder == path);
            if (file.IsDirectory && file.Link is null && depth < _maxDepth && !otherFileSystem)
            {
                if (!machine.Allows(file, user, 4) || !machine.Allows(file, user, 1)) _errors.Append($"find: ‘{shown}’: Permission denied\n");
                else
                    foreach (var child in shell.Children(path).ToList())
                        if (machine.Files.ContainsKey(child))
                            Walk(child, (shown == "/" ? "" : shown.TrimEnd('/')) + "/" + child[(child.LastIndexOf('/') + 1)..], depth + 1, test, print);
            }
            if (_depthFirst) Visit();
        }

        // ---- reading the expression ----
        // Each of these returns null after noting the problem.

        // Parts joined by -o.
        private Func<Found, bool>? Expression()
        {
            var left = AndChain();
            while (left is not null && _at < _words.Count && _words[_at] is "-o" or "-or")
            {
                _at++;
                var right = AndChain();
                if (right is null) return null;
                var (l, r) = (left, right);
                left = f => l(f) || r(f);
            }
            return left;
        }

        // Parts joined by -a, or written side by side.
        private Func<Found, bool>? AndChain()
        {
            var left = Unary();
            while (left is not null && _at < _words.Count && _words[_at] is not ("-o" or "-or" or ")"))
            {
                if (_words[_at] is "-a" or "-and") _at++;
                var right = Unary();
                if (right is null) return null;
                var (l, r) = (left, right);
                left = f => l(f) && r(f);
            }
            return left;
        }

        // One part, perhaps with ! before it or parentheses around it.
        private Func<Found, bool>? Unary()
        {
            if (_at >= _words.Count) return Wrong($"find: expected an expression after '{_words[^1]}'");
            if (_words[_at] is "!" or "-not")
            {
                _at++;
                var inner = Unary();
                return inner is null ? null : f => !inner(f);
            }
            if (_words[_at] == "(")
            {
                _at++;
                var inner = Expression();
                if (inner is null) return null;
                if (_at >= _words.Count || _words[_at] != ")") return Wrong("find: invalid expression; I was expecting to find a ')' somewhere but did not see one.");
                _at++;
                return inner;
            }
            return Primary();
        }

        private Func<Found, bool>? Wrong(string problem)
        {
            _problem ??= problem;
            return null;
        }

        // ---- the single tests and actions ----

        private Func<Found, bool>? Primary()
        {
            var option = _words[_at];
            if (!option.StartsWith('-')) return Wrong($"find: paths must precede expression: `{option}'");
            switch (option)
            {
                case "-print": _at++; _hasAction = true; return f => { _output.Append(f.Shown).Append('\n'); return true; };
                case "-print0": _at++; _hasAction = true; return f => { _output.Append(f.Shown).Append('\0'); return true; };
                case "-true": _at++; return _ => true;
                case "-false": _at++; return _ => false;
                case "-depth": _at++; _depthFirst = true; return _ => true;
                case "-empty": _at++; return f => f.File.IsDirectory ? !shell.Children(f.Path).Any() : f.File.Link is null && f.File.Content.Length == 0;
                case "-readable" or "-writable" or "-executable": _at++; return AccessTest(option);
                case "-delete": _at++; _hasAction = _depthFirst = true; return Delete;
                case "-exec" or "-execdir" or "-ok": return Exec(option);
                case "-printf": return PrintFormat();
                case "-maxdepth" or "-mindepth" or "-name" or "-iname" or "-path" or "-wholename" or "-ipath" or "-type" or "-user" or "-group"
                    or "-uid" or "-gid" or "-perm" or "-size" or "-mtime" or "-mmin" or "-atime" or "-amin" or "-ctime" or "-cmin" or "-newer":
                    return WithValue(option);
                default: return machine.IsRhcsa && PracticeTest(option) is { } more ? more : Wrong($"find: unknown predicate `{option}'");
            }
        }

        private Func<Found, bool> AccessTest(string option)
        {
            var bit = option == "-readable" ? 4 : option == "-writable" ? 2 : 1;
            return f => machine.Allows(f.File, user, bit) && (bit != 1 || f.File.IsDirectory || (f.File.Mode & 0b001_001_001) != 0);
        }

        private bool Delete(Found f)
        {
            if (f.Depth == 0 && f.Shown == ".") return true;
            var folder = f.File.IsDirectory && f.File.Link is null;
            var why = folder && shell.Children(f.Path).Any() ? "Directory not empty"
                : !machine.Allows(machine.Files[Parent(f.Path)], user, 2) ? "Permission denied"
                : folder && (f.Path == "/" || shell.Mount(f.Path) == f.Path) ? "Device or resource busy" : null;
            if (why is not null)
            {
                _errors.Append($"find: cannot delete ‘{f.Shown}’: {why}\n");
                return false;
            }
            machine.Files.Remove(f.Path);
            return true;
        }

        // -printf: the fields of a file that scripts ask for, with \n and \t read as a new line and a tab.
        private Func<Found, bool>? PrintFormat()
        {
            if (_at + 1 >= _words.Count) return Wrong("find: missing argument to `-printf'");
            var format = _words[_at + 1].Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\t", "\t", StringComparison.Ordinal);
            if (Regex.Match(format, "%(?![pPfhsugm%])") is { Success: true })
                return Wrong("find: the simulated server's -printf has %p, %P, %f, %h, %s, %u, %g, %m and %%");
            _at += 2;
            _hasAction = true;
            return f =>
            {
                _output.Append(Regex.Replace(format, "%(.)", m => m.Groups[1].Value[0] switch
                {
                    'p' => f.Shown,
                    'P' => f.Depth == 0 ? "" : string.Join('/', f.Shown.Split('/')[^f.Depth..]),
                    'f' => f.Name,
                    'h' => f.Shown.LastIndexOf('/') is var slash && slash < 0 ? "." : f.Shown[..slash],
                    's' => shell.Bytes(f.File).ToString(CultureInfo.InvariantCulture),
                    'u' => f.File.Owner,
                    'g' => f.File.Group,
                    'm' => Convert.ToString(f.File.Mode & 0xFFF, 8),
                    _ => "%",
                }));
                return true;
            };
        }

        // Runs a command line and keeps what it prints. Returns its exit status.
        private int Execute(List<string> command)
        {
            var result = shell.Execute(command, "", user);
            _output.Append(result.Output);
            _errors.Append(result.Error);
            return result.Code;
        }

        // -exec command {} ; runs once per file, and -exec command {} + once with all of them.
        private Func<Found, bool>? Exec(string option)
        {
            var end = _words.FindIndex(_at + 1, w => w is ";" or "+");
            if (end < 0 || end == _at + 1 || (_words[end] == "+" && _words[end - 1] != "{}")) return Wrong($"find: missing argument to `{option}'");
            if (option == "-ok") return Wrong("find: the simulated server cannot ask questions; use -exec");
            var command = _words.GetRange(_at + 1, end - _at - 1);
            var batched = _words[end] == "+";
            _at = end + 1;
            _hasAction = true;
            if (batched)
            {
                var batch = (Command: command[..^1], Paths: new List<string>());
                _batches.Add(batch);
                return f => { batch.Paths.Add(f.Shown); return true; };
            }
            return f => Execute(command.Select(w => w.Replace("{}", f.Shown, StringComparison.Ordinal)).ToList()) == 0;
        }

        // The tests and options that take the next word as their value.
        private Func<Found, bool>? WithValue(string option)
        {
            if (_at + 1 >= _words.Count) return Wrong($"find: missing argument to `{option}'");
            var value = _words[_at + 1];
            _at += 2;
            if (machine.IsRhcsa && TimeTest(option, value) is { } timed) return timed;
            return option switch
            {
                "-maxdepth" or "-mindepth" => Depth(option, value),
                "-name" or "-iname" or "-path" or "-wholename" or "-ipath" => NameTest(option, value),
                "-type" => TypeTest(value),
                "-user" or "-group" => OwnerTest(option == "-user", value),
                "-uid" or "-gid" when machine.IsRhcsa => OwnerTest(option == "-uid", value),
                "-perm" => PermissionTest(value),
                "-size" => SizeTest(value),
                _ => Wrong($"find: {option} is not supported on the simulated server"),
            };
        }

        private Func<Found, bool>? Depth(string option, string value)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var depth))
                return Wrong($"find: Expected a positive decimal integer argument to {option}, but got ‘{value}’");
            if (option == "-maxdepth") _maxDepth = depth;
            else _minDepth = depth;
            return _ => true;
        }

        private static Func<Found, bool> NameTest(string option, string value)
        {
            var glob = Glob(value, option is "-iname" or "-ipath");
            return option is "-name" or "-iname" ? f => glob.IsMatch(f.Name) : f => glob.IsMatch(f.Shown);
        }

        private Func<Found, bool>? TypeTest(string value)
        {
            if (value is not ("f" or "d" or "l")) return Wrong($"find: Unknown argument to -type: {value}");
            return f => value == "l" ? f.File.Link is not null : f.File.Link is null && f.File.IsDirectory == (value == "d");
        }

        private Func<Found, bool>? OwnerTest(bool byUser, string value)
        {
            if (machine.IsRhcsa && int.TryParse(value, out var id)) value = (byUser ? machine.RhcsaUsers().FirstOrDefault(u => u.Uid == id)?.Name : machine.RhcsaGroups().FirstOrDefault(g => g.Gid == id)?.Name) ?? value;
            else if (byUser ? !machine.UserExists(value) : !machine.GroupExists(value))
                return Wrong(byUser ? $"find: ‘{value}’ is not the name of a known user" : $"find: ‘{value}’ is not the name of an existing group");
            return f => (byUser ? f.File.Owner : f.File.Group) == value;
        }

        // -perm 644 asks for exactly those bits, -644 for all of them, /644 for any of them.
        private Func<Found, bool>? PermissionTest(string value)
        {
            var kind = value.Length > 0 && value[0] is '-' or '/' ? value[0] : ' ';
            var digits = kind == ' ' ? value : value[1..];
            // "-o+w" and its like name the bits by letter.
            if (SymbolicBits(digits) is { } named) digits = Convert.ToString(named, 8);
            if (!Regex.IsMatch(digits, @"\A[0-7]{1,4}\z")) return Wrong($"find: invalid mode ‘{value}’");
            var mode = SimMachine.Octal(digits);
            return f => kind == '-' ? (f.File.Mode & mode) == mode
                : kind == '/' ? mode == 0 || (f.File.Mode & mode) != 0
                : (f.File.Mode & 0xFFF) == mode;
        }

        // -size +10k and the like: the file's size, rounded up to whole units.
        private Func<Found, bool>? SizeTest(string value)
        {
            var m = Regex.Match(value, @"\A([+-]?)(\d+)([cwbkMG]?)\z");
            if (!m.Success)
                return Wrong(Regex.IsMatch(value, @"\A[+-]?\d+.\z") ? $"find: invalid -size type `{value[^1]}'" : $"find: invalid argument `{value}' to `-size'");
            var unit = m.Groups[3].Value switch { "c" => 1L, "w" => 2L, "k" => 1024L, "M" => 1L << 20, "G" => 1L << 30, _ => 512L };
            var count = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            return f =>
            {
                var units = (shell.Bytes(f.File) + unit - 1) / unit;
                return m.Groups[1].Value switch { "+" => units > count, "-" => units < count, _ => units == count };
            };
        }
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
