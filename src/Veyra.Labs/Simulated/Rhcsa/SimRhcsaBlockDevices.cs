using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>lsblk and blkid on the practice server: which devices there are, how they hang together and what they hold.</summary>
public sealed partial class SimCommands
{
    /// <summary>One device as lsblk sees it. <paramref name="Below"/> is what sits on it: partitions on a disk, volumes on a physical volume.</summary>
    private sealed record Block(string Device, string Numbers, long Bytes, string Type, string Mounted, string Parent, List<Block> Below);

    private static readonly HashSet<string> BlockColumns = new(StringComparer.Ordinal)
    {
        "NAME", "KNAME", "PATH", "PKNAME", "MAJ:MIN", "RM", "SIZE", "RO", "TYPE", "MOUNTPOINT", "MOUNTPOINTS", "FSTYPE", "FSVER", "LABEL", "UUID",
        "FSAVAIL", "FSUSE%", "FSSIZE", "FSUSED", "PTTYPE", "PTUUID", "PARTTYPENAME", "PARTLABEL", "PARTUUID", "START",
    };

    private List<Block> BlockTree(DiskSet disks)
    {
        List<Block> System() =>
        [
            new("vda1", "252:1", 2 * DiskSet.MiB, "part", "", "vda", []), new("vda2", "252:2", 200 * DiskSet.MiB, "part", "/boot/efi", "vda", []),
            new("vda3", "252:3", 2048 * DiskSet.MiB, "part", machine.ActiveSwap().Contains("/dev/vda3") ? "[SWAP]" : "", "vda", []), new("vda4", "252:4", 18230 * DiskSet.MiB, "part", "/", "vda", []),
        ];
        var volumes = disks.Groups.SelectMany(g => g.Lvs.Select(l => (Group: g, Volume: l, Name: $"{g.Name}/{l.Name}"))).ToList();
        // A volume is shown under every disk or partition that holds a piece of it, each time with the same number.
        List<Block> On(string pv) => [.. volumes.Select((v, i) => (v, i)).Where(e => e.v.Volume.Runs.Any(r => r.Pv == pv))
            .Select(e => new Block(e.v.Name, $"253:{e.i}", disks.Size(e.v.Name), "lvm", MountOf(disks, e.v.Name), pv, []))];
        List<Block> tree = [new("vda", "252:0", 20L * 1024 * DiskSet.MiB, "disk", "", "", System())];
        for (var d = 0; d < disks.All.Count; d++)
        {
            var disk = disks.All[d];
            var major = (d + 1) * 16;
            tree.Add(new(disk.Name, $"252:{major}", DiskSet.DiskSectors * DiskSet.Sector, "disk", MountOf(disks, disk.Name), "",
                [.. disk.Parts.OrderBy(p => p.Number).Select(p => new Block(disk.Name + p.Number, $"252:{major + p.Number}", p.Bytes, "part", MountOf(disks, disk.Name + p.Number), disk.Name, On(disk.Name + p.Number))), .. On(disk.Name)]));
        }
        return tree;
    }

    private Result ExamLsblk(List<string> args)
    {
        var disks = machine.ReadDisks();
        var columns = new List<string> { "NAME", "MAJ:MIN", "RM", "SIZE", "RO", "TYPE", "MOUNTPOINTS" };
        bool headings = true, top = false, paths = false, bytes = false, list = false, raw = false;
        var named = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (!a.StartsWith('-')) { named.Add(a); continue; }
            string letters = a switch { "--fs" => "f", "--noheadings" => "n", "--nodeps" => "d", "--paths" => "p", "--bytes" => "b", "--list" => "l", "--raw" => "r", "--output" => "o", _ => a.StartsWith("--output=", StringComparison.Ordinal) ? "o" + a[9..] : a.StartsWith("--", StringComparison.Ordinal) ? "" : a[1..] };
            for (var k = 0; k < letters.Length; k++)
            {
                if (letters[k] == 'f') columns = ["NAME", "FSTYPE", "FSVER", "LABEL", "UUID", "FSAVAIL", "FSUSE%", "MOUNTPOINTS"];
                else if (letters[k] == 'n') headings = false;
                else if (letters[k] == 'd') top = true;
                else if (letters[k] == 'p') paths = true;
                else if (letters[k] == 'b') bytes = true;
                else if (letters[k] == 'l') list = true;
                else if (letters[k] == 'r') raw = true;
                else if (letters[k] == 'o')
                {
                    var asked = k + 1 < letters.Length ? letters[(k + 1)..] : i + 1 < args.Count ? args[++i] : "";
                    var wanted = asked.TrimStart('+').ToUpperInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries);
                    if (wanted.FirstOrDefault(w => !BlockColumns.Contains(w)) is { } unknown) return Fail($"lsblk: unknown column: {unknown}");
                    columns = asked.StartsWith('+') ? [.. columns, .. wanted] : [.. wanted];
                    break;
                }
            }
        }

        var tree = BlockTree(disks);
        IEnumerable<Block> All(IEnumerable<Block> from) => from.SelectMany(b => All(b.Below).Prepend(b));
        var errors = "";
        if (named.Count > 0)
        {
            var chosen = new List<Block>();
            foreach (var name in named)
            {
                var device = SystemDevice(Full(name)) ?? disks.Short(Full(name));
                if (All(tree).FirstOrDefault(b => b.Device == device) is { } found) chosen.Add(found);
                else errors += $"lsblk: {name}: not a block device\n";
            }
            tree = [.. chosen.DistinctBy(c => c.Device).OrderBy(c => c.Type == "lvm").ThenBy(c => c.Type == "lvm" ? "" : c.Device, StringComparer.Ordinal)];
            if (tree.Count == 0) return new Result("", 32, errors);
        }

        List<string[]> rows = headings ? [[.. columns]] : [];
        string Shown(string device) => paths ? DiskSet.PathOf(device) : DiskSet.PathOf(device).Split('/')[^1];
        void Add(Block block, string before)
        {
            var facts = FactsOn(disks, block);
            rows.Add([.. columns.Select(c => c switch
            {
                "NAME" => before + Shown(block.Device),
                "KNAME" => (paths ? "/dev/" : "") + (block.Type == "lvm" ? "dm-" + block.Numbers[4..] : block.Device),
                "PATH" => DiskSet.PathOf(block.Device),
                "PKNAME" => (paths && block.Parent.Length > 0 ? "/dev/" : "") + block.Parent,
                "MAJ:MIN" => block.Numbers,
                "RM" or "RO" => "0",
                "SIZE" => bytes ? block.Bytes.ToString(CultureInfo.InvariantCulture) : Binary(block.Bytes),
                "TYPE" => block.Type,
                "MOUNTPOINT" or "MOUNTPOINTS" => block.Mounted.Split('\n')[0],
                _ => facts.GetValueOrDefault(c, ""),
            })]);
        }
        void AddMore(Block block)
        {
            if (columns.Contains("MOUNTPOINTS"))
                foreach (var folder in block.Mounted.Split('\n').Skip(1)) rows.Add([.. columns.Select(c => c == "MOUNTPOINTS" ? folder : "")]);
        }
        void Walk(List<Block> blocks, string indent, bool first)
        {
            for (var i = 0; i < blocks.Count; i++)
            {
                var last = i == blocks.Count - 1;
                Add(blocks[i], first || raw ? "" : indent + (last ? "└─" : "├─"));
                AddMore(blocks[i]);
                if (!top) Walk(blocks[i].Below, first ? "" : indent + (last ? "  " : "│ "), false);
            }
        }
        if (list) foreach (var block in (top ? tree : All(tree)).DistinctBy(b => b.Device).OrderBy(b => b.Type == "lvm"))
            {
                Add(block, "");
                AddMore(block);
            }
        else Walk(tree, "", true);
        if (raw) return new Result(string.Concat(rows.Select(r => string.Join(' ', r) + "\n")), errors.Length > 0 ? 64 : 0, errors);
        // util-linux sets numbers to the right; names and words stay to the left.
        return new Result(Aligned(rows, [.. columns.Select((c, i) => (c, i)).Where(e => e.c is "RM" or "RO" or "SIZE" or "FSAVAIL" or "FSUSE%" or "FSSIZE" or "FSUSED" or "START").Select(e => e.i)]), errors.Length > 0 ? 64 : 0, errors);
    }

    private static string? SystemDevice(string path) => path is "/dev/vda" or "/dev/vda1" or "/dev/vda2" or "/dev/vda3" or "/dev/vda4" ? path[5..] : null;

    // The system's own partitions are not among the practice disks, so what they hold is written out here.
    private static readonly Dictionary<string, (string Type, string Label, string Uuid)> SystemHolds = new(StringComparer.Ordinal)
    {
        ["vda2"] = ("vfat", "EFI", "07AF-A9AC"), ["vda3"] = ("swap", "", "5b9e1c3a-6f0e-4d0a-9a51-2f4f7a1d8c22"), ["vda4"] = ("xfs", "rocky", "726bc781-b6f1-49ed-b938-17929071430d"),
    };

    private Dictionary<string, string> FactsOn(DiskSet disks, Block block)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        var small = block.Bytes < 512 * DiskSet.MiB;
        var sig = disks.Signatures.GetValueOrDefault(block.Device);
        var (type, label, uuid) = sig is not null ? (sig.Type, sig.Label, sig.Uuid) : SystemHolds.GetValueOrDefault(block.Device, ("", "", ""));
        (facts["FSTYPE"], facts["LABEL"], facts["UUID"]) = (type, label, uuid);
        facts["FSVER"] = type switch { "ext4" or "ext3" or "ext2" => "1.0", "vfat" => small ? "FAT16" : "FAT32", "swap" => "1", "LVM2_member" => "LVM2 001", _ => "" };
        if (sig is not null && block.Mounted.StartsWith('/'))
        {
            var (size, used, available) = SpaceOn(disks, block.Device);
            (facts["FSAVAIL"], facts["FSUSE%"], facts["FSSIZE"], facts["FSUSED"]) = (Binary(available * 1024), $"{(used + available == 0 ? 0 : used * 100 / (used + available))}%", Binary(size * 1024), Binary(used * 1024));
        }
        else if (block.Device == "vda2") (facts["FSAVAIL"], facts["FSUSE%"]) = ("191M", "5%");
        else if (block.Device == "vda4") (facts["FSAVAIL"], facts["FSUSE%"]) = ("16G", "10%");
        var disk = disks.FindDisk(block.Type == "part" ? block.Parent : block.Device);
        if (block.Device.StartsWith("vda", StringComparison.Ordinal)) facts["PTTYPE"] = "gpt";
        if (disk is { Table: not "none" }) (facts["PTTYPE"], facts["PTUUID"]) = (disk.Table, DiskSet.TableId(disk));
        if (disks.FindPart(block.Device) is { } part)
            (facts["PARTTYPENAME"], facts["PARTLABEL"], facts["PARTUUID"], facts["START"]) = (PartitionType(part.Type, disk?.Table == "gpt"), part.Name, DiskSet.PartUuid(block.Device), $"{part.Start}");
        return facts;
    }

    private static string PartitionType(string type, bool gpt) => type switch
    {
        "swap" => gpt ? "Linux swap" : "Linux swap / Solaris", "lvm" => "Linux LVM", "msftdata" => gpt ? "Microsoft basic data" : "W95 FAT32", "esp" => "EFI System",
        _ => gpt ? "Linux filesystem" : "Linux",
    };

    private Result ExamBlkid(List<string> args)
    {
        var disks = machine.ReadDisks();
        string? format = null, byLabel = null, byUuid = null;
        var tagsAsked = new List<string>();
        (string Key, string Value)? token = null;
        var named = new List<string>();
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-s" or "--match-tag" && i + 1 < args.Count) tagsAsked.Add(args[++i]);
            else if (args[i] is "-o" or "--output" && i + 1 < args.Count) format = args[++i];
            else if (args[i] is "-L" or "--label" && i + 1 < args.Count) byLabel = args[++i];
            else if (args[i] is "-U" or "--uuid" && i + 1 < args.Count) byUuid = args[++i];
            else if (args[i] is "-t" or "--match-token" && i + 1 < args.Count && args[++i].Split('=', 2) is [var key, var value]) token = (key, value.Trim('"'));
            else if (!args[i].StartsWith('-')) named.Add(args[i]);

        var found = new List<(string Path, List<(string Key, string Value)> Tags)>();
        if (named.Count == 0)
            foreach (var device in new[] { "vda2", "vda3", "vda4" }.Concat(disks.Devices()))
                // A disk with partitions is left out until it is asked for by name.
                if (TagsOf(disks, device, disks.FindDisk(device) is { Parts.Count: 0 }) is { Count: > 0 } tags) found.Add((DiskSet.PathOf(device), tags));
        foreach (var name in named)
            if ((SystemDevice(Full(name)) ?? disks.Short(Full(name))) is { Length: > 0 } device && TagsOf(disks, device, true) is { Count: > 0 } tags) found.Add((name, tags));

        bool Has((string Path, List<(string Key, string Value)> Tags) f, string key, string value) => f.Tags.Any(t => t.Key == key && t.Value == value);
        if (byLabel is not null || byUuid is not null)
            return found.FirstOrDefault(f => byLabel is not null ? Has(f, "LABEL", byLabel) : Has(f, "UUID", byUuid!)).Path is { } one ? new Result(one + "\n") : new Result("", 2);
        if (token is { } wanted) found = [.. found.Where(f => Has(f, wanted.Key, wanted.Value))];
        if (found.Count == 0) return new Result("", 2);
        if (tagsAsked.Count > 0) found = [.. found.Select(f => (f.Path, f.Tags.Where(t => tagsAsked.Contains(t.Key)).ToList())).Where(f => f.Item2.Count > 0)];
        return new Result(string.Concat(found.Select(f => format switch
        {
            "value" => string.Concat(f.Tags.Select(t => t.Value + "\n")),
            "device" => f.Path + "\n",
            "export" => $"DEVNAME={f.Path}\n{string.Concat(f.Tags.Select(t => $"{t.Key}={t.Value}\n"))}",
            _ => $"{f.Path}: {string.Join(' ', f.Tags.Select(t => $"{t.Key}=\"{t.Value}\""))}\n",
        })));
    }

    private static List<(string Key, string Value)> TagsOf(DiskSet disks, string device, bool table)
    {
        var sig = disks.Signatures.GetValueOrDefault(device);
        var (type, label, uuid) = sig is not null ? (sig.Type, sig.Label, sig.Uuid) : SystemHolds.GetValueOrDefault(device, ("", "", ""));
        var tags = new List<(string, string)>();
        if (type == "vfat" && (sig?.SizeMiB ?? 200) < 512) tags.Add(("SEC_TYPE", "msdos"));
        if (type == "vfat" && label.Length > 0) tags.Add(("LABEL_FATBOOT", label));
        if (label.Length > 0) tags.Add(("LABEL", label));
        if (uuid.Length > 0) tags.Add(("UUID", uuid));
        if (type is "xfs" or "vfat") tags.Add(("BLOCK_SIZE", "512"));
        if (IsExt(type)) tags.Add(("BLOCK_SIZE", sig!.SmallBlocks ? "1024" : "4096"));
        if (type.Length > 0) tags.Add(("TYPE", type));
        if (disks.FindPart(device) is { } part)
        {
            if (part.Name.Length > 0) tags.Add(("PARTLABEL", part.Name));
            tags.Add(("PARTUUID", DiskSet.PartUuid(device)));
        }
        if (table && type.Length == 0 && disks.FindDisk(device) is { Table: not "none" } disk) tags.AddRange([("PTUUID", DiskSet.TableId(disk)), ("PTTYPE", disk.Table)]);
        return tags;
    }
}
