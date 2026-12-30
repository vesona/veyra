using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>parted and fdisk on the practice server.</summary>
public sealed partial class SimCommands
{
    private const long LastAligned = DiskSet.DiskSectors - 2048 - 1;

    // ---- parted --------------------------------------------------------------------------------

    private Result Parted(List<string> args)
    {
        if (args is ["--version"] or ["-v"]) return new Result("parted (GNU parted) 3.6\n");
        var script = args.Count > 0 && args[0] is "-s" or "--script";
        var rest = args.SkipWhile(a => a.StartsWith('-')).ToList();
        if (args.Any(a => a is "-l" or "--list")) return PartedList(machine.ReadDisks());
        if (rest.Count == 0) return Fail("parted: name a disk, for example: parted /dev/vdb");
        var disks = machine.ReadDisks();
        if (disks.FindDisk(Full(rest[0])) is not { } disk) return Fail($"Error: Could not stat device {rest[0]} - No such file or directory.");
        var name = disk.Name;
        var words = rest.Skip(1).ToList();
        if (words.Count > 0)
        {
            var output = PartedRun(name, words, out var failed);
            // A disk without a table is an error for scripts only.
            if (!script && words[0] is "print" or "p" && disk.Table == "none") failed = false;
            if (!script && !failed && words.Exists(w => w is "mklabel" or "mktable" or "mkpart" or "rm" or "resizepart" or "name" or "set")) output += "Information: You may need to update /etc/fstab.\n\n";
            return new Result(output, failed ? 1 : 0);
        }
        var unit = "";
        Result Step(string line)
        {
            var typed = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (typed is ["quit" or "q"])
            {
                EndWait();
                return new Result("Information: You may need to update /etc/fstab.\n\n");
            }
            if (typed is ["unit" or "u", var u]) { unit = u; return new Result(""); }
            if (typed is [] ) return new Result("");
            if (typed is ["help"]) return new Result("  mklabel gpt|msdos\n  mkpart NAME [FS] START END\n  print [free]\n  rm NUMBER\n  set NUMBER lvm|swap on\n  unit MiB|GiB\n  quit\n");
            if (typed[0] is "print" && unit.Length > 0) typed = ["unit", unit, .. typed];
            return new Result(PartedRun(name, typed, out _));
        }
        Wait("(parted) ", Step);
        return new Result($"GNU Parted 3.6\nUsing {DiskSet.PathOf(name)}\nWelcome to GNU Parted! Type 'help' to view a list of commands.\n");
    }

    private const string PartedUsage = """
        Usage: parted [OPTION]... [DEVICE [COMMAND [PARAMETERS]...]...]
        Apply COMMANDs with PARAMETERS to DEVICE.  If no COMMAND(s) are given, run in
        interactive mode.

        OPTIONs:
          -h, --help                      displays this help message
          -l, --list                      lists partition layout on all block devices
          -s, --script                    never prompts for user intervention
          -v, --version                   displays the version

        COMMANDs:
          align-check TYPE N                       check partition N for TYPE(min|opt) alignment
          mklabel,mktable LABEL-TYPE               create a new disklabel (partition table)
          mkpart PART-TYPE [FS-TYPE] START END     make a partition
          name NUMBER NAME                         name partition NUMBER as NAME
          print [devices|free|list,all]            display the partition table, or available devices, or free space, or all found partitions
          quit                                     exit program
          resizepart NUMBER END                    resize partition NUMBER
          rm NUMBER                                delete partition NUMBER
          set NUMBER FLAG STATE                    change the FLAG on partition NUMBER
          unit UNIT                                set the default unit to UNIT

        """;

    // parted -l: the disk the server starts from, then the others.
    private Result PartedList(DiskSet disks)
    {
        var text = new StringBuilder("Model: Virtio Block Device (virtblk)\nDisk /dev/vda: 21.5GB\nSector size (logical/physical): 512B/512B\nPartition Table: gpt\nDisk Flags: \n\n");
        text.Append(PartedTable(
        [
            ["Number", "Start", "End", "Size", "File system", "Name", "Flags"],
            [" 1", "1049kB", "3146kB", "2097kB", "", "", "bios_grub"],
            [" 2", "3146kB", "213MB", "210MB", "fat16", "", "boot, esp"],
            [" 3", "213MB", "2360MB", "2147MB", "linux-swap(v1)", "", "swap"],
            [" 4", "2360MB", "21.5GB", "19.1GB", "xfs", "", ""],
        ])).Append("\n\n");
        foreach (var disk in disks.All) text.Append(PartedPrint(disks, disk, "", false)).Append('\n');
        return new Result(text.ToString());
    }

    private string PartedRun(string name, List<string> words, out bool failed)
    {
        failed = false;
        var output = new StringBuilder();
        var unit = "";
        for (var i = 0; i < words.Count && !failed; i++)
        {
            var disks = machine.ReadDisks();
            var disk = disks.FindDisk(name)!;
            switch (words[i])
            {
                case "unit" or "u" when i + 1 < words.Count: unit = words[++i]; break;
                case "print" or "p":
                    var free = i + 1 < words.Count && words[i + 1] == "free";
                    if (free) i++;
                    output.Append(PartedPrint(disks, disk, unit, free));
                    failed = disk.Table == "none";
                    break;
                case "mklabel" or "mktable" when i + 1 < words.Count:
                    var table = words[++i];
                    if (table is not ("gpt" or "msdos" or "dos")) { output.Append($"Error: the simulated parted makes gpt and msdos labels only.\n"); failed = true; break; }
                    if (disk.Parts.Any(p => InUse(disks, name + p.Number))) { output.Append($"Error: Partition(s) on {DiskSet.PathOf(name)} are being used.\n"); failed = true; break; }
                    foreach (var p in disk.Parts) disks.Leave(name + p.Number);
                    disk.Parts.Clear();
                    disks.Overwrite(name, whole: false);
                    disk.Table = table == "gpt" ? "gpt" : "dos";
                    machine.WriteDisks(disks);
                    break;
                case "mkpart":
                    var left = words.Count - i - 1;
                    if (disk.Table == "none") { output.Append($"Error: {DiskSet.PathOf(name)}: unrecognised disk label\n"); failed = true; break; }
                    if (left < 3) { failed = true; break; }
                    var label = words[++i];
                    if (disk.Table == "dos" && label != "primary")
                    {
                        output.Append(label is "extended" or "logical" ? "Error: the practice server makes primary partitions on an msdos disk. Use gpt for more than four.\n"
                            : $"parted: invalid token: {label}\nError: Expecting a partition type.\n");
                        failed = true;
                        break;
                    }
                    // The filesystem type is optional: what follows the name is one unless it reads as a place on the disk.
                    var fs = left >= 4 && PartedSectors(words[i + 1], true) is null ? words[++i] : "";
                    var (from, to) = (words[++i], words[++i]);
                    if (Place(disk, from, to, null, output) is not var (first, last)) { failed = true; break; }
                    var number = Enumerable.Range(1, 128).First(n => disk.Parts.All(p => p.Number != n));
                    if (disk.Table == "dos" && number > 4) { output.Append("Error: Too many primary partitions.\n"); failed = true; break; }
                    disk.Parts.Add(new()
                    {
                        Number = number, Start = first, Sectors = last - first + 1, Name = disk.Table == "gpt" ? label : "",
                        Type = fs.StartsWith("linux-swap", StringComparison.Ordinal) ? "swap"
                            : disk.Table == "gpt" && fs is "fat16" or "fat32" or "ntfs" ? "msftdata" : "linux",
                    });
                    disks.Find(name + number);
                    machine.WriteDisks(disks);
                    break;
                case "resizepart" when i + 2 < words.Count:
                    var grown = disk.Parts.FirstOrDefault(p => p.Number.ToString(CultureInfo.InvariantCulture) == words[i + 1]);
                    var until = words[i + 2];
                    i += 2;
                    if (grown is null) { output.Append("Error: Partition doesn't exist.\n"); failed = true; break; }
                    if (Place(disk, $"{grown.Start}s", until, grown, output) is not var (_, end)) { failed = true; break; }
                    if (end < grown.End) { output.Append("Warning: Shrinking a partition can cause data loss, are you sure you want to continue?\n"); failed = true; break; }
                    grown.Sectors = end - grown.Start + 1;
                    machine.WriteDisks(disks);
                    break;
                case "name" when i + 2 < words.Count:
                    var named = disk.Parts.FirstOrDefault(p => p.Number.ToString(CultureInfo.InvariantCulture) == words[i + 1]);
                    i += 2;
                    if (named is null) { output.Append("Error: Partition doesn't exist.\n"); failed = true; break; }
                    if (disk.Table != "gpt") { output.Append("Error: msdos disk labels do not support partition names.\n"); failed = true; break; }
                    named.Name = words[i];
                    machine.WriteDisks(disks);
                    break;
                case "rm" when i + 1 < words.Count:
                    var gone = disk.Parts.FirstOrDefault(p => p.Number.ToString(CultureInfo.InvariantCulture) == words[i + 1]);
                    i++;
                    if (gone is null) { output.Append("Error: Partition doesn't exist.\n"); failed = true; break; }
                    if (InUse(disks, name + gone.Number)) { output.Append($"Warning: Partition {DiskSet.PathOf(name)}{gone.Number} is being used. Are you sure you want to continue?\n"); failed = true; break; }
                    disks.Leave(name + gone.Number);
                    disk.Parts.Remove(gone);
                    machine.WriteDisks(disks);
                    break;
                case "set" when i + 3 < words.Count:
                    var marked = disk.Parts.FirstOrDefault(p => p.Number.ToString(CultureInfo.InvariantCulture) == words[i + 1]);
                    var (flag, on) = (words[i + 2], words[i + 3]);
                    i += 3;
                    if (marked is null) { output.Append("Error: Partition doesn't exist.\n"); failed = true; break; }
                    if (flag is "boot" && disk.Table == "gpt") flag = "esp";
                    if (flag is not ("lvm" or "swap" or "msftdata" or "esp") || flag is "esp" && disk.Table != "gpt")
                    {
                        output.Append($"Error: the simulated parted sets the lvm, swap, msftdata and (on gpt) esp flags only.\n");
                        failed = true;
                        break;
                    }
                    if (on == "on") marked.Type = flag;
                    else if (marked.Type == flag) marked.Type = "linux";
                    machine.WriteDisks(disks);
                    break;
                case "align-check": i += 2; output.Append($"{words[i]} aligned\n"); break;
                default:
                    // parted explains itself and does not call this an error.
                    output.Append(PartedUsage);
                    return output.ToString();
            }
        }
        return output.ToString();
    }

    /// <summary>Whether a device, or a partition on it, is mounted, swapped to or part of a volume group.</summary>
    private bool InUse(DiskSet disks, string device) =>
        Held(disks, device) || (disks.FindDisk(device)?.Parts.Any(p => Held(disks, device + p.Number)) ?? false);

    private bool Held(DiskSet disks, string device) =>
        machine.Mounted().Any(m => m.Device == device) || machine.ActiveSwap().Contains(DiskSet.PathOf(device)) || disks.GroupOfPv(device) is not null;

    /// <summary>The first and last sector asked for, when they fit on the disk between the other partitions.</summary>
    private static (long First, long Last)? Place(DiskSet.Disk disk, string from, string to, DiskSet.Part? self, StringBuilder output)
    {
        foreach (var text in new[] { from, to })
        {
            if (PartedSectors(text, true) is { } at && at <= DiskSet.DiskSectors) continue;
            output.Append(PartedSectors(text, true) is null ? $"Error: Invalid number.\n" : $"Error: The location {text} is outside of the device {DiskSet.PathOf(disk.Name)}.\n");
            return null;
        }
        var (start, end) = (PartedSectors(from, true)!.Value, PartedSectors(to, false)!.Value);
        if (end < start)
        {
            output.Append($"Error: Can't have the end before the start! (start sector={start} length={end - start + 1})\n");
            return null;
        }
        // On an msdos disk a partition may go on to the last sector. A gpt disk keeps its second table there.
        var limit = disk.Table == "dos" ? DiskSet.DiskSectors - 1 : LastAligned;
        if (to == "100%") end = limit;
        var (first, last) = (Math.Max(2048, start), Math.Min(end, limit));
        var others = disk.Parts.Where(p => p != self).ToList();
        if (!others.Any(p => first <= p.End && last >= p.Start)) return (first, last);
        if (self is not null) { output.Append("Error: Can't have overlapping partitions.\n"); return null; }
        string Shown(long sector) => PartedSize(sector * 512, "");
        // The nearest free place: the part of the asked stretch that is free, or else one sector next to it.
        var free = new List<(long From, long To)>();
        var next = 2048L;
        foreach (var p in others.OrderBy(p => p.Start))
        {
            if (p.Start > next) free.Add((next, p.Start - 1));
            next = p.End + 1;
        }
        if (next < DiskSet.DiskSectors - 34) free.Add((next, DiskSet.DiskSectors - 34));
        output.Append($"Error: You requested a partition from {Shown(first)} to {Shown(last)} (sectors {first}..{last}).\n");
        if (free.Count > 0)
        {
            var near = free.MinBy(f => Math.Max(0, Math.Max(f.From - last, first - f.To)));
            var (a, b) = near.From > last ? (near.From, near.From) : near.To < first ? (near.To, near.To) : (Math.Max(first, near.From), Math.Min(last, near.To));
            output.Append($"The closest location we can manage is {Shown(a)} to {Shown(b)} (sectors {a}..{b}).\n");
        }
        return null;
    }

    // MB and GB are powers of ten and MiB and GiB powers of two, as in parted. An end stops one sector before its place.
    private static long? PartedSectors(string text, bool start)
    {
        var m = Regex.Match(text, @"\A(-?[\d.]+)\s*(s|B|kB|MB|GB|KiB|MiB|GiB|%)?\z", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
        var unit = m.Groups[2].Value.ToUpperInvariant();
        if (unit == "S") return (long)n;
        if (unit == "%" && n >= 100) return start ? DiskSet.DiskSectors : LastAligned;
        var bytes = unit == "%" ? DiskSet.DiskSectors * 512.0 * n / 100
            : n * unit switch { "B" => 1, "KB" => 1e3, "GB" => 1e9, "KIB" => 1024, "MIB" => 1048576, "GIB" => 1073741824, _ => 1e6 };
        if (n < 0) bytes = DiskSet.DiskSectors * 512.0 + bytes;
        // Both ends are put on the nearest whole MiB, which is what "align optimal" does.
        return (long)Math.Round(bytes / DiskSet.MiB, MidpointRounding.AwayFromZero) * DiskSet.SectorsPerMiB - (start ? 0 : 1);
    }

    // parted writes three digits: 1049kB, 537MB, 21.5GB.
    private static string PartedSize(long bytes, string unit)
    {
        if (unit is "MiB" or "GiB") return $"{bytes / (unit == "MiB" ? 1048576.0 : 1073741824.0):0.##}{unit}";
        if (unit is "MB" or "GB") return $"{bytes / (unit == "MB" ? 1e6 : 1e9):0.##}{unit}";
        if (unit is "s") return $"{bytes / 512}s";
        if (unit is "B") return $"{bytes}B";
        var (value, name) = bytes >= 10_000_000_000 ? (bytes / 1e9, "GB") : bytes >= 10_000_000 ? (bytes / 1e6, "MB") : bytes >= 10_000 ? (bytes / 1e3, "kB") : (bytes, "B");
        return value.ToString(value < 100 && name != "B" ? "0.0" : "0", CultureInfo.InvariantCulture).Replace(".0", "") + name;
    }

    // parted's names for filesystems. It does not know LVM.
    private static string FsName(DiskSet disks, string device) => disks.Signatures.GetValueOrDefault(device)?.Type switch
    {
        "swap" => "linux-swap(v1)", "vfat" => disks.Size(device) < 512 * DiskSet.MiB ? "fat16" : "fat32", "LVM2_member" or null => "", { } other => other,
    };

    private string PartedPrint(DiskSet disks, DiskSet.Disk disk, string unit, bool free)
    {
        var size = DiskSet.DiskSectors * 512;
        string Show(long bytes) => PartedSize(bytes, unit);
        var head = new StringBuilder();
        // parted shows a filesystem on the whole disk as one partition that takes all of it.
        var whole = disk.Table == "none" ? FsName(disks, disk.Name) : "";
        if (disk.Table == "none" && whole.Length == 0) head.Append($"Error: {DiskSet.PathOf(disk.Name)}: unrecognised disk label\n");
        head.Append($"Model: Virtio Block Device (virtblk)\nDisk {DiskSet.PathOf(disk.Name)}: {Show(size)}\nSector size (logical/physical): 512B/512B\n")
            .Append($"Partition Table: {(whole.Length > 0 ? "loop" : disk.Table == "none" ? "unknown" : disk.Table == "dos" ? "msdos" : disk.Table)}\nDisk Flags: \n");
        if (whole.Length > 0)
        {
            var (from, to) = (unit == "s" ? "0s" : unit == "" ? "0.00B" : Show(0), unit == "s" ? $"{DiskSet.DiskSectors - 1}s" : Show(size));
            return head + "\n" + PartedTable([["Number", "Start", "End", "Size", "File system", "Flags"], [" 1", from, to, Show(size), whole, ""]]) + "\n";
        }
        if (disk.Table == "none") return head.ToString();
        var gpt = disk.Table == "gpt";
        List<string[]> rows = [["Number", "Start", "End", "Size", gpt ? "File system" : "Type", gpt ? "Name" : "File system", "Flags"]];
        // In sectors parted names the last one; in every other unit, where the next thing starts.
        string End(long last) => unit == "s" ? $"{last}s" : Show((last + 1) * 512);
        long next = gpt ? 34 : 2;
        void Gap(long upTo)
        {
            if (free && upTo > next) rows.Add(gpt ? ["", Show(next * 512), End(upTo - 1), Show((upTo - next) * 512), "Free Space", "", ""] : ["", Show(next * 512), End(upTo - 1), Show((upTo - next) * 512), "", "Free Space", ""]);
        }
        foreach (var p in disk.Parts.OrderBy(p => p.Start))
        {
            Gap(p.Start);
            var fs = FsName(disks, disk.Name + p.Number);
            var flags = p.Type switch { "lvm" or "swap" => p.Type, "esp" => "boot, esp", "msftdata" => gpt ? "msftdata" : "", _ => "" };
            rows.Add([$" {p.Number}", Show(p.Start * 512), End(p.End), Show(p.Bytes), gpt ? fs : "primary", gpt ? p.Name : fs, flags]);
            next = p.End + 1;
        }
        Gap(DiskSet.DiskSectors - (gpt ? 33 : 0));
        return head + "\n" + PartedTable(rows) + "\n";
    }

    // parted keeps two spaces between its columns.
    private static string PartedTable(List<string[]> rows)
    {
        var widths = rows[0].Select((_, i) => rows.Max(r => r[i].Length)).ToArray();
        return string.Concat(rows.Select(r => string.Join("  ", r.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd() + "\n"));
    }

    // ---- fdisk ---------------------------------------------------------------------------------

    private Result Fdisk(List<string> args, string stdin)
    {
        var disks = machine.ReadDisks();
        if (args is ["-l", ..])
        {
            var named = args.Count > 1 ? disks.FindDisk(Full(args[1])) : null;
            if (args.Count > 1 && named is null) return Fail($"fdisk: cannot open {args[1]}: No such file or directory");
            return new Result(string.Join("\n", (named is null ? disks.All : [named]).Select(FdiskList)));
        }
        // Whether old signatures are wiped changes nothing here, because a new partition never has one.
        bool TakesValue(string option) => option is "-w" or "-W" or "--wipe" or "--wipe-partitions";
        var target = args.Where((a, i) => !a.StartsWith('-') && (i == 0 || !TakesValue(args[i - 1]))).FirstOrDefault();
        if (target is null || disks.FindDisk(Full(target)) is not { } disk) return Fail($"fdisk: cannot open {target ?? "(no disk)"}: No such file or directory");
        var session = new FdiskSession(this, disk.Name, disks, stdin.Length > 0);
        var intro = "\nWelcome to fdisk (util-linux 2.40.2).\nChanges will remain in memory only, until you decide to write them.\nBe careful before using the write command.\n\n";
        if (InUse(disks, disk.Name)) intro += "This disk is currently in use - repartitioning is probably a bad idea.\nIt's recommended to umount all file systems, and swapoff all swap\npartitions on this disk.\n\n\n";
        session.Written(session.Chosen.Table);
        if (session.Chosen.Table == "none")
        {
            session.Chosen.Table = "dos";
            intro += $"Device does not contain a recognized partition table.\nCreated a new DOS (MBR) disklabel with disk identifier 0x{DiskSet.TableId(session.Chosen)}.\n\n";
        }
        Wait("Command (m for help): ", session.Line);
        if (stdin.Length == 0) return new Result(intro);
        // Keys piped in, as in printf 'n\np\n...' | fdisk DISK.
        var said = new StringBuilder(intro);
        foreach (var line in stdin.TrimEnd('\n').Split('\n'))
        {
            if (_program is null) break;
            said.Append(ProgramPrompt).Append(_program(line).Output);
        }
        EndWait();
        return new Result(said.ToString());
    }

    private static string FdiskList(DiskSet.Disk disk)
    {
        var text = new StringBuilder($"Disk {DiskSet.PathOf(disk.Name)}: 5 GiB, 5368709120 bytes, {DiskSet.DiskSectors} sectors\nUnits: sectors of 1 * 512 = 512 bytes\n")
            .Append("Sector size (logical/physical): 512 bytes / 512 bytes\nI/O size (minimum/optimal): 512 bytes / 512 bytes\n");
        if (disk.Table == "none") return text.ToString();
        text.Append($"Disklabel type: {disk.Table}\nDisk identifier: {(disk.Table == "gpt" ? DiskSet.TableId(disk).ToUpperInvariant() : "0x" + DiskSet.TableId(disk))}\n");
        if (disk.Parts.Count == 0) return text.ToString();
        var gpt = disk.Table == "gpt";
        List<string[]> rows = [gpt ? ["Device", "Start", "End", "Sectors", "Size", "Type"] : ["Device", "Boot", "Start", "End", "Sectors", "Size", "Id", "Type"]];
        foreach (var p in disk.Parts.OrderBy(p => p.Number))
        {
            string[] numbers = [p.Start.ToString(CultureInfo.InvariantCulture), p.End.ToString(CultureInfo.InvariantCulture), p.Sectors.ToString(CultureInfo.InvariantCulture), Binary(p.Bytes)];
            var type = PartitionType(p.Type, gpt);
            rows.Add(gpt ? [DiskSet.PathOf(disk.Name) + p.Number, .. numbers, type]
                : [DiskSet.PathOf(disk.Name) + p.Number, "", .. numbers, p.Type switch { "swap" => "82", "lvm" => "8e", "msftdata" => "b", _ => "83" }, type]);
        }
        var widths = Enumerable.Range(0, rows[0].Length).Select(i => rows.Max(r => r[i].Length)).ToArray();
        bool Left(int i) => i == 0 || i == rows[0].Length - 1 || !gpt && i == 1;
        return text.Append('\n').Append(string.Concat(rows.Select(r => string.Join(' ', r.Select((cell, i) => Left(i) ? cell.PadRight(widths[i]) : cell.PadLeft(widths[i]))).TrimEnd() + "\n"))).ToString();
    }

    /// <summary>One run of fdisk. Nothing reaches the disk until "w".</summary>
    private sealed class FdiskSession(SimCommands shell, string name, DiskSet disks, bool piped)
    {
        public DiskSet.Disk Chosen => disks.FindDisk(name)!;

        // New partitions whose old signature is to go when the table is written.
        private readonly HashSet<int> _wiped = [];
        // The partition table that was on the disk when fdisk opened it.
        private string _written = "none";
        public void Written(string table) => _written = table;
        private Func<string, string>? _question;
        private string _prompt = "Command (m for help): ";

        public SimCommands.Result Line(string line)
        {
            var text = line.Trim();
            string said;
            if (_question is { } answer)
            {
                _question = null;
                _prompt = "Command (m for help): ";
                said = answer(text);
            }
            else said = Command(text);
            if (shell.ProgramPrompt is not null) shell.Wait(_prompt, Line);
            return new(said);
        }

        private string Ask(string prompt, Func<string, string> then)
        {
            (_prompt, _question) = (prompt, then);
            return "";
        }

        private string Command(string key)
        {
            switch (key)
            {
                case "": return "";
                case "m":
                    return "\nHelp:\n\n  Generic\n   d   delete a partition\n   F   list free unpartitioned space\n   l   list known partition types\n   n   add a new partition\n"
                        + "   p   print the partition table\n   t   change a partition type\n\n  Save & Exit\n   w   write table to disk and exit\n   q   quit without saving changes\n\n"
                        + "  Create a new label\n   g   create a new empty GPT partition table\n   o   create a new empty MBR (DOS) partition table\n\n";
                case "p": return FdiskList(Chosen) + "\n";
                case "l":
                    return Chosen.Table == "gpt" ? " 19 Linux swap                     0657FD6D-A4AB-43C4-84E5-0933C84B4F4F\n 20 Linux filesystem               0FC63DAF-8483-4772-8E79-3D69D8477DE4\n 44 Linux LVM                      E6D6D379-F507-44C2-A23C-238F2A3DF928\n\nAliases:\n   linux, swap, lvm\n\n"
                        : "82  Linux swap / So\n83  Linux\n8e  Linux LVM\n\nAliases:\n   linux          - 83\n   swap           - 82\n   lvm            - 8E\n\n";
                case "g" or "o":
                    var table = key == "g" ? "gpt" : "dos";
                    var warning = Chosen.Table != table && _written is not "none"
                        ? $"The device contains a '{_written}' signature in the first sector; it will not be wiped unless you create a new partition table. Alternatively, use wipefs(8).\n" : "";
                    Chosen.Parts.Clear();
                    Chosen.Table = table;
                    return (key == "g" ? $"Created a new GPT disklabel (GUID: {DiskSet.TableId(Chosen).ToUpperInvariant()}).\n" : $"Created a new DOS (MBR) disklabel with disk identifier 0x{DiskSet.TableId(Chosen)}.\n") + "\n" + warning;
                case "n": return NewPartition();
                case "d": return Pick(p =>
                {
                    var several = Chosen.Parts.Count > 1;
                    Chosen.Parts.Remove(p);
                    return $"{(several ? "\n" : "")}Partition {p.Number} has been deleted.\n\n";
                });
                case "t": return Pick(p => Ask(Chosen.Table == "gpt" ? "Partition type or alias (type L to list all): " : "Hex code or alias (type L to list all): ", code =>
                {
                    var type = code.ToLowerInvariant() switch { "swap" or "19" when Chosen.Table == "gpt" => "swap", "swap" or "82" => "swap", "lvm" or "8e" => "lvm", "44" when Chosen.Table == "gpt" => "lvm", "linux" or "20" or "83" => "linux", "11" when Chosen.Table == "gpt" => "msftdata", "uefi" or "1" when Chosen.Table == "gpt" => "esp", "b" or "c" or "0b" or "0c" => "msftdata", _ => "" };
                    if (type.Length == 0) return $"Failed to parse type '{code}'\n\n";
                    var was = TypeName(p.Type);
                    p.Type = type;
                    return $"{(Chosen.Parts.Count > 1 ? "\n" : "")}Changed type of partition '{was}' to '{TypeName(type)}'.\n\n";
                }));
                case "w": return WriteOut();
                case "q":
                    shell.EndWait();
                    return "\n";
                default: return $"{key}: unknown command\n\n";
            }
        }

        private string TypeName(string type) => PartitionType(type, Chosen.Table == "gpt");

        private string Pick(Func<DiskSet.Part, string> then)
        {
            if (Chosen.Parts.Count == 0) return "No partition is defined yet!\n\n";
            var numbers = Chosen.Parts.Select(p => p.Number).Order().ToList();
            if (numbers.Count == 1) return $"Selected partition {numbers[0]}\n" + then(Chosen.Parts[0]);
            return Ask($"Partition number ({Ranges(numbers)}, default {numbers[^1]}): ", typed =>
            {
                var number = typed.Length == 0 ? numbers[^1] : int.TryParse(typed, out var n) ? n : -1;
                return Chosen.Parts.FirstOrDefault(p => p.Number == number) is { } part ? then(part) : "Value out of range.\n\n";
            });
        }

        // 1,2 and 1-3 and 1,3-5, as fdisk writes them.
        private static string Ranges(List<int> numbers)
        {
            var text = new StringBuilder();
            for (var i = 0; i < numbers.Count;)
            {
                var last = i;
                while (last + 1 < numbers.Count && numbers[last + 1] == numbers[last] + 1) last++;
                text.Append(i > 0 ? "," : "").Append(numbers[i]);
                if (last > i) text.Append(last == i + 1 ? "," : "-").Append(numbers[last]);
                i = last + 1;
            }
            return text.ToString();
        }

        private string NewPartition()
        {
            var gpt = Chosen.Table == "gpt";
            var most = gpt ? 128 : 4;
            var free = Enumerable.Range(1, most).Where(n => Chosen.Parts.All(p => p.Number != n)).ToList();
            if (free.Count == 0) return "All space for primary partitions is in use.\n\n";
            string Number() => Ask($"Partition number ({Ranges(free)}, default {free[0]}): ", typed =>
            {
                var number = typed.Length == 0 ? free[0] : int.TryParse(typed, out var n) ? n : -1;
                if (!free.Contains(number)) return "Value out of range.\n" + Number();
                return First(number);
            });
            if (Chosen.Table != "dos") return Number();
            var primary = Chosen.Parts.Count;
            var head = $"Partition type\n   p   primary ({primary} primary, 0 extended, {4 - primary} free)\n   e   extended (container for logical partitions)\n";
            Ask("Select (default p): ", typed => typed is "" or "p" ? (typed.Length == 0 ? "\nUsing default response p.\n" : "") + Number()
                : "The practice server makes primary partitions on a DOS disk. Use a GPT disk for more than four.\n\n");
            return head;
        }

        // The free stretches a partition can start in: the first free sector, the one on a whole MiB, and the last one.
        private List<(long Free, long From, long To)> Gaps()
        {
            var gaps = new List<(long Free, long From, long To)>();
            var free = Chosen.Table == "gpt" ? 34L : 2048L;
            void Add(long to)
            {
                var from = (free + 2047) / 2048 * 2048;
                if (to - from >= 2047) gaps.Add((free, from, to));
            }
            foreach (var part in Chosen.Parts.OrderBy(p => p.Start))
            {
                Add(part.Start - 1);
                free = Math.Max(free, part.End + 1);
            }
            Add(Chosen.Table == "gpt" ? DiskSet.DiskSectors - 34 : DiskSet.DiskSectors - 1);
            return gaps;
        }

        // As on Rocky 10.3: a GPT table offers the start of the largest free stretch, an MBR table the first free one.
        private string First(int number)
        {
            var gpt = Chosen.Table == "gpt";
            var gaps = Gaps();
            if (gaps.Count == 0) return "No free sectors available.\n\n";
            var (lowest, highest) = (gaps[0].Free, gaps[^1].To);
            var offered = (gpt ? gaps.MaxBy(g => g.To - g.From) : gaps[0]).From;
            return Ask($"First sector ({lowest}-{highest}, default {offered}): ", typed =>
            {
                var start = typed.Length == 0 ? offered : long.TryParse(typed, out var s) ? s : -1;
                if (start < lowest || start > highest) return "Value out of range.\n" + First(number);
                if (Chosen.Parts.Any(p => p.Start <= start && start <= p.End)) return $"Sector {start} {(gpt ? "already used" : "is already allocated")}.\n" + First(number);
                return Last(number, start, Chosen.Parts.Where(p => p.Start > start).Select(p => p.Start - 1).DefaultIfEmpty(highest).Min());
            });
        }

        private string Last(int number, long start, long limit)
        {
            var usual = (limit + 1) / 2048 * 2048 - 1;
            return Ask($"Last sector, +/-sectors or +/-size{{K,M,G,T,P}} ({start}-{limit}, default {usual}): ", typed =>
            {
                long? end = usual;
                if (Regex.Match(typed, @"\A\+(\d+)([KMGT])i?B?\z", RegexOptions.IgnoreCase) is { Success: true } size)
                    end = start + long.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture)
                        * (long)Math.Pow(1024, " KMGT".IndexOf(char.ToUpperInvariant(size.Groups[2].Value[0]))) / 512 - 1;
                else if (typed.Length > 0) end = long.TryParse(typed.TrimStart('+'), out var sector) ? (typed.StartsWith('+') ? start + sector : sector) : null;
                if (end is null || end < start || end > limit) return "Value out of range.\n" + Last(number, start, limit);
                Chosen.Parts.Add(new() { Number = number, Start = start, Sectors = end.Value - start + 1, Name = "" });
                var made = $"\nCreated a new partition {number} of type '{TypeName("linux")}' and of size {Binary((end.Value - start + 1) * 512).Replace("M", " MiB").Replace("G", " GiB")}.\n";
                var live = shell.machine.ReadDisks();
                var held = live.Traces.GetValueOrDefault($"{name}@{start}") ?? live.FindDisk(name)!.Parts.Where(p => p.Start == start).Select(p => live.Signatures.GetValueOrDefault(name + p.Number)).FirstOrDefault();
                _wiped.Remove(number);
                if (held is null) return made + "\n";
                made += $"Partition #{number} contains a {held.Type} signature.\n\n";
                return piped ? made : made + Ask("Do you want to remove the signature? [Y]es/[N]o: ", answer =>
                {
                    if (!answer.StartsWith("y", StringComparison.OrdinalIgnoreCase)) return "\n";
                    _wiped.Add(number);
                    return "\nThe signature will be removed by a write command.\n\n";
                });
            });
        }

        private string WriteOut()
        {
            var live = shell.machine.ReadDisks();
            var old = live.FindDisk(name)!;
            if (shell.Held(live, name))
            {
                shell.EndWait();
                return "fdisk: failed to write disklabel: Device or resource busy\n";
            }
            foreach (var part in old.Parts)
                if (shell.InUse(live, name + part.Number) && !Chosen.Parts.Any(p => p.Number == part.Number && p.Start == part.Start && p.Sectors == part.Sectors))
                {
                    shell.EndWait();
                    return "Partition table entries are not changed: a partition that would move or go away is in use.\n";
                }
            // What the old partitions held stays where it is. A new partition that starts there has it again.
            foreach (var part in old.Parts) live.Leave(name + part.Number);
            live.Overwrite(name, whole: false);
            old.Table = Chosen.Table;
            old.Parts.Clear();
            old.Parts.AddRange(Chosen.Parts);
            foreach (var part in Chosen.Parts)
            {
                live.Find(name + part.Number);
                if (_wiped.Contains(part.Number)) live.Overwrite(name + part.Number, whole: false);
            }
            shell.machine.WriteDisks(live);
            shell.EndWait();
            return $"The partition table has been altered.\n{(shell.InUse(live, name) ? "" : "Calling ioctl() to re-read partition table.\n")}Syncing disks.\n\n";
        }
    }
}
