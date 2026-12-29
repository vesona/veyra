using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>blkid, findmnt, mount by /etc/fstab and the default target, for the servers that did not start properly.</summary>
public sealed partial class SimCommands
{
    private sealed record Disk(string Device, string Uuid, string Label);

    private IEnumerable<Disk> Disks()
    {
        yield return new("/dev/sda2", BootLab.RootUuid, "");
        if (machine.HasDataDisk) yield return new(BootLab.Device, BootLab.Uuid, BootLab.Label);
    }

    /// <summary>The device a first fstab field names, or null when there is none.</summary>
    private Disk? Named(string source) => Disks().FirstOrDefault(d => source == d.Device || source == "UUID=" + d.Uuid
        || source == "/dev/disk/by-uuid/" + d.Uuid || d.Label.Length > 0 && (source == "LABEL=" + d.Label || source == "/dev/disk/by-label/" + d.Label));

    private sealed record FstabLine(string Source, string Target, string Type, string Options)
    {
        public bool Has(string option) => Options.Split(',').Contains(option);
    }

    private List<FstabLine> Fstab() => !machine.Files.TryGetValue("/etc/fstab", out var file) ? [] : [.. file.Content.Split('\n')
        .Select(l => l.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        .Where(f => f.Length > 0 && !f[0].StartsWith('#'))
        .Select(f => new FstabLine(f[0], f.ElementAtOrDefault(1) ?? "", f.ElementAtOrDefault(2) ?? "", f.ElementAtOrDefault(3) ?? "defaults"))];

    private Result Blkid(List<string> args, string user)
    {
        if (user != "root") return new Result("", 2);
        var named = args.FirstOrDefault(a => !a.StartsWith('-'));
        var found = Disks().Where(d => named is null || d.Device == named).ToList();
        return new Result(Join(found.Select(d => $"{d.Device}: {(d.Label.Length > 0 ? $"LABEL=\"{d.Label}\" " : "")}UUID=\"{d.Uuid}\" BLOCK_SIZE=\"4096\" TYPE=\"ext4\"")),
            found.Count > 0 ? 0 : 2);
    }

    private Result LsblkFilesystems() => new(Join(new[] { "NAME   FSTYPE LABEL  UUID                                 MOUNTPOINTS", "sda", "├─sda1",
        $"└─sda2 ext4          {BootLab.RootUuid} /" }.Concat(machine.HasDataDisk
            ? ["sdb", $"└─sdb1 ext4   {BootLab.Label} {BootLab.Uuid} {(machine.DataMounted ? BootLab.Folder : "")}"] : [])));

    /// <summary>findmnt with --verify, --fstab, -n, -o and a mount point or device.</summary>
    private Result Findmnt(List<string> args)
    {
        bool fstab = false, verify = false, headings = true;
        string[] columns = ["TARGET", "SOURCE", "FSTYPE", "OPTIONS"];
        string? wanted = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "--fstab" or "-s") fstab = true;
            else if (a is "--verify" or "-x") verify = true;
            else if (a == "--noheadings") headings = false;
            else if (a.StartsWith('-') && !a.StartsWith("--") && a.Length > 1 && a[1..].All(c => c is 'n' or 'o' or 's'))
            {
                if (a.Contains('n')) headings = false;
                if (a.Contains('s')) fstab = true;
                if (a.Contains('o'))
                {
                    if (i + 1 >= args.Count) return Fail("findmnt: option requires an argument -- 'o'");
                    columns = args[++i].ToUpperInvariant().Split(',');
                }
            }
            else if (a.StartsWith('-')) return Fail($"findmnt: the simulated server does not have {a}");
            else wanted = a;
        }
        if (verify) return VerifyFstab();

        var rows = fstab
            ? Fstab().Select(l => (l.Target, l.Source, l.Type, l.Options))
            : Filesystems().Select(f => (f.Target, f.Source, f.Type, "rw,relatime"));
        var shown = rows.Where(r => wanted is null || r.Item1 == wanted.TrimEnd('/') || r.Item1 == wanted || r.Item2 == wanted).ToList();
        if (shown.Count == 0) return new Result("", 1);
        var output = new StringBuilder(headings ? string.Join(' ', columns) + "\n" : "");
        foreach (var (target, source, type, options) in shown)
            output.Append(string.Join(' ', columns.Select(c => c switch { "TARGET" => target, "SOURCE" => source, "FSTYPE" => type, _ => options }))).Append('\n');
        return new Result(output.ToString());
    }

    private Result VerifyFstab()
    {
        var report = new StringBuilder();
        var errors = 0;
        foreach (var line in Fstab())
        {
            var problems = new List<string>();
            var disk = Named(line.Source);
            if (disk is null && line.Type is not ("tmpfs" or "proc" or "sysfs" or "swap"))
                problems.Add($"[E] unreachable on boot required source: {line.Source}");
            if (line.Type != "swap" && !machine.Files.ContainsKey(line.Target) && line.Target != "/")
                problems.Add("[E] unreachable on boot required target: No such file or directory");
            if (disk is not null && line.Type is not ("ext4" or "auto"))
                problems.Add($"[E] {line.Type} does not match the filesystem on the disk, ext4");
            if (problems.Count == 0) continue;
            errors += problems.Count;
            report.Append(line.Target).Append('\n');
            foreach (var problem in problems) report.Append("   ").Append(problem).Append('\n');
        }
        return report.Length == 0 ? new Result("Success, no errors or warnings detected\n")
            : new Result($"{report}\n0 parse errors, {errors} {(errors == 1 ? "error" : "errors")}, 0 warnings\n", 1);
    }

    /// <summary>
    /// The unit systemd makes from the data disk's fstab line. One that only waited for a missing disk is inactive,
    /// not failed, so it is not among the failed units.
    /// </summary>
    private Result? DataMountUnit(string verb, List<string> operands)
    {
        if (!machine.HasDataDisk || operands.ElementAtOrDefault(1) != "srv-data.mount") return null;
        var mounted = machine.DataMounted;
        return verb switch
        {
            "is-active" => new Result(mounted ? "active\n" : "inactive\n", mounted ? 0 : 3),
            "status" => new Result($"{(mounted ? "●" : "○")} srv-data.mount - {BootLab.Folder}\n     Loaded: loaded (/etc/fstab; generated)\n"
                + $"     Active: {(mounted ? "active (mounted)" : "inactive (dead)")}\n      Where: {BootLab.Folder}\n", mounted ? 0 : 3),
            _ => null,
        };
    }

    /// <summary>Mounts what a start needs from /etc/fstab, and says so in the log when a needed line cannot be.</summary>
    private bool MountsForStart()
    {
        if (!machine.HasDataDisk || MountByFstab(["-a"], "root").Code == 0) return true;
        machine.Log("systemd[1]", "Dependency failed for Local File Systems.");
        machine.Log("systemd[1]", "You are in emergency mode.");
        return false;
    }

    /// <summary>mount -a, mount FOLDER and mount DEVICE FOLDER on a server with a data disk.</summary>
    private Result MountByFstab(List<string> args, string user)
    {
        if (user != "root") return Fail($"mount: {args[^1]}: must be superuser to use mount.", 32);
        if (args is ["-a"])
        {
            var failed = new StringBuilder();
            foreach (var line in Fstab().Where(l => l.Target != "/" && !l.Has("noauto")))
                if (MountOne(line.Source, line.Target, line.Type) is { } why && !line.Has("nofail")) failed.Append(why);
            return new Result("", failed.Length > 0 ? 32 : 0, failed.ToString());
        }
        FstabLine? entry = args is [var one] ? Fstab().FirstOrDefault(l => l.Target == one.TrimEnd('/') || l.Source == one)
            : args is [var device, var folder] ? new(device, folder.TrimEnd('/'), "auto", "defaults") : null;
        if (entry is null)
            return Fail(args.Count == 1 ? $"mount: {args[0]}: can't find in /etc/fstab." : "mount: the simulated server has mount -a, mount FOLDER and mount DEVICE FOLDER", 1);
        return MountOne(entry.Source, entry.Target, entry.Type) is { } error ? new Result("", 32, error) : new Result("");
    }

    private string? MountOne(string source, string target, string type)
    {
        if (Named(source) is not { } disk) return $"mount: {target}: can't find {source}.\n";
        if (!machine.Files.ContainsKey(target)) return $"mount: {target}: mount point does not exist.\n";
        if (type is not ("ext4" or "auto")) return $"mount: {target}: wrong fs type, bad option, bad superblock on {disk.Device}.\n";
        if (disk.Device != BootLab.Device) return null;
        if (target != BootLab.Folder) return $"mount: the simulated server mounts {BootLab.Device} on {BootLab.Folder} only.\n";
        if (!machine.DataMounted) machine.MountData();
        return null;
    }

    private const string NoRestart =
        "the simulated server does not restart. The checks read what the next start would use: /etc/fstab and the default target.";

    /// <summary>The verbs about which target the server starts into.</summary>
    private Result TargetVerb(List<string> operands, string user)
    {
        var verb = operands[0];
        if (verb == "get-default")
            return new Result(machine.DefaultTargetName + "\n", 0, machine.IsRhcsa && machine.Files["/proc/cmdline"].Content.Contains("systemd.unit=", StringComparison.Ordinal)
                ? "Note: found \"systemd.unit\" on the kernel command line, which overrides the default unit.\n" : "");
        if (verb == "reboot") return Fail($"systemctl: {NoRestart}");
        if (user != "root") return Fail($"Failed to {verb}: Interactive authentication required.");
        var target = verb == "default" ? "default.target" : operands.ElementAtOrDefault(1) ?? "";
        // As systemd does, a name without a suffix is taken to be a target, and default.target stands for the chosen one.
        if (target.Length > 0 && !target.Contains('.')) target += ".target";
        if (target == "default.target") target = machine.DefaultTargetName;
        // Some targets are only ever brought in by other units, and say so when asked for by name.
        if (verb == "isolate" && target is "network.target" or "network-pre.target" or "local-fs-pre.target" or "remote-fs-pre.target")
            return Fail($"Failed to start {target}: Operation refused, unit {target} may be requested by dependency only (it is configured to refuse manual start/stop).\n"
                + $"See system logs and 'systemctl status {target}' for details.", 4);
        if (verb is "set-default" or "isolate" && !BootLab.Targets.Contains(target))
            return Fail($"Failed to {verb}: Unit {(target.Length > 0 ? target : "?")} could not be found.");
        if (verb == "set-default")
        {
            machine.SetDefaultTarget(target);
            return new Result(machine.IsRhcsa
                ? $"Removed '{BootLab.DefaultTarget}'.\nCreated symlink '{BootLab.DefaultTarget}' → '{BootLab.TargetFolder}{target}'.\n"
                : $"Removed \"{BootLab.DefaultTarget}\".\nCreated symlink {BootLab.DefaultTarget} → {BootLab.TargetFolder}{target}.\n");
        }
        // Going on to the normal target starts what is enabled for it, as long as its disk is there.
        if (target is "multi-user.target" or "graphical.target" && MountsForStart())
            foreach (var (name, unit) in machine.Units.Where(u => u.Value.Enabled).ToList())
                machine.Units[name] = unit with { Active = true, Failed = false };
        return new Result("");
    }
}
