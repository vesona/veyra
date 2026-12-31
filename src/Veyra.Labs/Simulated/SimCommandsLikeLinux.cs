using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Small habits of the GNU tools that a learner can see: how sed saves a file, what chown takes away and how ls shows a name.</summary>
public sealed partial class SimCommands
{
    private const int GroupExecute = 0b001_000;

    /// <summary>
    /// How "sed -i" saves: it writes a new file beside the old one and gives it the old name. So it is the folder that
    /// must allow writing, a hard link keeps the old content, and a symbolic link becomes a plain file.
    /// </summary>
    private string? RenameOver(string path, string content, string user)
    {
        lock (machine.Gate)
        {
            if (!machine.IsRhcsa && machine.Inside is null && IsAccountFile(Follow(path))) return Write(path, content, user);
            var old = machine.Files[Follow(path)];
            if (machine.Inside is { } box ? box.ReadOnly(path) : machine.IsRhcsa && machine.MountedWith(path, "ro")) return "Read-only file system";
            if (!machine.Files.TryGetValue(Parent(path), out var folder)) return "No such file or directory";
            if (!Reachable(path, user) || !machine.Allows(folder, user, 2)) return "Permission denied";
            if (folder.Attributes.Contains('i') || old.Attributes.Contains('i') || old.Attributes.Contains('a')) return "Operation not permitted";
            if (machine.NoRoom(path, true)) return "No space left on device";
            // Only root can give the new file the old owner.
            var owner = user == "root" ? old.Owner : user;
            var group = user == "root" || machine.GroupsOf(user).Contains(old.Group) ? old.Group
                : machine.IsRhcsa ? machine.PrimaryGroupOf(user) : machine.PrimaryGroup(user);
            machine.Files[path] = new SimFile { Content = content, Owner = owner, Group = group, Mode = old.Mode, Label = old.Label, Modified = machine.Now };
            return null;
        }
    }

    /// <summary>A file that changes hands stops running as its owner, and as its group if the group may run it.</summary>
    private static void DropSetIds(SimFile file)
    {
        if (file.IsDirectory) return;
        file.Mode &= ~SetUserId;
        if ((file.Mode & GroupExecute) != 0) file.Mode &= ~SimMachine.SetGroupId;
    }

    /// <summary>
    /// A name as GNU ls writes it on a terminal: in quotes when the shell would read it as more than one plain word.
    /// Into a pipe or a file the name is written as it is.
    /// </summary>
    private static string QuotedName(string name)
    {
        var needed = name.Length > 0 && (name[0] is '#' or '~' || name is "{" or "}" || name.AsSpan().IndexOfAny(" \t\n!\"$&'()*;<=>?[\\^`|") >= 0);
        if (!needed) return name;
        if (name.AsSpan().IndexOfAny("\t\n") < 0)
            return name.Contains('\'') && name.AsSpan().IndexOfAny("\"$`\\") < 0 ? $"\"{name}\"" : $"'{name.Replace("'", "'\\''", StringComparison.Ordinal)}'";
        // A tab or a new line is written as the shell would have to type it.
        var shown = new StringBuilder("'");
        foreach (var c in name)
            shown.Append(c switch { '\t' => "'$'\\t''", '\n' => "'$'\\n''", '\'' => "'\\''", _ => c.ToString() });
        return shown.Append('\'').ToString();
    }
}
