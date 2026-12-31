using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>chmod, chown and chgrp, and permissions written as letters.</summary>
public sealed partial class SimCommands
{
    private const int SetUserId = 0b100_000_000_000, Sticky = 0b001_000_000_000;

    private static string Symbolic(SimFile file)
    {
        var text = new StringBuilder(file.Link is not null ? "l" : file.IsDirectory ? "d" : "-");
        for (var bit = 8; bit >= 0; bit--) text.Append((file.Mode & (1 << bit)) != 0 ? "rwx"[(8 - bit) % 3] : '-');
        // The three special bits take the place of an x: small when the x is there too, capital when it is not.
        if ((file.Mode & SetUserId) != 0) text[3] = (file.Mode & 0b001_000_000) != 0 ? 's' : 'S';
        if ((file.Mode & SimMachine.SetGroupId) != 0) text[6] = (file.Mode & 0b000_001_000) != 0 ? 's' : 'S';
        if ((file.Mode & Sticky) != 0) text[9] = (file.Mode & 1) != 0 ? 't' : 'T';
        return text.ToString();
    }

    /// <summary>The named files, and with -R everything inside the folders among them.</summary>
    private IEnumerable<(string Name, SimFile? File)> Targets(IEnumerable<string> names, bool recursive)
    {
        foreach (var name in names)
        {
            var path = Full(name);
            var file = machine.Files.GetValueOrDefault(path);
            yield return (name, file);
            if (!recursive || file is not { IsDirectory: true }) continue;
            var below = path.TrimEnd('/') + "/";
            foreach (var key in machine.Files.Keys.Where(k => k.StartsWith(below, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
                yield return (key, machine.Files[key]);
        }
    }

    private Result Chmod(List<string> args, string user)
    {
        // A mode such as -x starts with a dash too, so only the real options are taken out.
        var recursive = args.Exists(a => a is "-R" or "--recursive" or "-Rv" or "-vR");
        args.RemoveAll(a => a is "-R" or "--recursive");
        var verbose = args.RemoveAll(a => a is "-v" or "--verbose" or "-Rv" or "-vR") > 0;
        args.RemoveAll(a => a is "-f");
        if (args.Count < 2) return Missing("chmod", args.Count == 0 ? "missing operand" : $"missing operand after ‘{args[0]}’");
        var spec = args[0];
        var said = new StringBuilder();
        void Change(string name, SimFile file, int mode)
        {
            var before = Described(file);
            file.Mode = mode;
            var after = Described(file);
            if (verbose) said.Append(before == after ? $"mode of '{name}' retained as {after}\n" : $"mode of '{name}' changed from {before} to {after}\n");
        }
        static string Described(SimFile file) => $"{Convert.ToString(file.Mode, 8).PadLeft(4, '0')} ({Symbolic(file)[1..]})";
        // As GNU chmod does, one name that fails does not stop the others.
        var errors = new StringBuilder();
        foreach (var (name, file) in Targets(args.Skip(1), recursive))
        {
            if (file is null) { errors.Append($"chmod: cannot access '{name}': No such file or directory\n"); continue; }
            if ((user != "root" && file.Owner != user) || file.Attributes.Contains('i') || file.Attributes.Contains('a')) { errors.Append($"chmod: changing permissions of '{name}': Operation not permitted\n"); continue; }
            if (OctalMode().IsMatch(spec))
            {
                // As GNU chmod does, a directory keeps its set-user-ID and set-group-ID bits unless a fifth digit clears them.
                var kept = file.IsDirectory && spec.Length < 5 ? file.Mode & 0b110_000_000_000 : 0;
                Change(name, file, (SimMachine.Octal(spec) & 0xFFF) | kept);
                continue;
            }
            var mode = file.Mode;
            foreach (var clause in spec.Split(','))
            {
                var match = SymbolicMode().Match(clause);
                if (!match.Success) return Fail($"chmod: invalid mode: ‘{spec}’\nTry 'chmod --help' for more information.");
                var who = match.Groups[1].Value is "" or "a" ? "ugo" : match.Groups[1].Value;
                // X is execute for folders, and for files that someone may already run.
                var runs = file.IsDirectory || (mode & 0b001_001_001) != 0;
                var bits = match.Groups[3].Value.Sum(c => c == 'r' ? 4 : c == 'w' ? 2 : c == 'x' || (c == 'X' && runs) ? 1 : 0);
                var change = match.Groups[2].Value;
                // "s" is set-user-ID for u and set-group-ID for g; "t" is the sticky bit, which goes with others.
                foreach (var (to, letter, bit) in new[] { ('u', 's', SetUserId), ('g', 's', SimMachine.SetGroupId), ('o', 't', Sticky) })
                {
                    if (!who.Contains(to)) continue;
                    var named = match.Groups[3].Value.Contains(letter);
                    if (named && change != "-") mode |= bit;
                    else if ((named && change == "-") || change == "=") mode &= ~bit;
                }
                foreach (var w in who)
                {
                    var shift = w == 'u' ? 6 : w == 'g' ? 3 : 0;
                    mode = match.Groups[2].Value switch
                    {
                        "+" => mode | (bits << shift),
                        "-" => mode & ~(bits << shift),
                        _ => (mode & ~(7 << shift)) | (bits << shift),
                    };
                }
            }
            Change(name, file, mode);
        }
        return new Result(said.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result Chown(string command, List<string> operands, string user, bool recursive, bool verbose, bool changes)
    {
        if (operands.Count < 2) return Missing(command, operands.Count == 0 ? "missing operand" : $"missing operand after '{operands[0]}'");
        var spec = operands[0].Split(':', 2);
        var owner = command == "chown" ? spec[0] : "";
        var group = command == "chgrp" ? operands[0] : spec.Length > 1 ? spec[1] : "";
        // "chown name:" gives the file that account's own group too.
        if (command == "chown" && spec.Length > 1 && group == "") group = machine.IsRhcsa ? machine.PrimaryGroupOf(owner) : owner;
        // A number is taken as it is, and stands for the account that has it.
        if (machine.IsRhcsa && int.TryParse(owner, out var uid)) owner = machine.RhcsaUsers().FirstOrDefault(u => u.Uid == uid)?.Name ?? owner;
        else if (owner != "" && !machine.UserExists(owner)) return Fail($"{command}: invalid user: ‘{operands[0]}’");
        if (machine.IsRhcsa && int.TryParse(group, out var gid)) group = machine.RhcsaGroups().FirstOrDefault(g => g.Gid == gid)?.Name ?? group;
        else if (group != "" && !machine.GroupExists(group)) return Fail($"{command}: invalid group: ‘{operands[0]}’");
        var said = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var (name, file) in Targets(operands.Skip(1), recursive))
        {
            if (file is null) { errors.Append($"{command}: cannot access '{name}': No such file or directory\n"); continue; }
            // Only root gives a file away. Its owner may hand it to another of their own groups.
            var allowed = user == "root" || (file.Owner == user && (owner == "" || owner == user)
                && (group == "" || group == file.Group || machine.GroupsOf(user).Contains(group)));
            if (!allowed || file.Attributes.Contains('i') || file.Attributes.Contains('a'))
            {
                errors.Append($"{command}: changing {(command == "chgrp" ? "group" : "ownership")} of '{name}': Operation not permitted\n");
                continue;
            }
            // Only what was asked for is named: "chown bram" says nothing about the group.
            string Named() => owner == "" ? file.Group : group == "" ? file.Owner : $"{file.Owner}:{file.Group}";
            var before = Named();
            if (owner != "") file.Owner = owner;
            if (group != "") file.Group = group;
            DropSetIds(file);
            var what = owner == "" ? "group" : "ownership";
            if (before != Named() && (verbose || changes)) said.Append($"changed {what} of '{name}' from {before} to {Named()}\n");
            else if (verbose) said.Append($"{what} of '{name}' retained as {before}\n");
        }
        return new Result(said.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    /// <summary>The permission bits "u+s", "o+w" or "go=r" name, or null when it is not written that way.</summary>
    private static int? SymbolicBits(string mode)
    {
        var total = 0;
        foreach (var clause in mode.Split(','))
        {
            var match = SymbolicMode().Match(clause);
            if (!match.Success || match.Groups[2].Value == "-") return null;
            var who = match.Groups[1].Value is "" or "a" ? "ugo" : match.Groups[1].Value;
            foreach (var what in match.Groups[3].Value)
                foreach (var whose in who)
                    total |= (what, whose) switch
                    {
                        ('s', 'u') => 0x800, ('s', 'g') => 0x400, ('t', _) => 0x200, ('s', _) => 0,
                        _ => (what == 'r' ? 4 : what == 'w' ? 2 : what == 'x' ? 1 : 0) << (whose == 'u' ? 6 : whose == 'g' ? 3 : 0),
                    };
        }
        return total;
    }

    [GeneratedRegex(@"\A[0-7]{3,5}\z")] private static partial Regex OctalMode();
    [GeneratedRegex(@"\A([ugo]*|a)([+\-=])([rwxXst]*)\z")] private static partial Regex SymbolicMode();
}
