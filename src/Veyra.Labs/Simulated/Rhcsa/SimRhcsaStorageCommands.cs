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
        "lsblk", "blkid", "findmnt", "df", "mount", "umount", "free", "swapon", "swapoff", "mkswap", "mkfs", "mkfs.xfs", "mkfs.ext4", "mkfs.ext3", "mkfs.ext2",
        "mkfs.vfat", "wipefs", "xfs_growfs", "resize2fs", "fsck", "fsck.ext4", "e2fsck", "xfs_repair", "xfs_admin", "e2label", "fatlabel", "tune2fs", "parted", "fdisk", "partprobe", "udevadm",
        "pvcreate", "pvs", "pvscan", "pvdisplay", "pvresize", "pvmove", "pvremove", "vgchange", "vgcreate", "vgs", "vgscan", "vgdisplay", "vgextend", "vgreduce", "vgrename", "vgremove",
        "lvcreate", "lvs", "lvscan", "lvdisplay", "lvextend", "lvreduce", "lvresize", "lvrename", "lvremove",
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
                _ when command[..2] is "pv" or "vg" or "lv" => Fail("  WARNING: Running as a non-root user. Functionality may be unavailable.\n  Permission denied", 5),
                _ => Fail($"{command}: Permission denied"),
            };
        return command switch
        {
            "mount" => ExamMount(args),
            "umount" => ExamUmount(args),
            "swapon" => ExamSwapon(args),
            "swapoff" => ExamSwapoff(args),
            "mkswap" => Mkswap(args),
            "mkfs" or "mkfs.xfs" or "mkfs.ext4" or "mkfs.ext3" or "mkfs.ext2" or "mkfs.vfat" => Mkfs(command, args, stdin),
            "wipefs" => Wipefs(args),
            "partprobe" => new Result(""),
            "xfs_growfs" => XfsGrow(args),
            "resize2fs" => Resize2fs(args),
            "fsck" or "fsck.ext4" or "e2fsck" or "xfs_repair" => Fsck(command, args),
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
        return value.ToString("0.#", CultureInfo.InvariantCulture) + suffixes[at];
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
        // Mounted in two places, it has two lines, the last one first.
        return string.Join('\n', Enumerable.Reverse(machine.Mounted()).Where(m => m.Device == device).Select(m => m.Folder));
    }

    // ---- filesystems: space, mounting ----------------------------------------------------------

    private static string Percent(long used, long available) => $"{(used + available == 0 ? 0 : (used * 100 + used + available - 1) / (used + available))}%";

    // df -h rounds up.
    private static string Rounded(long kib)
    {
        double value = kib;
        var at = 0;
        while (value >= 1024 && at < 3) { value /= 1024; at++; }
        var text = value < 10 ? (Math.Ceiling(value * 10) / 10).ToString("0.0", CultureInfo.InvariantCulture) : Math.Ceiling(value).ToString("0", CultureInfo.InvariantCulture);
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

    // free writes "2.0G" where the others write "2G", and "13G" where they write "12.9G".
    private static string OneDecimal(string size) => double.Parse(size[..^1], CultureInfo.InvariantCulture) is var value && value < 10
        ? value.ToString("0.0", CultureInfo.InvariantCulture) + size[^1] : value.ToString("0", CultureInfo.InvariantCulture) + size[^1];

    private Result SwapShow(List<string> args)
    {
        var disks = machine.ReadDisks();
        var active = machine.SwapInUse();
        if (active.Count == 0) return new Result("");
        long Bytes(string d) => machine.SwapBytes(disks, d);
        string Kind(string d) => d.StartsWith("/dev/", StringComparison.Ordinal) ? "partition" : "file";
        if (args is ["-s"] or ["--summary"])
            return new Result("Filename\t\t\t\tType\t\tSize\t\tUsed\t\tPriority\n" + string.Concat(active.Select(d => $"{d.Path,-40}{Kind(d.Path)}\t{Bytes(d.Path) / 1024 - 4}\t\t0\t\t{d.Priority}\n")));
        // The kernel knows a volume by its number, and that is the name swapon shows.
        var volumes = disks.Volumes().Select(DiskSet.PathOf).ToList();
        string Shown(string d) => volumes.IndexOf(d) is var number and >= 0 ? $"/dev/dm-{number}" : d;
        var shown = args.FirstOrDefault(a => a.StartsWith("--show=", StringComparison.Ordinal))?[7..].ToUpperInvariant().Split(',') ?? ["NAME", "TYPE", "SIZE", "USED", "PRIO"];
        if (shown.FirstOrDefault(c => c is not ("NAME" or "TYPE" or "SIZE" or "USED" or "PRIO")) is { } unknown) return Fail($"swapon: unknown column: {unknown}");
        var raw = args.Contains("--bytes");
        List<string[]> rows = args.Contains("--noheadings") ? [] : [shown];
        rows.AddRange(active.Select(d => shown.Select(c => c switch
        {
            "NAME" => Shown(d.Path), "TYPE" => Kind(d.Path), "SIZE" => raw ? $"{Bytes(d.Path)}" : Binary(Bytes(d.Path)), "USED" => raw ? "0" : "0B", _ => $"{d.Priority}",
        }).ToArray()));
        // Sizes and priority stand against the right, as swapon prints them.
        return new Result(Aligned(rows, [.. Enumerable.Range(0, shown.Length).Where(i => shown[i] is "SIZE" or "USED" or "PRIO")]));
    }

    private Result ExamMountList(string? type)
    {
        return new Result(string.Concat(machine.MountTable().Where(m => OfType(m.Type, type)).Select(m => $"{m.Source} on {m.Folder} type {m.Type} ({m.Options})\n")));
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
        bool all = false, verbose = false;
        void With(string option) => options = options is null ? option : $"{options},{option}";
        args = OneByOne(args, "otLUTO");
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-t" or "--types" && i + 1 < args.Count) type = args[++i];
            else if (args[i] is "-o" or "--options" && i + 1 < args.Count) With(args[++i]);
            else if (args[i] is "-r" or "--read-only") With("ro");
            else if (args[i] is "-w" or "--rw" or "--read-write") With("rw");
            else if (args[i] is "-a" or "--all") all = true;
            else if (args[i] is "-v" or "--verbose") verbose = true;
            else if (args[i] is "-U" && i + 1 < args.Count) rest.Add("UUID=" + args[++i]);
            else if (args[i] is "-L" && i + 1 < args.Count) rest.Add("LABEL=" + args[++i]);
            else rest.Add(args[i]);

        // Said after something was mounted from a table that systemd has not read yet.
        string FstabHint() => machine.FstabChangedSinceRead() ? "mount: (hint) your fstab has been modified, but systemd still uses\n       the old version; use 'systemctl daemon-reload' to reload.\n" : "";
        if (all)
        {
            var errors = new StringBuilder(string.Concat(UnreadableLines(listed).Select(n => $"mount: {table}: parse error at line {n} -- ignored\n")));
            var (output, hint) = (new StringBuilder(), FstabHint());
            var (worked, failed) = (0, 0);
            foreach (var each in SimMachine.ReadFstab(listed))
            {
                void Tell(string what) { if (verbose) output.Append($"{each.Folder,-25}: {what}\n"); }
                if (each.Folder == "/" || each.Type is "swap" or "autofs" || each.Has("noauto") || !OfType(each.Type, type)) { Tell("ignored"); continue; }
                if (SimMachine.SystemEntry(each) || IsMounted(each)) { Tell("already mounted"); continue; }
                var why = machine.MountEntry(each);
                output.Append(hint);
                hint = "";
                if (why is null) { worked++; Tell("successfully mounted"); }
                // "nofail" only keeps a disk that is missing from counting as a mistake.
                else if (each.Has("nofail")) worked++;
                else { errors.Append(Said(why) + "\n"); failed++; }
            }
            // 64 says that some of them worked.
            return new Result(output.ToString(), failed == 0 ? 0 : worked == 0 ? 32 : 64, errors.ToString());
        }
        string Done(string what, string where) => verbose ? $"mount: {what} mounted on {where}.\n" : "";
        if (options?.Split(',').Contains("remount") == true && rest is [.., var mounted])
            return machine.Remount(Full(mounted), options) is { } unchanged ? Fail(Said(unchanged), 32) : new Result("");
        if (rest is [var one])
        {
            var full = one.Contains('=') ? one : Full(one);
            var entry = SimMachine.ReadFstab(listed).LastOrDefault(e => e.Folder == full || e.Spec == one || (disks.Resolve(e.Spec) is { Length: > 0 } d && d == disks.Resolve(full)));
            if (entry is null) return Fail($"mount: {one}: can't find in /etc/fstab.");
            if (entry.Folder is "/" or "/boot/efi") return Fail($"mount: {entry.Folder}: {(entry.Folder == "/" ? "/dev/vda4" : "/dev/vda2")} already mounted on {entry.Folder}.{more}", 32);
            var there = machine.Mounted().Count;
            return machine.MountEntry(entry) is { } why ? Fail(Said(why), 32)
                : new Result(Done(disks.Resolve(entry.Spec) is { Length: > 0 } from ? DiskSet.PathOf(from) : entry.Spec, entry.Folder), 0, machine.Mounted().Count > there ? FstabHint() : "");
        }
        if (rest is not [var source, var target]) return Fail("mount: bad usage\nTry 'mount --help' for more information.");
        var folder = Full(target);
        // "server:/folder" is a share. A device path may hold a ":" too, but begins with "/".
        var isShare = type is "nfs" or "nfs4" || type is null && !source.StartsWith('/') && source.Contains(':');
        if (isShare) return machine.MountNfs(source, folder, options ?? "defaults") is { } refused ? Fail(refused, 32) : new Result(Done(source, folder));
        var spec = source.Contains('=') ? source : Full(source);
        if (machine.Files.GetValueOrDefault(folder) is not { IsDirectory: true }) return Fail($"mount: {target}: mount point does not exist.\n       dmesg(1) may have more information after failed mount system call.", 32);
        if (disks.Resolve(spec) is not { Length: > 0 } device) return Fail($"mount: {target}: special device {source} does not exist.\n       dmesg(1) may have more information after failed mount system call.", 32);
        return machine.MountEntry(new(spec, folder, type ?? "auto", options ?? "defaults")) is { } error ? Fail(Said(error), 32) : new Result(Done(DiskSet.PathOf(device), folder));

        bool IsMounted(SimMachine.FstabEntry each) => each.IsShare ? machine.NetworkMounts().Any(m => m.Target == each.Folder.TrimEnd('/'))
            : disks.Resolve(each.Spec) is { Length: > 0 } its && machine.Mounted().Any(m => m.Device == its && m.Folder == each.Folder);
    }

    // "-av" is "-a -v", and "-oro" is "-o ro": letters written together, where those in "takesValue" have something behind them.
    private static List<string> OneByOne(List<string> args, string takesValue)
    {
        var apart = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not ['-', not '-', _, ..]) { apart.Add(args[i]); continue; }
            for (var j = 1; j < args[i].Length; j++)
            {
                apart.Add("-" + args[i][j]);
                if (!takesValue.Contains(args[i][j])) continue;
                if (j + 1 < args[i].Length) apart.Add(args[i][(j + 1)..]);
                break;
            }
        }
        return apart;
    }

    private Result ExamUmount(List<string> args)
    {
        var disks = machine.ReadDisks();
        var errors = new StringBuilder();
        bool Flag(char letter, string word) => args.Contains(word) || args.Any(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains(letter));
        var below = Flag('R', "--recursive") || Flag('l', "--lazy");
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (Flag('a', "--all"))
        {
            // Every filesystem of the spare disks, the last one first. "-t" keeps it to one type.
            var type = args.IndexOf("-t") is var at and >= 0 && at + 1 < args.Count ? args[at + 1] : null;
            names = [.. Enumerable.Reverse(machine.Mounted()).Where(m => type is null || m.Type == type).Select(m => m.Folder)];
        }
        if (names.Count == 0 && !Flag('a', "--all")) return Fail("umount: bad usage\nTry 'umount --help' for more information.");
        foreach (var named in names)
        {
            var full = Full(named);
            var device = named.Contains('=') ? disks.Resolve(named) : disks.Short(full);
            var share = machine.NetworkMounts().LastOrDefault(m => m.Target == full || m.Source == named).Target;
            var at = share ?? machine.Mounted().LastOrDefault(m => m.Folder == full || (device.Length > 0 && m.Device == device)).Folder;
            if (at is null) { errors.Append(device.Length > 0 || machine.Files.ContainsKey(full) ? $"umount: {named}: not mounted.\n" : $"umount: {named}: no mount point specified.\n"); continue; }
            var inside = Enumerable.Reverse(machine.Mounted()).Where(m => m.Folder.StartsWith(at + "/", StringComparison.Ordinal)).Select(m => m.Folder).ToList();
            var shares = machine.NetworkMounts().Where(m => m.Target.StartsWith(at + "/", StringComparison.Ordinal)).Select(m => m.Target).ToList();
            // A folder somebody works in, a swap file and another filesystem further down all keep it busy.
            var busy = Cwd == at || Cwd.StartsWith(at + "/", StringComparison.Ordinal)
                || machine.ActiveSwap().Any(s => s.StartsWith(at + "/", StringComparison.Ordinal)) || inside.Count + shares.Count > 0 && !below;
            if (busy)
            {
                errors.Append(share is null ? $"umount: {at}: target is busy.\n" : $"umount.nfs4: {at}: device is busy\n");
                continue;
            }
            foreach (var folder in shares) machine.UnmountNfs(folder);
            foreach (var folder in inside) machine.Detach(folder);
            if (share is null) machine.Detach(at);
            else machine.UnmountNfs(at);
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
            : [.. machine.MountTable().Select(m => (m.Folder, m.Source, m.Type, m.Options))];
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
        }
        var named = SwapNamed(args);
        if (named is null) return SwapShow([]);
        var device = disks.Resolve(named.Contains('=') ? named : Full(named));
        var file = device.Length == 0 && machine.Files.ContainsKey(Full(named));
        if (device.Length == 0 && named.Contains('=')) return Fail($"swapon: cannot find the device for {(args.Contains(named) ? named : named[(named.IndexOf('=') + 1)..])}", 255);
        var shown = file || device.Length == 0 ? named : DiskSet.PathOf(device);
        if (machine.ActiveSwap().Contains(file ? Full(named) : DiskSet.PathOf(device)) || (device.Length > 0 && Held(disks, device)))
            return Fail($"swapon: {shown}: swapon failed: Device or resource busy", 255);
        if (machine.SwapOn(device, file ? Full(named) : named, priority) is { } why) return Fail(why, 255);
        var open = file && (machine.Files[Full(named)].Mode & 0b111_111) != 0;
        return new Result("", 0, open ? $"swapon: {named}: insecure permissions 0{Convert.ToString(machine.Files[Full(named)].Mode, 8)}, 0600 suggested.\n" : "");
    }

    // "-L name" and "-U id" are other ways to write LABEL=name and UUID=id. A priority has its own value.
    private static string? SwapNamed(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-L" && i + 1 < args.Count) return "LABEL=" + args[i + 1];
            else if (args[i] is "-U" && i + 1 < args.Count) return "UUID=" + args[i + 1];
            else if (args[i] is "-p" or "--priority" or "-o" or "--options") i++;
            else if (!args[i].StartsWith('-')) return args[i];
        return null;
    }

    private Result ExamSwapoff(List<string> args)
    {
        var disks = machine.ReadDisks();
        if (args.Contains("-a") || args.Contains("--all")) { machine.SaveSwap([]); return new Result(""); }
        if (SwapNamed(args) is not { } named) return Fail("swapoff: bad usage\nTry 'swapoff --help' for more information.", 1);
        var device = disks.Resolve(named.Contains('=') ? named : Full(named));
        if (device.Length == 0 && named.Contains('=')) return Fail($"swapoff: cannot find the device for {named}", 4);
        if (device.Length == 0 && !machine.Files.ContainsKey(Full(named))) return Fail($"swapoff: {named}: swapoff failed: No such file or directory", 4);
        var path = device.Length > 0 ? DiskSet.PathOf(device) : Full(named);
        var active = machine.ActiveSwap();
        if (!active.Remove(path)) return Fail($"swapoff: {named}: swapoff failed: Invalid argument", 4);
        machine.SaveSwap(active);
        return new Result("");
    }
}
