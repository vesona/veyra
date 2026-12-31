using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>What is mounted and with which options, as the kernel tells mount and findmnt, and what those options stop.</summary>
public sealed partial class SimMachine
{
    /// <summary>Everything the practice server has mounted: its own filesystems, those of the spare disks, and shares.</summary>
    internal List<(string Source, string Folder, string Type, string Options)> MountTable() =>
    [
        ("/dev/vda4", "/", "xfs", KernelOptions("xfs", "")),
        ("/dev/vda2", "/boot/efi", "vfat", KernelOptions("vfat", "umask=0077,shortname=winnt")),
        ("tmpfs", "/dev/shm", "tmpfs", "rw,nosuid,nodev,seclabel,inode64"),
        .. Mounted().Select(m => (DiskSet.PathOf(m.Device), m.Folder, m.Type, KernelOptions(m.Type, m.Options))),
        .. NetworkMounts().Select(m => (m.Source, m.Target, m.Type, m.Options)),
    ];

    /// <summary>The options in force for a filesystem mounted with these, in the kernel's order. Of two that contradict, the last counts.</summary>
    internal static string KernelOptions(string type, string given)
    {
        var options = new List<string>();
        foreach (var option in given.Split(',', StringSplitOptions.RemoveEmptyEntries))
            // A user who may mount it cannot use it to run programs or become root.
            if (option is "user" or "users" or "owner" or "group") options.AddRange(["noexec", "nosuid", "nodev"]);
            else options.Add(option);
        // Whether the first of a pair was given after the second.
        bool On(string option, string against) => options.LastIndexOf(option) > options.LastIndexOf(against);
        string Value(string name, string otherwise) => options.FindLast(o => o.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..] ?? otherwise;

        List<string> said = [On("ro", "rw") || type == "iso9660" ? "ro" : "rw"];
        foreach (var limit in new[] { "suid", "dev", "exec" })
            if (On("no" + limit, limit)) said.Add("no" + limit);
        if (options.Contains("noatime")) said.Add("noatime");
        else
        {
            if (options.Contains("nodiratime")) said.Add("nodiratime");
            if (!options.Contains("strictatime")) said.Add("relatime");
        }
        if (On("sync", "async")) said.Add("sync");
        if (type is "xfs" or "ext4" or "ext3" or "ext2") said.Add("seclabel");
        var quotas = new[] { "usrquota", "grpquota", "prjquota" }.Where(options.Contains).ToList();
        string[] discard = options.Contains("discard") ? ["discard"] : [];
        if (type == "xfs") said.AddRange(["attr2", .. discard, "inode64", "logbufs=8", "logbsize=32k", .. quotas.Count > 0 ? quotas : ["noquota"]]);
        if (type.StartsWith("ext", StringComparison.Ordinal))
        {
            said.AddRange([.. discard, .. quotas.Count > 0 ? quotas.Prepend("quota") : []]);
            if (Value("errors", "") is { Length: > 0 } errors) said.Add($"errors={errors}");
        }
        if (type == "vfat")
        {
            foreach (var id in new[] { "uid", "gid" })
                if (Value(id, "") is { Length: > 0 } number) said.Add($"{id}={number}");
            foreach (var mask in new[] { "fmask", "dmask" }) said.Add($"{mask}={Value(mask, Value("umask", "0022")).PadLeft(4, '0')}");
            said.Add($"codepage=437,iocharset=ascii,shortname={Value("shortname", "mixed")},errors=remount-ro");
        }
        return string.Join(',', said);
    }

    /// <summary>"mount -o remount,OPTIONS": gives a mounted filesystem other options. Null when that worked, or the reason why not.</summary>
    internal string? Remount(string named, string options)
    {
        var added = string.Join(',', options.Split(',').Where(o => o != "remount"));
        // The system's own filesystems are in use all the time.
        if (named is "/") return added.Split(',').LastOrDefault(o => o is "ro" or "rw") == "ro" ? "mount: /: mount point is busy." : null;
        if (named is "/boot" or "/boot/efi" or "/dev/shm" || NetworkMounts().Any(m => m.Target == named)) return null;
        var mounts = Mounted();
        var device = ReadDisks().Resolve(named);
        var at = mounts.FindLastIndex(m => m.Folder == named || device.Length > 0 && m.Device == device);
        if (at < 0) return Files.ContainsKey(named) && device.Length == 0 ? $"mount: {named}: mount point not mounted or bad option." : $"mount: {named}: mount point does not exist.";
        var mount = mounts[at];
        // The options of /etc/fstab come first when it names the filesystem. Only noatime stays from before.
        var before = FstabEntries().LastOrDefault(e => e.Folder == mount.Folder)?.Options ?? mount.Options;
        if (mount.Options.Split(',').Contains("noatime")) before += ",noatime";
        var together = new FstabEntry(named, mount.Folder, mount.Type, added.Length > 0 ? $"{before},{added}" : before);
        if (UnknownOption(together) is { } odd) return $"mount: {mount.Folder}: fsconfig system call failed: {mount.Type}: Unknown parameter '{odd}'.";
        mounts[at] = mount with { Options = together.Options };
        SaveMounts(mounts);
        return null;
    }

    /// <summary>
    /// Whether a path lies on a spare disk's filesystem or on a share that is mounted with this option, such as "ro" or "noexec".
    /// It is asked for every file that is written, so it looks at nothing else.
    /// </summary>
    /// <summary>Whether a folder is on XFS, the practice server's own file system, and not on memory or another kind.</summary>
    internal bool OnXfs(string path)
    {
        if (path.Split('/', 3) is [_, "dev" or "run" or "proc" or "sys", ..] || ShareAt(path) is not null) return false;
        if (Files.GetValueOrDefault(Mounts) is not { Content.Length: > 0 }) return true;
        var holds = Mounted().Where(m => path == m.Folder || path.StartsWith(m.Folder + "/", StringComparison.Ordinal)).OrderByDescending(m => m.Folder.Length).FirstOrDefault();
        return holds.Folder is null || holds.Type == "xfs";
    }

    internal bool MountedWith(string path, string option)
    {
        if (option == "ro" && RootIsReadOnly && !(path.StartsWith("/run/", StringComparison.Ordinal) || path.StartsWith("/dev/", StringComparison.Ordinal))) return true;
        if (ShareAt(path) is { } share) return share.Split(',').Contains(option);
        if (Files.GetValueOrDefault(Mounts) is not { Content.Length: > 0 }) return false;
        var holds = Mounted().Where(m => path == m.Folder || path.StartsWith(m.Folder + "/", StringComparison.Ordinal)).OrderByDescending(m => m.Folder.Length).FirstOrDefault();
        return holds.Folder is not null && KernelOptions(holds.Type, holds.Options).Split(',').Contains(option);
    }
}

public sealed partial class SimCommands
{
    /// <summary>What a command that changes files says about those on a filesystem that is mounted read-only. Null when there are none.</summary>
    private Result? OnReadOnly(string command, List<string> args, string stdin, string user)
    {
        // The words of each command before the name, in the message, and which of its options take the next word.
        (string Says, string Valued)? how = command switch
        {
            "touch" => ("cannot touch", "-d -t -r --date --reference"),
            "mkdir" => ("cannot create directory", "-m --mode"),
            "rm" => ("cannot remove", ""),
            "rmdir" => ("failed to remove", ""),
            "chmod" => ("changing permissions of", ""),
            "chown" => ("changing ownership of", ""),
            "chgrp" => ("changing group of", ""),
            "ln" => (args.Any(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('s')) ? "failed to create symbolic link" : "failed to create hard link", ""),
            "mv" => ("cannot move", ""),
            _ => null,
        };
        if (how is not { } known) return null;
        var valued = known.Valued.Split(' ');
        var places = Enumerable.Range(0, args.Count).Where(i => !args[i].StartsWith('-') && (i == 0 || !valued.Contains(args[i - 1]))).ToList();
        if (command is "chmod" or "chown" or "chgrp" && places.Count > 0) places.RemoveAt(0);
        if (command is "ln" or "mv") return places.Count == 2 ? IntoReadOnly(command, known.Says, args[places[0]], args[places[1]]) : null;

        // A name that is not there, or a folder that is, gets the command's usual answer.
        bool Changes(string path) => command == "touch" || machine.Files.ContainsKey(path) == (command != "mkdir");
        var refused = places.Where(i => Changes(Full(args[i])) && machine.MountedWith(Follow(Full(args[i])), "ro")).ToList();
        if (refused.Count == 0) return null;
        var (open, close) = command == "mkdir" ? ('‘', '’') : ('\'', '\'');
        var errors = string.Concat(refused.Select(i => $"{command}: {known.Says} {open}{args[i]}{close}: Read-only file system\n"));
        if (refused.Count == places.Count) return new Result("", 1, errors);
        var rest = Execute([command, .. args.Where((_, i) => !refused.Contains(i))], stdin, user);
        return rest with { Code = 1, Error = errors + rest.Error };
    }

    // ln and mv have a source and a place to put it.
    private Result? IntoReadOnly(string command, string says, string source, string destination)
    {
        var target = Full(destination);
        if (machine.Files.TryGetValue(Follow(target), out var there) && there.IsDirectory) destination = destination.TrimEnd('/') + "/" + LastPart(source);
        var (from, into) = (machine.MountedWith(Full(source), "ro"), machine.MountedWith(Follow(Full(destination)), "ro"));
        if (command == "ln") return into ? Fail($"ln: {says} '{destination}': Read-only file system") : null;
        if (!machine.Files.ContainsKey(Full(source)) || !from && !into) return null;
        return Fail(from && into ? $"mv: {says} '{source}' to '{destination}': Read-only file system"
            : from ? $"mv: cannot remove '{source}': Read-only file system"
            : $"mv: inter-device move failed: '{source}' to '{destination}'; unable to remove target: Read-only file system");
    }
}
