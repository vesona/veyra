using System.Globalization;
using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>ls, and how names, sizes and times are laid out.</summary>
public sealed partial class SimCommands
{
    /// <summary>A file's length. The leftover dump filled what was left of its 2 MiB disk, though the simulator holds only a few letters of it.</summary>
    private long Bytes(SimFile file) =>
        file.Link is { } link ? Encoding.UTF8.GetByteCount(link) : file.IsDirectory ? 4096
        : machine.LeftoverFillsDisk && ReferenceEquals(machine.Files[BackupJob.Leftover], file) ? 2 * 1024 * 1024 - 4096
        : file.Size > 0 ? file.Size : Encoding.UTF8.GetByteCount(file.Content);

    // XFS keeps a small folder's names in the inode: 6 bytes, then 8 more than its length for each name, and no block of
    // its own. A folder with more than fits there takes a block, and shows 4096 like a folder on ext4.
    private const int MostInInode = 330;

    private long LengthOf(string path, SimFile file)
    {
        if (file.Link is not null || !file.IsDirectory || !machine.IsRhcsa || !machine.OnXfs(path)) return Bytes(file);
        var inInode = 6L + Children(path).Sum(child => 8L + Encoding.UTF8.GetByteCount(child[(child.LastIndexOf('/') + 1)..]));
        return inInode <= MostInInode ? inInode : 4096;
    }

    /// <summary>The kibibytes "ls -l" counts for one entry in its total.</summary>
    private long BlocksOf(string path, SimFile file) =>
        file.Link is not null ? 0 : !file.IsDirectory ? (Bytes(file) + 4095) / 4096 * 4 : LengthOf(path, file) < 4096 ? 0 : 4;

    private static string Human(long bytes) =>
        bytes < 1024 ? bytes.ToString(CultureInfo.InvariantCulture)
        : bytes < 10 * 1024 ? (Math.Ceiling(bytes / 102.4) / 10).ToString("0.0", CultureInfo.InvariantCulture) + "K"
        : bytes < 1024 * 1024 ? Math.Ceiling(bytes / 1024.0).ToString(CultureInfo.InvariantCulture) + "K"
        : (Math.Ceiling(bytes / 104857.6) / 10).ToString("0.0", CultureInfo.InvariantCulture) + "M";

    /// <summary>A time as ls -l shows it: the hour within the last half year, the year otherwise.</summary>
    private string Stamp(DateTime at) => at > machine.Now.AddDays(-182) && at <= machine.Now.AddMinutes(1)
        ? at.ToString("MMM", CultureInfo.InvariantCulture) + $" {at.Day,2} " + at.ToString("HH:mm", CultureInfo.InvariantCulture)
        : at.ToString("MMM", CultureInfo.InvariantCulture) + $" {at.Day,2}  " + at.ToString("yyyy", CultureInfo.InvariantCulture);

    /// <summary>Names in columns, filled downwards, as ls lays them out for a terminal of the given width.</summary>
    private static string Columns(List<string> names, int width)
    {
        for (var columns = names.Count; columns > 1; columns--)
        {
            var rows = (names.Count + columns - 1) / columns;
            if ((names.Count + rows - 1) / rows != columns) continue;
            var widths = Enumerable.Range(0, columns).Select(c => names.Skip(c * rows).Take(rows).Max(n => n.Length) + 2).ToList();
            if (widths.Sum() - 2 > width) continue;
            var text = new StringBuilder();
            for (var r = 0; r < rows; r++)
            {
                var line = new StringBuilder();
                for (var c = 0; c < columns && c * rows + r < names.Count; c++)
                {
                    var name = names[c * rows + r];
                    line.Append(c + 1 < columns && (c + 1) * rows + r < names.Count ? name.PadRight(widths[c]) : name);
                }
                text.Append(line).Append('\n');
            }
            return text.ToString();
        }
        return Join(names);
    }

    private int LinkCount(string path, SimFile file) => file.IsDirectory
        ? 2 + Children(path).Count(c => machine.Files[c] is { IsDirectory: true, Link: null })
        : machine.Files.Values.Count(f => ReferenceEquals(f, file));

    // How this ls writes the times, when it was asked for something else than usual.
    private string? _lsTime;
    // Whether this ls puts quotes around names that need them.
    private bool _lsQuotes;

    /// <summary>ls of any number of names: the files first, then each folder under its own heading, as GNU ls does.</summary>
    private Result ListAll(List<string> operands, List<string> flags, string user)
    {
        // --full-time is -l with the whole time, and --time-style=+FORMAT writes it as date would.
        var style = flags.LastOrDefault(f => f.StartsWith("--time-style=", StringComparison.Ordinal))?[13..] ?? (flags.Contains("--full-time") ? "full-iso" : "locale");
        if (flags.Contains("--full-time")) flags = [.. flags, "-l"];
        _lsTime = style switch { "full-iso" => "%F %T.%N %z", "long-iso" => "%F %R", "iso" => "%m-%d %R", ['+', ..] => style[1..], _ => null };
        if (_lsTime is null && style != "locale")
            return new Result("", 2, $"ls: invalid argument ‘{style}’ for ‘time style’\nValid arguments are:\n  - [posix-]full-iso\n  - [posix-]long-iso\n  - [posix-]iso\n  - [posix-]locale\n"
                + "  - +FORMAT (e.g., +%H:%M) for a 'date'-style format\nTry 'ls --help' for more information.\n");
        bool Has(char c) => flags.Any(f => !f.StartsWith("--", StringComparison.Ordinal) && f.Contains(c))
            || (c == 'a' && flags.Contains("--all")) || (c == 'A' && flags.Contains("--almost-all"))
            || (c == 'd' && flags.Contains("--directory")) || (c == 'h' && flags.Contains("--human-readable"));
        _lsQuotes = _toTerminal && !Has('N') && !flags.Contains("--literal") && !flags.Contains("--quoting-style=literal");
        var self = Has('d');
        var recurse = Has('R') || flags.Contains("--recursive");
        List<string> names = operands.Count == 0 ? ["."] : machine.IsRhcsa && !flags.Any(f => f.Contains('U')) ? [.. operands.Order(SimNameOrder.Instance)] : operands;
        var errors = new StringBuilder();
        var code = 0;
        var files = new List<(string Name, string Path)>();
        var folders = new List<(string Name, string Path)>();
        foreach (var name in names)
        {
            var path = Full(name);
            if (name.Length == 0 || !machine.Files.ContainsKey(path) || !Reachable(path, user))
            {
                errors.Append($"ls: cannot access '{name}': {(name.Length > 0 && machine.Files.ContainsKey(path) ? "Permission denied" : "No such file or directory")}\n");
                code = 2;
                continue;
            }
            // A link to a folder is listed as the folder, unless -l asks about the link itself.
            var followed = Follow(path);
            // "link/" is the folder behind the link, also for ls -ld, and -L asks about what is behind any link.
            var behindLink = name.EndsWith('/') || Has('L') || flags.Contains("--dereference");
            if (behindLink && WhyNotBehind(name, followed) is { } why)
            {
                errors.Append($"ls: cannot access '{name}': {why}\n");
                code = 2;
                continue;
            }
            if (behindLink) path = followed;
            if (!self && machine.Files.TryGetValue(followed, out var real) && real.IsDirectory && (machine.Files[path].Link is null || !Has('l')))
                folders.Add((name, followed));
            else files.Add((name, path));
        }
        var text = new StringBuilder();
        if (files.Count > 0) text.Append(Describe(Ordered(files, Has), Has, total: false));
        var waiting = new Stack<(string Name, string Path)>(Ordered(folders, Has).AsEnumerable().Reverse());
        while (waiting.TryPop(out var folder))
        {
            var (name, path) = folder;
            if (!machine.Allows(machine.Files[path], user, 4))
            {
                errors.Append($"ls: cannot open directory '{name}': Permission denied\n");
                code = 2;
                continue;
            }
            if (text.Length > 0) text.Append('\n');
            if (names.Count > 1 || recurse) text.Append(_lsQuotes ? QuotedName(name) : name).Append(":\n");
            var entries = Children(path).Select(c => (Name: c[(c.LastIndexOf('/') + 1)..], Path: c)).ToList();
            if (Has('a')) entries.InsertRange(0, [(".", path), ("..", Parent(path))]);
            else if (!Has('A')) entries.RemoveAll(e => e.Name.StartsWith('.'));
            entries = Ordered(entries, Has);
            text.Append(Describe(entries, Has, total: true));
            if (!recurse) continue;
            // Depth first, in the order just listed; links are not followed.
            foreach (var (child, at) in Enumerable.Reverse(entries))
                if (child is not ("." or "..") && machine.Files[at] is { IsDirectory: true, Link: null })
                    waiting.Push((name.TrimEnd('/') + "/" + child, at));
        }
        // What ls cannot find, it says before it lists what it can.
        return new Result(text.ToString(), code, errors.ToString()) { Mixed = errors.Length > 0 ? errors.ToString() + text : null };
    }

    /// <summary>Why a link cannot be followed to the end, or why a name with "/" behind it is no folder. Null when all is well.</summary>
    private string? WhyNotBehind(string name, string followed) =>
        !machine.Files.TryGetValue(followed, out var there) || there.Link is not null ? "No such file or directory"
        : name.EndsWith('/') && !there.IsDirectory ? "Not a directory" : null;

    /// <summary>The order ls -t, -S and -r ask for; names are already in order.</summary>
    private List<(string Name, string Path)> Ordered(List<(string Name, string Path)> entries, Func<char, bool> has)
    {
        var sorted = has('S') ? entries.OrderByDescending(e => LengthOf(e.Path, machine.Files[e.Path])).ThenBy(e => e.Name, StringComparer.Ordinal).ToList()
            : has('t') ? entries.OrderByDescending(e => machine.Files[e.Path].Modified).ThenBy(e => e.Name, StringComparer.Ordinal).ToList()
            : entries.ToList();
        if (has('r')) sorted.Reverse();
        return sorted;
    }

    private string Describe(List<(string Name, string Path)> entries, Func<char, bool> has, bool total)
    {
        // On a terminal ls fills columns down the screen, as wide as it is; into a pipe or a file it writes one name a line.
        // -F marks what each name is: a folder, a link or a program.
        // ls -i, which only the practice server has so far, puts the inode number first.
        string Number((string Name, string Path) e) => has('i') && machine.IsRhcsa ? $"{machine.InodeOf(machine.Files[e.Path])} " : "";
        // Where one name is quoted, the others get a space in front, so that the columns of names line up.
        var column = !has('1') || has('l');
        var anyQuoted = _lsQuotes && entries.Any(e => QuotedName(e.Name) != e.Name);
        string Written(string name) => !_lsQuotes ? name : QuotedName(name) is var quoted && quoted == name && anyQuoted && column ? " " + name : quoted;
        string Marked((string Name, string Path) e) => !has('F') ? Written(e.Name) : Written(e.Name) + (machine.Files[e.Path] is { Link: not null } ? "@"
            : machine.Files[e.Path].IsDirectory ? "/" : (machine.Files[e.Path].Mode & 0b001_001_001) != 0 ? "*" : "");
        // -Z puts the SELinux context before each name.
        var labels = has('Z') && machine.IsRhcsa;
        if (!has('l') && !(has('n') && machine.IsRhcsa))
        {
            var contexts = labels ? entries.Select(e => machine.ContextOf(e.Path).Length).DefaultIfEmpty(0).Max() : 0;
            var shownNames = entries.Select(e => Number(e) + (labels ? $"{machine.ContextOf(e.Path).PadLeft(contexts)} " : "") + Marked(e)).ToList();
            return shownNames.Count == 0 ? "" : has('1') || !_toTerminal ? Join(shownNames) : Columns(shownNames, ScreenColumns);
        }
        var text = new StringBuilder();
        var rows = entries.Select(e => (e.Name, e.Path, File: machine.Files[e.Path])).ToList();
        if (total)
            text.Append($"total {rows.Sum(r => BlocksOf(r.Path, r.File))}\n");
        var sizes = rows.Select(r => LengthOf(r.Path, r.File)).Select(bytes => has('h') ? Human(bytes) : bytes.ToString(CultureInfo.InvariantCulture)).ToList();
        var width = sizes.Select(s => s.Length).DefaultIfEmpty(1).Max();
        Func<DateTime, string> time = _lsTime is null ? Stamp : at => TimeText(_lsTime, new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Unspecified), machine.LocalZone.GetUtcOffset(DateTime.SpecifyKind(at, DateTimeKind.Unspecified))), false);
        // -n shows the numbers of the owner and the group.
        string Who(string name) => has('n') && machine.IsRhcsa ? Id(name).ToString(CultureInfo.InvariantCulture) : name;
        var owners = rows.Select(r => Who(r.File.Owner).Length).DefaultIfEmpty(1).Max();
        var groups = rows.Select(r => Who(r.File.Group).Length).DefaultIfEmpty(1).Max();
        var labelWidth = labels ? rows.Select(r => machine.ContextOf(r.Path).Length).DefaultIfEmpty(0).Max() : 0;
        var links = rows.Select(r => $"{LinkCount(r.Path, r.File)}".Length).DefaultIfEmpty(1).Max();
        foreach (var ((name, path, file), size) in rows.Zip(sizes))
        {
            var shown = path == SimMachine.CollectorOutput ? $"{Written(name)} -> {Collector.Log} (deleted)"
                : file.Link is { } link ? $"{Written(name)} -> {(_lsQuotes ? QuotedName(link) : link)}" : Written(name);
            text.Append(Number((name, path))).Append($"{Symbolic(file)}{(file.Acl is not null || file.DefaultAcl is not null ? "+" : machine.IsRhcsa ? "." : "")} {LinkCount(path, file).ToString(CultureInfo.InvariantCulture).PadLeft(links)} {Who(file.Owner).PadRight(owners)} {Who(file.Group).PadRight(groups)} {(labels ? machine.ContextOf(path).PadRight(labelWidth) + " " : "")}{size.PadLeft(width)} {time(file.Modified)} {shown}\n");
        }
        return text.ToString();
    }
}
