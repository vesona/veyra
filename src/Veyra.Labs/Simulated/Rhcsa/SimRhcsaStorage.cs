using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>Disks on the practice server: how they start out, what is mounted, what a restart does and how it is graded.</summary>
public sealed partial class SimMachine
{
    internal const string Mounts = "/run/veyra/mounts";
    internal const string Swaps = "/run/veyra/swaps";
    private const string SystemSwap = "/dev/vda3";
    private const string RootUuid = "726bc781-b6f1-49ed-b938-17929071430d";
    private const string BootUuid = "082dff6e-a303-460a-908d-5164f02c17ab";
    private const string SwapUuid = "5b9e1c3a-6f0e-4d0a-9a51-2f4f7a1d8c22";

    internal DiskSet ReadDisks() => DiskSet.Load(Files.GetValueOrDefault(DiskSet.Store)?.Content ?? "");

    internal void WriteDisks(DiskSet disks)
    {
        Put(DiskSet.Store, disks.Save(), "root", "root", "600");
        NameDevices(disks);
    }

    // The entries under /dev that ls and tab completion see.
    private void NameDevices(DiskSet disks)
    {
        var groups = disks.Groups.Select(g => g.Name).ToList();
        foreach (var path in Files.Keys.Where(p => p.StartsWith("/dev/vd", StringComparison.Ordinal) || p.StartsWith("/dev/mapper/", StringComparison.Ordinal)
            || Files[p].Owner == "disk-link").ToList()) Files.Remove(path);
        foreach (var name in disks.Devices().Concat(["vda", "vda1", "vda2", "vda3", "vda4"]))
        {
            var path = DiskSet.PathOf(name);
            Put(path, "", "root", "disk", "660");
            if (name.Contains('/'))
            {
                Put($"/dev/{name}", "", "disk-link", "disk", "777");
                Files[$"/dev/{name}"].Link = path;
            }
        }
    }

    private void SetUpStorage()
    {
        Put("/etc/fstab", "\n#\n# /etc/fstab\n#\n# Accessible filesystems, by reference, are maintained under '/dev/disk/'.\n# See man pages fstab(5), findfs(8), mount(8) and/or blkid(8) for more info.\n#\n"
            + $"UUID={RootUuid} /                       xfs     defaults        0 0\n"
            + $"UUID={BootUuid} /boot                   xfs     defaults        0 0\n"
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

    internal void Attach(string device, string uuid, string folder, string type, string options)
    {
        var mounts = Mounted();
        // What the folder already holds is hidden until the filesystem is unmounted again.
        MoveTree(folder, $"under:{folder}");
        MoveTree($"vol:{uuid}", folder);
        if (!Files.ContainsKey(folder)) Files[folder] = new SimFile { IsDirectory = true, Mode = Octal("755"), Modified = Now };
        mounts.Add((device, folder, type, options));
        SaveMounts(mounts);
    }

    internal void Detach(string folder)
    {
        var mounts = Mounted();
        var at = mounts.FindLastIndex(m => m.Folder == folder);
        if (at < 0) return;
        var uuid = ReadDisks().Signatures.GetValueOrDefault(mounts[at].Device)?.Uuid ?? "lost";
        MoveTree(folder, $"vol:{uuid}");
        MoveTree($"under:{folder}", folder);
        mounts.RemoveAt(at);
        SaveMounts(mounts);
    }

    /// <summary>Forgets what a filesystem held, when its device is formatted or wiped.</summary>
    internal void Erase(string uuid)
    {
        foreach (var path in Files.Keys.Where(p => p == $"vol:{uuid}" || p.StartsWith($"vol:{uuid}/", StringComparison.Ordinal)).ToList()) Files.Remove(path);
    }

    /// <summary>Puts a file into a filesystem that is not mounted, for a task that starts with data on a disk.</summary>
    internal void PutOnVolume(string uuid, string name, string content)
    {
        if (!Files.ContainsKey($"vol:{uuid}")) Files[$"vol:{uuid}"] = new SimFile { IsDirectory = true, Mode = Octal("755"), Modified = Now };
        if (name.Length > 0) Files[$"vol:{uuid}/{name}"] = new SimFile { Content = content, Modified = Now };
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
    internal static bool SystemEntry(FstabEntry e) => e.Folder is "/" or "/boot" || e.Spec is $"UUID={SwapUuid}" or SystemSwap;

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
        if (sig is { Type: "xfs" or "ext4" or "ext3" } && (entry.Type == "auto" || entry.Type == sig.Type) && !KnownOptions(entry))
            return $"mount: {entry.Folder}: fsconfig system call failed: {sig.Type}: Unknown parameter '{UnknownOption(entry)}'.";
        if (sig is null || sig.Type is "swap" or "LVM2_member" || !KnownOptions(entry) || (entry.Type != "auto" && entry.Type != sig.Type))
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
            MoveTree(folder, $"vol:{uuid}");
            MoveTree($"under:{folder}", folder);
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

    private string? StartingStorage(string unit) => null;
    private void StoppedStorage(string unit) { }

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
                group.Lvs.Add(new() { Name = a["volume"], Extents = Number("mib") / 4 });
                disks.Groups.Add(group);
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
        var mounted = args.ContainsKey("folder") ? Mounted().LastOrDefault(m => m.Folder == args["folder"]) : default;
        switch (type)
        {
            case "rhcsa_storage_gpt": return disks.FindDisk(args["disk"])?.Table == "gpt";
            // A partition of the asked size and type on the disk.
            case "rhcsa_storage_partition":
                return disks.FindDisk(args["disk"])?.Parts.Any(p => (p.Type == args["type"] || args["type"] == "linux" && p.Type == "msftdata") && Between(p.Bytes)) ?? false;
            case "rhcsa_storage_vg":
                return disks.Groups.Any(g => g.Name == args["group"] && g.ExtentMiB == Number("extent")) && OnDisk();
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
                return Between(ActiveSwap().Where(d => d != SystemSwap && (!args.TryGetValue("on", out var holder) || disks.Short(d).StartsWith(holder, StringComparison.Ordinal))).Sum(d => SwapBytes(disks, d)));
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
