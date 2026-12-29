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
        if (rest.Count == 0) return Fail("parted: name a disk, for example: parted /dev/vdb");
        var disks = machine.ReadDisks();
        if (disks.FindDisk(Full(rest[0])) is not { } disk) return Fail($"Error: Could not stat device {rest[0]} - No such file or directory.");
        var name = disk.Name;
        var words = rest.Skip(1).ToList();
        if (words.Count > 0)
        {
            var output = PartedRun(name, words, out var failed);
            if (!script && !failed && words[0] is not "print") output += "Information: You may need to update /etc/fstab.\n\n";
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
                    if (table is not ("gpt" or "msdos")) { output.Append($"Error: the simulated parted makes gpt and msdos labels only.\n"); failed = true; break; }
                    if (disk.Parts.Any(p => InUse(disks, name + p.Number))) { output.Append($"Error: Partition(s) on {DiskSet.PathOf(name)} are being used.\n"); failed = true; break; }
                    foreach (var p in disk.Parts) disks.Signatures.Remove(name + p.Number);
                    disk.Parts.Clear();
                    disks.Signatures.Remove(name);
                    disk.Table = table == "msdos" ? "dos" : table;
                    machine.WriteDisks(disks);
                    break;
                case "mkpart":
                    var left = words.Count - i - 1;
                    if (disk.Table == "none") { output.Append($"Error: {DiskSet.PathOf(name)}: unrecognised disk label\n"); failed = true; break; }
                    if (left < 3) { output.Append(disk.Table == "gpt" ? "Usage: mkpart NAME [FILE-SYSTEM] START END\n" : "Usage: mkpart primary [FILE-SYSTEM] START END\n"); failed = true; break; }
                    var label = words[++i];
                    // The filesystem type is optional: what follows the name is one unless it reads as a place on the disk.
                    var fs = left >= 4 && PartedSectors(words[i + 1], true) is null ? words[++i] : "";
                    var (start, end) = (PartedSectors(words[++i], true), PartedSectors(words[++i], false));
                    if (start is null || end is null || end <= start) { output.Append("Error: Invalid number.\n"); failed = true; break; }
                    var (from, to) = (Math.Max(2048, start.Value), Math.Min(end.Value, LastAligned));
                    if (disk.Parts.Any(p => from <= p.End && to >= p.Start)) { output.Append("Error: Can't have overlapping partitions.\n"); failed = true; break; }
                    var number = Enumerable.Range(1, 128).First(n => disk.Parts.All(p => p.Number != n));
                    disk.Parts.Add(new()
                    {
                        Number = number, Start = from, Sectors = to - from + 1, Name = disk.Table == "gpt" ? label : "primary",
                        Type = fs.StartsWith("linux-swap", StringComparison.Ordinal) ? "swap" : "linux",
                    });
                    machine.WriteDisks(disks);
                    break;
                case "rm" when i + 1 < words.Count:
                    var gone = disk.Parts.FirstOrDefault(p => p.Number.ToString(CultureInfo.InvariantCulture) == words[i + 1]);
                    i++;
                    if (gone is null) { output.Append("Error: Partition doesn't exist.\n"); failed = true; break; }
                    if (InUse(disks, name + gone.Number)) { output.Append($"Error: Partition {DiskSet.PathOf(name)}{gone.Number} is being used.\n"); failed = true; break; }
                    disk.Parts.Remove(gone);
                    disks.Signatures.Remove(name + gone.Number);
                    machine.WriteDisks(disks);
                    break;
                case "set" when i + 3 < words.Count:
                    var marked = disk.Parts.FirstOrDefault(p => p.Number.ToString(CultureInfo.InvariantCulture) == words[i + 1]);
                    var (flag, on) = (words[i + 2], words[i + 3]);
                    i += 3;
                    if (marked is null) { output.Append("Error: Partition doesn't exist.\n"); failed = true; break; }
                    if (flag is not ("lvm" or "swap" or "msftdata")) { output.Append($"Error: the simulated parted sets the lvm, swap and msftdata flags only.\n"); failed = true; break; }
                    marked.Type = on == "on" ? flag : "linux";
                    machine.WriteDisks(disks);
                    break;
                case "align-check": i += 2; output.Append($"{words[i]} aligned\n"); break;
                default:
                    output.Append($"Error: unknown or incomplete command: {words[i]}\n");
                    failed = true;
                    break;
            }
        }
        return output.ToString();
    }

    private bool InUse(DiskSet disks, string device) =>
        machine.Mounted().Any(m => m.Device == device) || machine.ActiveSwap().Contains(DiskSet.PathOf(device)) || disks.GroupOfPv(device) is not null;

    // MB and GB are powers of ten and MiB and GiB powers of two, as in parted. An end in MiB or GiB stops one sector before it.
    private static long? PartedSectors(string text, bool start)
    {
        var m = Regex.Match(text, @"\A(-?[\d.]+)\s*(s|kB|MB|GB|KiB|MiB|GiB|%)?\z", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
        var unit = m.Groups[2].Value.ToUpperInvariant();
        if (unit == "S") return (long)n;
        if (unit == "%") return n >= 100 ? (start ? DiskSet.DiskSectors : LastAligned) : (long)(DiskSet.DiskSectors * n / 100 / 2048) * 2048 - (start ? 0 : 1);
        var bytes = n * unit switch { "KB" => 1e3, "GB" => 1e9, "KIB" => 1024, "MIB" => 1048576, "GIB" => 1073741824, _ => 1e6 };
        if (n < 0) bytes = DiskSet.DiskSectors * 512.0 + bytes;
        var sectors = (long)(bytes / 512);
        // Both ends are put on whole MiB, which is what "align optimal" does.
        var aligned = start ? (sectors + 2047) / 2048 * 2048 : sectors / 2048 * 2048 - 1;
        return aligned;
    }

    private string PartedPrint(DiskSet disks, DiskSet.Disk disk, string unit, bool free)
    {
        var size = DiskSet.DiskSectors * 512;
        string Show(long bytes) => unit switch
        {
            "MiB" => $"{bytes / 1048576.0:0.##}MiB",
            "GiB" => $"{bytes / 1073741824.0:0.##}GiB",
            "s" => $"{bytes / 512}s",
            _ => bytes >= 10_000_000_000 ? $"{bytes / 1e9:0}GB" : bytes >= 10_000_000 ? $"{bytes / 1e6:0}MB" : $"{bytes / 1e3:0}kB",
        };
        var head = new StringBuilder();
        if (disk.Table == "none") head.Append($"Error: {DiskSet.PathOf(disk.Name)}: unrecognised disk label\n");
        head.Append($"Model: Virtio Block Device (virtblk)\nDisk {DiskSet.PathOf(disk.Name)}: {Show(size)}\nSector size (logical/physical): 512B/512B\n")
            .Append($"Partition Table: {(disk.Table == "none" ? "unknown" : disk.Table == "dos" ? "msdos" : disk.Table)}\nDisk Flags: \n");
        if (disk.Table == "none") return head.ToString();
        var gpt = disk.Table == "gpt";
        List<string[]> rows = [["Number", "Start", "End", "Size", gpt ? "File system" : "Type", gpt ? "Name" : "File system", "Flags"]];
        long next = 34;
        void Gap(long upTo)
        {
            if (free && upTo - next >= 100) rows.Add(["", Show(next * 512), Show(upTo * 512), Show((upTo - next) * 512), "Free Space", "", ""]);
        }
        foreach (var p in disk.Parts.OrderBy(p => p.Start))
        {
            Gap(p.Start);
            var fs = disks.Signatures.GetValueOrDefault(disk.Name + p.Number)?.Type switch { "swap" => "linux-swap(v1)", "vfat" => "fat32", "LVM2_member" => "", { } other => other, _ => "" };
            if (p.Type == "swap" && fs.Length == 0) fs = "linux-swap(v1)";
            rows.Add([p.Number.ToString(CultureInfo.InvariantCulture), Show(p.Start * 512), Show((p.End + 1) * 512), Show(p.Bytes), gpt ? fs : "primary", gpt ? p.Name : fs, p.Type is "lvm" or "swap" ? p.Type : ""]);
            next = p.End + 1;
        }
        Gap(DiskSet.DiskSectors - 33);
        return head + "\n" + Table(rows) + "\n";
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
        var session = new FdiskSession(this, disk.Name, disks);
        var intro = "\nWelcome to fdisk (util-linux 2.40.2).\nChanges will remain in memory only, until you decide to write them.\nBe careful before using the write command.\n\n";
        if (session.Chosen.Table == "none")
        {
            session.Chosen.Table = "dos";
            intro += "Device does not contain a recognized partition table.\nCreated a new DOS (MBR) disklabel with disk identifier 0x5aac7b8a.\n\n";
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
        text.Append($"Disklabel type: {disk.Table}\nDisk identifier: {(disk.Table == "gpt" ? "AF69FAC5-037F-4808-BD64-F66605268EFC" : "0x5aac7b8a")}\n");
        if (disk.Parts.Count == 0) return text.ToString();
        var gpt = disk.Table == "gpt";
        List<string[]> rows = [gpt ? ["Device", "Start", "End", "Sectors", "Size", "Type"] : ["Device", "Boot", "Start", "End", "Sectors", "Size", "Id", "Type"]];
        foreach (var p in disk.Parts.OrderBy(p => p.Number))
        {
            string[] numbers = [p.Start.ToString(CultureInfo.InvariantCulture), p.End.ToString(CultureInfo.InvariantCulture), p.Sectors.ToString(CultureInfo.InvariantCulture), Binary(p.Bytes)];
            var type = p.Type switch { "swap" => gpt ? "Linux swap" : "Linux swap / Solaris", "lvm" => "Linux LVM", "msftdata" => gpt ? "Microsoft basic data" : "W95 FAT32", _ => gpt ? "Linux filesystem" : "Linux" };
            rows.Add(gpt ? [DiskSet.PathOf(disk.Name) + p.Number, .. numbers, type]
                : [DiskSet.PathOf(disk.Name) + p.Number, "", .. numbers, p.Type switch { "swap" => "82", "lvm" => "8e", "msftdata" => "b", _ => "83" }, type]);
        }
        return text.Append('\n').Append(Table(rows)).ToString();
    }

    /// <summary>One run of fdisk. Nothing reaches the disk until "w".</summary>
    private sealed class FdiskSession(SimCommands shell, string name, DiskSet disks)
    {
        public DiskSet.Disk Chosen => disks.FindDisk(name)!;

        private readonly List<string> _removed = [];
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
                    var warning = Chosen.Table != table && Chosen.Table != "none"
                        ? $"The device contains a '{Chosen.Table}' signature in the first sector; it will not be wiped unless you create a new partition table. Alternatively, use wipefs(8).\n" : "";
                    _removed.AddRange(Chosen.Parts.Select(p => name + p.Number));
                    Chosen.Parts.Clear();
                    Chosen.Table = table;
                    return (key == "g" ? "Created a new GPT disklabel (GUID: EBB7C0D7-160A-42DB-9182-C50D956D0CE3).\n" : "Created a new DOS (MBR) disklabel with disk identifier 0x44f01231.\n") + "\n" + warning;
                case "n": return NewPartition();
                case "d": return Pick("", p =>
                {
                    Chosen.Parts.Remove(p);
                    _removed.Add(name + p.Number);
                    return $"Partition {p.Number} has been deleted.\n\n";
                });
                case "t": return Pick("", p => Ask(Chosen.Table == "gpt" ? "Partition type or alias (type L to list all): " : "Hex code or alias (type L to list all): ", code =>
                {
                    var type = code.ToLowerInvariant() switch { "swap" or "19" when Chosen.Table == "gpt" => "swap", "swap" or "82" => "swap", "lvm" or "8e" => "lvm", "lvm " or "44" when Chosen.Table == "gpt" => "lvm", "linux" or "20" or "83" => "linux", "11" when Chosen.Table == "gpt" => "msftdata", "b" or "c" or "0b" or "0c" => "msftdata", _ => "" };
                    if (type.Length == 0) return $"Failed to parse type '{code}'\n\n";
                    var was = TypeName(p.Type);
                    p.Type = type;
                    return $"Changed type of partition '{was}' to '{TypeName(type)}'.\n\n";
                }));
                case "w": return WriteOut();
                case "q":
                    shell.EndWait();
                    return "\n";
                default: return $"{key}: unknown command\n\n";
            }
        }

        private string TypeName(string type) => type switch { "swap" => Chosen.Table == "gpt" ? "Linux swap" : "Linux swap / Solaris", "lvm" => "Linux LVM", "msftdata" => Chosen.Table == "gpt" ? "Microsoft basic data" : "W95 FAT32", _ => Chosen.Table == "gpt" ? "Linux filesystem" : "Linux" };

        private string Pick(string unused, Func<DiskSet.Part, string> then)
        {
            if (Chosen.Parts.Count == 0) return "No partition is defined yet!\n\n";
            var numbers = Chosen.Parts.Select(p => p.Number).Order().ToList();
            if (numbers.Count == 1) return $"Selected partition {numbers[0]}\n" + then(Chosen.Parts[0]);
            return Ask($"Partition number ({string.Join(',', numbers)}, default {numbers[^1]}): ", typed =>
            {
                var number = typed.Length == 0 ? numbers[^1] : int.TryParse(typed, out var n) ? n : -1;
                return Chosen.Parts.FirstOrDefault(p => p.Number == number) is { } part ? then(part) : "Value out of range.\n\n";
            });
        }

        private string NewPartition()
        {
            var most = Chosen.Table == "gpt" ? 128 : 4;
            var free = Enumerable.Range(1, most).Where(n => Chosen.Parts.All(p => p.Number != n)).ToList();
            if (free.Count == 0) return "All space for primary partitions is in use.\n\n";
            string Number() => Ask($"Partition number ({free[0]}{(Chosen.Table == "gpt" ? "-128" : "-4")}, default {free[0]}): ", typed =>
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

        // The free stretches of the disk, each beginning at a full mebibyte.
        private List<(long From, long To)> Gaps()
        {
            var gaps = new List<(long From, long To)>();
            var from = 2048L;
            foreach (var part in Chosen.Parts.OrderBy(p => p.Start))
            {
                if (part.Start > from) gaps.Add((from, part.Start - 1));
                from = Math.Max(from, (part.End + 2048) / 2048 * 2048);
            }
            if (from < LastSector) gaps.Add((from, LastSector));
            return gaps;
        }

        private long LastSector => Chosen.Table == "gpt" ? DiskSet.DiskSectors - 34 : DiskSet.DiskSectors - 1;

        // As on Rocky 10.3: on a GPT disk the largest free stretch is offered, on a DOS disk the first one.
        private string First(int number)
        {
            var gpt = Chosen.Table == "gpt";
            var gaps = Gaps();
            if (gaps.Count == 0) return "No free sectors available.\n\n";
            var usual = (gpt ? gaps.MaxBy(g => g.To - g.From) : gaps[0]).From;
            var lowest = gpt ? 34 : usual;
            return Ask($"First sector ({lowest}-{LastSector}, default {usual}): ", typed =>
            {
                var start = typed.Length == 0 ? usual : long.TryParse(typed, out var s) ? s : -1;
                if (start < lowest || start > LastSector) return "Value out of range.\n" + First(number);
                if (Chosen.Parts.Any(p => p.Start <= start && start <= p.End)) return (gpt ? $"Sector {start} already used.\n" : $"Sector {start} is already allocated.\n") + First(number);
                return Last(number, start, Chosen.Parts.Where(p => p.Start > start).Select(p => p.Start - 1).DefaultIfEmpty(LastSector).Min());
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
                return $"\nCreated a new partition {number} of type '{TypeName("linux")}' and of size {Binary((end.Value - start + 1) * 512).Replace("M", " MiB").Replace("G", " GiB")}.\n\n";
            });
        }

        private string WriteOut()
        {
            var live = shell.machine.ReadDisks();
            var old = live.FindDisk(name)!;
            foreach (var part in old.Parts)
                if (shell.InUse(live, name + part.Number) && !Chosen.Parts.Any(p => p.Number == part.Number && p.Start == part.Start && p.Sectors == part.Sectors))
                {
                    shell.EndWait();
                    return "Partition table entries are not changed: a partition that would move or go away is in use.\n";
                }
            old.Table = Chosen.Table;
            old.Parts.Clear();
            old.Parts.AddRange(Chosen.Parts);
            foreach (var gone in _removed.Where(g => Chosen.Parts.All(p => name + p.Number != g))) live.Signatures.Remove(gone);
            live.Signatures.Remove(name);
            shell.machine.WriteDisks(live);
            shell.EndWait();
            return "The partition table has been altered.\nCalling ioctl() to re-read partition table.\nSyncing disks.\n\n";
        }
    }
}
