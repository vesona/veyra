using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The disk commands of the practice server. Their messages are Rocky Linux 10.3's own, copied from a real run.
/// </summary>
public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaStorageNames =
    [
        "lsblk", "blkid", "findmnt", "df", "mount", "umount", "free", "swapon", "swapoff", "mkswap", "mkfs", "mkfs.xfs", "mkfs.ext4", "mkfs.ext3",
        "mkfs.vfat", "wipefs", "xfs_growfs", "resize2fs", "xfs_admin", "e2label", "fatlabel", "tune2fs", "parted", "fdisk", "partprobe", "udevadm",
        "pvcreate", "pvs", "pvdisplay", "pvremove", "pvmove", "vgchange", "vgcreate", "vgs", "vgdisplay", "vgextend", "vgreduce", "vgremove",
        "lvcreate", "lvs", "lvdisplay", "lvextend", "lvreduce", "lvresize", "lvremove",
    ];

    private Result? RhcsaStorage(string command, List<string> args, string stdin, string user)
    {
        if (!RhcsaStorageNames.Contains(command)) return null;
        TriggerAutomounts(args);
        // Looking is open to everyone; everything that reads or writes a disk is root's.
        switch (command)
        {
            case "lsblk": return ExamLsblk(args);
            case "findmnt": return ExamFindmnt(args);
            case "df": return ExamDf(args);
            case "free": return ExamFree(args);
            case "blkid": return user == "root" ? ExamBlkid(args) : new Result("", 2);
            case "mount" when args is [] or ["-l"]: return ExamMountList(null);
            case "mount" when args is ["-t" or "--types", var types]: return ExamMountList(types);
            case "swapon" when args is [] or ["-s"] or ["--summary"] || args.Any(a => a.StartsWith("--show", StringComparison.Ordinal)): return SwapShow(args);
            case "udevadm": return new Result("");
        }
        if (user != "root")
            return command switch
            {
                "mount" => Fail($"mount: {args[^1]}: must be superuser to use mount.", 32),
                "umount" => Fail($"umount: {args.LastOrDefault() ?? "?"}: must be superuser to unmount.", 32),
                "fdisk" or "parted" or "wipefs" => Fail($"{command}: cannot open {args.LastOrDefault(a => a.StartsWith("/dev/", StringComparison.Ordinal)) ?? "device"}: Permission denied"),
                "pvs" or "vgs" or "lvs" or "pvdisplay" or "vgdisplay" or "lvdisplay" or "pvcreate" or "vgchange" or "vgcreate" or "lvcreate" or "lvextend" or "lvresize" or "lvremove" or "vgextend" or "vgreduce" or "pvmove" or "pvremove"
                    => Fail("  WARNING: Running as a non-root user. Functionality may be unavailable.\n  Permission denied", 5),
                _ => Fail($"{command}: Permission denied"),
            };
        return command switch
        {
            "mount" => ExamMount(args),
            "umount" => ExamUmount(args),
            "swapon" => ExamSwapon(args),
            "swapoff" => ExamSwapoff(args),
            "mkswap" => Mkswap(args),
            "mkfs" or "mkfs.xfs" or "mkfs.ext4" or "mkfs.ext3" or "mkfs.vfat" => Mkfs(command, args),
            "wipefs" => Wipefs(args),
            "partprobe" => new Result(""),
            "xfs_growfs" or "resize2fs" => GrowCommand(command, args),
            "xfs_admin" or "e2label" or "tune2fs" or "fatlabel" => Relabel(command, args),
            "parted" => Parted(args),
            "fdisk" => Fdisk(args, stdin),
            _ => Lvm(command, args, stdin),
        };
    }

    // ---- shared -------------------------------------------------------------------------------

    private static string Binary(long bytes, string suffixes = "BKMGT")
    {
        double value = bytes;
        var at = 0;
        while (value >= 1024 && at < suffixes.Length - 1) { value /= 1024; at++; }
        var text = value >= 10 || value == Math.Floor(value) ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture) : value.ToString("0.#", CultureInfo.InvariantCulture);
        return text + suffixes[at];
    }

    private static string Columns(IReadOnlyList<string[]> rows)
    {
        var widths = Enumerable.Range(0, rows[0].Length).Select(i => rows.Max(r => r[i].Length)).ToArray();
        return string.Concat(rows.Select(r => string.Join(' ', r.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd() + "\n"));
    }

    private static string Aligned(IReadOnlyList<string[]> rows, int[] right)
    {
        var widths = Enumerable.Range(0, rows[0].Length).Select(i => rows.Max(r => r[i].Length)).ToArray();
        return string.Concat(rows.Select(r => string.Join(' ', r.Select((cell, i) => right.Contains(i) ? cell.PadLeft(widths[i]) : cell.PadRight(widths[i]))).TrimEnd() + "\n"));
    }

    private string MountOf(DiskSet disks, string device)
    {
        var path = DiskSet.PathOf(device);
        if (machine.ActiveSwap().Contains(path)) return "[SWAP]";
        return machine.Mounted().LastOrDefault(m => m.Device == device).Folder ?? "";
    }

    private static readonly string[] LsblkColumns = ["NAME", "KNAME", "PATH", "MAJ:MIN", "RM", "SIZE", "RO", "TYPE", "MOUNTPOINT", "MOUNTPOINTS", "START",
        "FSTYPE", "FSVER", "LABEL", "UUID", "FSAVAIL", "FSUSE%"];

    private Result ExamLsblk(List<string> args)
    {
        var disks = machine.ReadDisks();
        var fs = args.Contains("-f") || args.Contains("--fs");
        var only = args.FirstOrDefault(a => a.StartsWith("/dev/", StringComparison.Ordinal));
        if (only is not null && disks.Short(only).Length == 0 && !only.StartsWith("/dev/vda", StringComparison.Ordinal)) return Fail($"lsblk: {only}: not a block device", 32);
        var flags = string.Concat(args.Where(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal)).Select(a => a[1..]));
        var bare = flags.Contains('n') || args.Contains("--noheadings");
        var raw = flags.Contains('r') || args.Contains("--raw");
        var exact = flags.Contains('b') || args.Contains("--bytes");
        var paths = flags.Contains('p') || args.Contains("--paths");
        var topOnly = flags.Contains('d') || args.Contains("--nodeps");
        var asked = args.FirstOrDefault(a => a.StartsWith("--output=", StringComparison.Ordinal))?[9..]
            ?? (args.FindIndex(a => a == "--output" || a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.EndsWith('o')) is var o and >= 0 ? args.ElementAtOrDefault(o + 1) ?? "" : null);
        string[] columns = asked?.ToUpperInvariant().Split(',') ?? (fs ? ["NAME", "FSTYPE", "FSVER", "LABEL", "UUID", "FSAVAIL", "FSUSE%", "MOUNTPOINTS"] : ["NAME", "MAJ:MIN", "RM", "SIZE", "RO", "TYPE", "MOUNTPOINTS"]);
        if (columns.FirstOrDefault(c => !LsblkColumns.Contains(c)) is { } unknown) return Fail($"lsblk: unknown column: {unknown}");
        List<string[]> rows = bare ? [] : [columns];
        var minor = 0;
        void Add(string shown, string device, string numbers, long bytes, string type, string mounted)
        {
            if (topOnly && type != "disk") return;
            // The system's own partitions are not among the practice disks, so what they hold is written out here.
            var (kind, label, uuid, avail, used) = device switch
            {
                "vda2" => ("vfat", "EFI", "07AF-A9AC", "191M", "5%"),
                "vda3" => ("swap", "", "5b9e1c3a-6f0e-4d0a-9a51-2f4f7a1d8c22", "", ""),
                "vda4" => ("xfs", "rocky", "726bc781-b6f1-49ed-b938-17929071430d", "16G", "10%"),
                _ => ("", "", "", "", ""),
            };
            if (disks.Signatures.GetValueOrDefault(device) is { } sig)
            {
                (kind, label, uuid) = (sig.Type, sig.Label, sig.Uuid);
                if (mounted.StartsWith('/') && SpaceOn(disks, device) is var usage) (avail, used) = (Binary(usage.Available * 1024), Percent(usage.Used, usage.Available));
            }
            var version = kind switch { "ext4" => "1.0", "vfat" => "FAT32", "swap" => "1", _ => "" };
            var part = disks.All.SelectMany(d => d.Parts.Select(p => (Name: d.Name + p.Number, p.Start))).FirstOrDefault(p => p.Name == device);
            var name = shown.TrimStart(' ', '│', '├', '└', '─');
            var tree = shown[..^name.Length];
            if (paths) name = (type == "lvm" ? "/dev/mapper/" : "/dev/") + name;
            rows.Add([.. columns.Select(c => c switch
            {
                "NAME" => raw ? name : tree + name, "KNAME" => name, "PATH" => DiskSet.PathOf(device), "MAJ:MIN" => numbers, "RM" or "RO" => "0",
                "SIZE" => exact ? $"{bytes}" : Binary(bytes), "TYPE" => type, "MOUNTPOINT" or "MOUNTPOINTS" => mounted, "START" => part.Name is null ? "" : $"{part.Start}",
                "FSTYPE" => kind, "FSVER" => version, "LABEL" => label, "UUID" => uuid, "FSAVAIL" => avail, _ => used,
            })]);
        }
        if (only is null || only == "/dev/vda")
        {
            Add("vda", "vda", "252:0", 20L * 1024 * DiskSet.MiB, "disk", "");
            (string Name, long MiB, string Mount)[] system = [("vda1", 2, ""), ("vda2", 200, "/boot/efi"), ("vda3", 2048, "[SWAP]"), ("vda4", 18230, "/")];
            for (var i = 0; i < system.Length; i++)
                Add((i == system.Length - 1 ? "└─" : "├─") + system[i].Name, system[i].Name, $"252:{i + 1}", system[i].MiB * DiskSet.MiB, "part", system[i].Mount);
        }
        for (var d = 0; d < disks.All.Count; d++)
        {
            var disk = disks.All[d];
            var major = (d + 1) * 16;
            var whole = only is null || disks.Short(only) == disk.Name;
            if (whole) Add(disk.Name, disk.Name, $"252:{major}", DiskSet.DiskSectors * DiskSet.Sector, "disk", MountOf(disks, disk.Name));
            var children = disk.Parts.Count > 0 ? disk.Parts.OrderBy(p => p.Number).Select(p => (Name: disk.Name + p.Number, p.Bytes, Numbers: $"252:{major + p.Number}")).ToList() : [];
            // Volumes are shown under the device that holds their group, as the real one does.
            List<(string Name, DiskSet.Vg Group, DiskSet.Lv Volume)> VolumesOn(string pv) => disks.GroupOfPv(pv) is { } vg
                ? [.. vg.Lvs.Select(l => ($"{vg.Name}/{l.Name}", vg, l))] : [];
            void Volumes(string pv, string indent)
            {
                var volumes = VolumesOn(pv);
                for (var i = 0; i < volumes.Count; i++)
                    Add($"{indent}{(i == volumes.Count - 1 ? "└─" : "├─")}{DiskSet.Mapper(volumes[i].Group.Name, volumes[i].Volume.Name)}", volumes[i].Name, $"253:{minor++}",
                        disks.Size(volumes[i].Name), "lvm", MountOf(disks, volumes[i].Name));
            }
            if (!whole && !children.Any(c => c.Name == disks.Short(only!))) continue;
            for (var i = 0; i < children.Count; i++)
            {
                if (!whole && children[i].Name != disks.Short(only!)) continue;
                var last = i == children.Count - 1;
                Add((last ? "└─" : "├─") + children[i].Name, children[i].Name, children[i].Numbers, children[i].Bytes, "part", MountOf(disks, children[i].Name));
                Volumes(children[i].Name, last ? "  " : "│ ");
            }
            if (whole) Volumes(disk.Name, "");
        }
        // util-linux sets numbers to the right; names and words stay to the left.
        return new Result(raw ? string.Concat(rows.Select(r => string.Join(' ', r) + "\n"))
            : Aligned(rows, [.. Enumerable.Range(0, columns.Length).Where(i => columns[i] is "RM" or "RO" or "SIZE" or "START" or "FSAVAIL" or "FSUSE%")]));
    }

    private Result ExamBlkid(List<string> args)
    {
        var disks = machine.ReadDisks();
        string? tag = null, format = null;
        var named = new List<string>();
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-s" && i + 1 < args.Count) tag = args[++i];
            else if (args[i] is "-o" && i + 1 < args.Count) format = args[++i];
            else if (!args[i].StartsWith('-')) named.Add(args[i]);
        var wanted = named.Select(a => disks.Short(Full(a))).ToList();
        var found = new List<(string Path, List<(string Key, string Value)> Tags)>();
        foreach (var (device, path, type, label, uuid) in new[]
        {
            ("vda2", "/dev/vda2", "vfat", "EFI", "07AF-A9AC"), ("vda3", "/dev/vda3", "swap", "", "5b9e1c3a-6f0e-4d0a-9a51-2f4f7a1d8c22"),
            ("vda4", "/dev/vda4", "xfs", "rocky", "726bc781-b6f1-49ed-b938-17929071430d"),
        }.Concat(disks.Devices().Where(disks.Signatures.ContainsKey)
            .Select(d => (d, DiskSet.PathOf(d), disks.Signatures[d].Type, disks.Signatures[d].Label, disks.Signatures[d].Uuid))))
        {
            if (named.Count > 0 && !wanted.Contains(device) && !named.Contains(path)) continue;
            var tags = new List<(string, string)>();
            if (label.Length > 0) tags.Add(("LABEL", label));
            tags.Add(("UUID", uuid));
            if (type is "xfs" or "vfat") tags.Add(("BLOCK_SIZE", "512"));
            if (type is "ext4" or "ext3") tags.Add(("BLOCK_SIZE", "4096"));
            tags.Add(("TYPE", type));
            foreach (var disk in disks.All)
                if (disk.Parts.FirstOrDefault(p => disk.Name + p.Number == device) is { } part)
                {
                    if (part.Name.Length > 0) tags.Add(("PARTLABEL", part.Name));
                    tags.Add(("PARTUUID", DiskSet.PartUuid(device)));
                }
            if (tag is not null) tags = [.. tags.Where(t => t.Item1 == tag)];
            if (tags.Count > 0) found.Add((path, tags));
        }
        var text = string.Concat(found.Select(f => format == "value"
            ? string.Concat(f.Tags.Select(t => t.Value + "\n"))
            : $"{f.Path}: {string.Join(' ', f.Tags.Select(t => $"{t.Key}=\"{t.Value}\""))}\n"));
        return new Result(text, found.Count == 0 ? 2 : 0);
    }

    // ---- filesystems: space, mounting ----------------------------------------------------------

    // In KiB. XFS keeps a 64 MiB log, ext4 its tables and a reserve: the numbers follow what df showed on real volumes.
    private (long Size, long Used, long Available) SpaceOn(DiskSet disks, string device)
    {
        var sig = disks.Signatures[device];
        var all = sig.SizeMiB * 1024;
        var files = machine.Mounted().LastOrDefault(m => m.Device == device).Folder is { } folder
            ? machine.Files.Where(f => f.Key.StartsWith(folder + "/", StringComparison.Ordinal)).Sum(f => (long)f.Value.Content.Length) / 1024 : 0;
        var (size, used, reserved) = sig.Type switch
        {
            "xfs" => (all - 65536, 32 * 1024 + all / 50 + files, 0L),
            "vfat" => (all - all / 250, 4 + files, 0L),
            _ => (all * 92 / 100, 14 + files, all * 5 / 100),
        };
        return (size, used, Math.Max(0, size - used - reserved));
    }

    private static string Percent(long used, long available) => $"{(used + available == 0 ? 0 : (used * 100 + used + available - 1) / (used + available))}%";

    // df -h rounds up.
    private static string Rounded(long kib)
    {
        double value = kib;
        var at = 0;
        while (value >= 1024 && at < 3) { value /= 1024; at++; }
        var text = value < 10 && at > 0 ? (Math.Ceiling(value * 10) / 10).ToString("0.0", CultureInfo.InvariantCulture) : Math.Ceiling(value).ToString("0", CultureInfo.InvariantCulture);
        return kib == 0 ? "0" : text + "KMGT"[at];
    }

    private Result ExamDf(List<string> args)
    {
        var disks = machine.ReadDisks();
        var human = args.Any(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('h'));
        var types = args.Any(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('T'));
        var type = TypeAsked(args);
        var named = args.Where(a => !a.StartsWith('-')).Select(Full).ToList();
        List<(string Source, string Type, long Size, long Used, long Available, string Folder)> all =
        [
            ("devtmpfs", "devtmpfs", 4096, 0, 4096, "/dev"),
            ("tmpfs", "tmpfs", 989184, 0, 989184, "/dev/shm"),
            ("/dev/vda4", "xfs", 18600960, 1843200, 16757760, "/"),
            ("/dev/vda2", "vfat", 204572, 9168, 195404, "/boot/efi"),
        ];
        foreach (var m in machine.Mounted().Where(m => disks.Signatures.ContainsKey(m.Device)))
        {
            var (size, used, available) = SpaceOn(disks, m.Device);
            all.Add((DiskSet.PathOf(m.Device), m.Type, size, used, available, m.Folder));
        }
        foreach (var path in named) machine.Automount(path + "/.");
        // Every share is shown as a disk of 10 GB with 1.2 GB on it, in KB.
        all.AddRange(machine.NetworkMounts().Select(m => (m.Source, m.Type, 10485760L, 1258240L, 9227520L, m.Target)));
        if (named.Count > 0)
        {
            List<(string, string, long, long, long, string)> picked = [];
            foreach (var path in named)
            {
                if (!machine.Files.ContainsKey(path)) return Fail($"df: {path}: No such file or directory");
                picked.Add(all.Where(e => path == e.Folder || path.StartsWith(e.Folder.TrimEnd('/') + "/", StringComparison.Ordinal)).OrderByDescending(e => e.Folder.Length).First());
            }
            all = picked;
        }
        all.RemoveAll(e => !OfType(e.Type, type));
        if (all.Count == 0) return Fail("df: no file systems processed");
        List<string[]> rows = [["Filesystem", "Type", human ? "Size" : "1K-blocks", "Used", human ? "Avail" : "Available", "Use%", "Mounted on"]];
        foreach (var e in all)
            rows.Add([e.Source, e.Type, human ? Rounded(e.Size) : e.Size.ToString(CultureInfo.InvariantCulture), human ? Rounded(e.Used) : e.Used.ToString(CultureInfo.InvariantCulture),
                human ? Rounded(e.Available) : e.Available.ToString(CultureInfo.InvariantCulture), Percent(e.Used, e.Available), e.Folder]);
        if (!types) rows = [.. rows.Select(r => r.Where((_, i) => i != 1).ToArray())];
        return new Result(DfTable(rows, types));
    }

    // As coreutils lines df up: names to the left, numbers to the right.
    private static string DfTable(IReadOnlyList<string[]> rows, bool types)
    {
        var count = rows[0].Length;
        bool Left(int i) => i == 0 || i == count - 1 || types && i == 1;
        var widths = Enumerable.Range(0, count).Select(i => Math.Max(i == 0 ? 14 : i == count - 1 ? 0 : types && i == 1 ? 4 : i == count - 2 ? 4 : 5, rows.Max(r => r[i].Length))).ToArray();
        return string.Concat(rows.Select(r => string.Join(' ', r.Select((cell, i) => Left(i) ? cell.PadRight(widths[i]) : cell.PadLeft(widths[i]))).TrimEnd() + "\n"));
    }

    private Result ExamFree(List<string> args)
    {
        var disks = machine.ReadDisks();
        var swap = machine.ActiveSwap().Sum(d => Math.Max(0, machine.SwapBytes(disks, d) - 4096));
        string Show(long bytes) => args.Contains("-h") || args.Contains("--human") ? (bytes == 0 ? "0B" : OneDecimal(Binary(bytes, "BKMGT")) + "i")
            : (bytes / (args.Contains("-m") ? DiskSet.MiB : 1024)).ToString(CultureInfo.InvariantCulture);
        return new Result("               total        used        free      shared  buff/cache   available\n"
            + $"Mem:    {Show(2048 * DiskSet.MiB),12}{Show(412 * DiskSet.MiB),12}{Show(1302 * DiskSet.MiB),12}{Show(8 * DiskSet.MiB),12}{Show(334 * DiskSet.MiB),12}{Show(1636 * DiskSet.MiB),12}\n"
            + $"Swap:   {Show(swap),12}{Show(0),12}{Show(swap),12}\n");
    }

    // free writes "2.0G" where the others write "2G".
    private static string OneDecimal(string size) => size.Length == 2 && char.IsAsciiDigit(size[0]) ? $"{size[0]}.0{size[1]}" : size;

    private Result SwapShow(List<string> args)
    {
        var disks = machine.ReadDisks();
        var active = machine.SwapInUse();
        if (active.Count == 0) return new Result("");
        long Bytes(string d) => machine.SwapBytes(disks, d);
        string Kind(string d) => d.StartsWith("/dev/", StringComparison.Ordinal) ? "partition" : "file";
        if (args is ["-s"] or ["--summary"])
            return new Result("Filename\t\t\t\tType\t\tSize\t\tUsed\t\tPriority\n" + string.Concat(active.Select(d => $"{d.Path,-40}{Kind(d.Path)}\t{Bytes(d.Path) / 1024 - 4}\t\t0\t\t{d.Priority}\n")));
        var shown = args.FirstOrDefault(a => a.StartsWith("--show=", StringComparison.Ordinal))?[7..].ToUpperInvariant().Split(',') ?? ["NAME", "TYPE", "SIZE", "USED", "PRIO"];
        if (shown.FirstOrDefault(c => c is not ("NAME" or "TYPE" or "SIZE" or "USED" or "PRIO")) is { } unknown) return Fail($"swapon: unknown column: {unknown}");
        var raw = args.Contains("--bytes");
        List<string[]> rows = args.Contains("--noheadings") ? [] : [shown];
        rows.AddRange(active.Select(d => shown.Select(c => c switch
        {
            "NAME" => d.Path, "TYPE" => Kind(d.Path), "SIZE" => raw ? $"{Bytes(d.Path)}" : Binary(Bytes(d.Path)), "USED" => raw ? "0" : "0B", _ => $"{d.Priority}",
        }).ToArray()));
        // Sizes and priority stand against the right, as swapon prints them.
        return new Result(Aligned(rows, [.. Enumerable.Range(0, shown.Length).Where(i => shown[i] is "SIZE" or "USED" or "PRIO")]));
    }

    private Result ExamMountList(string? type)
    {
        List<(string Source, string Folder, string Type, string Options)> all =
        [
            ("/dev/vda4", "/", "xfs", "rw,relatime,seclabel,attr2,inode64,logbufs=8,logbsize=32k,noquota"),
            ("/dev/vda2", "/boot/efi", "vfat", "rw,relatime,fmask=0077"),
        ];
        foreach (var m in machine.Mounted())
            all.Add((DiskSet.PathOf(m.Device), m.Folder, m.Type, ShownOptions(m.Type, m.Options)));
        foreach (var share in machine.NetworkMounts()) all.Add((share.Source, share.Target, share.Type, share.Options));
        return new Result(string.Concat(all.Where(m => OfType(m.Type, type)).Select(m => $"{m.Source} on {m.Folder} type {m.Type} ({m.Options})\n")));
    }

    // The options as mount and findmnt show them: what is in force, not what only says when to mount.
    private static string ShownOptions(string type, string given)
    {
        var options = given.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var kept = options.Where(o => o is "nosuid" or "nodev" or "noexec" or "sync" or "dirsync" or "nodiratime" or "discard");
        var own = options.Where(o => o.Split('=')[0] is "uid" or "gid" or "umask" or "fmask" or "dmask");
        return string.Join(',', [options.LastOrDefault(o => o is "ro" or "rw") ?? "rw", .. kept,
            options.LastOrDefault(o => o is "noatime" or "relatime" or "strictatime") ?? "relatime", .. type == "vfat" ? own : ["seclabel"]]);
    }

    // The list after -t, as in "-t xfs,ext4". It is taken out of the arguments. Null when no type is asked for.
    private static string? TypeAsked(List<string> args)
    {
        var at = args.FindIndex(a => a is "-t" or "--types" or "--type");
        if (at < 0 || at + 1 == args.Count) return null;
        var type = args[at + 1];
        args.RemoveRange(at, 2);
        return type;
    }

    private static bool OfType(string type, string? asked) => asked is null || asked.Split(',').Contains(type);

    private Result ExamMount(List<string> args)
    {
        var disks = machine.ReadDisks();
        var table = TableNamed(args, ["-T", "--fstab"]);
        var listed = machine.Files.GetValueOrDefault(table)?.Content ?? "";
        var more = "\n       dmesg(1) may have more information after failed mount system call.";
        string Said(string why) => why.EndsWith(".", StringComparison.Ordinal) && !why.Contains("can't find", StringComparison.Ordinal) ? why + more : why;
        string? type = null, options = null;
        var rest = new List<string>();
        var all = false;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-t" && i + 1 < args.Count) type = args[++i];
            else if (args[i] is "-o" && i + 1 < args.Count) options = args[++i];
            else if (args[i] is "-a" or "--all") all = true;
            else if (args[i] is "-v" or "--verbose") continue;
            else if (args[i] is "-U" && i + 1 < args.Count) rest.Add("UUID=" + args[++i]);
            else if (args[i] is "-L" && i + 1 < args.Count) rest.Add("LABEL=" + args[++i]);
            else rest.Add(args[i]);

        if (all)
        {
            var errors = new StringBuilder(string.Concat(UnreadableLines(listed).Select(n => $"mount: {table}: parse error at line {n} -- ignored\n")));
            var failed = false;
            foreach (var each in SimMachine.ReadFstab(listed).Where(e => !SimMachine.SystemEntry(e) && e.Type is not ("swap" or "autofs") && !e.Has("noauto") && OfType(e.Type, type)))
            {
                var alreadyThere = each.IsShare && machine.NetworkMounts().Any(m => m.Target == each.Folder.TrimEnd('/'));
                if (alreadyThere) continue;
                if (machine.MountEntry(each) is { } why && !each.Has("nofail")) { errors.Append(Said(why) + "\n"); failed = true; }
            }
            return new Result("", failed ? 32 : 0, errors.ToString());
        }
        if (rest is [var one])
        {
            var full = one.Contains('=') ? one : Full(one);
            var entry = SimMachine.ReadFstab(listed).LastOrDefault(e => e.Folder == full || e.Spec == one || (disks.Resolve(e.Spec) is { Length: > 0 } d && d == disks.Resolve(full)));
            if (entry is null) return Fail($"mount: {one}: can't find in /etc/fstab.");
            return machine.MountEntry(entry) is { } why ? Fail(Said(why), 32) : new Result("");
        }
        if (rest is not [var source, var target]) return Fail("mount: bad usage\nTry 'mount --help' for more information.");
        var folder = Full(target);
        // "server:/folder" is a share. A device path may hold a ":" too, but begins with "/".
        var isShare = type is "nfs" or "nfs4" || type is null && !source.StartsWith('/') && source.Contains(':');
        if (isShare) return machine.MountNfs(source, folder, options ?? "defaults") is { } refused ? Fail(refused, 32) : new Result("");
        var spec = source.Contains('=') ? source : Full(source);
        if (machine.Files.GetValueOrDefault(folder) is not { IsDirectory: true }) return Fail($"mount: {target}: mount point does not exist.\n       dmesg(1) may have more information after failed mount system call.", 32);
        if (disks.Resolve(spec) is not { Length: > 0 } device) return Fail($"mount: {target}: special device {source} does not exist.\n       dmesg(1) may have more information after failed mount system call.", 32);
        if (machine.Mounted().Any(m => m.Device == device)) return Fail($"mount: {target}: {DiskSet.PathOf(device)} already mounted or mount point busy.", 32);
        return machine.MountEntry(new(spec, folder, type ?? "auto", options ?? "defaults")) is { } error ? Fail(Said(error), 32) : new Result("");
    }

    private Result ExamUmount(List<string> args)
    {
        var disks = machine.ReadDisks();
        var errors = new StringBuilder();
        foreach (var named in args.Where(a => !a.StartsWith('-')))
        {
            var full = Full(named);
            var device = disks.Short(full);
            var share = machine.NetworkMounts().LastOrDefault(m => m.Target == full || m.Source == named).Target;
            var folder = share ?? machine.Mounted().LastOrDefault(m => m.Folder == full || (device.Length > 0 && m.Device == device)).Folder;
            if (folder is null) { errors.Append($"umount: {named}: not mounted.\n"); continue; }
            if (Cwd == folder || Cwd.StartsWith(folder + "/", StringComparison.Ordinal))
            {
                errors.Append(share is null ? $"umount: {folder}: target is busy.\n" : $"umount.nfs4: {folder}: device is busy\n");
                continue;
            }
            if (share is null) machine.Detach(folder);
            else machine.UnmountNfs(folder);
        }
        return new Result("", errors.Length > 0 ? 32 : 0, errors.ToString());
    }

    private Result ExamFindmnt(List<string> args)
    {
        var disks = machine.ReadDisks();
        var table = TableNamed(args, ["-F", "--tab-file"]);
        if (args.Contains("--verify") || args.Contains("-x")) return VerifyTable(disks, table);
        var type = TypeAsked(args);
        bool fstab = false, headings = true;
        string[] columns = ["TARGET", "SOURCE", "FSTYPE", "OPTIONS"];
        var named = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "--fstab" or "-s") fstab = true;
            else if (a == "--noheadings") headings = false;
            else if (a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal))
            {
                if (a.Contains('n')) headings = false;
                if (a.EndsWith('o') && i + 1 < args.Count) columns = args[++i].ToUpperInvariant().Split(',');
                else if (a.EndsWith('t') && i + 1 < args.Count) type = args[++i];
            }
            else named.Add(a.StartsWith('/') ? Full(a) : a);
        }
        var entries = fstab
            ? SimMachine.ReadFstab(machine.Files.GetValueOrDefault(table)?.Content ?? "").Select(e => (Target: e.Folder, Source: e.Spec, Type: e.Type, Options: e.Options)).ToList()
            : [("/", "/dev/vda4", "xfs", "rw,relatime,seclabel"), .. machine.Mounted().Select(m => (m.Folder, DiskSet.PathOf(m.Device), m.Type, ShownOptions(m.Type, m.Options))),
                .. machine.NetworkMounts().Select(m => (m.Target, m.Source, m.Type, m.Options))];
        entries.RemoveAll(e => !OfType(e.Type, type));
        if (named is [var one]) entries = [.. entries.Where(e => e.Target == one || e.Source == one)];
        if (entries.Count == 0) return new Result("", 1);
        List<string[]> rows = headings ? [columns] : [];
        rows.AddRange(entries.Select(e => columns.Select(c => c switch { "TARGET" => e.Target, "SOURCE" => e.Source, "FSTYPE" => e.Type, "OPTIONS" => e.Options, "UUID" => disks.Signatures.GetValueOrDefault(disks.Resolve(e.Source))?.Uuid ?? "", _ => "" }).ToArray()));
        return new Result(Columns(rows));
    }

    // ---- swap, filesystems on devices ----------------------------------------------------------

    private Result ExamSwapon(List<string> args)
    {
        var disks = machine.ReadDisks();
        if (args.Contains("-a") || args.Contains("--all"))
        {
            var errors = machine.FstabEntries().Where(e => e.Type == "swap" && !SimMachine.SystemEntry(e) && !e.Has("noauto"))
                .Where(e => !machine.ActiveSwap().Contains(e.Spec)).Select(e => machine.SwapOn(disks.Resolve(e.Spec), e.Spec, e.Priority)).Where(w => w is not null).ToList();
            // The system's own swap, when fstab still names it.
            if (machine.FstabEntries().Any(e => e.Type == "swap" && SimMachine.SystemEntry(e))) machine.SwapOnSystem();
            return new Result("", errors.Count > 0 ? 255 : 0, string.Concat(errors.Select(e => e + "\n")));
        }
        int? priority = null;
        if (args.FindIndex(a => a is "-p" or "--priority") is var at and >= 0)
        {
            if (at + 1 >= args.Count || !int.TryParse(args[at + 1], out var number)) return Fail($"swapon: failed to parse priority: '{args.ElementAtOrDefault(at + 1)}'");
            priority = number;
            args = [.. args.Where((_, i) => i != at && i != at + 1)];
        }
        var named = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (named is null) return SwapShow([]);
        var device = disks.Resolve(named.Contains('=') ? named : Full(named));
        var file = device.Length == 0 && machine.Files.ContainsKey(Full(named));
        if (machine.ActiveSwap().Contains(file ? Full(named) : DiskSet.PathOf(device))) return Fail($"swapon: {named}: swapon failed: Device or resource busy", 255);
        if (machine.SwapOn(device, file ? Full(named) : named, priority) is { } why) return Fail(why, 255);
        var open = file && (machine.Files[Full(named)].Mode & 0b111_111) != 0;
        return new Result("", 0, open ? $"swapon: {named}: insecure permissions 0{Convert.ToString(machine.Files[Full(named)].Mode, 8)}, 0600 suggested.\n" : "");
    }

    private Result ExamSwapoff(List<string> args)
    {
        var disks = machine.ReadDisks();
        if (args.Contains("-a") || args.Contains("--all")) { machine.SaveSwap([]); return new Result(""); }
        var named = args.FirstOrDefault(a => !a.StartsWith('-')) ?? "";
        var path = machine.Files.ContainsKey(Full(named)) && disks.Short(Full(named)).Length == 0 ? Full(named)
            : DiskSet.PathOf(disks.Resolve(named.Contains('=') ? named : Full(named)));
        var active = machine.ActiveSwap();
        if (!active.Remove(path)) return Fail($"swapoff: {named}: swapoff failed: Invalid argument", 255);
        machine.SaveSwap(active);
        return new Result("");
    }

    // The device a command was given, as long as it may be written over.
    private string? Writable(DiskSet disks, string command, string named, out Result refused)
    {
        refused = new Result("");
        var device = disks.Short(Full(named));
        if (device.Length == 0) refused = Fail($"{command}: cannot open {named}: No such file or directory");
        else if (machine.Mounted().Any(m => m.Device == device) || machine.ActiveSwap().Contains(DiskSet.PathOf(device)))
            refused = Fail($"{command}: {named} contains a mounted filesystem");
        else if (disks.Busy(device)) refused = Fail($"{command}: cannot use {named}: device is in use or partitioned");
        else return device;
        return null;
    }

    private void Format(DiskSet disks, string device, string type, string label)
    {
        if (disks.Signatures.TryGetValue(device, out var old)) machine.Erase(old.Uuid);
        var sig = new DiskSet.Signature { Type = type, Uuid = disks.NewUuid(type), Label = label, SizeMiB = disks.Size(device) / DiskSet.MiB };
        disks.Signatures[device] = sig;
        machine.WriteDisks(disks);
        if (type != "swap") machine.PutOnVolume(sig.Uuid, "", "");
    }

    private Result Mkfs(string command, List<string> args)
    {
        var disks = machine.ReadDisks();
        var type = command.Length > 4 ? command[5..] : "ext2";
        var label = "";
        var force = false;
        string? named = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-t" && i + 1 < args.Count && command == "mkfs") type = args[++i];
            else if (args[i] is "-L" && type == "vfat")
                return Fail("mkfs.vfat: invalid option -- 'L'\nUsage: mkfs.vfat [OPTIONS] TARGET [BLOCKS]\n  -n LABEL        Set volume name to LABEL (up to 11 characters long)\nmkfs.fat 4.2 (2021-01-31)");
            else if (args[i] is "-L" or "-n" && i + 1 < args.Count) label = args[++i];
            else if (args[i] is "-f" or "-F" && type != "vfat") force = true;
            else if (args[i] is "-F" && i + 1 < args.Count) i++;
            else if (!args[i].StartsWith('-')) named = args[i];
        if (type is not ("xfs" or "ext4" or "ext3" or "vfat")) return Fail($"mkfs: failed to execute mkfs.{type}: No such file or directory");
        if (named is null) return Fail($"mkfs.{type}: no device specified");
        if (Writable(disks, $"mkfs.{type}", named, out var refused) is not { } device) return refused;
        if (disks.Signatures.TryGetValue(device, out var old) && !force && type == "xfs")
            return Fail($"mkfs.xfs: {named} appears to contain an existing filesystem ({old.Type}).\nmkfs.xfs: Use the -f option to force overwrite.");
        var mib = disks.Size(device) / DiskSet.MiB;
        if (type == "xfs" && mib <= 300) return Fail("Filesystem must be larger than 300MB.");
        Format(disks, device, type, label);
        var uuid = machine.ReadDisks().Signatures[device].Uuid;
        return type switch
        {
            "xfs" => new Result($"meta-data={named,-22} isize=512    agcount=4, agsize={mib * 64} blks\n"
                + $"data     =                       bsize=4096   blocks={mib * 256}, imaxpct=25\nlog      =internal log           bsize=4096   blocks=16384, version=2\nDiscarding blocks...Done.\n"),
            "vfat" => new Result("mkfs.fat 4.2 (2021-01-31)\n"),
            _ => new Result($"mke2fs 1.47.1 (20-May-2024)\nCreating filesystem with {mib * 256} 4k blocks and {mib * 64} inodes\nFilesystem UUID: {uuid}\n"
                + "Allocating group tables: done                            \nWriting inode tables: done                            \nCreating journal: done\nWriting superblocks and filesystem accounting information: done\n\n"),
        };
    }

    private Result Mkswap(List<string> args)
    {
        var disks = machine.ReadDisks();
        var label = "";
        string? named = null;
        var create = false;
        long? size = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-L" && i + 1 < args.Count) label = args[++i];
            else if (args[i] is "-F" or "--file") create = true;
            else if (args[i] is "-s" or "--size" && i + 1 < args.Count || args[i].StartsWith("--size=", StringComparison.Ordinal))
            {
                var text = args[i].StartsWith("--size=", StringComparison.Ordinal) ? args[i][7..] : args[++i];
                if (ByteCount(text) is not { } bytesWanted || bytesWanted <= 0) return Fail($"mkswap: invalid size: '{text}'");
                size = bytesWanted;
            }
            else if (!args[i].StartsWith('-')) named = args[i];
        if (named is null) return Fail("mkswap: error: Nowhere to set up swap on?");
        // --file with --size makes the file itself; mkswap will not take over one that is there.
        if (create && size is { } room && disks.Short(Full(named)).Length == 0)
        {
            var path = Full(named);
            if (machine.Files.ContainsKey(path)) return Fail($"mkswap: cannot set permissions on swap file {named}: Success");
            if (room > RoomForFiles) return Fail($"mkswap: cannot allocate space for swap file {named}: No space left on device");
            if (machine.Files.GetValueOrDefault(path[..Math.Max(path.LastIndexOf('/'), 1)]) is not { IsDirectory: true })
                return Fail($"mkswap: cannot open {named}: No such file or directory");
            machine.Put(path, "");
            var made = machine.Files[path];
            (made.Mode, made.Size) = (0b110_000_000, room);
            return SwapFile(named, label);
        }
        if (disks.Short(Full(named)).Length == 0 && machine.Files.ContainsKey(Full(named)))
            return SwapFile(named, label);
        if (Writable(disks, "mkswap", named, out var refused) is not { } device) return refused;
        Format(disks, device, "swap", label);
        var bytes = disks.Size(device) - 4096;
        var sig = machine.ReadDisks().Signatures[device];
        return new Result($"Setting up swapspace version 1, size = {Binary(bytes, "BKMGT")}iB ({bytes} bytes)\n{(label.Length > 0 ? $"LABEL={label}, " : "no label, ")}UUID={sig.Uuid}\n");
    }

    private Result SwapFile(string named, string label)
    {
        var path = Full(named);
        var file = machine.Files[path];
        if (file.IsDirectory) return Fail($"mkswap: {named}: Is a directory");
        if (machine.ActiveSwap().Contains(path)) return Fail($"mkswap: error: {named} is mounted; will not make swapspace");
        if (file.Size < 40 * 1024) return Fail("mkswap: error: swap area needs to be at least 40 KiB");
        var uuid = machine.ReadDisks().NewUuid("swap" + path);
        var bytes = file.Size - 4096;
        var open = (file.Mode & 0b111_111) != 0 ? $"mkswap: {named}: insecure permissions 0{Convert.ToString(file.Mode, 8)}, fix with: chmod 0600 {named}\n" : "";
        file.Content = $"{SimMachine.SwapMark}{uuid}\t{label}\n";
        return new Result($"Setting up swapspace version 1, size = {Binary(bytes, "BKMGT").TrimEnd('B', 'K', 'M', 'G', 'T')} {Binary(bytes, "BKMGT")[^1]}iB ({bytes} bytes)\n"
            + $"{(label.Length > 0 ? $"LABEL={label}, " : "no label, ")}UUID={uuid}\n", 0, open);
    }

    private Result Wipefs(List<string> args)
    {
        var disks = machine.ReadDisks();
        var all = args.Contains("-a") || args.Contains("--all");
        var named = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (named is null || disks.Short(Full(named)) is not { Length: > 0 } device) return Fail($"wipefs: error: {named ?? "no device specified"}: probing initialization failed: No such file or directory");
        var sig = disks.Signatures.GetValueOrDefault(device);
        var disk = disks.FindDisk(device);
        if (!all)
        {
            var type = sig?.Type ?? (disk is { Table: not "none" } ? disk.Table : null);
            return new Result(type is null ? "" : $"DEVICE OFFSET TYPE UUID                                 LABEL\n{named[5..]}    0x0    {type} {sig?.Uuid} {sig?.Label}\n");
        }
        if (machine.Mounted().Any(m => m.Device == device) || disks.GroupOfPv(device) is not null || disk?.Parts.Any(p => machine.Mounted().Any(m => m.Device == device + p.Number)) == true)
            return Fail($"wipefs: error: {named}: probing initialization failed: Device or resource busy");
        if (sig is not null)
        {
            machine.Erase(sig.Uuid);
            disks.Signatures.Remove(device);
        }
        if (disk is not null)
        {
            foreach (var part in disk.Parts) disks.Signatures.Remove(device + part.Number);
            disk.Parts.Clear();
            disk.Table = "none";
        }
        machine.WriteDisks(disks);
        return new Result($"{named}: signatures were erased\n");
    }

    private Result GrowCommand(string command, List<string> args)
    {
        var disks = machine.ReadDisks();
        var named = args.FirstOrDefault(a => !a.StartsWith('-')) ?? "";
        var full = Full(named);
        var device = disks.Short(full);
        if (device.Length == 0) device = machine.Mounted().LastOrDefault(m => m.Folder == full).Device ?? "";
        if (command == "xfs_growfs")
        {
            if (!machine.Mounted().Any(m => m.Device == device && m.Type == "xfs")) return Fail($"xfs_growfs: {named} is not a mounted XFS filesystem");
        }
        else if (disks.Signatures.GetValueOrDefault(device)?.Type is not ("ext4" or "ext3"))
            return Fail($"resize2fs: Bad magic number in super-block while trying to open {named}\nCouldn't find valid filesystem superblock.");
        var sig = disks.Signatures[device];
        var now = disks.Size(device) / DiskSet.MiB;
        if (sig.SizeMiB >= now) return new Result(command == "xfs_growfs" ? "data size unchanged, skipping\n" : "resize2fs 1.47.1 (20-May-2024)\nThe filesystem is already at its full size.  Nothing to do!\n\n");
        var before = sig.SizeMiB;
        sig.SizeMiB = now;
        machine.WriteDisks(disks);
        return new Result(command == "xfs_growfs" ? $"data blocks changed from {before * 256} to {now * 256}\n"
            : $"resize2fs 1.47.1 (20-May-2024)\nThe filesystem on {named} is now {now * 256} (4k) blocks long.\n\n");
    }

    private Result Relabel(string command, List<string> args)
    {
        var disks = machine.ReadDisks();
        var named = args.LastOrDefault() ?? "";
        string? label = null;
        if (command is "e2label" or "fatlabel") (named, label) = args is [var d, var l] ? (d, l) : (named, null);
        else if (args is ["-L", var given, _]) label = given;
        var device = disks.Short(Full(named));
        var sig = disks.Signatures.GetValueOrDefault(device);
        if (sig is null || (command == "xfs_admin" ? sig.Type != "xfs" : command == "fatlabel" ? sig.Type != "vfat" : sig.Type is not ("ext4" or "ext3")))
            return Fail($"{command}: {named} is not a valid {(command == "xfs_admin" ? "XFS" : command == "fatlabel" ? "FAT" : "ext4")} filesystem");
        if (command is "e2label" or "fatlabel" && label is null) return new Result(sig.Label + "\n");
        if (label is null) return Fail($"{command}: the practice server supports -L LABEL DEVICE here");
        if (machine.Mounted().Any(m => m.Device == device) && command == "xfs_admin") return Fail("xfs_admin: cannot change the label of a mounted filesystem", 1);
        sig.Label = label;
        machine.WriteDisks(disks);
        return new Result(command == "xfs_admin" ? $"writing all SBs\nnew label = \"{label}\"\n" : "");
    }
}
