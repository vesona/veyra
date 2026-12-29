using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>mv, ln, readlink, rmdir, basename and dirname, and what -v says about rm, mkdir, cp and mv.</summary>
public sealed partial class SimCommands
{
    private static string LastPart(string path) => path.TrimEnd('/')[(path.TrimEnd('/').LastIndexOf('/') + 1)..];

    private Result MakeLink(List<string> args, string user)
    {
        var symbolic = false;
        var force = false;
        var operands = new List<string>();
        foreach (var a in args)
        {
            if (a is "--symbolic") symbolic = true;
            else if (a is "--force") force = true;
            else if (a.Length > 1 && a[0] == '-')
            {
                symbolic |= a.Contains('s');
                force |= a.Contains('f');
            }
            else operands.Add(a);
        }
        if (operands.Count == 0) return Missing("ln", "missing file operand");
        if (operands.Count > 2) return Fail("ln: the simulated server makes one link at a time: ln [-s] TARGET LINK_NAME");
        var target = operands[0];
        var name = operands.Count == 2 ? operands[1] : LastPart(target);
        var path = Full(name);
        if (machine.Files.TryGetValue(Follow(path), out var into) && into.IsDirectory)
        {
            path = Follow(path).TrimEnd('/') + "/" + LastPart(target);
            name = (operands.Count == 2 ? name.TrimEnd('/') + "/" : "") + LastPart(target);
        }
        var kind = symbolic ? "symbolic link" : "hard link";
        if (!symbolic)
        {
            if (!machine.Files.TryGetValue(Follow(Full(target)), out var source)) return Fail($"ln: failed to access '{target}': No such file or directory");
            if (source.IsDirectory) return Fail($"ln: {target}: hard link not allowed for directory");
        }
        if (machine.Files.TryGetValue(path, out var there))
        {
            if (!force) return Fail($"ln: failed to create {kind} '{name}': File exists");
            if (there.IsDirectory) return Fail($"ln: cannot overwrite directory '{name}'");
        }
        if (!machine.Files.TryGetValue(Parent(path), out var dir) || !dir.IsDirectory) return Fail($"ln: failed to create {kind} '{name}': No such file or directory");
        if (!Reachable(path, user) || !machine.Allows(dir, user, 2)) return Fail($"ln: failed to create {kind} '{name}': Permission denied");
        if (!symbolic && Mount(Follow(Full(target))) != Mount(path)) return Fail($"ln: failed to create hard link '{name}' => '{target}': Invalid cross-device link");
        // A hard link is the same file under a second name, so a change through one shows through the other.
        machine.Files[path] = symbolic
            ? new SimFile { Link = target, Owner = user, Group = user, Mode = SimMachine.Octal("777"), Modified = machine.Now }
            : machine.Files[Follow(Full(target))];
        return new Result("");
    }

    private Result ReadLink(List<string> args)
    {
        var canonical = args.Any(a => a is "-f" or "-e" or "-m" or "--canonicalize");
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (names.Count == 0) return Missing("readlink", "missing operand");
        var output = new StringBuilder();
        var code = 0;
        foreach (var name in names)
        {
            var path = Full(name);
            // -f needs every folder on the way to exist, -e the name too, -m nothing.
            var target = Follow(path);
            if (machine.IsRhcsa && target.StartsWith("/dev/", StringComparison.Ordinal)) target = machine.ReadDisks().KernelPath(target);
            if (canonical && (args.Contains("-m") || (args.Contains("-e") ? machine.Files.ContainsKey(target)
                : machine.Files.TryGetValue(Parent(target), out var above) && above.IsDirectory))) output.Append(target).Append('\n');
            else if (canonical) code = 1;
            else if (machine.Files.TryGetValue(path, out var file) && file.Link is { } link) output.Append(link).Append('\n');
            else code = 1;
        }
        return new Result(output.ToString(), code);
    }

    /// <summary>Whether cp or mv may write over what is there: always, never (-n), or only on a yes (-i).</summary>
    private enum Replace { Yes, No, Ask }

    private sealed record Replacing(Replace Rule, bool Answered, bool OnlyNewer = false);

    // The last of -f, -i and -n counts.
    private static Replacing MayReplace(List<string> flags, string stdin)
    {
        var rule = Replace.Yes;
        foreach (var flag in flags)
            if (flag == "--no-clobber") rule = Replace.No;
            else if (flag == "--interactive") rule = Replace.Ask;
            else if (flag == "--force") rule = Replace.Yes;
            else if (!flag.StartsWith("--", StringComparison.Ordinal))
                foreach (var letter in flag[1..])
                    rule = letter switch { 'n' => Replace.No, 'i' => Replace.Ask, 'f' => Replace.Yes, _ => rule };
        var newer = flags.Any(f => f == "--update" || !f.StartsWith("--", StringComparison.Ordinal) && f.Contains('u'));
        return new(rule, stdin.TrimStart().StartsWith('y') || stdin.TrimStart().StartsWith('Y'), newer);
    }

    /// <summary>Operands that -n or -i left alone in this command, so -v does not claim them.</summary>
    private readonly HashSet<string> _spared = new(StringComparer.Ordinal);

    /// <summary>True when what is at the target is to be kept. The error says so where real tools would have asked.</summary>
    private bool Keeps(Replacing how, string command, string name, string shown, out string? why)
    {
        why = null;
        if (how.Rule == Replace.Yes || (how.Rule == Replace.Ask && how.Answered)) return false;
        _spared.Add(name);
        // Nothing here can wait for an answer, so -i without one keeps the file.
        if (how.Rule == Replace.Ask) why = $"{command}: overwrite '{shown}'? Not answered, so it was kept.";
        return true;
    }

    private Result Move(List<string> operands, string user, Replacing how)
    {
        if (operands.Count == 0) return Missing("mv", "missing file operand");
        if (operands.Count == 1) return Missing("mv", $"missing destination file operand after '{operands[0]}'");
        var destination = operands[^1];
        var into = machine.Files.TryGetValue(Follow(Full(destination)), out var last) && last.IsDirectory;
        if (operands.Count > 2 && !into)
            return Fail($"mv: target '{destination}': {(machine.Files.ContainsKey(Full(destination)) ? "Not a directory" : "No such file or directory")}");
        var errors = new StringBuilder();
        foreach (var name in operands.Take(operands.Count - 1))
        {
            var from = Full(name);
            var to = into ? Follow(Full(destination)).TrimEnd('/') + "/" + LastPart(from) : Full(destination);
            var shown = into ? destination.TrimEnd('/') + "/" + LastPart(from) : destination;
            if (MoveOne(name, from, shown, to, user, how) is { } why) errors.Append(why + "\n");
        }
        return new Result("", errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private string? MoveOne(string name, string from, string destination, string to, string user, Replacing how)
    {
        if (!machine.Files.TryGetValue(from, out var file)) return $"mv: cannot stat '{name}': No such file or directory";
        if (from == to || (machine.Files.TryGetValue(to, out var same) && ReferenceEquals(same, file))) return $"mv: '{name}' and '{destination}' are the same file";
        if (from == "/" || to.StartsWith(from + "/", StringComparison.Ordinal)) return $"mv: cannot move '{name}' to a subdirectory of itself, '{destination}'";
        if (!machine.Files.TryGetValue(Parent(to), out var above)) return $"mv: cannot move '{name}' to '{destination}': No such file or directory";
        if (!above.IsDirectory) return $"mv: cannot stat '{destination}': Not a directory";
        if (!Reachable(from, user) || !Reachable(to, user) || !machine.Allows(machine.Files[Parent(from)], user, 2) || !machine.Allows(above, user, 2))
            return $"mv: cannot move '{name}' to '{destination}': Permission denied";
        if (Stuck(from, user) || (machine.Files.ContainsKey(to) && Stuck(to, user))) return $"mv: cannot move '{name}' to '{destination}': Operation not permitted";
        if (machine.Files.TryGetValue(to, out var there))
        {
            if (there.IsDirectory && !file.IsDirectory) return $"mv: cannot overwrite directory '{destination}' with non-directory";
            if (!there.IsDirectory && file.IsDirectory) return $"mv: cannot overwrite non-directory '{destination}' with directory '{name}'";
            if (there.IsDirectory && Children(to).Any()) return $"mv: cannot move '{name}' to '{destination}': Directory not empty";
            // -u leaves a file that is as new as the one coming.
            if (how.OnlyNewer && !there.IsDirectory && there.Modified >= file.Modified) { _spared.Add(name); return null; }
            if (Keeps(how, "mv", name, destination, out var kept)) return kept;
            KeepBackup(to, destination);
        }
        // Across filesystems mv copies, so a full one refuses the move.
        if (Mount(from) != Mount(to) && machine.NoRoom(to, true)) return $"mv: error writing '{destination}': No space left on device";
        // A moved file keeps the label it had.
        if (machine.IsRhcsa) machine.KeepLabels(from);
        // A folder takes what is in it along.
        foreach (var path in machine.Files.Keys.Where(k => k == from || k.StartsWith(from + "/", StringComparison.Ordinal)).ToList())
        {
            var moved = machine.Files[path];
            machine.Files.Remove(path);
            machine.Files[to + path[from.Length..]] = moved;
        }
        return null;
    }

    private void KeepCopiedLabels(List<string> operands)
    {
        var to = Follow(Full(operands[^1]));
        var into = machine.Files.TryGetValue(to, out var target) && target.IsDirectory;
        foreach (var name in operands.Take(operands.Count - 1))
        {
            var from = Full(name);
            machine.CopyLabels(from, into && machine.Files.ContainsKey(to + "/" + LastPart(from)) ? to + "/" + LastPart(from) : to);
        }
    }

    /// <summary>The folder a path's filesystem is mounted on.</summary>
    private string Mount(string path) => new[]
        {
            machine.Files.ContainsKey(Collector.Script) ? Collector.Folder : null,
            machine.Files.ContainsKey(Sessions.Script) ? Sessions.Folder : null,
            HasSmallDisk ? BackupJob.Destination : null,
        }
        .OfType<string>()
        .FirstOrDefault(m => path == m || path.StartsWith(m + "/", StringComparison.Ordinal)) ?? "/";

    private Result RemoveFolder(List<string> args, string user)
    {
        var parents = args.Remove("-p") | args.Remove("--parents");
        if (args.Count == 0) return Missing("rmdir", "missing operand");
        var errors = new StringBuilder();
        foreach (var name in args)
        {
            var shown = name;
            for (var at = Full(name); ;)
            {
                string? why = !machine.Files.TryGetValue(at, out var dir) ? "No such file or directory"
                    : !dir.IsDirectory || dir.Link is not null ? "Not a directory"
                    : Children(at).Any() ? "Directory not empty"
                    : !Reachable(at, user) || !machine.Allows(machine.Files[Parent(at)], user, 2) ? "Permission denied"
                    : at == "/" || Mount(at) == at ? "Device or resource busy" : null;
                if (why is not null) { errors.Append($"rmdir: failed to remove '{shown}': {why}\n"); break; }
                machine.Files.Remove(at);
                // -p removes each folder named in the path, as far as the path goes.
                if (!parents || !shown.TrimEnd('/').Contains('/')) break;
                shown = shown.TrimEnd('/')[..shown.TrimEnd('/').LastIndexOf('/')];
                if (shown.Length == 0) break;
                at = Full(shown);
            }
        }
        return new Result("", errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result Page(string command, List<string> operands, string user)
    {
        var result = ReadAll(operands, user, command);
        // less names the file without saying which program it is.
        return command == "less" ? result with { Error = result.Error.Replace("less: ", "", StringComparison.Ordinal) } : result;
    }

    private static Result BaseName(List<string> args)
    {
        string? suffix = null;
        var many = false;
        var operands = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-a" or "--multiple") many = true;
            else if (args[i] == "-s" && i + 1 < args.Count) (suffix, many) = (args[++i], true);
            else if (args[i].StartsWith("--suffix=", StringComparison.Ordinal)) (suffix, many) = (args[i][9..], true);
            else operands.Add(args[i]);
        }
        if (operands.Count == 0) return Missing("basename", "missing operand");
        if (!many && operands.Count > 2) return Missing("basename", $"extra operand ‘{operands[2]}’");
        if (!many && operands.Count == 2) (suffix, operands) = (operands[1], [operands[0]]);
        return new Result(Join(operands.Select(o =>
        {
            var path = o.TrimEnd('/');
            var name = path.Length == 0 ? (o.Length == 0 ? "" : "/") : path[(path.LastIndexOf('/') + 1)..];
            return suffix is { Length: > 0 } && name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
        })));
    }

    private static Result DirName(List<string> operands)
    {
        if (operands.Count == 0) return Missing("dirname", "missing operand");
        return new Result(Join(operands.Select(o =>
        {
            var path = o.TrimEnd('/');
            if (path.Length == 0) return o.StartsWith('/') ? "/" : ".";
            var slash = path.LastIndexOf('/');
            return slash < 0 ? "." : path[..slash].TrimEnd('/') is { Length: > 0 } parent ? parent : "/";
        })));
    }

    /// <summary>With -v, rm, mkdir, cp and mv say what they did.</summary>
    private Result Told(string command, List<string> flags, List<string> operands, Func<Result> act)
    {
        var verbose = flags.Any(f => f == "--verbose" || (!f.StartsWith("--", StringComparison.Ordinal) && f.Contains('v')));
        if (!verbose) return act();
        // What is there now is what a folder removal or creation is told against.
        _spared.Clear();
        var before = machine.Files.ToDictionary(f => f.Key, f => f.Value.IsDirectory, StringComparer.Ordinal);
        var targets = operands.Count > 1 ? operands[^1] : "";
        var into = targets.Length > 0 && machine.Files.TryGetValue(Full(targets), out var there) && there.IsDirectory;
        var result = act();
        var lines = new StringBuilder();
        string Named(string path, string given) => given.StartsWith('/') ? path : given.TrimEnd('/') + path[Full(given).Length..];
        if (command is "rm")
            foreach (var given in operands)
                foreach (var path in before.Keys.Where(p => p == Full(given) || p.StartsWith(Full(given) + "/", StringComparison.Ordinal))
                    .Where(p => !machine.Files.ContainsKey(p)).OrderDescending(StringComparer.Ordinal))
                    lines.Append(before[path] ? "removed directory " : "removed ").Append('\'').Append(Named(path, given)).Append("'\n");
        else if (command is "mkdir")
            foreach (var path in machine.Files.Keys.Where(p => !before.ContainsKey(p)).Order(StringComparer.Ordinal))
                lines.Append("mkdir: created directory '").Append(operands.Select(o => (Given: o, Full: Full(o))).Where(o => o.Full == path || o.Full.StartsWith(path + "/", StringComparison.Ordinal))
                    .Select(o => o.Given[..Math.Max(0, o.Given.Length - (o.Full.Length - path.Length))]).FirstOrDefault() ?? path).Append("'\n");
        else if (result.Code == 0)
            foreach (var source in operands.SkipLast(1).Where(o => !_spared.Contains(o)))
            {
                var shown = into ? targets.TrimEnd('/') + "/" + LastPart(source) : targets;
                lines.Append(command == "mv" ? "renamed '" : "'").Append(source).Append("' -> '").Append(shown).Append('\'').Append(BackupNote(shown)).Append('\n');
            }
        return result with { Output = lines + result.Output };
    }
}
