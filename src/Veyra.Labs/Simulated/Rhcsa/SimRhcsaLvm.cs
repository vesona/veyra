using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>LVM on the practice server: physical volumes, volume groups and logical volumes.</summary>
public sealed partial class SimCommands
{
    // "3.49g", "800.00m", and "<3.50g" when rounding made it look larger than it is.
    private static string LvmSize(long bytes, bool words = false)
    {
        if (bytes == 0) return words ? "0   " : "0 ";
        var giga = bytes >= 1024 * DiskSet.MiB;
        var value = bytes / (double)(giga ? 1024 * DiskSet.MiB : DiskSet.MiB);
        var shown = Math.Round(value, 2);
        return (shown > value ? "<" : "") + shown.ToString("0.00", CultureInfo.InvariantCulture) + (words ? giga ? " GiB" : " MiB" : giga ? "g" : "m");
    }

    private static string LvmTable(IReadOnlyList<string[]> rows)
    {
        var widths = Enumerable.Range(0, rows[0].Length).Select(i => rows.Max(r => r[i].Length)).ToArray();
        return string.Concat(rows.Select(r => "  " + string.Join(' ', r.Select((cell, i) => cell.PadRight(widths[i]))) + "\n"));
    }

    private sealed record LvmOptions(Dictionary<char, string> Values, HashSet<char> Flags, List<string> Words);

    private static LvmOptions Options(List<string> args, string withValue)
    {
        var values = new Dictionary<char, string>();
        var flags = new HashSet<char>();
        var words = new List<string>();
        var longNames = new Dictionary<string, char> { ["--name"] = 'n', ["--size"] = 'L', ["--extents"] = 'l', ["--yes"] = 'y', ["--resizefs"] = 'r', ["--physicalextentsize"] = 's', ["--activate"] = 'a', ["--options"] = 'o', ["--noheadings"] = 'H', ["--force"] = 'f' };
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var (name, value) = a.Split('=', 2) is [var n, var v] ? (n, v) : (a, null);
                if (!longNames.TryGetValue(name, out var letter)) continue;
                if (withValue.Contains(letter)) values[letter] = value ?? (i + 1 < args.Count ? args[++i] : "");
                else flags.Add(letter);
            }
            else if (a.StartsWith('-') && a.Length > 1)
                for (var k = 1; k < a.Length; k++)
                {
                    if (!withValue.Contains(a[k])) { flags.Add(a[k]); continue; }
                    values[a[k]] = k + 1 < a.Length ? a[(k + 1)..] : i + 1 < args.Count ? args[++i] : "";
                    break;
                }
            else words.Add(a);
        }
        return new(values, flags, words);
    }

    private Result Lvm(string command, List<string> args, string stdin)
    {
        var disks = machine.ReadDisks();
        var o = Options(args, command switch { "lvcreate" or "lvextend" or "lvreduce" or "lvresize" => "nLlW", "vgcreate" or "vgchange" => "sa", "pvs" or "vgs" or "lvs" => "o", _ => "" });
        return command switch
        {
            "pvcreate" => PvCreate(disks, o),
            "pvremove" => PvRemove(disks, o),
            "pvmove" => PvMove(disks, o),
            "pvs" => Pvs(disks, o),
            "pvdisplay" => PvDisplay(disks, o),
            "vgcreate" => VgCreate(disks, o),
            "vgchange" => VgChange(disks, o),
            "vgextend" => VgExtend(disks, o),
            "vgreduce" => VgReduce(disks, o),
            "vgremove" => VgRemove(disks, o, stdin),
            "vgs" => Vgs(disks, o),
            "vgdisplay" => VgDisplay(disks, o),
            "lvcreate" => LvCreate(disks, o),
            "lvs" => Lvs(disks, o),
            "lvdisplay" => LvDisplay(disks, o),
            "lvextend" => LvResize(disks, o, grow: true),
            "lvreduce" => LvResize(disks, o, grow: false),
            "lvresize" => LvResize(disks, o, grow: null),
            "lvremove" => LvRemove(disks, o, stdin),
            _ => Unknown(command),
        };
    }

    private DiskSet.Vg? Group(DiskSet disks, string name) => disks.Groups.FirstOrDefault(g => g.Name == name.Replace("/dev/", ""));

    private static Result NoGroup(string name) => Fail($"  Volume group \"{name}\" not found\n  Cannot process volume group {name}", 5);

    // Null when the device can become a physical volume, and then it has.
    private Result? MakePv(DiskSet disks, string named, StringBuilder said)
    {
        var device = disks.Short(Full(named));
        if (device.Length == 0) return Fail($"  No device found for {named}.", 5);
        if (disks.GroupOfPv(device) is { } owner) return Fail($"  Can't initialize physical volume \"{named}\" of volume group \"{owner.Name}\" without -ff", 5);
        if (disks.FindDisk(device) is { Parts.Count: > 0 }) return Fail($"  Cannot use {named}: device is partitioned", 5);
        if (machine.Mounted().Any(m => m.Device == device) || machine.ActiveSwap().Contains(DiskSet.PathOf(device))) return Fail($"  Can't open {named} exclusively.  Mounted filesystem?", 5);
        if (disks.Signatures.TryGetValue(device, out var old))
        {
            if (old.Type == "LVM2_member") return null;
            // The real one asks before wiping a filesystem; the practice server refuses, so that data is never lost by a stray key.
            return Fail($"WARNING: {old.Type} signature detected on {named}. Wipe it? [y/n]: n\n  Aborted wiping of {old.Type}.\n  1 existing signature left on the device.\n  Wipe it first with: wipefs -a {named}", 5);
        }
        disks.Signatures[device] = new() { Type = "LVM2_member", Uuid = disks.NewUuid("LVM2_member") };
        said.Append($"  Physical volume \"{named}\" successfully created.\n");
        return null;
    }

    private Result PvCreate(DiskSet disks, LvmOptions o)
    {
        var said = new StringBuilder();
        foreach (var named in o.Words)
            if (MakePv(disks, named, said) is { } refused) return refused;
        if (o.Words.Count == 0) return Fail("  Please enter a physical volume path.", 3);
        machine.WriteDisks(disks);
        return new Result(said.ToString());
    }

    private Result PvRemove(DiskSet disks, LvmOptions o)
    {
        var said = new StringBuilder();
        foreach (var named in o.Words)
        {
            var device = disks.Short(Full(named));
            if (disks.GroupOfPv(device) is { } owner) return Fail($"  PV {named} is used by VG {owner.Name} so please use vgreduce on it first.", 5);
            if (disks.Signatures.GetValueOrDefault(device)?.Type != "LVM2_member") return Fail($"  No PV found on device {named}.", 5);
            disks.Signatures.Remove(device);
            said.Append($"  Labels on physical volume \"{named}\" successfully wiped.\n");
        }
        machine.WriteDisks(disks);
        return new Result(said.ToString());
    }

    // Moves everything off a physical volume. Volumes fill the physical volumes in order, so the emptied one goes last.
    private Result PvMove(DiskSet disks, LvmOptions o)
    {
        if (o.Words.Count == 0) return new Result("");
        var from = disks.Short(Full(o.Words[0]));
        if (disks.GroupOfPv(from) is not { } vg) return Fail($"  Failed to find physical volume \"{o.Words[0]}\".", 5);
        var to = o.Words.Skip(1).Select(w => disks.Short(Full(w))).ToList();
        var stranger = to.FindIndex(pv => !vg.Pvs.Contains(pv));
        if (stranger >= 0) return Fail($"  Physical Volume \"{o.Words[stranger + 1]}\" not found in Volume Group \"{vg.Name}\".", 5);

        var used = disks.PvExtents(from, vg.ExtentMiB) - FreeOn(disks, vg, from);
        if (used == 0) return Fail($"  No data to move for {vg.Name}.", 5);
        var room = vg.Pvs.Where(pv => pv != from && (to.Count == 0 || to.Contains(pv))).Sum(pv => FreeOn(disks, vg, pv));
        if (room < used)
            return Fail(room == 0 ? "  No extents available for allocation."
                : $"  Insufficient free space: {used} extents needed, but only {room} available", 5);
        vg.Pvs.Remove(from);
        vg.Pvs.Add(from);
        machine.WriteDisks(disks);
        var named = DiskSet.PathOf(from);
        return new Result($"  {named}: Moved: 12.50%\n  {named}: Moved: 100.00%\n");
    }

    private static IEnumerable<string> Pvs_(DiskSet disks) => disks.Signatures.Where(s => s.Value.Type == "LVM2_member").Select(s => s.Key).Order(StringComparer.Ordinal);

    private Result Pvs(DiskSet disks, LvmOptions o)
    {
        var chosen = Pvs_(disks).Where(p => o.Words.Count == 0 || o.Words.Any(w => disks.Short(Full(w)) == p)).ToList();
        if (o.Words.Count > 0 && chosen.Count == 0) return Fail($"  Failed to find physical volume \"{o.Words[0]}\".", 5);
        long Size(string pv) => disks.GroupOfPv(pv) is { } g ? disks.PvExtents(pv, g.ExtentMiB) * g.ExtentMiB * DiskSet.MiB : disks.Size(pv);
        long Free(string pv) => disks.GroupOfPv(pv) is { } g ? FreeOn(disks, g, pv) * g.ExtentMiB * DiskSet.MiB : disks.Size(pv);
        return LvmReport(o, "pv_name,vg_name,pv_fmt,pv_attr,pv_size,pv_free", chosen, name => name switch
        {
            "pv_name" => ("PV", DiskSet.PathOf),
            "vg_name" => ("VG", pv => disks.GroupOfPv(pv)?.Name ?? ""),
            "pv_fmt" => ("Fmt", _ => "lvm2"),
            "pv_attr" => ("Attr", pv => disks.GroupOfPv(pv) is null ? "---" : "a--"),
            "pv_size" => ("PSize", pv => LvmSize(Size(pv))),
            "pv_free" => ("PFree", pv => LvmSize(Free(pv))),
            "pv_used" => ("Used", pv => LvmSize(Size(pv) - Free(pv))),
            "pv_uuid" => ("PV UUID", pv => disks.Signatures.GetValueOrDefault(pv)?.Uuid ?? ""),
            _ => null,
        });
    }

    // The table of pvs, vgs and lvs. "-o NAMES" replaces the usual columns and "-o +NAMES" adds to them.
    private static Result LvmReport<T>(LvmOptions o, string usual, List<T> lines, Func<string, (string Title, Func<T, string> Value)?> column)
    {
        var asked = o.Values.GetValueOrDefault('o') ?? "";
        if (asked.Length == 0 || asked.StartsWith('+')) asked = $"{usual},{asked.TrimStart('+')}";
        var picked = new List<(string Title, Func<T, string> Value)>();
        foreach (var name in asked.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (column(name) is { } found) picked.Add(found);
            else return Fail($"  Unrecognised field: {name}", 5);
        if (lines.Count == 0) return new Result("");
        List<string[]> rows = o.Flags.Contains('H') ? [] : [[.. picked.Select(c => c.Title)]];
        rows.AddRange(lines.Select(line => picked.Select(c => c.Value(line)).ToArray()));
        return new Result(LvmTable(rows));
    }

    // Volumes fill the physical volumes in the order they joined.
    private static long FreeOn(DiskSet disks, DiskSet.Vg vg, string pv)
    {
        var used = vg.Lvs.Sum(l => l.Extents);
        foreach (var each in vg.Pvs)
        {
            var size = disks.PvExtents(each, vg.ExtentMiB);
            var taken = Math.Min(size, used);
            used -= taken;
            if (each == pv) return size - taken;
        }
        return 0;
    }

    private Result PvDisplay(DiskSet disks, LvmOptions o)
    {
        var text = new StringBuilder();
        foreach (var pv in Pvs_(disks).Where(p => o.Words.Count == 0 || o.Words.Any(w => disks.Short(Full(w)) == p)))
        {
            var vg = disks.GroupOfPv(pv);
            var size = vg is null ? 0 : disks.PvExtents(pv, vg.ExtentMiB);
            text.Append(vg is null ? $"  \"{DiskSet.PathOf(pv)}\" is a new physical volume of \"{LvmSize(disks.Size(pv), true)}\"\n  --- NEW Physical volume ---\n" : "  --- Physical volume ---\n")
                .Append($"  PV Name               {DiskSet.PathOf(pv)}\n  VG Name               {vg?.Name}\n  PV Size               {LvmSize(disks.Size(pv), true)}\n")
                .Append($"  Allocatable           {(vg is null ? "NO" : "yes")}\n  PE Size               {(vg is null ? "0   " : LvmSize(vg.ExtentMiB * DiskSet.MiB, true))}\n")
                .Append($"  Total PE              {size}\n  Free PE               {(vg is null ? 0 : FreeOn(disks, vg, pv))}\n  Allocated PE          {(vg is null ? 0 : size - FreeOn(disks, vg, pv))}\n  PV UUID               {disks.Signatures[pv].Uuid}\n   \n");
        }
        return new Result(text.ToString());
    }

    private Result VgCreate(DiskSet disks, LvmOptions o)
    {
        if (o.Words.Count < 2) return Fail("  Missing required physical volume argument.\n  Run 'vgcreate --help' for more information.", 3);
        var name = o.Words[0];
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9+_.][A-Za-z0-9+_.-]*\z")) return Fail($"  \"{name}\" is not a valid volume group name.", 3);
        if (Group(disks, name) is not null) return Fail($"  A volume group called {name} already exists.", 5);
        long extent = 4;
        if (o.Values.TryGetValue('s', out var s))
        {
            extent = ExtentMiB(s);
            if (extent <= 0 || (extent & (extent - 1)) != 0 || extent > 1024) return Fail($"  Physical extent size must be a power of 2, such as 4m, 8m or 16m.", 3);
        }
        var said = new StringBuilder();
        var vg = new DiskSet.Vg { Name = name, ExtentMiB = extent };
        foreach (var named in o.Words.Skip(1))
        {
            if (MakePv(disks, named, said) is { } refused) return refused;
            vg.Pvs.Add(disks.Short(Full(named)));
        }
        disks.Groups.Add(vg);
        machine.WriteDisks(disks);
        return new Result(said.Append($"  Volume group \"{name}\" successfully created\n").ToString());
    }

    // -s 8, 8m, 1g: in MiB, or nothing when it cannot be read.
    private static long ExtentMiB(string text)
    {
        var m = Regex.Match(text, @"\A(\d{1,9})([mMgG]?)i?[bB]?\z");
        return m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * (m.Groups[2].Value is "g" or "G" ? 1024 : 1) : 0;
    }

    private Result VgChange(DiskSet disks, LvmOptions o)
    {
        var chosen = disks.Groups.Where(g => o.Words.Count == 0 || o.Words.Contains(g.Name)).ToList();
        if (o.Words.Count > 0 && chosen.Count == 0)
            return Fail($"  Volume group \"{o.Words[0]}\" not found\n  Cannot process volume group {o.Words[0]}", 5);
        var said = new StringBuilder();
        if (o.Values.TryGetValue('a', out var active))
        {
            foreach (var g in chosen)
                said.Append($"  {(active.StartsWith('n') ? 0 : g.Lvs.Count)} logical volume(s) in volume group \"{g.Name}\" now active\n");
            return new Result(said.ToString());
        }
        if (!o.Values.TryGetValue('s', out var s)) return Fail("  Please give an option, such as -s or -a. Run 'vgchange --help' for more information.", 3);
        var wanted = ExtentMiB(s);
        if (wanted <= 0 || (wanted % 4 != 0 && (wanted & (wanted - 1)) != 0))
            return Fail("  Physical extent size must be a power of 2, such as 4m, 8m or 16m.", 3);
        foreach (var g in chosen)
        {
            var old = g.ExtentMiB;
            // Every disk and volume of the group has to come out as a whole number of the new extents.
            var total = disks.VgExtents(g) * old;
            if (g.Pvs.Any(p => disks.PvExtents(p, old) * old % wanted != 0) || g.Lvs.Any(l => l.Extents * old % wanted != 0))
                return Fail(wanted < old || (wanted & (wanted - 1)) != 0
                    ? $"  New size {total * 2048} for {g.Name} not an exact number of new extents."
                    : "  New extent size is not a perfect fit", 5);
            foreach (var l in g.Lvs) l.Extents = l.Extents * old / wanted;
            g.ExtentMiB = wanted;
            said.Append($"  Volume group \"{g.Name}\" successfully changed\n");
        }
        machine.WriteDisks(disks);
        return new Result(said.ToString());
    }

    private Result VgExtend(DiskSet disks, LvmOptions o)
    {
        if (o.Words.Count < 2) return Fail("  Missing required physical volume argument.", 3);
        if (Group(disks, o.Words[0]) is not { } vg) return NoGroup(o.Words[0]);
        var said = new StringBuilder();
        foreach (var named in o.Words.Skip(1))
        {
            if (MakePv(disks, named, said) is { } refused) return refused;
            vg.Pvs.Add(disks.Short(Full(named)));
        }
        machine.WriteDisks(disks);
        return new Result(said.Append($"  Volume group \"{vg.Name}\" successfully extended\n").ToString());
    }

    private Result VgReduce(DiskSet disks, LvmOptions o)
    {
        if (o.Words.Count < 2 || Group(disks, o.Words[0]) is not { } vg) return Fail("  Please give the volume group and the physical volume to take out of it.", 3);
        var pv = disks.Short(Full(o.Words[1]));
        if (!vg.Pvs.Contains(pv)) return Fail($"  Physical volume \"{o.Words[1]}\" is not in volume group \"{vg.Name}\".", 5);
        if (vg.Pvs.Count == 1) return Fail($"  Can't remove the last physical volume of \"{vg.Name}\".", 5);
        if (FreeOn(disks, vg, pv) != disks.PvExtents(pv, vg.ExtentMiB)) return Fail($"  Physical volume \"{o.Words[1]}\" still in use", 5);
        vg.Pvs.Remove(pv);
        machine.WriteDisks(disks);
        return new Result($"  Removed \"{o.Words[1]}\" from volume group \"{vg.Name}\"\n");
    }

    private Result VgRemove(DiskSet disks, LvmOptions o, string stdin)
    {
        if (o.Words.Count == 0 || Group(disks, o.Words[0]) is not { } vg) return NoGroup(o.Words.FirstOrDefault() ?? "");
        Result Remove()
        {
            var said = new StringBuilder();
            foreach (var lv in vg.Lvs.ToList())
            {
                var device = $"{vg.Name}/{lv.Name}";
                if (machine.Mounted().Any(m => m.Device == device)) return Fail($"  Logical volume {vg.Name}/{lv.Name} contains a filesystem in use.", 5);
                Drop(disks, device);
                said.Append($"  Logical volume \"{lv.Name}\" successfully removed.\n");
            }
            disks.Groups.Remove(vg);
            machine.WriteDisks(disks);
            return new Result(said.Append($"  Volume group \"{vg.Name}\" successfully removed\n").ToString());
        }
        return vg.Lvs.Count == 0 || o.Flags.Contains('y') || o.Flags.Contains('f') ? Remove()
            : Confirm($"Do you really want to remove volume group \"{vg.Name}\" containing {vg.Lvs.Count} logical volumes? [y/n]: ", stdin, Remove, $"  Volume group \"{vg.Name}\" not removed\n");
    }

    private Result Confirm(string question, string stdin, Func<Result> yes, string no)
    {
        if (stdin.Length > 0) return stdin.TrimStart().StartsWith('y') ? yes() : new Result(no, 5);
        Wait(question, typed =>
        {
            EndWait();
            return typed.Trim().StartsWith('y') ? yes() : new Result(no, 5);
        });
        return new Result("");
    }

    private void Drop(DiskSet disks, string device)
    {
        if (disks.Signatures.TryGetValue(device, out var sig)) machine.Erase(sig.Uuid);
        disks.Signatures.Remove(device);
        if (disks.FindLv(device) is var (vg, lv)) vg.Lvs.Remove(lv);
    }

    private Result Vgs(DiskSet disks, LvmOptions o)
    {
        var chosen = disks.Groups.Where(g => o.Words.Count == 0 || o.Words.Contains(g.Name)).ToList();
        if (o.Words.Count > 0 && chosen.Count == 0) return NoGroup(o.Words[0]);

        string Bytes(DiskSet.Vg g, long extents) => LvmSize(extents * g.ExtentMiB * DiskSet.MiB);
        // A column about physical volumes gives every one of them a line.
        var perVolume = o.Values.GetValueOrDefault('o')?.Contains("pv_name", StringComparison.Ordinal) == true;
        var lines = perVolume ? chosen.SelectMany(g => g.Pvs.Select(pv => (Group: g, Pv: pv))).ToList() : [.. chosen.Select(g => (Group: g, Pv: ""))];
        return LvmReport(o, "vg_name,pv_count,lv_count,snap_count,vg_attr,vg_size,vg_free", lines, name => name switch
        {
            "vg_name" => ("VG", l => l.Group.Name),
            "pv_name" => ("PV", l => DiskSet.PathOf(l.Pv)),
            "pv_count" => ("#PV", l => $"{l.Group.Pvs.Count}"),
            "lv_count" => ("#LV", l => $"{l.Group.Lvs.Count}"),
            "snap_count" => ("#SN", _ => "0"),
            "vg_attr" => ("Attr", _ => "wz--n-"),
            "vg_size" => ("VSize", l => Bytes(l.Group, disks.VgExtents(l.Group))),
            "vg_free" => ("VFree", l => Bytes(l.Group, disks.VgFree(l.Group))),
            "vg_extent_size" => ("Ext", l => Bytes(l.Group, 1)),
            "vg_extent_count" => ("#Ext", l => $"{disks.VgExtents(l.Group)}"),
            "vg_free_count" => ("Free", l => $"{disks.VgFree(l.Group)}"),
            _ => null,
        });
    }

    private Result VgDisplay(DiskSet disks, LvmOptions o)
    {
        var chosen = disks.Groups.Where(g => o.Words.Count == 0 || o.Words.Contains(g.Name)).ToList();
        if (o.Words.Count > 0 && chosen.Count == 0) return NoGroup(o.Words[0]);
        var text = new StringBuilder();
        foreach (var g in chosen)
        {
            var (total, free, extent) = (disks.VgExtents(g), disks.VgFree(g), g.ExtentMiB * DiskSet.MiB);
            text.Append($"  --- Volume group ---\n  VG Name               {g.Name}\n  Format                lvm2\n  VG Access             read/write\n  VG Status             resizable\n")
                .Append($"  Cur LV                {g.Lvs.Count}\n  Cur PV                {g.Pvs.Count}\n  Act PV                {g.Pvs.Count}\n  VG Size               {LvmSize(total * extent, true)}\n")
                .Append($"  PE Size               {LvmSize(extent, true)}\n  Total PE              {total}\n  Alloc PE / Size       {total - free} / {LvmSize((total - free) * extent, true)}\n  Free  PE / Size       {free} / {LvmSize(free * extent, true)}\n   \n");
        }
        return new Result(text.ToString());
    }

    // A size in extents: -L 500M, -L +1G, -l 100, -l +100%FREE. Negative when it could not be read.
    private long Extents(DiskSet disks, DiskSet.Vg vg, LvmOptions o, long now, StringBuilder said, out bool relative, out int sign)
    {
        relative = false;
        sign = 1;
        if (o.Values.TryGetValue('l', out var l))
        {
            if (l.StartsWith('+') || l.StartsWith('-')) { relative = true; sign = l[0] == '-' ? -1 : 1; l = l[1..]; }
            var m = Regex.Match(l, @"\A(\d+)(%FREE|%VG)?\z", RegexOptions.IgnoreCase);
            if (!m.Success) return -1;
            var n = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return m.Groups[2].Value.ToUpperInvariant() switch { "%FREE" => disks.VgFree(vg) * n / 100, "%VG" => disks.VgExtents(vg) * n / 100, _ => n };
        }
        var size = o.Values.GetValueOrDefault('L', "");
        if (size.StartsWith('+') || size.StartsWith('-')) { relative = true; sign = size[0] == '-' ? -1 : 1; size = size[1..]; }
        var read = Regex.Match(size, @"\A([\d.]+)([mMgGtT]?)i?[bB]?\z");
        if (!read.Success || !double.TryParse(read.Groups[1].Value, CultureInfo.InvariantCulture, out var value)) return -1;
        var mib = value * read.Groups[2].Value.ToUpperInvariant() switch { "G" => 1024, "T" => 1048576, _ => 1 };
        // Growing rounds the size up to whole extents, and shrinking takes away no more than was asked.
        var extents = (long)(sign < 0 ? Math.Floor(mib / vg.ExtentMiB) : Math.Ceiling(mib / vg.ExtentMiB));
        if (extents * vg.ExtentMiB != mib)
            said.Append(relative ? $"  Rounding size to boundary between physical extents: {LvmSize(extents * vg.ExtentMiB * DiskSet.MiB, true)}.\n"
                : $"  Rounding up size to full physical extent {LvmSize(extents * vg.ExtentMiB * DiskSet.MiB, true)}\n");
        return extents;
    }

    private Result LvCreate(DiskSet disks, LvmOptions o)
    {
        if (o.Words.Count == 0) return Fail("  Please specify a volume group name.\n  Run 'lvcreate --help' for more information.", 3);
        if (Group(disks, o.Words[0]) is not { } vg) return NoGroup(o.Words[0]);
        if (!o.Values.ContainsKey('L') && !o.Values.ContainsKey('l')) return Fail("  Please specify either size or extents.\n  Run 'lvcreate --help' for more information.", 3);
        var name = o.Values.GetValueOrDefault('n') ?? Enumerable.Range(0, 99).Select(i => $"lvol{i}").First(n => vg.Lvs.All(l => l.Name != n));
        if (vg.Lvs.Any(l => l.Name == name)) return Fail($"  Logical Volume \"{name}\" already exists in volume group \"{vg.Name}\"", 5);
        var said = new StringBuilder();
        var extents = Extents(disks, vg, o, 0, said, out var relative, out _);
        if (extents <= 0 || relative) return Fail("  Invalid size.\n  Run 'lvcreate --help' for more information.", 3);
        if (extents > disks.VgFree(vg)) return Fail($"  Volume group \"{vg.Name}\" has insufficient free space ({disks.VgFree(vg)} extents): {extents} required.", 5);
        vg.Lvs.Add(new() { Name = name, Extents = extents });
        machine.WriteDisks(disks);
        return new Result(said.Append($"  Logical volume \"{name}\" created.\n").ToString());
    }

    private IEnumerable<(DiskSet.Vg Group, DiskSet.Lv Volume)> Volumes(DiskSet disks, List<string> words) =>
        disks.Groups.SelectMany(g => g.Lvs.Select(l => (Group: g, Volume: l)))
            .Where(v => words.Count == 0 || words.Any(w => w == v.Group.Name || disks.Short(w) == $"{v.Group.Name}/{v.Volume.Name}" || w == $"{v.Group.Name}/{v.Volume.Name}"));

    private Result Lvs(DiskSet disks, LvmOptions o)
    {
        var chosen = Volumes(disks, o.Words).ToList();
        if (chosen.Count == 0) return o.Words.Count > 0 ? NoGroup(o.Words[0]) : new Result("");
        return LvmReport(o, "lv_name,vg_name,lv_attr,lv_size", chosen, name => name switch
        {
            "lv_name" => ("LV", l => l.Item2.Name),
            "vg_name" => ("VG", l => l.Item1.Name),
            "lv_attr" => ("Attr", l => machine.Mounted().Any(m => m.Device == $"{l.Item1.Name}/{l.Item2.Name}") ? "-wi-ao----" : "-wi-a-----"),
            "lv_size" => ("LSize", l => LvmSize(l.Item2.Extents * l.Item1.ExtentMiB * DiskSet.MiB)),
            "lv_path" => ("Path", l => $"/dev/{l.Item1.Name}/{l.Item2.Name}"),
            "seg_size_pe" => ("SSize", l => $"{l.Item2.Extents}"),
            "vg_extent_size" => ("Ext", l => LvmSize(l.Item1.ExtentMiB * DiskSet.MiB)),
            _ => null,
        });
    }

    private Result LvDisplay(DiskSet disks, LvmOptions o)
    {
        var text = new StringBuilder();
        foreach (var (g, l) in Volumes(disks, o.Words))
            text.Append($"  --- Logical volume ---\n  LV Path                /dev/{g.Name}/{l.Name}\n  LV Name                {l.Name}\n  VG Name                {g.Name}\n  LV Write Access        read/write\n  LV Status              available\n")
                .Append($"  LV Size                {LvmSize(l.Extents * g.ExtentMiB * DiskSet.MiB, true)}\n  Current LE             {l.Extents}\n   \n");
        return new Result(text.ToString());
    }

    // lvextend only grows and lvreduce only shrinks. lvresize (null) does what the new size asks for.
    private Result LvResize(DiskSet disks, LvmOptions o, bool? grow)
    {
        var command = grow switch { true => "lvextend", false => "lvreduce", null => "lvresize" };
        if (o.Words.Count == 0) return Fail("  Please provide the logical volume name", 3);
        var named = o.Words[0];
        var device = disks.Short(named.StartsWith('/') || named.Count(c => c == '/') != 1 ? Full(named) : "/dev/" + named);
        if (disks.FindLv(device) is not var (vg, lv)) return Fail($"  Failed to find logical volume \"{named.Replace("/dev/", "")}\"", 5);
        if (!o.Values.ContainsKey('L') && !o.Values.ContainsKey('l')) return Fail($"  Please specify either size or extents to {command}.", 3);
        var said = new StringBuilder();
        var number = Extents(disks, vg, o, lv.Extents, said, out var relative, out var sign);
        if (number < 0) return Fail("  Invalid size.", 3);
        var target = relative ? lv.Extents + sign * number : number;
        var extent = vg.ExtentMiB * DiskSet.MiB;
        if (grow is null && target == lv.Extents) return Fail($"  New size ({target} extents) matches existing size ({lv.Extents} extents).", 5);
        var larger = grow ?? target > lv.Extents;
        if (larger && target <= lv.Extents)
            return Fail($"  New size given ({target} extents) not larger than existing size ({lv.Extents} extents)", 5);
        if (!larger && (target >= lv.Extents || target <= 0)) return Fail($"  New size given ({target} extents) not less than existing size ({lv.Extents} extents)", 5);
        if (larger && target - lv.Extents > disks.VgFree(vg))
            return Fail($"  Insufficient free space: {target - lv.Extents} extents needed, but only {disks.VgFree(vg)} available", 5);
        var sig = disks.Signatures.GetValueOrDefault(device);
        var resize = o.Flags.Contains('r');
        var mounted = machine.Mounted().Any(m => m.Device == device);
        if (resize && sig is not null) said.Append($"  File system {sig.Type} found on {vg.Name}/{lv.Name}{(mounted ? $" mounted at {machine.Mounted().Last(m => m.Device == device).Folder}" : "")}.\n");
        if (!larger)
        {
            var wanted = target * extent / DiskSet.MiB;
            if (sig?.Type == "xfs" && sig.SizeMiB > wanted)
                return Fail(said + $"  File system size ({LvmSize(sig.SizeMiB * DiskSet.MiB, true)}) is larger than the requested size ({LvmSize(target * extent, true)}).\n  File system reduce is required and not supported (xfs).", 5);
            if (!resize && sig is not null && sig.SizeMiB > wanted)
                return Fail($"  WARNING: {vg.Name}/{lv.Name} holds a {sig.Type} file system larger than the new size. Use lvreduce -r so that it is made smaller first.", 5);
            if (resize && sig is not null) sig.SizeMiB = Math.Min(sig.SizeMiB, wanted);
        }
        said.Append($"  Size of logical volume {vg.Name}/{lv.Name} changed from {LvmSize(lv.Extents * extent, true)} ({lv.Extents} extents) to {LvmSize(target * extent, true)} ({target} extents).\n");
        lv.Extents = target;
        if (larger && resize && sig is not null)
        {
            sig.SizeMiB = target * extent / DiskSet.MiB;
            said.Append($"  Extended file system {sig.Type} on {vg.Name}/{lv.Name}.\n");
        }
        machine.WriteDisks(disks);
        return new Result(said.Append($"  Logical volume {vg.Name}/{lv.Name} successfully resized.\n").ToString());
    }

    private Result LvRemove(DiskSet disks, LvmOptions o, string stdin)
    {
        var chosen = Volumes(disks, o.Words).ToList();
        if (o.Words.Count == 0 || chosen.Count == 0) return Fail($"  Failed to find logical volume \"{o.Words.FirstOrDefault()?.Replace("/dev/", "")}\"", 5);
        var (vg, lv) = chosen[0];
        var device = $"{vg.Name}/{lv.Name}";
        if (machine.Mounted().Any(m => m.Device == device)) return Fail($"  Logical volume {device} contains a filesystem in use.", 5);
        Result Remove()
        {
            Drop(disks, device);
            machine.WriteDisks(disks);
            return new Result($"  Logical volume \"{lv.Name}\" successfully removed.\n");
        }
        return o.Flags.Contains('y') || o.Flags.Contains('f') ? Remove()
            : Confirm($"Do you really want to remove active logical volume {device}? [y/n]: ", stdin, Remove, $"  Logical volume {device} not removed.\n");
    }
}
