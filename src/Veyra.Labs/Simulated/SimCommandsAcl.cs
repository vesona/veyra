using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>getfacl and setfacl, printing what acl 2.3 prints.</summary>
public sealed partial class SimCommands
{
    private const string SetfaclUsage = "Usage: setfacl [-bkndRLP] { -m|-M|-x|-X ... } file ...\nTry `setfacl --help' for more information.";

    private sealed record AclEntry(bool Default, char Kind, string Name, string? Perms);

    private Result Setfacl(List<string> args, string user)
    {
        bool recursive = false, removeAll = false, removeDefault = false, asDefault = false;
        var set = new List<AclEntry>();
        var remove = new List<AclEntry>();
        var names = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] != '-') { names.Add(a); continue; }
            var letters = a switch
            {
                "--modify" => "m", "--remove" => "x", "--remove-all" => "b", "--remove-default" => "k",
                "--default" => "d", "--recursive" => "R", _ => a[1..],
            };
            for (var j = 0; j < letters.Length; j++)
            {
                var letter = letters[j];
                if (letter == 'R') recursive = true;
                else if (letter == 'b') removeAll = true;
                else if (letter == 'k') removeDefault = true;
                else if (letter == 'd') asDefault = true;
                else if (letter is 'm' or 'x')
                {
                    var spec = j + 1 < letters.Length ? letters[(j + 1)..] : i + 1 < args.Count ? args[++i] : null;
                    if (spec is null) return Fail($"setfacl: option requires an argument -- '{letter}'\n{SetfaclUsage}", 2);
                    if (ReadEntries(spec, letter, letter == 'm' ? set : remove) is { } wrong) return Fail($"setfacl: Option -{letter}{wrong}", 2);
                    break;
                }
                else return Fail($"setfacl: the simulated server does not have -{letter}\n{SetfaclUsage}", 2);
            }
        }
        if (names.Count == 0 || (set.Count == 0 && remove.Count == 0 && !removeAll && !removeDefault)) return Fail(SetfaclUsage, 2);
        if (asDefault)
        {
            set = [.. set.Select(e => e with { Default = true })];
            remove = [.. remove.Select(e => e with { Default = true })];
        }

        var errors = new StringBuilder();
        foreach (var (name, file) in AclTargets(names, recursive, user))
        {
            if (file is null) { errors.Append($"setfacl: {name}: No such file or directory\n"); continue; }
            if ((user != "root" && file.Owner != user) || file.Attributes.Contains('i') || file.Attributes.Contains('a'))
            {
                errors.Append($"setfacl: {name}: Operation not permitted\n");
                continue;
            }
            // Under -R, default entries are for the folders only.
            var defaults = set.Any(e => e.Default);
            if (defaults && !file.IsDirectory && !recursive) { errors.Append($"setfacl: {name}: Only directories can have default ACLs\n"); continue; }
            if (removeAll)
            {
                if (file.Acl is { } had) file.Mode = (file.Mode & ~0b000_111_000) | ((had.Group & ((file.Mode >> 3) & 7)) << 3);
                file.Acl = null;
                file.DefaultAcl = null;
            }
            if (removeDefault) file.DefaultAcl = null;
            ChangeAccess(file, [.. set.Where(e => !e.Default)], [.. remove.Where(e => !e.Default)]);
            if (file.IsDirectory) ChangeDefault(file, [.. set.Where(e => e.Default)], [.. remove.Where(e => e.Default)]);
        }
        return new Result("", errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    /// <summary>Reads "u:ben:rw,d:g:adm:r". Returns what setfacl says is wrong, or null.</summary>
    private string? ReadEntries(string spec, char option, List<AclEntry> into)
    {
        var at = 0;
        foreach (var entry in spec.Split(','))
        {
            var parts = entry.Split(':');
            var first = parts[0] is "d" or "default" ? 1 : 0;
            string Invalid(int part) => $": Invalid argument near character {at + parts.Take(part).Sum(p => p.Length + 1) + 1}";
            if (parts.Length <= first) return Invalid(0);
            char kind = parts[first] switch { "u" or "user" => 'u', "g" or "group" => 'g', "o" or "other" => 'o', "m" or "mask" => 'm', _ => '?' };
            if (kind == '?') return Invalid(first);
            var rest = parts[(first + 1)..];
            // "o::r" and "o:r" are the same, and so for the mask.
            var named = kind is 'u' or 'g';
            var name = rest.Length > 0 && (named || rest.Length > 1) ? rest[0] : "";
            var perms = rest.Length > 1 ? rest[1] : named || rest.Length == 0 ? null : rest[0];
            if (name.Length > 0)
            {
                if (!named) return Invalid(first + 1);
                if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) name = NameOfId(number, kind) ?? name;
                if (kind == 'u' ? !machine.UserExists(name) : !machine.GroupExists(name)) return Invalid(first + 1);
            }
            if (option == 'm')
            {
                if (perms is null) return " incomplete";
                if (PermBits(perms, false) is null) return Invalid(parts.Length - 1);
            }
            else if (!string.IsNullOrEmpty(perms)) return Invalid(parts.Length - 1);
            into.Add(new AclEntry(first == 1, kind, name, perms));
            at += entry.Length + 1;
        }
        return null;
    }

    private string? NameOfId(int id, char kind) => new[] { "root", "daemon", "www-data", "nobody", SimMachine.Learner }
        .Concat(machine.Groups.Keys).Concat(machine.NamedGroups)
        .FirstOrDefault(n => (kind == 'u' ? machine.UserExists(n) : machine.GroupExists(n)) && Id(n) == id);

    // X is execute for folders, and for files that someone may already run.
    private static int? PermBits(string perms, bool runs)
    {
        if (perms.Length == 1 && perms[0] is >= '0' and <= '7') return perms[0] - '0';
        var bits = 0;
        foreach (var c in perms)
            if (c == 'r') bits |= 4;
            else if (c == 'w') bits |= 2;
            else if (c == 'x' || (c == 'X' && runs)) bits |= 1;
            else if (c is not ('-' or 'X')) return null;
        return bits;
    }

    private static void ChangeAccess(SimFile file, List<AclEntry> set, List<AclEntry> remove)
    {
        if (set.Count == 0 && remove.Count == 0) return;
        var runs = file.IsDirectory || (file.Mode & 0b001_001_001) != 0;
        var acl = file.Acl;
        var shift = (file.Mode >> 3) & 7;
        SimAcl Acl() => acl ??= new SimAcl { Group = shift };
        int? mask = null;
        foreach (var e in remove)
        {
            if (e.Kind == 'u') acl?.Users.Remove(e.Name);
            else if (e.Kind == 'g') acl?.Groups.Remove(e.Name);
        }
        foreach (var e in set)
        {
            var bits = PermBits(e.Perms!, runs)!.Value;
            if (e.Kind == 'm') { Acl(); mask = bits; }
            else if (e.Kind == 'o') file.Mode = (file.Mode & ~7) | bits;
            else if (e.Name.Length > 0) (e.Kind == 'u' ? Acl().Users : Acl().Groups)[e.Name] = bits;
            else if (e.Kind == 'u') file.Mode = (file.Mode & ~0b111_000_000) | (bits << 6);
            else if (acl is not null) acl.Group = bits;
            else file.Mode = (file.Mode & ~0b000_111_000) | (bits << 3);
        }
        file.Acl = acl;
        // A change of the owner's or others' entry alone leaves the mask as it was.
        if (acl is not null && (mask is not null || remove.Count > 0 || set.Any(e => e.Name.Length > 0 || e.Kind == 'g')))
            file.Mode = (file.Mode & ~0b000_111_000) | ((mask ?? acl.Union()) << 3);
    }

    private static void ChangeDefault(SimFile folder, List<AclEntry> set, List<AclEntry> remove)
    {
        if (set.Count == 0 && (remove.Count == 0 || folder.DefaultAcl is null)) return;
        // The first default entry brings the folder's own owner, group and others with it.
        var acl = folder.DefaultAcl ??= new SimAcl
        {
            User = (folder.Mode >> 6) & 7, Group = folder.Acl?.Group ?? (folder.Mode >> 3) & 7, Other = folder.Mode & 7,
        };
        foreach (var e in remove)
        {
            if (e.Kind == 'u') acl.Users.Remove(e.Name);
            else if (e.Kind == 'g') acl.Groups.Remove(e.Name);
        }
        int? mask = null;
        foreach (var e in set)
        {
            var bits = PermBits(e.Perms!, true)!.Value;
            if (e.Kind == 'm') mask = bits;
            else if (e.Kind == 'o') acl.Other = bits;
            else if (e.Name.Length > 0) (e.Kind == 'u' ? acl.Users : acl.Groups)[e.Name] = bits;
            else if (e.Kind == 'u') acl.User = bits;
            else acl.Group = bits;
        }
        if (mask is not null) acl.Mask = mask;
        else if (acl.Mask is not null || acl.Users.Count > 0 || acl.Groups.Count > 0) acl.Mask = acl.Union();
    }

    /// <summary>The named files, and with -R what is inside them, each named from what was typed.</summary>
    private IEnumerable<(string Name, SimFile? File)> AclTargets(IEnumerable<string> names, bool recursive, string user)
    {
        foreach (var name in names)
        {
            var path = Follow(Full(name));
            var file = Reachable(path, user) ? machine.Files.GetValueOrDefault(path) : null;
            yield return (name, file);
            if (!recursive || file is not { IsDirectory: true }) continue;
            var below = path.TrimEnd('/') + "/";
            foreach (var key in machine.Files.Keys.Where(k => k.StartsWith(below, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
                if (machine.Files[key].Link is null) yield return ($"{name.TrimEnd('/')}/{key[below.Length..]}", machine.Files[key]);
        }
    }

    private Result Getfacl(List<string> args, string user)
    {
        bool recursive = false, bare = false, absolute = false;
        var names = new List<string>();
        foreach (var a in args)
        {
            if (a.Length < 2 || a[0] != '-') names.Add(a);
            else if (a == "--recursive") recursive = true;
            else if (a == "--omit-header") bare = true;
            else if (a == "--absolute-names") absolute = true;
            else foreach (var letter in a[1..])
                if (letter == 'R') recursive = true;
                else if (letter == 'c') bare = true;
                else if (letter == 'p') absolute = true;
                else return Fail($"getfacl: the simulated server does not have -{letter}", 2);
        }
        if (names.Count == 0) return Fail("Usage: getfacl [-aceEsRLPtpndvh] file ...", 2);
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var warned = false;
        foreach (var (name, file) in AclTargets(names, recursive, user))
        {
            if (file is null) { errors.Append($"getfacl: {name}: No such file or directory\n"); continue; }
            var shown = name.Length > 1 ? name.TrimEnd('/') : name;
            if (!absolute && shown.StartsWith('/'))
            {
                if (!warned) errors.Append("getfacl: Removing leading '/' from absolute path names\n");
                warned = true;
                shown = shown.TrimStart('/');
            }
            if (!bare)
            {
                output.Append($"# file: {shown}\n# owner: {file.Owner}\n# group: {file.Group}\n");
                var special = file.Mode >> 9;
                if (special != 0) output.Append($"# flags: {((special & 4) != 0 ? 's' : '-')}{((special & 2) != 0 ? 's' : '-')}{((special & 1) != 0 ? 't' : '-')}\n");
            }
            var group = (file.Mode >> 3) & 7;
            var access = file.Acl ?? new SimAcl { Group = group };
            List(output, "", access, (file.Mode >> 6) & 7, file.Mode & 7, file.Acl is null ? null : group);
            if (file.DefaultAcl is { } d) List(output, "default:", d, d.User, d.Other, d.Mask);
            output.Append('\n');
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());

        void List(StringBuilder to, string prefix, SimAcl acl, int owner, int other, int? mask)
        {
            static string Rwx(int bits) => $"{((bits & 4) != 0 ? 'r' : '-')}{((bits & 2) != 0 ? 'w' : '-')}{((bits & 1) != 0 ? 'x' : '-')}";
            void Line(string what, int bits, bool masked)
            {
                to.Append(prefix).Append(what).Append(':').Append(Rwx(bits));
                if (masked && mask is { } m && (bits & ~m) != 0) to.Append("\t#effective:").Append(Rwx(bits & m));
                to.Append('\n');
            }
            Line("user:", owner, false);
            foreach (var (name, bits) in acl.Users.OrderBy(e => Id(e.Key))) Line("user:" + name, bits, true);
            Line("group:", acl.Group, true);
            foreach (var (name, bits) in acl.Groups.OrderBy(e => Id(e.Key))) Line("group:" + name, bits, true);
            if (mask is { } limit) Line("mask:", limit, false);
            Line("other:", other, false);
        }
    }

    /// <summary>
    /// What a folder's default list gives a file or folder made in it, in place of the umask. Of the permissions the
    /// program asked for, only those the list allows are kept.
    /// </summary>
    private static void Inherit(SimFile folder, SimFile made, int asked)
    {
        if (folder.DefaultAcl is not { } d) return;
        var group = (d.Mask ?? d.Group) & (asked >> 3);
        made.Mode = (made.Mode & ~0b111_111_111) | ((d.User & (asked >> 6)) << 6) | ((group & 7) << 3) | (d.Other & asked & 7);
        made.Acl = d.Mask is null ? null : new SimAcl { Group = d.Group, Users = new(d.Users, StringComparer.Ordinal), Groups = new(d.Groups, StringComparer.Ordinal) };
        if (made.IsDirectory) made.DefaultAcl = d.Copy();
    }
}
