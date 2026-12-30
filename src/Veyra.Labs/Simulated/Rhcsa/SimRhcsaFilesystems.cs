using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Making, checking, growing and labelling filesystems and swap space. The messages, the sizes and what is refused were
/// compared with a real Rocky Linux 10.3 server.
/// </summary>
public sealed partial class SimCommands
{
    private const string E2fs = " 1.47.1 (20-May-2024)\n";
    private const string FatVersion = "\nmkfs.fat 4.2 (2021-01-31)";

    private static bool IsExt(string? type) => type is "ext2" or "ext3" or "ext4";

    // ---- space ---------------------------------------------------------------------------------

    // Total and free KiB of new filesystems by size in MiB, as df showed them on the real server.
    private static readonly (double MiB, double Size, double Available)[] ExtSpace =
    [
        (20, 17849, 16402), (52, 44773, 41033), (100, 90333, 83151), (200, 186299, 171949), (300, 277623, 258153), (400, 373358, 348768),
        (508, 477010, 446891), (512, 498900, 462180), (640, 627724, 581828), (800, 788320, 730952), (1000, 989032, 921424), (1024, 996780, 927944),
        (1500, 1474600, 1381392), (2048, 1992552, 1871288), (3000, 2949248, 2779240), (5000, 4954112, 4681704),
    ];

    private static readonly (double MiB, double Used, double Unused)[] XfsUsed =
    [
        (300, 20304, 0), (400, 27372, 0), (500, 34444, 0), (512, 35312, 0), (640, 44352, 0), (800, 47512, 0), (1000, 51424, 0), (1024, 51928, 0),
        (1500, 61236, 0), (2048, 71988, 0), (3000, 90656, 0), (5000, 129888, 0),
    ];

    // Between two measured sizes the numbers lie on a straight line.
    private static (long First, long Second) Between((double MiB, double First, double Second)[] measured, double mib)
    {
        var at = Math.Clamp(Array.FindIndex(measured, m => m.MiB >= mib), 0, measured.Length - 1);
        if (mib > measured[^1].MiB) at = measured.Length - 1;
        var (high, low) = (measured[at], measured[Math.Max(at - 1, 0)]);
        if (at == 0) return ((long)(high.First * mib / high.MiB), (long)(high.Second * mib / high.MiB));
        var part = (mib - low.MiB) / (high.MiB - low.MiB);
        return ((long)(low.First + (high.First - low.First) * part), (long)(low.Second + (high.Second - low.Second) * part));
    }

    /// <summary>Total, used and available KiB of a filesystem on the spare disks.</summary>
    private (long Size, long Used, long Available) SpaceOn(DiskSet disks, string device)
    {
        var sig = disks.Signatures[device];
        var files = FilesOn(device);
        switch (sig.Type)
        {
            case "xfs":
                var total = sig.SizeMiB * 1024 - 65536;
                var used = Between(XfsUsed, sig.SizeMiB).First + files;
                return (total, used, Math.Max(0, total - used));
            case "vfat":
                var fat = sig.SizeMiB * 1024 * 998 / 1000;
                files += sig.SizeMiB >= 512 ? 4 : 0;
                return (fat, files, Math.Max(0, fat - files));
            default:
                var (size, available) = Between(ExtSpace, sig.SizeMiB);
                return (size, (sig.SmallBlocks ? 14 : 24) + files, Math.Max(0, available - files));
        }
    }

    // KiB of the files on a mounted filesystem, without those of a filesystem mounted further down.
    private long FilesOn(string device)
    {
        if (machine.Mounted().LastOrDefault(m => m.Device == device).Folder is not { } folder) return 0;
        var below = machine.Mounted().Where(m => m.Folder.StartsWith(folder + "/", StringComparison.Ordinal)).Select(m => m.Folder + "/").ToList();
        return machine.Files.Where(f => f.Key.StartsWith(folder + "/", StringComparison.Ordinal) && !below.Any(b => f.Key.StartsWith(b, StringComparison.Ordinal)))
            .Sum(f => Math.Max(f.Value.Size, f.Value.Content.Length)) / 1024;
    }

    // ---- making them ---------------------------------------------------------------------------

    private string? MountedAt(string device) => machine.Mounted().LastOrDefault(m => m.Device == device).Folder;

    private void Format(DiskSet disks, string device, string type, string label, bool pretend = false)
    {
        // A filesystem on the whole disk takes the place of its partitions.
        if (disks.FindDisk(device) is { } disk) disk.Clear(disks);
        disks.Overwrite(device, whole: type is not ("swap" or "vfat"));
        var mib = disks.Size(device) / DiskSet.MiB;
        var sig = new DiskSet.Signature { Type = type, Uuid = disks.NewUuid(type), Label = label, SizeMiB = mib, SmallBlocks = IsExt(type) && mib < 512 };
        disks.Signatures[device] = sig;
        if (pretend) return;
        machine.WriteDisks(disks);
        if (type != "swap") machine.PutOnVolume(sig.Uuid, "", "");
        if (IsExt(type)) machine.PutOnVolume(sig.Uuid, "lost+found/", "");
    }

    private Result Mkfs(string command, List<string> args, string stdin)
    {
        var disks = machine.ReadDisks();
        var type = command.Length > 4 ? command[5..] : "ext2";
        var label = "";
        bool force = false, quiet = false, pretend = false;
        string? named = null;
        if (command == "mkfs" && args.IndexOf("-t") is >= 0 and var at && at + 1 < args.Count)
        {
            type = args[at + 1];
            args.RemoveRange(at, 2);
        }
        var (alone, valued) = MkfsLetters(type);
        args = [.. args.SelectMany(a => Parted(a, valued))];
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not ['-', var letter])
            {
                if (!args[i].StartsWith('-')) named ??= args[i];
                continue;
            }
            if (!(alone + valued).Contains(letter)) return MkfsRefuses(type, letter, withoutValue: false);
            if (valued.Contains(letter) && ++i == args.Count) return MkfsRefuses(type, letter, withoutValue: true);
            if (letter == (type is "vfat" or "fat" ? 'n' : 'L')) label = args[i];
            force |= letter == (type switch { "xfs" => 'f', "vfat" or "fat" => 'I', _ => 'F' });
            quiet |= letter == 'q';
            // These two show what would be made, and make nothing.
            pretend |= letter == (type switch { "xfs" => 'N', "vfat" or "fat" => ' ', _ => 'n' });
        }
        // Two names for one program.
        if (type == "fat") type = "vfat";
        if (type is not ("xfs" or "ext4" or "ext3" or "ext2" or "vfat")) return Fail($"mkfs: failed to execute mkfs.{type}: No such file or directory");
        if (named is null) return Fail(type == "xfs" ? "no device name given in argument list" : $"mkfs.{type}: no device specified");

        var device = disks.Short(Full(named));
        var intro = IsExt(type) ? "mke2fs" + E2fs : "";
        if (device.Length == 0)
            return Fail(type switch
            {
                "xfs" => $"Error accessing specified device {named}: No such file or directory",
                "vfat" => $"mkfs.vfat: unable to open {named}: No such file or directory{FatVersion}",
                _ => $"{intro}The file {named} does not exist and no size was specified.",
            });
        var mounted = MountedAt(device) is not null;
        if (mounted || InUse(disks, device))
            return Fail(type switch
            {
                "xfs" => mounted ? $"mkfs.xfs: {named} contains a mounted filesystem" : $"mkfs.xfs: cannot open {named}: Device or resource busy",
                "vfat" => (mounted ? $"mkfs.vfat: {named} contains a mounted filesystem." : $"mkfs.vfat: unable to open {named}: Device or resource busy") + FatVersion,
                _ => intro + $"{named} is {(mounted || machine.ActiveSwap().Contains(DiskSet.PathOf(device)) ? "mounted" : "apparently in use by the system")}; will not make a filesystem here!",
            });

        var old = disks.Signatures.GetValueOrDefault(device);
        var table = disks.FindDisk(device) is { Table: not "none" } partitioned ? partitioned.Table : null;
        if (!force && type == "xfs" && (old is not null || table is not null))
            return Fail($"mkfs.xfs: {named} appears to contain {(table is not null ? $"a partition table ({table})" : $"an existing filesystem ({old!.Type})")}.\nmkfs.xfs: Use the -f option to force overwrite.");
        if (!force && type == "vfat" && disks.FindDisk(device) is { Parts.Count: > 0 })
            return Fail($"mkfs.vfat: Partitions or virtual mappings on device '{named}', not making filesystem (use -I to override){FatVersion}");
        if (type == "xfs" && disks.Size(device) < 300 * DiskSet.MiB) return Fail("Filesystem must be larger than 300MB.");
        if (type == "vfat" && label.Length > 11) return Fail("mkfs.vfat: Label can be no longer than 11 characters" + FatVersion);
        if (type == "xfs" && label.Length > 12) return Fail($"Invalid value {label} for -L option. ");

        Result Make()
        {
            var warning = "";
            if (IsExt(type) && label.Length > 16)
            {
                label = label[..16];
                warning = $"Warning: label too long; will be truncated to '{label}'\n";
            }
            if (type == "vfat" && label.Any(char.IsAsciiLetterLower)) warning = "mkfs.fat: Warning: lowercase labels might not work properly on some systems\n";
            Format(disks, device, type, label, pretend);
            var made = type switch { "vfat" => "mkfs.fat 4.2 (2021-01-31)\n", _ when quiet => "", "xfs" => XfsMade(named, disks.Size(device), !pretend), _ => intro + ExtMade(disks, device) };
            if (pretend && IsExt(type) && !quiet) made = made[..(made.IndexOf("\nAllocating", StringComparison.Ordinal) + 1)];
            return new Result(made, 0, warning);
        }
        // mke2fs asks before it writes over something, but only when somebody can answer.
        if (IsExt(type) && !force && (old is not null || table is not null) && stdin.Length == 0)
        {
            var found = table is not null ? $"Found a {table} partition table in {named}\n"
                : $"{named} contains a {old!.Type} file system{(old.Label.Length > 0 ? $" labelled '{old.Label}'" : "")}\n";
            Wait($"{intro}{found}Proceed anyway? (y,N) ", line =>
            {
                EndWait();
                intro = "";
                return line.TrimStart().StartsWith("y", StringComparison.OrdinalIgnoreCase) ? Make() : new Result("", 1);
            });
            return new Result("");
        }
        return Make();
    }

    // Letters may stand together, and a value right behind its letter: -qf, -Ldata.
    private static IEnumerable<string> Parted(string word, string valued)
    {
        if (word.Length < 3 || word[0] != '-' || word[1] == '-') return [word];
        var letters = word[1..].TakeWhile(c => !valued.Contains(c)).Count();
        var parts = word[1..].Take(letters + 1).Select(c => $"-{c}");
        return letters + 2 < word.Length ? parts.Append(word[(letters + 2)..]) : parts;
    }

    private static string XfsMade(string named, long bytes, bool made = true)
    {
        var blocks = bytes / 4096;
        return $"meta-data={named,-22} isize=512    agcount=4, agsize={(blocks + 3) / 4} blks\n"
            + "         =                       sectsz=512   attr=2, projid32bit=1\n"
            + "         =                       crc=1        finobt=1, sparse=1, rmapbt=1\n"
            + "         =                       reflink=1    bigtime=1 inobtcount=1 nrext64=1\n"
            + "         =                       exchange=0   metadir=0\n"
            + $"data     =                       bsize=4096   blocks={blocks}, imaxpct=25\n"
            + "         =                       sunit=0      swidth=0 blks\n"
            + "naming   =version 2              bsize=4096   ascii-ci=0, ftype=1, parent=0\n"
            + "log      =internal log           bsize=4096   blocks=16384, version=2\n"
            + "         =                       sectsz=512   sunit=0 blks, lazy-count=1\n"
            + "realtime =none                   extsz=4096   blocks=0, rtextents=0\n"
            + "         =                       rgcount=0    rgsize=0 extents\n"
            + "         =                       zoned=0      start=0 reserved=0\n"
            + (made ? "Discarding blocks...Done.\n" : "");
    }

    private static string ExtMade(DiskSet disks, string device)
    {
        var sig = disks.Signatures[device];
        var (blocks, inodes, perGroup) = ExtNumbers(sig, disks.Size(device));
        // Copies of the superblock are in group 1 and in the groups that are powers of 3, 5 and 7.
        var groups = (blocks + perGroup - 1) / perGroup;
        var copies = new SortedSet<long> { 1 };
        foreach (var number in new[] { 3, 5, 7 }) for (long power = number; power < groups; power *= number) copies.Add(power);
        var journal = blocks switch { < 32768 => 1024, < 262144 => 4096, < 524288 => 8192, _ => 16384 };
        return $"Creating filesystem with {blocks} {sig.BlockKiB}k blocks and {inodes} inodes\nFilesystem UUID: {sig.Uuid}\n"
            + (groups > 1 ? $"Superblock backups stored on blocks: \n\t{string.Join(", ", copies.Where(c => c < groups).Select(c => c * perGroup + (sig.SmallBlocks ? 1 : 0)))}\n" : "")
            + "\nAllocating group tables: done                            \nWriting inode tables: done                            \n"
            + (sig.Type == "ext2" ? "" : $"Creating journal ({journal} blocks): done\n") + "Writing superblocks and filesystem accounting information: done\n\n";
    }

    private static (long Blocks, long Inodes, long PerGroup) ExtNumbers(DiskSet.Signature sig, long bytes)
    {
        var blocks = bytes / (sig.BlockKiB * 1024);
        long perGroup = sig.SmallBlocks ? 8192 : 32768;
        var groups = Math.Max(1, (blocks + perGroup - 1) / perGroup);
        // One inode for every 16 KiB, or every 4 KiB on a small filesystem, in whole blocks of the inode table.
        var each = Math.Ceiling((double)(blocks * sig.BlockKiB * 1024 / (sig.SmallBlocks ? 4096 : 16384)) / groups);
        var step = sig.SmallBlocks ? 8 : 16;
        return (blocks, (long)Math.Ceiling(each / step) * step * groups, perGroup);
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
        if (named is null) return Fail("mkswap: error: Nowhere to set up swap on?\nTry 'mkswap --help' for more information.");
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
        var device = disks.Short(Full(named));
        if (device.Length == 0)
            return machine.Files.ContainsKey(Full(named)) ? SwapFile(named, label) : Fail($"mkswap: cannot open {named}: No such file or directory");
        if (MountedAt(device) is not null || machine.ActiveSwap().Contains(DiskSet.PathOf(device))) return Fail($"mkswap: error: {named} is mounted; will not make swapspace");
        if (InUse(disks, device)) return Fail($"mkswap: cannot open {named}: Device or resource busy");
        var warning = disks.FindDisk(device) is { Table: not "none" } disk ? $"mkswap: {named}: warning: don't erase bootbits sectors\n        ({disk.Table} partition table detected). Use -f to force.\n"
            : disks.Signatures.GetValueOrDefault(device) is { } old ? $"mkswap: {named}: warning: wiping old {old.Type} signature.\n" : "";
        Format(disks, device, "swap", label);
        return new Result(SwapMade(disks.Size(device) - 4096, label, disks.Signatures[device].Uuid), 0, warning);
    }

    private static string SwapMade(long bytes, string label, string uuid)
    {
        var size = Binary(bytes, "BKMGT");
        return $"Setting up swapspace version 1, size = {size[..^1]} {size[^1]}iB ({bytes} bytes)\n{(label.Length > 0 ? $"LABEL={label}, " : "no label, ")}UUID={uuid}\n";
    }

    private Result SwapFile(string named, string label)
    {
        var path = Full(named);
        var file = machine.Files[path];
        if (file.IsDirectory) return Fail($"mkswap: {named}: Is a directory");
        if (machine.ActiveSwap().Contains(path)) return Fail($"mkswap: error: {named} is mounted; will not make swapspace");
        if (file.Size < 40 * 1024) return Fail("mkswap: error: swap area needs to be at least 40 KiB");
        var uuid = machine.ReadDisks().NewUuid("swap" + path);
        var open = (file.Mode & 0b111_111) != 0 ? $"mkswap: {named}: insecure permissions 0{Convert.ToString(file.Mode, 8)}, fix with: chmod 0600 {named}\n" : "";
        file.Content = $"{SimMachine.SwapMark}{uuid}\t{label}\n";
        return new Result(SwapMade(file.Size - 4096, label, uuid), 0, open);
    }

    // ---- taking them off -----------------------------------------------------------------------

    // Where a signature is, how many bytes are erased and what they are.
    private static readonly Dictionary<string, (long Offset, string Bytes)[]> SignatureBytes = new(StringComparer.Ordinal)
    {
        ["xfs"] = [(0, "58 46 53 42")], ["ext2"] = [(0x438, "53 ef")], ["ext3"] = [(0x438, "53 ef")], ["ext4"] = [(0x438, "53 ef")],
        ["swap"] = [(0xff6, "53 57 41 50 53 50 41 43 45 32")], ["LVM2_member"] = [(0x218, "4c 56 4d 32 20 30 30 31")],
        ["vfat"] = [(0x52, "46 41 54 33 32 20 20 20"), (0, "eb"), (0x1fe, "55 aa")], ["dos"] = [(0x1fe, "55 aa")],
        ["gpt"] = [(0x200, "45 46 49 20 50 41 52 54"), (DiskSet.DiskSectors * DiskSet.Sector - 512, "45 46 49 20 50 41 52 54"), (0x1fe, "55 aa")],
    };

    private Result Wipefs(List<string> args)
    {
        var disks = machine.ReadDisks();
        bool Flag(char letter, string word) => args.Contains(word) || args.Any(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains(letter));
        bool all = Flag('a', "--all"), quiet = Flag('q', "--quiet");
        var output = new StringBuilder();
        var rows = new List<string[]>();
        foreach (var named in args.Where(a => !a.StartsWith('-')))
        {
            if (disks.Short(Full(named)) is not { Length: > 0 } device) return new Result(output.ToString(), 1, $"wipefs: error: {named}: probing initialization failed: No such file or directory\n");
            var sig = disks.Signatures.GetValueOrDefault(device);
            var disk = disks.FindDisk(device);
            var type = sig?.Type ?? (disk is { Table: not "none" } ? disk.Table : null);
            if (!all)
            {
                foreach (var (offset, _) in type is null ? [] : SignatureBytes[type])
                    rows.Add([device.Split('/')[^1], $"0x{offset:x}", type == "gpt" && offset == 0x1fe ? "PMBR" : type!, sig?.Uuid ?? "", sig?.Label ?? ""]);
                continue;
            }
            // On the real server -f goes ahead even here and breaks what is in use. The practice server does not let it.
            if (InUse(disks, device)) return new Result(output.ToString(), 1, $"wipefs: error: {named}: probing initialization failed: Device or resource busy\n");
            foreach (var (offset, bytes) in type is null ? [] : SignatureBytes[type])
                output.Append($"{named}: {(bytes.Length == 2 ? "1 byte was" : $"{(bytes.Length + 1) / 3} bytes were")} erased at offset 0x{offset:x8} ({(type == "gpt" && offset == 0x1fe ? "PMBR" : type)}): {bytes}\n");
            if (sig is null && type is not null) output.Append($"{named}: calling ioctl to re-read partition table: Success\n");
            disks.Overwrite(device, whole: false);
            disk?.Clear(disks);
        }
        if (!all) return new Result(rows.Count == 0 ? "" : Columns([["DEVICE", "OFFSET", "TYPE", "UUID", "LABEL"], .. rows]));
        machine.WriteDisks(disks);
        return new Result(quiet ? "" : output.ToString());
    }

    // ---- size ----------------------------------------------------------------------------------

    private Result XfsGrow(List<string> args)
    {
        var disks = machine.ReadDisks();
        var named = args.LastOrDefault(a => !a.StartsWith('-')) ?? "";
        var full = Full(named);
        var device = disks.Short(full);
        if (device.Length == 0) device = machine.Mounted().LastOrDefault(m => m.Folder == full).Device ?? "";
        if (device.Length == 0 && !machine.Files.ContainsKey(full)) return Fail($"xfs_growfs: path resolution failed for {named}: No such file or directory");
        if (!machine.Mounted().Any(m => m.Device == device && m.Type == "xfs")) return Fail($"xfs_growfs: {named} is not a mounted XFS filesystem");
        var sig = disks.Signatures[device];
        var before = sig.SizeMiB;
        var now = disks.Size(device) / DiskSet.MiB;
        var shape = XfsMade(DiskSet.PathOf(device), before * DiskSet.MiB, made: false);
        if (before >= now) return new Result(shape);
        sig.SizeMiB = now;
        machine.WriteDisks(disks);
        return new Result($"{shape}data blocks changed from {before * 256} to {now * 256}\n");
    }

    private Result Resize2fs(List<string> args)
    {
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        const string intro = "resize2fs" + E2fs;
        if (words.Count == 0) return Fail("Usage: resize2fs [-d debug_flags] [-f] [-F] [-M] [-P] [-p] device [-b|-s|new_size] [-S RAID-stride] [-z undo_file]\n");
        var disks = machine.ReadDisks();
        var named = words[0];
        var device = disks.Short(Full(named));
        if (device.Length == 0)
            return Fail($"{intro}open: {(machine.Files.GetValueOrDefault(Full(named)) is { IsDirectory: true } ? "Is a directory" : "No such file or directory")} while opening {named}");
        var sig = disks.Signatures.GetValueOrDefault(device);
        if (sig is null || !IsExt(sig.Type))
            return Fail($"{intro}resize2fs: Bad magic number in super-block while trying to open {named}\n{(sig is null ? "Couldn't find valid filesystem superblock." : $"{named} contains a {sig.Type} file system{(sig.Label.Length > 0 ? $" labelled '{sig.Label}'" : "")}")}");

        var room = disks.Size(device) / DiskSet.MiB;
        var wanted = room;
        if (words.Count > 1)
        {
            // A plain number counts blocks of the filesystem.
            var bytes = char.IsAsciiDigit(words[1][^1]) ? long.TryParse(words[1], out var blocks) ? blocks * sig.BlockKiB * 1024 : null : ByteCount(words[1].ToUpperInvariant());
            if (bytes is not > 0) return Fail($"{intro}resize2fs: Invalid new size: {words[1]}\n");
            wanted = bytes.Value / DiskSet.MiB;
            long Blocks(long mib) => mib * 1024 / sig.BlockKiB;
            if (wanted > room && !args.Contains("-f"))
                return Fail($"{intro}The containing partition (or device) is only {Blocks(room)} ({sig.BlockKiB}k) blocks.\nYou requested a new size of {Blocks(wanted)} blocks.\n");
            wanted = Math.Min(wanted, room);
        }
        var mounted = MountedAt(device);
        if (mounted is null && sig.Unchecked && !args.Contains("-f")) return Fail($"{intro}Please run 'e2fsck -f {named}' first.\n");
        if (wanted == sig.SizeMiB) return new Result($"The filesystem is already {wanted * 1024 / sig.BlockKiB} ({sig.BlockKiB}k) blocks long.  Nothing to do!\n\n", 0, intro);
        if (mounted is not null && wanted < sig.SizeMiB)
            return Fail($"{intro}Filesystem at {named} is mounted on {mounted}; on-line resizing required\nresize2fs: On-line shrinking not supported");
        // What is in use has to fit: the files, and the tables of the filesystem itself.
        if (wanted < sig.SizeMiB && wanted < 8) return Fail($"{intro}resize2fs: New size smaller than minimum ({8 * 1024 / sig.BlockKiB})\n");
        sig.SizeMiB = wanted;
        machine.WriteDisks(disks);
        return new Result(Resized(Full(named), sig, mounted));
    }

    // ---- checking ------------------------------------------------------------------------------

    private Result Fsck(string command, List<string> args)
    {
        var disks = machine.ReadDisks();
        var named = args.LastOrDefault(a => !a.StartsWith('-') && a is not ("ext4" or "ext3" or "ext2" or "xfs" or "vfat"));
        var front = command == "fsck" ? "fsck from util-linux 2.40.2\n" : "";
        if (named is null) return command == "fsck" ? new Result(front) : Fail($"Usage: {command} [-panyrcdfktvDFV] [-b superblock] [-B blocksize]\n\t\t[-l|-L bad_blocks_file] [-C fd] [-j external_journal]\n\t\t[-E extended-options] [-z undo_file] device", 16);
        var device = named.Contains('=') ? disks.Resolve(named) : disks.Short(Full(named));
        var sig = disks.Signatures.GetValueOrDefault(device);
        if (command == "xfs_repair")
        {
            if (device.Length == 0) return Fail($"{named}: No such file or directory\n\nfatal error -- couldn't initialize XFS library");
            if (MountedAt(device) is not null) return Fail($"xfs_repair: {named} contains a mounted filesystem\n\nfatal error -- couldn't initialize XFS library");
            if (InUse(disks, device)) return Fail($"xfs_repair: cannot open {named}: Device or resource busy");
            if (sig?.Type != "xfs") return new Result("Phase 1 - find and verify superblock...\n", 1, "bad primary superblock - bad magic number !!!\n\nattempting to find secondary superblock...\nSorry, could not find valid secondary superblock\nExiting now.\n");
            return new Result("Phase 1 - find and verify superblock...\nPhase 2 - using internal log\n        - zero log...\n        - scan filesystem freespace and inode maps...\n        - found root inode chunk\n"
                + "Phase 3 - for each AG...\n        - process known inodes and perform inode discovery...\n        - process newly discovered inodes...\nPhase 4 - check for duplicate blocks...\n"
                + (args.Contains("-n") ? "No modify flag set, skipping phase 5\n" : "Phase 5 - rebuild AG headers and trees...\n        - reset superblock...\n")
                + "Phase 6 - check inode connectivity...\n        - traversing filesystem ...\n        - traversal finished ...\n        - moving disconnected inodes to lost+found ...\n"
                + (args.Contains("-n") ? "Phase 7 - verify link counts...\nNo modify flag set, skipping filesystem flush and exiting.\n" : "Phase 7 - verify and correct link counts...\ndone\n"));
        }
        if (command == "fsck" && sig?.Type == "xfs")
            return new Result(front + "If you wish to check the consistency of an XFS filesystem or\nrepair a damaged filesystem, see xfs_repair(8).\n");
        front += "e2fsck" + E2fs;
        if (device.Length == 0) return Fail($"{front}e2fsck: No such file or directory while trying to open {named}\nPossibly non-existent device?", 8);
        if (MountedAt(device) is not null) return Fail($"{front}{named} is mounted.\ne2fsck: Cannot continue, aborting.\n\n", 8);
        if (InUse(disks, device)) return Fail($"{front}{named} is in use.\ne2fsck: Cannot continue, aborting.\n\n", 8);
        if (sig is null || !IsExt(sig.Type))
            return Fail($"{front}ext2fs_open2: Bad magic number in super-block\ne2fsck: Superblock invalid, trying backup blocks...\ne2fsck: Bad magic number in super-block while trying to open {named}\n\n"
                + "The superblock could not be read or does not describe a valid ext2/ext3/ext4\nfilesystem.", 8);
        var (blocks, inodes, _) = ExtNumbers(sig, sig.SizeMiB * DiskSet.MiB);
        var files = machine.Files.Count(f => f.Key.StartsWith($"vol:{sig.Uuid}/", StringComparison.Ordinal));
        var used = blocks - Between(ExtSpace, sig.SizeMiB).First / sig.BlockKiB + files;
        var name = sig.Label.Length > 0 ? sig.Label : named;
        var full = args.Any(a => a.StartsWith('-') && a.Contains('f') && !a.StartsWith("--", StringComparison.Ordinal));
        if (!full) return new Result($"{name}: clean, {11 + files}/{inodes} files, {used}/{blocks} blocks\n", 0, front);
        if (sig.Unchecked && !args.Contains("-n"))
        {
            sig.Unchecked = false;
            machine.WriteDisks(disks);
        }
        return new Result("Pass 1: Checking inodes, blocks, and sizes\nPass 2: Checking directory structure\nPass 3: Checking directory connectivity\nPass 4: Checking reference counts\n"
            + $"Pass 5: Checking group summary information\n{name}: {11 + files}/{inodes} files (0.0% non-contiguous), {used}/{blocks} blocks\n", 0, front);
    }

    // ---- labels and ids ------------------------------------------------------------------------

    private Result Relabel(string command, List<string> args)
    {
        var disks = machine.ReadDisks();
        var named = args.LastOrDefault() ?? "";
        string? label = null, uuid = null;
        if (command is "e2label" or "fatlabel") (named, label) = args.Where(a => !a.StartsWith('-')).ToList() is [var d, var l] ? (d, l) : (named, null);
        else if (args is ["-L", var given, _]) label = given;
        else if (args is [['-', 'L', .. var joined], _]) label = joined;
        else if (args is ["-U", var id, _]) uuid = id;
        var intro = command == "tune2fs" ? "tune2fs" + E2fs : "";
        var device = disks.Short(Full(named));
        if (device.Length == 0)
            return Fail(command switch
            {
                "xfs_admin" => $"{named}: No such file or directory\n\nfatal error -- couldn't initialize XFS library",
                "fatlabel" => "open: No such file or directory",
                _ => $"{intro}{command}: No such file or directory while trying to open {named}\nCouldn't find valid filesystem superblock.",
            });
        var sig = disks.Signatures.GetValueOrDefault(device);
        if (command == "xfs_admin" && sig?.Type != "xfs")
            return Fail($"xfs_admin: {named} is not a valid XFS filesystem (unexpected SB magic number 0x00000000)\nUse -F to force a read attempt.");
        if (command == "fatlabel" && sig?.Type != "vfat") return Fail("Logical sector size is zero.");
        if (command is "e2label" or "tune2fs" && !IsExt(sig?.Type))
            return Fail($"{intro}{command}: Bad magic number in super-block while trying to open {named}\n{(sig is null ? "Couldn't find valid filesystem superblock." : $"{named} contains a {sig.Type} file system{(sig.Label.Length > 0 ? $" labelled '{sig.Label}'" : "")}")}");

        var mounted = MountedAt(device) is not null;
        if (uuid is not null)
        {
            if (command == "xfs_admin" && mounted) return Fail($"xfs_admin: {named} contains a mounted filesystem\n\nfatal error -- couldn't initialize XFS library");
            if (command == "tune2fs" && (sig!.Unchecked || mounted)) return Fail(intro + "\nThis operation requires a freshly checked filesystem.\n\nPlease run e2fsck -f on the filesystem.\n");
            if (uuid is "random" or "generate" or "time") uuid = disks.NewUuid(sig!.Type);
            else if (!Guid.TryParse(uuid, out _)) return Fail(command == "xfs_admin" ? "invalid UUID" : intro + "Invalid UUID format");
            machine.RenameVolume(sig!.Uuid, uuid);
            sig.Uuid = uuid;
            machine.WriteDisks(disks);
            return new Result(command == "xfs_admin" ? $"Clearing log and setting UUID\nwriting all SBs\nnew UUID = {uuid}\n" : intro);
        }
        if (label is null)
            return args.FirstOrDefault() switch
            {
                _ when command is "e2label" or "fatlabel" => new Result(sig!.Label + "\n"),
                "-l" when command == "xfs_admin" => new Result($"label = \"{sig!.Label}\"\n"),
                "-u" when command == "xfs_admin" => new Result($"UUID = {sig!.Uuid}\n"),
                "-l" => new Result(intro + ExtSettings(sig!)),
                _ => Fail($"{command}: the practice server supports -L LABEL, -U UUID and -l here"),
            };

        var warning = "";
        var longest = command switch { "xfs_admin" => 12, "fatlabel" => 11, _ => 16 };
        if (command == "fatlabel" && label.Length > longest) return Fail("fatlabel: labels can be no longer than 11 characters");
        if (label.Length > longest)
        {
            warning = command == "xfs_admin" ? $"xfs_admin: truncating label length from {label.Length} to {longest}\n" : "Warning: label too long, truncating.\n";
            label = label[..longest];
        }
        // xfs_admin takes "--" to remove a label.
        if (command == "xfs_admin" && label == "--") label = "";
        sig!.Label = label;
        machine.WriteDisks(disks);
        return new Result(command switch { "xfs_admin" when mounted => $"label = \"{label}\"\n", "xfs_admin" => $"writing all SBs\nnew label = \"{label}\"\n", _ => intro }, 0, warning);
    }

    // The part of "tune2fs -l" that says what the filesystem is.
    private static string ExtSettings(DiskSet.Signature sig)
    {
        var (blocks, inodes, perGroup) = ExtNumbers(sig, sig.SizeMiB * DiskSet.MiB);
        return $"Filesystem volume name:   {(sig.Label.Length > 0 ? sig.Label : "<none>")}\nLast mounted on:          <not available>\nFilesystem UUID:          {sig.Uuid}\nFilesystem magic number:  0xEF53\n"
            + $"Filesystem revision #:    1 (dynamic)\nFilesystem state:         clean\nErrors behavior:          Continue\nFilesystem OS type:       Linux\nInode count:              {inodes}\n"
            + $"Block count:              {blocks}\nReserved block count:     {blocks / 20}\nBlock size:               {sig.BlockKiB * 1024}\nBlocks per group:         {perGroup}\nInode size:               256\n";
    }
}
