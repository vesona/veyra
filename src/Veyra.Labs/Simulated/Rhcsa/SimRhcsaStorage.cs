using System.Globalization;
using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>Disks on the practice server: how they start out, what is mounted, what a restart does and how it is graded.</summary>
public sealed partial class SimMachine
{
    internal const string Mounts = "/run/veyra/mounts";
    internal const string Swaps = "/run/veyra/swaps";
    private const string SystemSwap = "/dev/vda3";
    internal const string RootUuid = "726bc781-b6f1-49ed-b938-17929071430d";
    private const string FirmwareUuid = "07AF-A9AC";
    private const string SwapUuid = "5b9e1c3a-6f0e-4d0a-9a51-2f4f7a1d8c22";

    internal DiskSet ReadDisks() => DiskSet.Load(Files.GetValueOrDefault(DiskSet.Store)?.Content ?? "");

    internal void WriteDisks(DiskSet disks)
    {
        foreach (var uuid in disks.Overwritten) Erase(uuid);
        disks.Overwritten.Clear();
        Put(DiskSet.Store, disks.Save(), "root", "root", "600");
        NameDevices(disks);
    }

    // The entries under /dev that ls and tab completion see.
    private void NameDevices(DiskSet disks)
    {
        foreach (var path in Files.Keys.Where(p => p.StartsWith("/dev/vd", StringComparison.Ordinal) || p.StartsWith("/dev/mapper/", StringComparison.Ordinal)
            || p.StartsWith("/dev/dm-", StringComparison.Ordinal) || Files[p].Owner == "disk-link"
            || p.StartsWith("/dev/", StringComparison.Ordinal) && Files[p].Link?.StartsWith("../dm-", StringComparison.Ordinal) == true).ToList()) Files.Remove(path);
        Put("/dev/mapper/control", "", "root", "root", "600");
        foreach (var name in disks.Devices().Concat(["vda", "vda1", "vda2", "vda3", "vda4"]))
        {
            var path = DiskSet.PathOf(name);
            var volume = disks.Volumes().IndexOf(name);
            Put(volume < 0 ? path : $"/dev/dm-{volume}", "", "root", "disk", "660");
            if (volume < 0) continue;
            // A volume's real name is its number. /dev/GROUP/VOLUME and /dev/mapper/GROUP-VOLUME are links to it.
            foreach (var link in new[] { path, $"/dev/{name}" })
            {
                Put(link, "", "root", "root", "777");
                Files[link].Link = $"../dm-{volume}";
            }
        }
        Put("/proc/partitions", ProcPartitions(disks), "root", "root", "444");
    }

    private static string ProcPartitions(DiskSet disks)
    {
        var text = new StringBuilder("major minor  #blocks  name\n\n");
        void Row(int major, int minor, long bytes, string name) => text.Append($"{major,4} {minor,8} {bytes / 1024,10} {name}\n");
        Row(252, 0, 20480 * DiskSet.MiB, "vda");
        foreach (var (number, mib) in new[] { (1, 2), (2, 200), (3, 2048), (4, 18230) }) Row(252, number, mib * DiskSet.MiB, $"vda{number}");
        for (var d = 0; d < disks.All.Count; d++)
        {
            Row(252, (d + 1) * 16, DiskSet.DiskSectors * DiskSet.Sector, disks.All[d].Name);
            foreach (var part in disks.All[d].Parts.OrderBy(p => p.Number)) Row(252, (d + 1) * 16 + part.Number, part.Bytes, $"{disks.All[d].Name}{part.Number}");
        }
        var volumes = disks.Volumes();
        for (var v = 0; v < volumes.Count; v++) Row(253, v, disks.Size(volumes[v]), $"dm-{v}");
        return text.ToString();
    }

    private void SetUpStorage()
    {
        Put("/etc/fstab", "\n#\n# /etc/fstab\n#\n# Accessible filesystems, by reference, are maintained under '/dev/disk/'.\n# See man pages fstab(5), findfs(8), mount(8) and/or blkid(8) for more info.\n#\n"
            + $"UUID={RootUuid} /                       xfs     defaults        0 0\n"
            + $"UUID={FirmwareUuid}          /boot/efi               vfat    defaults,umask=0077,shortname=winnt 0 2\n"
            + $"UUID={SwapUuid} none                    swap    defaults        0 0\n");
        WriteDisks(new DiskSet());
    }

    // ---- mounting ------------------------------------------------------------------------------

    /// <summary>What is mounted on the spare disks' filesystems: device, folder, type and options.</summary>
    internal List<(string Device, string Folder, string Type, string Options)> Mounted() =>
        [.. (Files.GetValueOrDefault(Mounts)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t')).Select(f => (f[0], f[1], f[2], f[3]))];

    private void SaveMounts(IEnumerable<(string Device, string Folder, string Type, string Options)> mounts) =>
        Put(Mounts, string.Concat(mounts.Select(m => $"{m.Device}\t{m.Folder}\t{m.Type}\t{m.Options}\n")));

    // The files of a filesystem that is not mounted are kept under its UUID, where no path reaches them.
    private void MoveTree(string from, string to)
    {
        foreach (var path in Files.Keys.Where(p => p == from || p.StartsWith(from.TrimEnd('/') + "/", StringComparison.Ordinal)).ToList())
        {
            Files[to + path[from.Length..]] = Files[path];
            Files.Remove(path);
        }
    }

    private void ShareTree(string from, string to)
    {
        foreach (var path in Files.Keys.Where(p => p == from || p.StartsWith(from + "/", StringComparison.Ordinal)).ToList())
            Files.TryAdd(to + path[from.Length..], Files[path]);
    }

    internal void Attach(string device, string uuid, string folder, string type, string options)
    {
        var mounts = Mounted();
        // What the folder already holds is hidden until the filesystem is unmounted again.
        MoveTree(folder, $"under:{folder}");
        // A filesystem may be mounted in two places. The second one shows the same files.
        if (mounts.LastOrDefault(m => m.Device == device).Folder is { } first) ShareTree(first, folder);
        else MoveTree($"vol:{uuid}", folder);
        if (!Files.ContainsKey(folder)) Files[folder] = NewRoot(type);
        mounts.Add((device, folder, type, options));
        SaveMounts(mounts);
        NoteMountUnit(folder, true);
        var disks = ReadDisks();
        if (disks.Signatures.GetValueOrDefault(device) is { Type: "ext2" or "ext3" or "ext4", Unchecked: false } sig)
        {
            sig.Unchecked = true;
            WriteDisks(disks);
        }
    }

    // The top folder of a new filesystem has no SELinux label until restorecon gives it one, wherever it is mounted.
    private SimFile NewRoot(string type = "") =>
        new() { IsDirectory = true, Mode = Octal("755"), Modified = Now, Label = type is "vfat" or "msdos" ? "dosfs_t" : "unlabeled_t" };

    // Takes a filesystem out of its folder. Labels are kept on the disk, so it has them wherever it is mounted next.
    private void PutAway(string folder, string uuid)
    {
        KeepLabels(folder);
        MoveTree(folder, $"vol:{uuid}");
        MoveTree($"under:{folder}", folder);
    }

    internal void Detach(string folder)
    {
        var mounts = Mounted();
        var at = mounts.FindLastIndex(m => m.Folder == folder);
        if (at < 0) return;
        var uuid = ReadDisks().Signatures.GetValueOrDefault(mounts[at].Device)?.Uuid ?? "lost";
        if (mounts.FirstOrDefault(m => m.Device == mounts[at].Device && m.Folder != folder).Folder is { } other)
        {
            // It stays mounted in the other place, which gets what is new here.
            ShareTree(folder, other);
            foreach (var path in Files.Keys.Where(p => p == folder || p.StartsWith(folder + "/", StringComparison.Ordinal)).ToList()) Files.Remove(path);
            MoveTree($"under:{folder}", folder);
        }
        else PutAway(folder, uuid);
        mounts.RemoveAt(at);
        SaveMounts(mounts);
        NoteMountUnit(folder, false);
    }

    /// <summary>A volume or its group got another name while it was mounted or used as swap.</summary>
    internal void RenameMounted(Func<string, string> renamed)
    {
        SaveMounts([.. Mounted().Select(m => m with { Device = renamed(m.Device) })]);
        var volumes = ReadDisks().Groups.SelectMany(g => g.Lvs.Select(l => $"{g.Name}/{l.Name}")).ToDictionary(DiskSet.PathOf, renamed);
        SaveSwap([.. ActiveSwap().Select(d => volumes.TryGetValue(d, out var name) ? DiskSet.PathOf(name) : d)]);
    }

    /// <summary>A filesystem that is not mounted got another UUID; its files are kept under it.</summary>
    internal void RenameVolume(string from, string to)
    {
        MoveTree($"vol:{from}", $"vol:{to}");
    }

    /// <summary>Forgets what a filesystem held, when its device is formatted or wiped.</summary>
    internal void Erase(string uuid)
    {
        foreach (var path in Files.Keys.Where(p => p == $"vol:{uuid}" || p.StartsWith($"vol:{uuid}/", StringComparison.Ordinal)).ToList()) Files.Remove(path);
    }

    /// <summary>Puts a file into a filesystem that is not mounted, for a task that starts with data on a disk.</summary>
    internal void PutOnVolume(string uuid, string name, string content)
    {
        if (!Files.ContainsKey($"vol:{uuid}")) Files[$"vol:{uuid}"] = NewRoot();
        if (name.EndsWith('/')) Files[$"vol:{uuid}/{name.TrimEnd('/')}"] = new SimFile { IsDirectory = true, Mode = Octal("700"), Modified = Now };
        else if (name.Length > 0) Files[$"vol:{uuid}/{name}"] = new SimFile { Content = content, Modified = Now };
    }

    /// <summary>One fstab line that says what to mount.</summary>
    internal sealed record FstabEntry(string Spec, string Folder, string Type, string Options)
    {
        public bool Has(string option) => Options.Split(',').Contains(option);

        /// <summary>The "pri=" of a swap line. The kernel uses the swap with the highest number first.</summary>
        public int? Priority => Options.Split(',').FirstOrDefault(o => o.StartsWith("pri=", StringComparison.Ordinal)) is { } set && int.TryParse(set[4..], out var number) ? number : null;
        /// <summary>A folder that another server shares, so there is no disk behind it here.</summary>
        public bool IsShare => Type is "nfs" or "nfs4";
    }

    internal List<FstabEntry> FstabEntries() =>
        ReadFstab(Files.GetValueOrDefault("/etc/fstab")?.Content ?? "");

    internal static List<FstabEntry> ReadFstab(string table) =>
        [.. table.Split('\n').Select(l => l.Split('#')[0])
            .Select(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            .Where(f => f.Length >= 3)
            .Select(f => new FstabEntry(f[0], f[1], f[2], f.Length > 3 ? f[3] : "defaults"))];

    /// <summary>Whether an entry is for the system disk, which the simulation never takes apart.</summary>
    internal static bool SystemEntry(FstabEntry e) => e.Folder is "/" or "/boot" or "/boot/efi" || e.Spec is $"UUID={SwapUuid}" or SystemSwap;

    // What mount takes in the options column. A real server stops at boot on a misspelt one, so this one does too.
    private static readonly HashSet<string> MountOptions = new(StringComparer.Ordinal)
    {
        "defaults", "ro", "rw", "exec", "noexec", "suid", "nosuid", "dev", "nodev", "sync", "async", "dirsync", "auto", "noauto",
        "user", "nouser", "users", "owner", "group", "atime", "noatime", "relatime", "strictatime", "diratime", "nodiratime",
        "nofail", "_netdev", "discard", "inode64", "nouuid", "noquota", "usrquota", "grpquota", "prjquota", "quota", "acl",
        "user_xattr", "flush", "sw",
    };

    private static readonly string[] ValuedOptions =
        ["pri", "uid", "gid", "umask", "fmask", "dmask", "shortname", "codepage", "iocharset", "data", "errors", "logbufs", "logbsize", "context", "comment"];

    private static bool KnownOptions(FstabEntry entry) => UnknownOption(entry) is null;

    private static string? UnknownOption(FstabEntry entry) => entry.Options.Split(',').FirstOrDefault(o => !(MountOptions.Contains(o)
        || o.StartsWith("x-", StringComparison.Ordinal) || o.IndexOf('=') is var at and > 0 && ValuedOptions.Contains(o[..at])));

    /// <summary>
    /// Mounts one entry, a disk or a share. Null when that worked, or the reason why not. At a start systemd makes a missing folder
    /// itself, which the mount command does not (seen on Rocky 10.3).
    /// </summary>
    internal string? MountEntry(FstabEntry entry, bool starting = false)
    {
        if (entry.IsShare) return MountNfs(entry.Spec, entry.Folder.TrimEnd('/'), entry.Options);
        var disks = ReadDisks();
        var device = disks.Resolve(entry.Spec);
        if (device.Length == 0) return $"mount: {entry.Folder}: can't find {entry.Spec}.";
        if (entry.Type is not ("auto" or "xfs" or "ext2" or "ext3" or "ext4" or "vfat" or "swap" or "iso9660"))
            return $"mount: {entry.Folder}: unknown filesystem type '{entry.Type}'.";
        disks.Signatures.TryGetValue(device, out var sig);
        if (sig is { Type: "swap" or "LVM2_member" } && entry.Type == "auto") return $"mount: {entry.Folder}: unknown filesystem type '{sig.Type}'.";
        if (sig is { Type: "xfs" or "ext4" or "ext3" } && (entry.Type == "auto" || entry.Type == sig.Type) && !KnownOptions(entry))
            return $"mount: {entry.Folder}: fsconfig system call failed: {sig.Type}: Unknown parameter '{UnknownOption(entry)}'.";
        if (sig is null || sig.Type is "swap" or "LVM2_member" || !KnownOptions(entry) || (entry.Type != "auto" && entry.Type != sig.Type)
            // A filesystem larger than its device was cut off by a smaller volume or partition.
            || sig.SizeMiB * DiskSet.MiB > disks.Size(device))
            return $"mount: {entry.Folder}: wrong fs type, bad option, bad superblock on {DiskSet.PathOf(device)}, missing codepage or helper program, or other error.";
        if (starting && !Files.ContainsKey(entry.Folder)) Folder(entry.Folder);
        if (Files.GetValueOrDefault(entry.Folder) is not { IsDirectory: true }) return $"mount: {entry.Folder}: mount point does not exist.";
        if (Mounted().Any(m => m.Device == device && m.Folder == entry.Folder)) return null;
        Attach(device, sig.Uuid, entry.Folder, sig.Type, entry.Options);
        return null;
    }

    internal List<string> ActiveSwap() => [.. (Files.GetValueOrDefault(Swaps)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    internal void SaveSwap(IEnumerable<string> devices) => Put(Swaps, string.Concat(devices.Select(d => d + "\n")));

    private void BootStorage()
    {
        // /run is already gone, so the table of mounts is empty. Files left in mounted places go back to their volumes first.
        foreach (var (folder, uuid) in MountedBeforeRestart())
        {
            PutAway(folder, uuid);
        }
        SaveMounts([]);
        NameDevices(ReadDisks());
        SystemdReadFstab();
        // The system's own swap comes back only while fstab still names it.
        SaveSwap(FstabEntries().Any(e => e.Type == "swap" && e.Spec is $"UUID={SwapUuid}" or SystemSwap) ? [SystemSwap] : []);
        foreach (var entry in FstabEntries().Where(e => !SystemEntry(e) && !e.Has("noauto") && !e.Type.StartsWith("nfs", StringComparison.Ordinal) && e.Type != "autofs"))
        {
            var error = entry.Type != "swap" ? MountEntry(entry, starting: true) : KnownOptions(entry) ? SwapOn(ReadDisks().Resolve(entry.Spec), entry.Spec, entry.Priority) : $"swapon: {entry.Spec}: unknown option in {entry.Options}";
            if (error is null || entry.Has("nofail")) continue;
            Log("systemd[1]", $"Timed out waiting for device {entry.Spec}.");
            Log("mount", error);
            Log("systemd[1]", $"Dependency failed for {(entry.Type == "swap" ? "Swaps" : entry.Folder)}.");
            // Swap that is missing only delays the start. Emergency mode is for file systems (seen on Rocky 10.3).
            if (entry.Type == "swap") continue;
            Log("systemd[1]", "Dependency failed for Local File Systems.");
            SetBootStage("emergency");
        }
    }

    // Set while a restart is under way, since /run is emptied before the filesystems are put back.
    private readonly List<(string Folder, string Uuid)> _wasMounted = [];

    private List<(string Folder, string Uuid)> MountedBeforeRestart()
    {
        var found = _wasMounted.ToList();
        _wasMounted.Clear();
        return found;
    }

    internal void RememberMounts()
    {
        var disks = ReadDisks();
        _wasMounted.Clear();
        _wasMounted.AddRange(Enumerable.Reverse(Mounted()).Select(m => (m.Folder, disks.Signatures.GetValueOrDefault(m.Device)?.Uuid ?? "lost")));
    }

    internal string? SwapOn(string device, string named, int? priority = null)
    {
        if (device.Length == 0 && !named.StartsWith("/dev/", StringComparison.Ordinal) && Files.TryGetValue(named, out var file))
        {
            if (!IsSwapFile(named)) return $"swapon: {named}: read swap header failed";
            var on = ActiveSwap();
            if (!on.Contains(named)) SaveSwap([.. on, named]);
            SetSwapPriority(named, priority);
            // It works, with a warning for a file others can read.
            return null;
        }
        if (device.Length == 0) return $"swapon: cannot open {named}: No such file or directory";
        var disks = ReadDisks();
        if (disks.Signatures.GetValueOrDefault(device)?.Type != "swap") return $"swapon: {DiskSet.PathOf(device)}: read swap header failed";
        var active = ActiveSwap();
        if (!active.Contains(DiskSet.PathOf(device))) SaveSwap([.. active, DiskSet.PathOf(device)]);
        SetSwapPriority(DiskSet.PathOf(device), priority);
        return null;
    }

    // ---- mount units ---------------------------------------------------------------------------

    /// <summary>What a mount unit asks for, or null when it is none, or one for a share on another server.</summary>
    private FstabEntry? MountUnit(string unit)
    {
        if (!unit.EndsWith(".mount", StringComparison.Ordinal)) return null;
        var lines = (Files.GetValueOrDefault(UnitFileOf(unit) ?? "")?.Content ?? "").Split('\n').Select(l => l.Trim().Split('=', 2))
            .Where(w => w.Length == 2).GroupBy(w => w[0].Trim()).ToDictionary(g => g.Key, g => g.Last()[1].Trim());
        if (lines.GetValueOrDefault("Type") is "nfs" or "nfs4" || lines.GetValueOrDefault("What", "").Contains(":/")) return null;
        return new(lines.GetValueOrDefault("What", ""), lines.GetValueOrDefault("Where", ""), lines.GetValueOrDefault("Type") is { Length: > 0 } type ? type : "auto", lines.GetValueOrDefault("Options") is { Length: > 0 } options ? options : "defaults");
    }

    // A unit is called after the folder it mounts: /srv/files is srv-files.mount, and a "-" in a name becomes \x2d.
    private static string MountUnitName(string folder) => folder.Trim('/').Replace("-", "\\x2d").Replace('/', '-') + ".mount";

    private string? StartingStorage(string unit)
    {
        if (MountUnit(unit) is not { } asked) return null;
        var folder = asked.Folder.TrimEnd('/');
        if (asked.Spec.Length == 0 || folder.Length == 0 || MountUnitName(folder) != unit)
            return $"Failed to start {unit}: Unit {unit} has a bad unit file setting.\nSee system logs and 'systemctl status {unit}' for details.";
        if (MountEntry(asked with { Folder = folder }, starting: true) is not { } why) return null;
        Log("mount", why);
        return "Job failed. See \"journalctl -xe\" for details.";
    }

    private void StoppedStorage(string unit)
    {
        if (MountUnit(unit) is { } asked) Detach(asked.Folder.TrimEnd('/'));
    }

    // systemd notices what mount and umount do by hand, so the unit's state always says whether the folder is mounted.
    private void NoteMountUnit(string folder, bool mounted)
    {
        var unit = MountUnitName(folder);
        if (!mounted) Files.Remove(ActiveUnits + unit);
        else if (UnitFileOf(unit) is not null) Put(ActiveUnits + unit, "");
    }

    // ---- tasks ---------------------------------------------------------------------------------

    private bool ApplyStorageTask(StepSpec step)
    {
        var a = step.Args;
        long Number(string key) => long.Parse(a[key], CultureInfo.InvariantCulture);
        var disks = ReadDisks();
        switch (step.Op)
        {
            // A volume with data on it, mounted at boot: disk, group, volume, mib, fs, folder.
            case "rhcsa_storage_volume":
                var disk = disks.FindDisk(a["disk"])!;
                if (disk.Table == "none")
                {
                    disk.Table = "gpt";
                    disk.Parts.Add(new() { Number = 1, Start = 2048, Sectors = Number("pvmib") * DiskSet.SectorsPerMiB, Type = "lvm", Name = "lvm" });
                }
                var pv = disk.Name + "1";
                disks.Signatures[pv] = new() { Type = "LVM2_member", Uuid = disks.NewUuid("LVM2_member") };
                var group = new DiskSet.Vg { Name = a["group"], ExtentMiB = 4 };
                group.Pvs.Add(pv);
                var volume = new DiskSet.Lv { Name = a["volume"] };
                group.Lvs.Add(volume);
                disks.Groups.Add(group);
                disks.Give(group, volume, Number("mib") / 4);
                var made = new DiskSet.Signature { Type = a["fs"], Uuid = disks.NewUuid(a["fs"]), SizeMiB = Number("mib") };
                disks.Signatures[$"{a["group"]}/{a["volume"]}"] = made;
                WriteDisks(disks);
                PutOnVolume(made.Uuid, "", "");
                PutOnVolume(made.Uuid, a["file"], "Keep this file. It was here before you started.\n");
                Put(a["folder"] + "/.keep", "");
                Files.Remove(a["folder"] + "/.keep");
                Append("/etc/fstab", $"{DiskSet.PathOf($"{a["group"]}/{a["volume"]}")} {a["folder"]} {a["fs"]} defaults 0 0\n");
                Reboot();
                return true;
            // A line in fstab for a device that is not there, then a restart: the machine comes up in emergency mode.
            case "rhcsa_storage_bad_fstab":
                Put(a["folder"] + "/.keep", "");
                Files.Remove(a["folder"] + "/.keep");
                Append("/etc/fstab", $"UUID={a["uuid"]} {a["folder"]} xfs defaults 0 0\n");
                Reboot();
                return true;
            default: return false;
        }
    }

    private void Append(string path, string line) => Files[path].Content += line;

    private bool? StorageHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        if (!type.StartsWith("rhcsa_storage_", StringComparison.Ordinal)) return null;
        var disks = ReadDisks();
        long Number(string key) => long.Parse(args[key], CultureInfo.InvariantCulture);
        bool Between(long bytes) => bytes >= Number("min") * DiskSet.MiB && bytes <= Number("max") * DiskSet.MiB;
        // When the task says which disk a volume group is to use.
        bool OnDisk() => !args.TryGetValue("disk", out var disk)
            || disks.Groups.Any(g => g.Name == args["group"] && g.Pvs.All(pv => pv.StartsWith(disk, StringComparison.Ordinal)));
        // A partition of the disk, or a logical volume in a group on it.
        bool LiesOn(string device, string disk) => device.StartsWith(disk, StringComparison.Ordinal)
            || disks.FindLv(device) is var (group, _) && group.Pvs.All(p => p.StartsWith(disk, StringComparison.Ordinal));
        var mounted = args.ContainsKey("folder") ? Mounted().LastOrDefault(m => m.Folder == args["folder"]) : default;
        switch (type)
        {
            case "rhcsa_storage_gpt": return disks.FindDisk(args["disk"])?.Table == "gpt";
            // A partition of the asked size and type on the disk.
            case "rhcsa_storage_partition":
                return disks.FindDisk(args["disk"])?.Parts.Any(p => (p.Type == args["type"] || args["type"] == "linux" && p.Type == "msftdata") && Between(p.Bytes)) ?? false;
            case "rhcsa_storage_partition_count": return disks.FindDisk(args["disk"])?.Parts.Count == Number("count");
            case "rhcsa_storage_vg":
                return disks.Groups.Any(g => g.Name == args["group"] && (!args.ContainsKey("extent") || g.ExtentMiB == Number("extent"))) && OnDisk();
            case "rhcsa_storage_lv":
                return disks.FindLv($"{args["group"]}/{args["volume"]}") is var (vg, lv) && Between(lv.Extents * vg.ExtentMiB * DiskSet.MiB) && OnDisk();
            case "rhcsa_storage_lv_extents":
                return disks.FindLv($"{args["group"]}/{args["volume"]}") is var (_, counted) && counted.Extents == Number("extents");
            // Mounted after a restart, of the right type and, when asked, on the right volume and named in fstab as asked.
            case "rhcsa_storage_mounted":
                if (mounted.Device is null || mounted.Type != args["fs"]) return false;
                if (args.TryGetValue("device", out var wanted) && mounted.Device != wanted) return false;
                if (args.TryGetValue("on", out var disk) && !mounted.Device.StartsWith(disk, StringComparison.Ordinal)) return false;
                var line = FstabEntries().LastOrDefault(e => e.Folder == args["folder"]);
                return line is not null && (!args.TryGetValue("by", out var by) || line.Spec.StartsWith(by.ToUpperInvariant() + "=", StringComparison.Ordinal) || line.Spec.StartsWith($"/dev/disk/by-{by}/", StringComparison.Ordinal))
                    && (!args.TryGetValue("label", out var label) || disks.Signatures.GetValueOrDefault(mounted.Device)?.Label == label);
            // The filesystem itself, not only the volume under it, is at least this large.
            case "rhcsa_storage_fs_size":
                return mounted.Device is not null && disks.Signatures.GetValueOrDefault(mounted.Device) is { } grown && grown.SizeMiB >= Number("min") && (!args.ContainsKey("max") || grown.SizeMiB <= Number("max"));
            case "rhcsa_storage_file":
                return Files.GetValueOrDefault($"{args["folder"]}/{args["file"]}")?.Content.StartsWith("Keep this file", StringComparison.Ordinal) ?? false;
            // Swap on the spare disks that is in use after a restart.
            case "rhcsa_storage_swap":
                return Between(ActiveSwap().Where(d => d != SystemSwap && (!args.TryGetValue("on", out var holder) || LiesOn(disks.Short(d), holder))).Sum(d => SwapBytes(disks, d)));
            case "rhcsa_storage_swap_kept": return ActiveSwap().Contains(SystemSwap);
            case "rhcsa_storage_no_mount":
                return mounted.Device is null && FstabEntries().All(e => e.Folder != args["folder"]);
            case "rhcsa_storage_no_vg": return disks.Groups.All(g => g.Name != args["group"]);
            case "rhcsa_storage_no_pv":
                return !disks.Signatures.Any(s => s.Key.StartsWith(args["disk"], StringComparison.Ordinal) && s.Value.Type == "LVM2_member");
            case "rhcsa_storage_no_partition": return disks.FindDisk(args["disk"])?.Parts.Count == 0;
            case "rhcsa_storage_boots": return true;
            default: return false;
        }
    }
}
