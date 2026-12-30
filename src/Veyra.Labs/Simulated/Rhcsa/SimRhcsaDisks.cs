using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// What is on the practice server's two spare disks: partition tables, volume groups and filesystems. It is one text
/// file, so it is saved with the machine and survives a restart, as data on a disk does. What is mounted is under /run.
/// </summary>
internal sealed partial class DiskSet
{
    public const string Store = "/var/lib/veyralab/disks";
    public const long Sector = 512, MiB = 1024 * 1024;
    public const long SectorsPerMiB = MiB / Sector;
    public const long DiskSectors = 5120 * SectorsPerMiB;

    public sealed class Part
    {
        public int Number;
        public long Start, Sectors;
        /// <summary>linux, swap or lvm.</summary>
        public string Type = "linux";
        public string Name = "";
        public long End => Start + Sectors - 1;
        public long Bytes => Sectors * Sector;
    }

    public sealed class Disk
    {
        public required string Name;
        /// <summary>none, gpt or dos.</summary>
        public string Table = "none";
        public readonly List<Part> Parts = [];

        /// <summary>Takes the partition table off. What the partitions held stays where it was.</summary>
        public void Clear(DiskSet disks)
        {
            foreach (var part in Parts) disks.Leave(Name + part.Number);
            Parts.Clear();
            Table = "none";
        }
    }

    /// <summary>What a device holds: a filesystem, swap space or an LVM physical volume.</summary>
    public sealed class Signature
    {
        public required string Type;
        public string Uuid = "", Label = "";
        /// <summary>How large the filesystem was made or last grown, which may be less than its device.</summary>
        public long SizeMiB;
        /// <summary>mke2fs uses 1 KiB blocks for a filesystem that starts below 512 MiB, and it keeps them when it grows.</summary>
        public bool SmallBlocks;
        public int BlockKiB => SmallBlocks ? 1 : 4;
        /// <summary>An ext filesystem that was mounted since it was made or checked. It wants e2fsck -f before it is resized.</summary>
        public bool Unchecked;
        public string Notes => string.Join(',', new[] { SmallBlocks ? "1k" : "", Unchecked ? "used" : "" }.Where(n => n.Length > 0));
    }

    public sealed class Lv
    {
        public required string Name;
        public long Extents;
        /// <summary>Where its extents are, in order. A volume may sit on several physical volumes.</summary>
        public readonly List<Run> Runs = [];
    }

    /// <summary>Extents next to each other on one physical volume.</summary>
    public sealed record Run(string Pv, long Start, long Count);

    public sealed class Vg
    {
        public required string Name;
        public long ExtentMiB = 4;
        public readonly List<string> Pvs = [];
        public readonly List<Lv> Lvs = [];
    }

    public readonly List<Disk> All = [new() { Name = "vdb" }, new() { Name = "vdc" }];
    public readonly Dictionary<string, Signature> Signatures = new(StringComparer.Ordinal);
    public readonly List<Vg> Groups = [];
    private int _made;

    public static DiskSet Load(string text)
    {
        var disks = new DiskSet();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\t');
            long Number(int i) => long.Parse(f[i], CultureInfo.InvariantCulture);
            bool Noted(string note) => f.Length > 6 && f[6].Split(',').Contains(note);
            switch (f[0])
            {
                case "made": disks._made = (int)Number(1); break;
                case "disk": disks.Disk_(f[1])!.Table = f[2]; break;
                case "part": disks.Disk_(f[1])!.Parts.Add(new() { Number = (int)Number(2), Start = Number(3), Sectors = Number(4), Type = f[5], Name = f[6] }); break;
                case "sig": disks.Signatures[f[1]] = new() { Type = f[2], Uuid = f[3], Label = f[4], SizeMiB = Number(5), SmallBlocks = Noted("1k"), Unchecked = Noted("used") }; break;
                case "vg":
                    var vg = new Vg { Name = f[1], ExtentMiB = Number(2) };
                    disks.Groups.Add(vg);
                    break;
                case "pv": disks.Groups[^1].Pvs.Add(f[1]); break;
                case "lv": disks.Groups[^1].Lvs.Add(new() { Name = f[1], Extents = Number(2) }); break;
                case "run": disks.Groups[^1].Lvs[^1].Runs.Add(new(f[1], Number(2), Number(3))); break;
                case "trace": disks.Traces[f[1]] = new() { Type = f[2], Uuid = f[3], Label = f[4], SizeMiB = Number(5), SmallBlocks = Noted("1k"), Unchecked = Noted("used") }; break;
            }
        }
        // A machine saved before volumes had places gets them now.
        foreach (var vg in disks.Groups)
            foreach (var lv in vg.Lvs.Where(l => l.Runs.Count == 0))
            {
                var extents = lv.Extents;
                lv.Extents = 0;
                disks.Give(vg, lv, extents);
            }
        return disks;
    }

    public string Save()
    {
        var text = new StringBuilder().Append(CultureInfo.InvariantCulture, $"made\t{_made}\n");
        foreach (var disk in All)
        {
            text.Append($"disk\t{disk.Name}\t{disk.Table}\n");
            foreach (var p in disk.Parts) text.Append(CultureInfo.InvariantCulture, $"part\t{disk.Name}\t{p.Number}\t{p.Start}\t{p.Sectors}\t{p.Type}\t{p.Name}\n");
        }
        foreach (var (device, s) in Signatures) text.Append(CultureInfo.InvariantCulture, $"sig\t{device}\t{s.Type}\t{s.Uuid}\t{s.Label}\t{s.SizeMiB}\t{s.Notes}\n");
        foreach (var vg in Groups)
        {
            text.Append(CultureInfo.InvariantCulture, $"vg\t{vg.Name}\t{vg.ExtentMiB}\n");
            foreach (var pv in vg.Pvs) text.Append($"pv\t{pv}\n");
            foreach (var lv in vg.Lvs) 
            {
                text.Append(CultureInfo.InvariantCulture, $"lv\t{lv.Name}\t{lv.Extents}\n");
                foreach (var run in lv.Runs) text.Append(CultureInfo.InvariantCulture, $"run\t{run.Pv}\t{run.Start}\t{run.Count}\n");
            }
        }
        foreach (var (place, s) in Traces) text.Append(CultureInfo.InvariantCulture, $"trace\t{place}\t{s.Type}\t{s.Uuid}\t{s.Label}\t{s.SizeMiB}\t{s.Notes}\n");
        return text.ToString();
    }

    private Disk? Disk_(string name) => All.FirstOrDefault(d => d.Name == name);

    public Disk? FindDisk(string device) => Disk_(Short(device));

    /// <summary>A new UUID. They are counted, not random, so that the same work gives the same machine.</summary>
    public string NewUuid(string type)
    {
        var hex = SimMachine.Sha256($"disk-{++_made}");
        // LVM writes its ids in its own way: 32 letters and digits as 6-4-4-4-4-4-6.
        if (type == "LVM2_member") return $"{hex[..6]}-{hex[6..10]}-{hex[10..14]}-{hex[14..18]}-{hex[18..22]}-{hex[22..26]}-{hex[26..32]}";
        return type == "vfat" ? $"{hex[..4]}-{hex[4..8]}".ToUpperInvariant() : $"{hex[..8]}-{hex[8..12]}-4{hex[13..16]}-a{hex[17..20]}-{hex[20..32]}";
    }

    // ---- names ---------------------------------------------------------------------------------

    /// <summary>A device's short name: vdb, vdb1 or group/volume, from any of the paths it goes by. "" when it is none.</summary>
    public string Short(string device)
    {
        if (device.StartsWith("/dev/mapper/", StringComparison.Ordinal))
        {
            var mapped = device[12..];
            foreach (var vg in Groups)
                foreach (var lv in vg.Lvs)
                    if (mapped == Mapper(vg.Name, lv.Name)) return $"{vg.Name}/{lv.Name}";
            return "";
        }
        if (device.StartsWith("/dev/dm-", StringComparison.Ordinal))
            return int.TryParse(device[8..], out var number) && number >= 0 && number < Volumes().Count ? Volumes()[number] : "";
        var name = device.StartsWith("/dev/", StringComparison.Ordinal) ? device[5..] : device;
        return Devices().Contains(name) ? name : "";
    }

    public static string Mapper(string vg, string lv) => $"{vg.Replace("-", "--")}-{lv.Replace("-", "--")}";

    /// <summary>The volumes as group/volume, in the order of the numbers the kernel gives them: the first is /dev/dm-0.</summary>
    public List<string> Volumes() => [.. Groups.SelectMany(g => g.Lvs.Select(l => $"{g.Name}/{l.Name}"))];

    public static string PathOf(string name) => name.Split('/') is [var vg, var lv] ? $"/dev/mapper/{Mapper(vg, lv)}" : "/dev/" + name;

    public IEnumerable<string> Devices() => All.SelectMany(d => d.Parts.OrderBy(p => p.Number).Select(p => d.Name + p.Number).Prepend(d.Name))
        .Concat(Volumes());

    /// <summary>The path the kernel gives a device. It knows a volume by its number: /dev/dm-0, /dev/dm-1 and on.</summary>
    public string KernelPath(string path) => Short(path) is var name && Volumes().IndexOf(name) is var number and >= 0 ? $"/dev/dm-{number}" : path;

    public Part? FindPart(string name) => All.SelectMany(d => d.Parts.Select(p => (Name: d.Name + p.Number, Part: p))).FirstOrDefault(p => p.Name == name).Part;

    public (Vg Group, Lv Volume)? FindLv(string name) => name.Split('/') is [var vg, var lv] && Groups.FirstOrDefault(g => g.Name == vg) is { } group
        && group.Lvs.FirstOrDefault(l => l.Name == lv) is { } volume ? (group, volume) : null;

    /// <summary>The device's size in bytes.</summary>
    public long Size(string name) =>
        FindDisk(name) is not null ? DiskSectors * Sector
        : FindPart(name) is { } part ? part.Bytes
        : FindLv(name) is var (vg, lv) ? lv.Extents * vg.ExtentMiB * MiB : 0;

    /// <summary>The device a filesystem, swap area or LABEL= / UUID= spec means, or "".</summary>
    public string Resolve(string spec)
    {
        if (spec.StartsWith("UUID=", StringComparison.Ordinal) || spec.StartsWith("/dev/disk/by-uuid/", StringComparison.Ordinal))
        {
            var uuid = spec[(spec.LastIndexOfAny(['=', '/']) + 1)..].Trim('"');
            return Signatures.FirstOrDefault(s => s.Value.Uuid == uuid && s.Value.Type != "LVM2_member").Key ?? "";
        }
        if (spec.StartsWith("LABEL=", StringComparison.Ordinal))
            return Labelled(spec[6..].Trim('"'));
        if (spec.StartsWith("/dev/disk/by-label/", StringComparison.Ordinal)) return Labelled(spec["/dev/disk/by-label/".Length..]);
        if (spec.StartsWith("PARTLABEL=", StringComparison.Ordinal) || spec.StartsWith("/dev/disk/by-partlabel/", StringComparison.Ordinal))
        {
            var name = spec[(spec.LastIndexOfAny(['=', '/']) + 1)..].Trim('"');
            return All.SelectMany(d => d.Parts.Where(p => p.Name == name && name.Length > 0).Select(p => d.Name + p.Number)).FirstOrDefault() ?? "";
        }
        if (spec.StartsWith("PARTUUID=", StringComparison.Ordinal) || spec.StartsWith("/dev/disk/by-partuuid/", StringComparison.Ordinal))
        {
            var id = spec[(spec.LastIndexOfAny(['=', '/']) + 1)..].Trim('"');
            return All.SelectMany(disk => disk.Parts.Select(p => disk.Name + p.Number)).FirstOrDefault(p => PartUuid(p) == id) ?? "";
        }
        return Short(spec);
    }

    /// <summary>The partition's own id, the same every time for the same place on the same disk.</summary>
    public static string PartUuid(string partition) => $"9a1c4e70-2d5b-4f08-9c3e-{(int)partition[2]:x2}{int.Parse(partition[3..], CultureInfo.InvariantCulture):x10}";

    /// <summary>The id of a disk's partition table.</summary>
    public static string TableId(Disk disk) => disk.Table == "gpt" ? $"af69fac5-037f-4808-bd64-f66605268e{(int)disk.Name[2]:x2}" : $"5aac7b{(int)disk.Name[2]:x2}";

    private string Labelled(string label) => Signatures.FirstOrDefault(s => s.Value.Label == label && label.Length > 0).Key ?? "";

    public Vg? GroupOfPv(string name) => Groups.FirstOrDefault(g => g.Pvs.Contains(name));

    public long PvExtents(string pv, long extentMiB) => (PvBytes(pv) - MiB) / (extentMiB * MiB);

    public long VgExtents(Vg vg) => vg.Pvs.Sum(p => PvExtents(p, vg.ExtentMiB));

    public long VgFree(Vg vg) => VgExtents(vg) - vg.Lvs.Sum(l => l.Extents);

}
