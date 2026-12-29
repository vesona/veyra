using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>"tree": a folder and what is in it, drawn as a tree.</summary>
public sealed partial class SimCommands
{
    private const int MostTreeRows = 2000;

    private sealed record TreeHow
    {
        public bool All { get; set; }
        public bool FoldersOnly { get; set; }
        public bool FoldersFirst { get; set; }
        public bool FullPath { get; set; }
        public bool Flat { get; set; }
        public bool Marks { get; set; }
        public bool Report { get; set; } = true;
        public bool ByTime { get; set; }
        public bool Reverse { get; set; }
        public int Levels { get; set; } = int.MaxValue;
        /// <summary>What stands in brackets before each name: p, u, g, s, h and D.</summary>
        public HashSet<char> Shown { get; } = [];
        public List<string> Only { get; } = [];
        public List<string> Without { get; } = [];
    }

    private Result Tree(List<string> args, string user)
    {
        var how = new TreeHow();
        var roots = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Length < 2 || arg[0] != '-') { roots.Add(arg); continue; }
            if (arg == "--noreport") { how.Report = false; continue; }
            if (arg == "--dirsfirst") { how.FoldersFirst = true; continue; }
            if (arg.StartsWith("--", StringComparison.Ordinal))
                return Fail($"tree: Invalid argument `{arg}'. The simulated server has -a -d -f -i -p -u -g -s -h -D -F -t -r -L -P -I --noreport and --dirsfirst.");
            foreach (var letter in arg[1..])
            {
                switch (letter)
                {
                    case 'a': how.All = true; break;
                    case 'd': how.FoldersOnly = true; break;
                    case 'f': how.FullPath = true; break;
                    case 'i': how.Flat = true; break;
                    case 'F': how.Marks = true; break;
                    case 't': how.ByTime = true; break;
                    case 'r': how.Reverse = true; break;
                    case 'p' or 'u' or 'g' or 's' or 'h' or 'D': how.Shown.Add(letter); break;
                    // Colour and the character set make no difference here.
                    case 'C' or 'n' or 'N' or 'q': break;
                    case 'L' or 'P' or 'I':
                        if (++i >= args.Count) return Fail($"tree: Missing argument to -{letter} option.");
                        if (letter == 'P') how.Only.AddRange(args[i].Split('|'));
                        else if (letter == 'I') how.Without.AddRange(args[i].Split('|'));
                        else if (int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var levels) && levels > 0) how.Levels = levels;
                        else return Fail("tree: Invalid level, must be greater than 0.");
                        break;
                    default: return Fail($"tree: Invalid argument -`{letter}'.");
                }
            }
        }
        if (roots.Count == 0) roots.Add(".");

        var output = new StringBuilder();
        var (folders, files, rows, code) = (0, 0, 0, 0);
        foreach (var root in roots)
        {
            var start = Follow(Full(root));
            if (!machine.Files.TryGetValue(start, out var top) || !top.IsDirectory)
            {
                output.Append(root + "  [error opening dir]\n");
                code = 2;
                continue;
            }
            // The folder that was named counts too.
            folders++;
            output.Append(TreeRow(start, root, how));
            Walk(start, root, "", 1);
        }
        if (how.Report)
            output.Append($"\n{folders} director{(folders == 1 ? "y" : "ies")}" + (how.FoldersOnly ? "\n" : $", {files} file{(files == 1 ? "" : "s")}\n"));
        return new Result(output.ToString(), code);

        void Walk(string path, string shown, string indent, int level)
        {
            var children = TreeChildren(path, how);
            for (var i = 0; i < children.Count && rows < MostTreeRows; i++, rows++)
            {
                var item = machine.Files[children[i]];
                var last = i == children.Count - 1;
                var name = children[i][(children[i].LastIndexOf('/') + 1)..];
                var full = shown.TrimEnd('/') + "/" + name;
                if (!how.Flat) output.Append(indent + (last ? "└── " : "├── "));
                output.Append(TreeRow(children[i], how.FullPath ? full : name, how));
                if (item.IsDirectory) folders++;
                else files++;
                if (item.IsDirectory && level < how.Levels && machine.Allows(item, user, 4)) Walk(children[i], full, indent + (last ? "    " : "│   "), level + 1);
            }
        }
    }

    private List<string> TreeChildren(string folder, TreeHow how)
    {
        bool IsFolder(string path) => machine.Files[path].IsDirectory;
        bool Fits(string name, List<string> patterns) => patterns.Any(p => Glob(p, ignoreCase: false).IsMatch(name));
        bool Wanted(string path)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (!how.All && name.StartsWith('.') || how.FoldersOnly && !IsFolder(path) || Fits(name, how.Without)) return false;
            return how.Only.Count == 0 || IsFolder(path) || Fits(name, how.Only);
        }
        var children = Children(folder).Where(Wanted).ToList();
        if (how.ByTime) children = [.. children.OrderBy(c => machine.Files[c].Modified)];
        if (how.Reverse) children.Reverse();
        return how.FoldersFirst ? [.. children.OrderBy(c => IsFolder(c) ? 0 : 1)] : children;
    }

    // "[drwxr-xr-x root     root    ]  www/"
    private string TreeRow(string path, string name, TreeHow how)
    {
        var file = machine.Files[path];
        var facts = new List<string>();
        if (how.Shown.Contains('p')) facts.Add(Symbolic(file));
        if (how.Shown.Contains('u')) facts.Add(file.Owner.PadRight(8));
        if (how.Shown.Contains('g')) facts.Add(file.Group.PadRight(8));
        if (how.Shown.Contains('h')) facts.Add(Human(Bytes(file)).PadLeft(5));
        else if (how.Shown.Contains('s')) facts.Add(Bytes(file).ToString(CultureInfo.InvariantCulture).PadLeft(11));
        if (how.Shown.Contains('D')) facts.Add(Stamp(file.Modified));
        var mark = !how.Marks || file.Link is not null || name.EndsWith('/') ? "" : file.IsDirectory ? "/" : (file.Mode & 0b001_001_001) != 0 ? "*" : "";
        return (facts.Count > 0 ? $"[{string.Join(' ', facts)}]  " : "") + name + mark + (file.Link is { } link ? " -> " + link : "") + "\n";
    }
}
