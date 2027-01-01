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

    private sealed record LvmOptions(Dictionary<char, string> Values, HashSet<char> Flags, List<string> Words);

    private static LvmOptions Options(List<string> args, string withValue)
    {
        var values = new Dictionary<char, string>();
        var flags = new HashSet<char>();
        var words = new List<string>();
        var longNames = new Dictionary<string, char> { ["--name"] = 'n', ["--size"] = 'L', ["--extents"] = 'l', ["--yes"] = 'y', ["--resizefs"] = 'r', ["--physicalextentsize"] = 's', ["--activate"] = 'a', ["--options"] = 'o', ["--noheadings"] = 'H', ["--units"] = 'U', ["--nosuffix"] = 'S', ["--wipesignatures"] = 'W', ["--force"] = 'f' };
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
        var o = Options(args, command switch
        {
            "lvcreate" or "lvextend" or "lvreduce" or "lvresize" => "nLlW", "vgcreate" or "vgchange" => "sa", "pvs" or "vgs" or "lvs" => "oU", _ => "",
        });
        if (command is "pvscan" or "vgscan" or "lvscan") return LvmScan(command, disks);
        return command switch
        {
            "pvcreate" => PvCreate(disks, o, stdin),
            "pvremove" => PvRemove(disks, o),
            "pvs" => Pvs(disks, o),
            "pvresize" => PvResize(disks, o),
            "pvmove" => PvMove(disks, o),
            "pvdisplay" => PvDisplay(disks, o),
            "vgcreate" => VgCreate(disks, o, stdin),
            "vgrename" => VgRename(disks, o),
            "vgchange" => VgChange(disks, o),
            "vgextend" => VgExtend(disks, o, stdin),
            "vgreduce" => VgReduce(disks, o),
            "vgremove" => VgRemove(disks, o, stdin),
            "vgs" => Vgs(disks, o),
            "vgdisplay" => VgDisplay(disks, o),
            "lvcreate" => LvCreate(disks, o, stdin),
            "lvrename" => LvRename(disks, o),
            "lvs" => Lvs(disks, o),
            "lvdisplay" => LvDisplay(disks, o),
            "lvextend" => LvResize(disks, o, stdin, command),
            "lvreduce" => LvResize(disks, o, stdin, command),
            "lvresize" => LvResize(disks, o, stdin, command),
            "lvremove" => LvRemove(disks, o, stdin),
            _ => Unknown(command),
        };
    }

    private DiskSet.Vg? Group(DiskSet disks, string name) => disks.Groups.FirstOrDefault(g => g.Name == name.Replace("/dev/", ""));

    private static Result NoGroup(string name) => Fail($"  Volume group \"{name}\" not found\n  Cannot process volume group {name}", 5);

    // Asks the questions one after the other. Each has its answer to "y"; the first "n" ends it with what `no` says.
    private Result AskAll(List<(string Question, Func<string> Yes, string No)> questions, bool yes, string stdin, Func<string, Result> done)
    {
        var said = new StringBuilder();
        var typed = new Queue<string>(stdin.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var at = 0;
        Result Next()
        {
            for (; at < questions.Count; at++)
            {
                var (question, onYes, no) = questions[at];
                if (!yes && typed.Count == 0 && stdin.Length == 0)
                {
                    Wait(question, line =>
                    {
                        EndWait();
                        said.Clear();
                        if (!line.TrimStart().StartsWith("y", StringComparison.OrdinalIgnoreCase)) return new Result("", 5, no);
                        said.Append(onYes());
                        at++;
                        return Next();
                    });
                    return new Result(said.ToString());
                }
                if (!yes)
                {
                    said.Append(question);
                    if (typed.Count == 0 || !typed.Dequeue().TrimStart().StartsWith("y", StringComparison.OrdinalIgnoreCase)) return new Result(said.ToString(), 5, no);
                }
                said.Append(onYes());
            }
            var last = done(said.ToString());
            return last;
        }
        return Next();
    }

    // Why a device cannot become a physical volume, or null when it can.
    private Result? NoPv(DiskSet disks, string named, string? joining = null)
    {
        var device = disks.Short(Full(named));
        if (device.Length == 0) return Fail($"  No device found for {named}.", 5);
        if (disks.GroupOfPv(device) is { } owner)
            return Fail(joining is null ? $"  Can't initialize physical volume \"{named}\" of volume group \"{owner.Name}\" without -ff\n  {named}: physical volume not initialized."
                : $"  Physical volume '{named}' is already in volume group '{owner.Name}'\n  Unable to add physical volume '{named}' to volume group '{joining}'\n  {named}: physical volume not initialized.", 5);
        if (disks.FindLv(device) is not null) return Fail($"  Cannot use {named}: device is an LV", 5);
        if (disks.FindDisk(device) is { Table: not "none" }) return Fail($"  Cannot use {named}: device is partitioned", 5);
        if (Held(disks, device)) return Fail($"  Can't open {named} exclusively.  Mounted filesystem?\n  Can't open {named} exclusively.  Mounted filesystem?\n  Error opening device {named} for reading at 0 length 4096.\n  Cannot use {named}: device has a signature", 5);
        return null;
    }

    // Turns devices into physical volumes, asking before a filesystem is wiped, and then goes on.
    private Result MakePvs(DiskSet disks, List<string> named, LvmOptions o, string stdin, bool again, string? joining, Func<string, Result> then)
    {
        foreach (var name in named)
            if (NoPv(disks, name, joining) is { } refused) return refused;
        var questions = new List<(string, Func<string>, string)>();
        foreach (var name in named)
            if (disks.Signatures.GetValueOrDefault(disks.Short(Full(name))) is { Type: not "LVM2_member" } old)
                questions.Add(($"WARNING: {old.Type} signature detected on {name} at offset {(old.Type == "swap" ? 4086 : old.Type == "xfs" ? 0 : old.Type == "vfat" ? 54 : 1080)}. Wipe it? [y/n]: ",
                    () => $"  Wiping {old.Type} signature on {name}.\n", $"  Aborted wiping of {old.Type}.\n  1 existing signature left on the device."));
        return AskAll(questions, o.Flags.Contains('y'), stdin, asked =>
        {
            var said = new StringBuilder(asked);
            foreach (var name in named)
            {
                var device = disks.Short(Full(name));
                if (!again && disks.Signatures.GetValueOrDefault(device)?.Type == "LVM2_member") continue;
                disks.Overwrite(device, whole: false);
                disks.Signatures[device] = new() { Type = "LVM2_member", Uuid = disks.NewUuid("LVM2_member"), SizeMiB = disks.Size(device) / DiskSet.MiB };
                said.Append($"  Physical volume \"{name}\" successfully created.\n");
            }
            return then(said.ToString());
        });
    }

    private static Result NoSuchSyntax(string command, string right) =>
        Fail($"  No command with matching syntax recognised.  Run '{command} --help' for more information.\n  Correct command syntax is:\n  {command} {right}", 3);

    private Result PvCreate(DiskSet disks, LvmOptions o, string stdin)
    {
        if (o.Words.Count == 0) return NoSuchSyntax("pvcreate", "PV ...");
        return MakePvs(disks, o.Words, o, stdin, again: true, joining: null, said =>
        {
            machine.WriteDisks(disks);
            return new Result(said);
        });
    }

    private Result PvResize(DiskSet disks, LvmOptions o)
    {
        if (o.Words.Count == 0) return NoSuchSyntax("pvresize", "PV ...");
        var said = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var named in o.Words)
        {
            var device = disks.Short(Full(named));
            if (disks.Signatures.GetValueOrDefault(device) is not { Type: "LVM2_member" } sig) { errors.Append($"  Failed to find physical volume \"{named}\".\n"); continue; }
            sig.SizeMiB = disks.Size(device) / DiskSet.MiB;
            said.Append($"  Physical volume \"{named}\" changed\n");
        }
        machine.WriteDisks(disks);
        var changed = said.ToString().Count(c => c == '\n');
        return new Result(said + $"  {changed} physical volume(s) resized or updated / 0 physical volume(s) not resized\n", errors.Length > 0 ? 5 : 0, errors.ToString());
    }

    private Result PvMove(DiskSet disks, LvmOptions o)
    {
        // Without a name it goes on with moves that were stopped, and there are none.
        if (o.Words.Count == 0) return new Result("");
        var from = disks.Short(Full(o.Words[0]));
        if (disks.GroupOfPv(from) is not { } vg) return Fail($"  Failed to find physical volume \"{o.Words[0]}\".", 5);
        var to = o.Words.Skip(1).Select(w => disks.Short(Full(w))).ToList();
        var stranger = to.FindIndex(pv => !vg.Pvs.Contains(pv));
        if (stranger >= 0) return Fail($"  Physical Volume \"{o.Words[stranger + 1]}\" not found in Volume Group \"{vg.Name}\".", 5);
        if (to.Count == 0) to = [.. vg.Pvs];
        to.Remove(from);

        var used = disks.PvUsed(vg, from);
        if (used == 0) return Fail($"  No data to move for {vg.Name}.", 5);
        var room = to.Sum(pv => disks.PvFree(vg, pv));
        if (!disks.MoveOff(vg, from, to))
            return Fail(room == 0 ? "  No extents available for allocation." : $"  Insufficient free space: {used} extents needed, but only {room} available", 5);
        machine.WriteDisks(disks);
        var named = DiskSet.PathOf(from);
        return new Result($"  {named}: Moved: 12.50%\n  {named}: Moved: 100.00%\n");
    }

    private Result LvmScan(string command, DiskSet disks)
    {
        var text = new StringBuilder();
        if (command == "vgscan") foreach (var g in disks.Groups) text.Append($"  Found volume group \"{g.Name}\" using metadata type lvm2\n");
        if (command == "lvscan")
            foreach (var (g, l) in Volumes(disks, [])) text.Append($"  ACTIVE            '/dev/{g.Name}/{l.Name}' [{LvmSize(l.Extents * g.ExtentMiB * DiskSet.MiB, true)}] inherit\n");
        if (command != "pvscan") return new Result(text.ToString());
        long total = 0, used = 0, spare = 0;
        var all = Pvs_(disks).ToList();
        if (all.Count == 0) return new Result("  No matching physical volumes found\n");
        var wide = all.Max(p => DiskSet.PathOf(p).Length);
        var group = all.Max(p => disks.GroupOfPv(p)?.Name.Length ?? 0);
        foreach (var pv in all.OrderBy(p => disks.GroupOfPv(p) is null))
        {
            var vg = disks.GroupOfPv(pv);
            var size = vg is null ? disks.Size(pv) : disks.PvExtents(pv, vg.ExtentMiB) * vg.ExtentMiB * DiskSet.MiB;
            total += size;
            if (vg is null) spare += size; else used += size;
            text.Append($"  PV {DiskSet.PathOf(pv).PadRight(wide)}   {(vg is null ? new string(' ', group + 3) : $"VG {vg.Name.PadRight(group)}")}   lvm2 [{LvmSize(size, true)}")
                .Append(vg is null ? "]\n" : $" / {LvmSize(disks.PvFree(vg, pv) * vg.ExtentMiB * DiskSet.MiB, true)} free]\n");
        }
        var inUse = all.Count(p => disks.GroupOfPv(p) is not null);
        return new Result(text.Append($"  Total: {all.Count} [{LvmSize(total, true)}] / in use: {inUse} [{LvmSize(used, true)}] / in no VG: {all.Count - inUse} [{LvmSize(spare, true)}]\n").ToString());
    }

    private Result PvRemove(DiskSet disks, LvmOptions o)
    {
        var said = new StringBuilder();
        foreach (var named in o.Words)
        {
            var device = disks.Short(Full(named));
            if (disks.GroupOfPv(device) is { } owner) return Fail($"  PV {named} is used by VG {owner.Name} so please use vgreduce first.\n  (If you are certain you need pvremove, then confirm by using --force twice.)\n  {named}: physical volume label not removed.", 5);
            if (disks.Signatures.GetValueOrDefault(device)?.Type != "LVM2_member") return Fail($"  No PV found on device {named}.", 5);
            disks.Overwrite(device, whole: false);
            said.Append($"  Labels on physical volume \"{named}\" successfully wiped.\n");
        }
        machine.WriteDisks(disks);
        return new Result(said.ToString());
    }

    private static IEnumerable<string> Pvs_(DiskSet disks) => disks.Signatures.Where(s => s.Value.Type == "LVM2_member").Select(s => s.Key).Order(StringComparer.Ordinal);

    // The report the -o option of pvs, vgs and lvs asks for: columns by name, sizes to the right, everything else to the left.
    private sealed record LvmColumn<T>(string Title, Func<T, string> Value, bool Number = false);

    private static Result LvmReport<T>(LvmOptions o, string[] usual, Func<string, LvmColumn<T>?> column, IEnumerable<T> items)
    {
        var asked = o.Values.GetValueOrDefault('o') ?? "";
        var names = asked.TrimStart('+').Split(',', StringSplitOptions.RemoveEmptyEntries);
        var columns = new List<LvmColumn<T>>();
        foreach (var name in asked.Length == 0 ? usual : asked.StartsWith('+') ? [.. usual, .. names] : names)
        {
            if (column(name) is not { } known) return Fail($"  Unrecognised field: {name}", 5);
            columns.Add(known);
        }
        var rows = items.Select(item => columns.Select(c => c.Value(item)).ToArray()).ToList();
        if (rows.Count == 0) return new Result("");
        var headings = !o.Flags.Contains('H');
        var widths = columns.Select((c, i) => Math.Max(headings ? c.Title.Length : 0, rows.Max(r => r[i].Length))).ToArray();
        var text = new StringBuilder();
        if (headings) text.Append("  " + string.Join(' ', columns.Select((c, i) => c.Title.PadRight(widths[i]))) + "\n");
        foreach (var row in rows) text.Append("  " + string.Join(' ', row.Select((cell, i) => columns[i].Number ? cell.PadLeft(widths[i]) : cell.PadRight(widths[i]))) + "\n");
        return new Result(text.ToString());
    }

    // The size of a report's cell: in the unit --units names, or readable.
    private static string Unit(LvmOptions o, long bytes)
    {
        var unit = o.Values.GetValueOrDefault('U') ?? "";
        if (unit is "" or "h" or "r") return LvmSize(bytes);
        var by = char.ToLowerInvariant(unit[0]) switch { 'b' => 1L, 's' => 512, 'k' => 1024, 'g' => 1024 * DiskSet.MiB, 't' => 1048576 * DiskSet.MiB, _ => DiskSet.MiB };
        if (char.IsAsciiLetterUpper(unit[0]) && unit[0] is not ('B' or 'S')) by = unit[0] switch { 'K' => 1000, 'G' => 1_000_000_000, 'T' => 1_000_000_000_000, _ => 1_000_000 };
        return (by is 1 or 512 ? $"{bytes / by}" : (bytes / (double)by).ToString("0.00", CultureInfo.InvariantCulture)) + (o.Flags.Contains('S') ? "" : unit[..1]);
    }

    private Result Pvs(DiskSet disks, LvmOptions o)
    {
        var all = Pvs_(disks).ToList();
        foreach (var named in o.Words)
            if (!all.Contains(disks.Short(Full(named)))) return Fail($"  Failed to find physical volume \"{named}\".", 5);
        if (o.Words.Count > 0) all = [.. all.Where(p => o.Words.Any(w => disks.Short(Full(w)) == p))];
        long Extents(string pv, Func<DiskSet.Vg, long> count) => disks.GroupOfPv(pv) is { } g ? count(g) * g.ExtentMiB * DiskSet.MiB : -1;
        string Bytes(string pv, Func<DiskSet.Vg, long> count) => Extents(pv, count) is var bytes and >= 0 ? Unit(o, bytes) : Unit(o, disks.Size(pv));
        return LvmReport(o, ["pv_name", "vg_name", "pv_fmt", "pv_attr", "pv_size", "pv_free"], name => name switch
        {
            "pv_name" or "name" => new LvmColumn<string>("PV", DiskSet.PathOf),
            "vg_name" => new("VG", p => disks.GroupOfPv(p)?.Name ?? ""),
            "pv_fmt" or "fmt" => new("Fmt", _ => "lvm2"),
            "pv_attr" or "attr" => new("Attr", p => disks.GroupOfPv(p) is null ? "---" : "a--"),
            "pv_size" or "size" => new("PSize", p => Bytes(p, g => disks.PvExtents(p, g.ExtentMiB)), true),
            "pv_free" or "free" => new("PFree", p => Bytes(p, g => disks.PvFree(g, p)), true),
            "pv_used" or "used" => new("Used", p => Unit(o, Math.Max(0, Extents(p, g => disks.PvUsed(g, p)))), true),
            "pv_pe_count" => new("PE", p => $"{(disks.GroupOfPv(p) is { } g ? disks.PvExtents(p, g.ExtentMiB) : 0)}", true),
            "pv_pe_alloc_count" => new("Alloc", p => $"{(disks.GroupOfPv(p) is { } g ? disks.PvUsed(g, p) : 0)}", true),
            "pv_uuid" or "uuid" => new("PV UUID", p => disks.Signatures[p].Uuid),
            _ => null,
        }, all);
    }

    private Result PvDisplay(DiskSet disks, LvmOptions o)
    {
        var text = new StringBuilder();
        foreach (var named in o.Words)
            if (disks.Signatures.GetValueOrDefault(disks.Short(Full(named)))?.Type != "LVM2_member") return Fail($"  Failed to find physical volume \"{named}\".", 5);
        foreach (var pv in Pvs_(disks).Where(p => o.Words.Count == 0 || o.Words.Any(w => disks.Short(Full(w)) == p)))
        {
            var vg = disks.GroupOfPv(pv);
            var size = vg is null ? 0 : disks.PvExtents(pv, vg.ExtentMiB);
            var lost = vg is null ? 0 : disks.PvBytes(pv) - size * vg.ExtentMiB * DiskSet.MiB;
            // LVM's own first MiB is not counted when nothing else is lost.
            if (lost == DiskSet.MiB) lost = 0;
            text.Append(vg is null ? $"  \"{DiskSet.PathOf(pv)}\" is a new physical volume of \"{LvmSize(disks.Size(pv), true)}\"\n  --- NEW Physical volume ---\n" : "  --- Physical volume ---\n")
                .Append($"  PV Name               {DiskSet.PathOf(pv)}\n  VG Name               {vg?.Name}\n  PV Size               {LvmSize(vg is null ? disks.Size(pv) : disks.PvBytes(pv), true)}{(vg is null ? "" : $" / not usable {LvmSize(lost, true)}")}\n")
                .Append($"  Allocatable           {(vg is null ? "NO" : disks.PvFree(vg, pv) == 0 ? "yes (but full)" : "yes")}\n  PE Size               {(vg is null ? "0" : LvmSize(vg.ExtentMiB * DiskSet.MiB, true))}\n")
                .Append($"  Total PE              {size}\n  Free PE               {(vg is null ? 0 : disks.PvFree(vg, pv))}\n  Allocated PE          {(vg is null ? 0 : size - disks.PvFree(vg, pv))}\n  PV UUID               {disks.Signatures[pv].Uuid}\n   \n");
        }
        return new Result(text.ToString());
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
            if (g.Pvs.Any(p => disks.PvExtents(p, old) * old % wanted != 0) || g.Lvs.Any(l => l.Runs.Any(r => r.Start * old % wanted != 0 || r.Count * old % wanted != 0)))
                return Fail(wanted < old || (wanted & (wanted - 1)) != 0
                    ? $"  New size {total * 2048} for {g.Name} not an exact number of new extents."
                    : "  New extent size is not a perfect fit", 5);
            foreach (var l in g.Lvs)
            {
                l.Extents = l.Extents * old / wanted;
                for (var i = 0; i < l.Runs.Count; i++) l.Runs[i] = new(l.Runs[i].Pv, l.Runs[i].Start * old / wanted, l.Runs[i].Count * old / wanted);
            }
            g.ExtentMiB = wanted;
            said.Append($"  Volume group \"{g.Name}\" successfully changed\n");
        }
        machine.WriteDisks(disks);
        return new Result(said.ToString());
    }

    private Result VgCreate(DiskSet disks, LvmOptions o, string stdin)
    {
        if (o.Words.Count < 2) return NoSuchSyntax("vgcreate", "VG_new PV ...");
        var name = o.Words[0];
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9+_.][A-Za-z0-9+_.-]*\z")) return Fail($"  Name contains invalid character, valid set includes: [a-zA-Z0-9.-_+].\n  New volume group name \"{name}\" is invalid.\n  Run `vgcreate --help' for more information.", 3);
        if (Group(disks, name) is not null) return Fail($"  /dev/{name}: already exists in filesystem\n  Run `vgcreate --help' for more information.", 3);
        long extent = 4;
        if (o.Values.TryGetValue('s', out var s))
        {
            extent = ExtentMiB(s);
            if (extent <= 0 || (extent & (extent - 1)) != 0 || extent > 1024) return Fail($"  Physical extent size must be a power of 2, such as 4m, 8m or 16m.", 3);
        }
        return MakePvs(disks, o.Words[1..], o, stdin, again: false, joining: name, said =>
        {
            var vg = new DiskSet.Vg { Name = name, ExtentMiB = extent };
            vg.Pvs.AddRange(o.Words.Skip(1).Select(w => disks.Short(Full(w))).Distinct());
            disks.Groups.Add(vg);
            machine.WriteDisks(disks);
            return new Result(said + $"  Volume group \"{name}\" successfully created\n");
        });
    }

    private Result VgExtend(DiskSet disks, LvmOptions o, string stdin)
    {
        if (o.Words.Count < 2) return NoSuchSyntax("vgextend", "VG PV ...");
        if (Group(disks, o.Words[0]) is not { } vg) return NoGroup(o.Words[0]);
        return MakePvs(disks, o.Words[1..], o, stdin, again: false, joining: vg.Name, said =>
        {
            vg.Pvs.AddRange(o.Words.Skip(1).Select(w => disks.Short(Full(w))).Distinct());
            machine.WriteDisks(disks);
            return new Result(said + $"  Volume group \"{vg.Name}\" successfully extended\n");
        });
    }

    // Moves everything that goes by the old name: what the volumes hold, where they are mounted and swapped to.
    private void Rename(DiskSet disks, string from, string to)
    {
        string New(string device) => device == from ? to : device.StartsWith(from + "/", StringComparison.Ordinal) ? to + device[from.Length..] : device;
        foreach (var device in disks.Signatures.Keys.Where(d => New(d) != d).ToList())
            if (disks.Signatures.Remove(device, out var held)) disks.Signatures[New(device)] = held;
        machine.RenameMounted(New);
    }

    private Result VgRename(DiskSet disks, LvmOptions o)
    {
        if (o.Words is not [var named, var wanted]) return NoSuchSyntax("vgrename", "VG VG_new");
        if (Group(disks, named) is not { } vg) return NoGroup(named);
        var name = wanted.Replace("/dev/", "");
        if (Group(disks, name) is not null) return Fail($"  New volume group \"{name}\" already exists", 5);
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9+_.][A-Za-z0-9+_.-]*\z")) return Fail($"  New volume group name \"{name}\" is invalid.", 3);
        var old = vg.Name;
        vg.Name = name;
        Rename(disks, old, name);
        machine.WriteDisks(disks);
        return new Result($"  Volume group \"{old}\" successfully renamed to \"{name}\"\n");
    }

    private Result LvRename(DiskSet disks, LvmOptions o)
    {
        // lvrename GROUP OLD NEW, or lvrename GROUP/OLD NEW with either written as a path.
        var words = o.Words.Select(w => w.Replace("/dev/", "")).ToList();
        if (words is [var one, var two] && one.Split('/') is [var g, var l]) words = [g, l, two];
        if (words.Count != 3) return NoSuchSyntax("lvrename", "VG LV LV_new");
        var (old, name) = (words[1].Split('/')[^1], words[2].Split('/')[^1]);
        if (Group(disks, words[0]) is not { } vg) return NoGroup(words[0]);
        if (vg.Lvs.FirstOrDefault(v => v.Name == old) is not { } lv) return Fail($"  Existing logical volume \"{old}\" not found in volume group \"{vg.Name}\"", 5);
        if (vg.Lvs.Any(v => v.Name == name)) return Fail($"  Logical Volume \"{name}\" already exists in volume group \"{vg.Name}\"", 5);
        lv.Name = name;
        Rename(disks, $"{vg.Name}/{old}", $"{vg.Name}/{name}");
        machine.WriteDisks(disks);
        return new Result($"  Renamed \"{old}\" to \"{name}\" in volume group \"{vg.Name}\"\n");
    }

    private Result VgReduce(DiskSet disks, LvmOptions o)
    {
        if (o.Words.Count < 2) return NoSuchSyntax("vgreduce", "VG PV ...");
        if (Group(disks, o.Words[0]) is not { } vg) return NoGroup(o.Words[0]);
        var said = new StringBuilder();
        foreach (var named in o.Words.Skip(1))
        {
            var pv = disks.Short(Full(named));
            if (!vg.Pvs.Contains(pv)) return new Result(said.ToString(), 5, $"  Failed to find physical volume \"{named}\".\n");
            if (disks.PvUsed(vg, pv) > 0) return new Result(said.ToString(), 5, $"  Physical volume \"{named}\" still in use\n");
            if (vg.Pvs.Count == 1) return new Result(said.ToString(), 5, $"  Can't remove final physical volume \"{named}\" from volume group \"{vg.Name}\"\n");
            vg.Pvs.Remove(pv);
            machine.WriteDisks(disks);
            said.Append($"  Removed \"{named}\" from volume group \"{vg.Name}\"\n");
        }
        return new Result(said.ToString());
    }

    private Result VgRemove(DiskSet disks, LvmOptions o, string stdin)
    {
        if (o.Words.Count == 0) return NoSuchSyntax("vgremove", "VG|Tag|Select ...");
        if (Group(disks, o.Words[0]) is not { } vg) return NoGroup(o.Words[0]);
        var questions = vg.Lvs.Count == 0 ? [] : RemovalQuestions(disks, [.. vg.Lvs.Select(l => (vg, l))]);
        if (questions.Count > 0) questions.Insert(0, ($"Do you really want to remove volume group \"{vg.Name}\" containing {vg.Lvs.Count} logical volumes? [y/n]: ", () => "", $"  Volume group \"{vg.Name}\" not removed"));
        if (InUseVolume(vg.Lvs.Select(l => (vg, l))) is { } used) return used;
        return AskAll(questions, o.Flags.Contains('y') || o.Flags.Contains('f'), stdin, said =>
        {
            disks.Groups.Remove(vg);
            foreach (var pv in vg.Pvs) if (disks.Signatures.TryGetValue(pv, out var sig)) sig.SizeMiB = disks.Size(pv) / DiskSet.MiB;
            machine.WriteDisks(disks);
            return new Result(said + $"  Volume group \"{vg.Name}\" successfully removed\n");
        });
    }

    // Each volume is taken away as soon as its own question is answered, so an "n" keeps only the rest.
    private List<(string Question, Func<string> Yes, string No)> RemovalQuestions(DiskSet disks, List<(DiskSet.Vg Group, DiskSet.Lv Volume)> chosen) =>
        [.. chosen.Select(v => ($"Do you really want to remove active logical volume {v.Group.Name}/{v.Volume.Name}? [y/n]: ", (Func<string>)(() =>
        {
            disks.Leave($"{v.Group.Name}/{v.Volume.Name}");
            v.Group.Lvs.Remove(v.Volume);
            machine.WriteDisks(disks);
            return $"  Logical volume \"{v.Volume.Name}\" successfully removed.\n";
        }), $"  Logical volume {v.Group.Name}/{v.Volume.Name} not removed."))];

    // LVM refuses to remove a volume that is mounted or swapped to.
    private Result? InUseVolume(IEnumerable<(DiskSet.Vg Group, DiskSet.Lv Volume)> volumes)
    {
        foreach (var (vg, lv) in volumes)
        {
            var device = $"{vg.Name}/{lv.Name}";
            if (machine.Mounted().Any(m => m.Device == device)) return Fail($"  Logical volume {device} contains a filesystem in use.", 5);
            if (machine.ActiveSwap().Contains(DiskSet.PathOf(device))) return Fail($"  Logical volume {device} in use.", 5);
        }
        return null;
    }

    private Result Vgs(DiskSet disks, LvmOptions o)
    {
        var chosen = disks.Groups.Where(g => o.Words.Count == 0 || o.Words.Contains(g.Name)).ToList();
        if (o.Words.Count > 0 && chosen.Count == 0) return NoGroup(o.Words[0]);

        string Bytes(DiskSet.Vg g, long extents) => Unit(o, extents * g.ExtentMiB * DiskSet.MiB);
        // A column about physical volumes gives every one of them a line.
        var perVolume = o.Values.GetValueOrDefault('o')?.Contains("pv_name", StringComparison.Ordinal) == true;
        var rows = chosen.OrderBy(g => g.Name, StringComparer.Ordinal).SelectMany(g => perVolume ? g.Pvs.Select(pv => (G: g, Pv: pv)) : [(G: g, Pv: "")]);
        return LvmReport(o, ["vg_name", "pv_count", "lv_count", "snap_count", "vg_attr", "vg_size", "vg_free"], name => name switch
        {
            "vg_name" or "name" => new LvmColumn<(DiskSet.Vg G, string Pv)>("VG", r => r.G.Name),
            "pv_name" => new("PV", r => DiskSet.PathOf(r.Pv)),
            "pv_count" => new("#PV", r => $"{r.G.Pvs.Count}", true),
            "lv_count" => new("#LV", r => $"{r.G.Lvs.Count}", true),
            "snap_count" => new("#SN", _ => "0", true),
            "vg_attr" or "attr" => new("Attr", _ => "wz--n--"),
            "vg_size" or "size" => new("VSize", r => Bytes(r.G, disks.VgExtents(r.G)), true),
            "vg_free" or "free" => new("VFree", r => Bytes(r.G, disks.VgFree(r.G)), true),
            "vg_extent_size" or "extent_size" => new("Ext", r => Bytes(r.G, 1), true),
            "vg_extent_count" => new("#Ext", r => $"{disks.VgExtents(r.G)}", true),
            "vg_free_count" => new("Free", r => $"{disks.VgFree(r.G)}", true),
            _ => null,
        }, rows);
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
            said.Append(now > 0 ? $"  Rounding size to boundary between physical extents: {LvmSize(extents * vg.ExtentMiB * DiskSet.MiB, true)}.\n"
                : $"  Rounding up size to full physical extent {LvmSize(extents * vg.ExtentMiB * DiskSet.MiB, true)}\n");
        return extents;
    }

    private Result LvCreate(DiskSet disks, LvmOptions o, string stdin)
    {
        if (!o.Values.ContainsKey('L') && !o.Values.ContainsKey('l')) return Fail("  No command with matching syntax recognised.  Run 'lvcreate --help' for more information.", 3);
        if (o.Words.Count == 0) return Fail("  Please specify a volume group name.\n  Run `lvcreate --help' for more information.", 3);
        if (Regex.IsMatch(o.Values.GetValueOrDefault('L', "1"), @"\A0+(\.0*)?\D*\z") || o.Values.GetValueOrDefault('l') == "0")
            return Fail($"  {(o.Values.ContainsKey('L') ? "--size" : "--extents")} may not be zero.\n  Run `lvcreate --help' for more information.", 3);
        if (Group(disks, o.Words[0]) is not { } vg) return NoGroup(o.Words[0]);
        var name = o.Values.GetValueOrDefault('n')?.Split('/')[^1] ?? Enumerable.Range(0, 99).Select(i => $"lvol{i}").First(n => vg.Lvs.All(l => l.Name != n));
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9+_.][A-Za-z0-9+_.-]*\z")) return Fail($"  Logical volume name \"{name}\" is invalid.\n  Run `lvcreate --help' for more information.", 3);
        if (vg.Lvs.Any(l => l.Name == name)) return Fail($"  Logical Volume \"{name}\" already exists in volume group \"{vg.Name}\"", 5);
        var rounding = new StringBuilder();
        var extents = Extents(disks, vg, o, 0, rounding, out var relative, out _);
        if (extents < 0 || relative) return Fail("  Invalid argument for --size: " + (o.Values.GetValueOrDefault('L') ?? o.Values.GetValueOrDefault('l')) + "\n  Error during parsing of command line.", 3);
        // More than all of the free space means all of it, when it was asked for as a share.
        if (o.Values.GetValueOrDefault('l') is { } share && share.Contains('%') && extents > disks.VgFree(vg))
        {
            extents = disks.VgFree(vg);
            if (share.EndsWith("%VG", StringComparison.OrdinalIgnoreCase))
                rounding.Append($"  Reducing {share} to remaining free space {LvmSize(extents * vg.ExtentMiB * DiskSet.MiB, true).Trim()} in VG.\n");
        }
        if (extents == 0) return Fail(rounding + "  Calculated size of logical volume is 0 extents. Needs to be larger.", 5);
        if (extents > disks.VgFree(vg)) return Fail($"{rounding}  Volume group \"{vg.Name}\" has insufficient free space ({disks.VgFree(vg)} extents): {extents} required.", 5);
        var made = new DiskSet.Lv { Name = name };
        vg.Lvs.Add(made);
        disks.Give(vg, made, extents);
        // The space may still hold the start of a filesystem from a volume that was removed.
        var device = $"{vg.Name}/{name}";
        var path = $"/dev/{device}";
        var questions = new List<(string, Func<string>, string)>();
        if (disks.Traces.GetValueOrDefault(disks.Place(device)) is { } old && o.Values.GetValueOrDefault('W') != "n")
            questions.Add(($"WARNING: {old.Type} signature detected on {path} at offset {(old.Type == "swap" ? 4086 : old.Type == "xfs" ? 0 : old.Type == "vfat" ? 54 : 1080)}. Wipe it? [y/n]: ", () => $"  Wiping {old.Type} signature on {path}.\n",
                $"  Aborted wiping of {old.Type}.\n  1 existing signature left on the device.\n  Failed to wipe signatures on logical volume {device}.\n  Aborting. Failed to wipe start of new LV.\n"));
        return AskAll(questions, o.Flags.Contains('y'), stdin, said =>
        {
            if (questions.Count > 0) disks.Overwrite(device, whole: false);
            else disks.Find(device);
            machine.WriteDisks(disks);
            return new Result($"{rounding}{said}  Logical volume \"{name}\" created.\n");
        });
    }

    private IEnumerable<(DiskSet.Vg Group, DiskSet.Lv Volume)> Volumes(DiskSet disks, List<string> words) =>
        disks.Groups.SelectMany(g => g.Lvs.Select(l => (Group: g, Volume: l)))
            .Where(v => words.Count == 0 || words.Any(w => w.Replace("/dev/", "") == v.Group.Name || disks.Short(w) == $"{v.Group.Name}/{v.Volume.Name}" || w == $"{v.Group.Name}/{v.Volume.Name}"));

    // Null when every name is a volume or a group, otherwise what LVM says about the first that is not.
    private Result? NoVolume(DiskSet disks, List<string> words)
    {
        foreach (var word in words)
        {
            if (Volumes(disks, [word]).Any()) continue;
            var name = word.StartsWith("/dev/mapper/", StringComparison.Ordinal) ? word : word.Replace("/dev/", "");
            if (disks.Groups.Any(g => g.Name == name)) continue;
            if (Group(disks, name.Split('/')[0]) is null && !name.StartsWith('/')) return NoGroup(name.Split('/')[0]);
            return Fail($"  Failed to find logical volume \"{name}\"", 5);
        }
        return null;
    }

    private bool LvOpen(string device) => machine.Mounted().Any(m => m.Device == device) || machine.ActiveSwap().Contains(DiskSet.PathOf(device));

    private Result Lvs(DiskSet disks, LvmOptions o)
    {
        if (NoVolume(disks, o.Words) is { } none) return none;
        var asked = o.Values.GetValueOrDefault('o') ?? "";
        // Asking for the devices gives a line for each stretch of a volume; otherwise each volume has one.
        var bySegment = Regex.IsMatch(asked, @"\b(devices|seg_\w+)\b");
        var rows = Volumes(disks, o.Words).OrderBy(v => v.Group.Name, StringComparer.Ordinal).ThenBy(v => v.Volume.Name, StringComparer.Ordinal)
            .SelectMany(v => bySegment ? v.Volume.Runs.Select(r => (G: v.Group, L: v.Volume, Run: (DiskSet.Run?)r)) : [(G: v.Group, L: v.Volume, Run: null)]);
        return LvmReport(o, ["lv_name", "vg_name", "lv_attr", "lv_size", "pool_lv", "origin", "data_percent", "metadata_percent", "move_pv", "mirror_log", "copy_percent", "convert_lv"], name => name switch
        {
            "lv_name" or "name" => new LvmColumn<(DiskSet.Vg G, DiskSet.Lv L, DiskSet.Run? Run)>("LV", r => r.L.Name),
            "vg_name" => new("VG", r => r.G.Name),
            "lv_attr" or "attr" => new("Attr", r => LvOpen($"{r.G.Name}/{r.L.Name}") ? "-wi-ao----" : "-wi-a-----"),
            "lv_size" or "size" => new("LSize", r => Unit(o, r.L.Extents * r.G.ExtentMiB * DiskSet.MiB), true),
            "lv_path" or "path" => new("Path", r => $"/dev/{r.G.Name}/{r.L.Name}"),
            "lv_dm_path" => new("DMPath", r => DiskSet.PathOf($"{r.G.Name}/{r.L.Name}")),
            "lv_full_name" => new("LV", r => $"{r.G.Name}/{r.L.Name}"),
            "devices" => new("Devices", r => $"{DiskSet.PathOf(r.Run!.Pv)}({r.Run.Start})"),
            "seg_count" => new("#Seg", r => $"{r.L.Runs.Count}", true),
            "seg_size" => new("SSize", r => Unit(o, r.Run!.Count * r.G.ExtentMiB * DiskSet.MiB), true),
            "seg_size_pe" => new("SSize", r => $"{r.Run!.Count}", true),
            "seg_pe_ranges" => new("PE Ranges", r => $"{DiskSet.PathOf(r.Run!.Pv)}:{r.Run.Start}-{r.Run.Start + r.Run.Count - 1}"),
            "vg_extent_size" => new("Ext", r => Unit(o, r.G.ExtentMiB * DiskSet.MiB), true),
            "vg_free" => new("VFree", r => Unit(o, disks.VgFree(r.G) * r.G.ExtentMiB * DiskSet.MiB), true),
            "pool_lv" => new("Pool", _ => ""), "origin" => new("Origin", _ => ""), "data_percent" => new("Data%", _ => "", true), "metadata_percent" => new("Meta%", _ => "", true),
            "move_pv" => new("Move", _ => ""), "mirror_log" => new("Log", _ => ""), "copy_percent" => new("Cpy%Sync", _ => "", true), "convert_lv" => new("Convert", _ => ""),
            _ => null,
        }, rows);
    }

    private Result LvDisplay(DiskSet disks, LvmOptions o)
    {
        if (NoVolume(disks, o.Words) is { } none) return none;
        var text = new StringBuilder();
        foreach (var (g, l) in Volumes(disks, o.Words))
            text.Append($"  --- Logical volume ---\n  LV Path                /dev/{g.Name}/{l.Name}\n  LV Name                {l.Name}\n  VG Name                {g.Name}\n  LV Write Access        read/write\n  LV Status              available\n  # open                 {(LvOpen($"{g.Name}/{l.Name}") ? 1 : 0)}\n")
                .Append($"  LV Size                {LvmSize(l.Extents * g.ExtentMiB * DiskSet.MiB, true)}\n  Current LE             {l.Extents}\n  Segments               {l.Runs.Count}\n  Allocation             inherit\n   \n");
        return new Result(text.ToString());
    }

    private Result LvResize(DiskSet disks, LvmOptions o, string stdin, string command)
    {
        if (!o.Values.ContainsKey('L') && !o.Values.ContainsKey('l') || o.Words.Count == 0) return Fail($"  No command with matching syntax recognised.  Run '{command} --help' for more information.", 3);
        if (NoVolume(disks, o.Words[..1]) is { } none) return none;
        var named = o.Words[0];
        var (vg, lv) = Volumes(disks, [named]).First();
        if (Volumes(disks, [named]).Skip(1).Any() || named.Replace("/dev/", "") == vg.Name) return Fail($"  Please provide a volume name, such as {vg.Name}/{lv.Name}.", 3);
        var device = $"{vg.Name}/{lv.Name}";
        var said = new StringBuilder();
        var number = Extents(disks, vg, o, lv.Extents, said, out var relative, out var sign);
        if (number < 0) return Fail("  Invalid argument for --size.\n  Error during parsing of command line.", 3);
        // lvextend -L -1G and lvreduce -L +1G are refused; a bare size is the size to have afterwards.
        if (relative && (command == "lvextend" && sign < 0 || command == "lvreduce" && sign > 0)) return Fail($"  Size may not be {(sign < 0 ? "negative" : "positive")} for {command}.\n  Run `{command} --help' for more information.", 3);
        var target = relative ? lv.Extents + sign * number : number;
        var extent = vg.ExtentMiB * DiskSet.MiB;
        var sig = disks.Signatures.GetValueOrDefault(device);
        var resize = o.Flags.Contains('r');
        if (target <= 0) return Fail($"{said}  New size of 0 not permitted.", 5);
        if (command == "lvextend" && target < lv.Extents) return Fail($"{said}  New size given ({target} extents) not larger than existing size ({lv.Extents} extents).", 5);
        if (command == "lvreduce" && target > lv.Extents) return Fail($"{said}  New size given ({target} extents) not less than existing size ({lv.Extents} extents).", 5);
        if (target == lv.Extents)
        {
            said.Append($"  New size ({target} extents) matches existing size ({lv.Extents} extents).\n");
            if (!resize) return Fail(said + "  No size change.", 5);
        }
        return target >= lv.Extents ? Grow(disks, vg, lv, sig, resize, target, said, o, stdin) : Shrink(disks, vg, lv, sig, resize, target, said, o, stdin);
    }

    private Result Grow(DiskSet disks, DiskSet.Vg vg, DiskSet.Lv lv, DiskSet.Signature? sig, bool resize, long target, StringBuilder said, LvmOptions o, string stdin)
    {
        var (device, extent) = ($"{vg.Name}/{lv.Name}", vg.ExtentMiB * DiskSet.MiB);
        var mounted = machine.Mounted().LastOrDefault(m => m.Device == device).Folder;
        if (resize && sig is null) return Fail(said + "  File system not found for --resizefs or --fs options.", 5);
        if (resize && sig!.Type is not ("xfs" or "ext4" or "ext3")) return Fail($"{said}  File system extend is not supported ({sig.Type}).", 5);
        var questions = new List<(string, Func<string>, string)>();
        if (resize)
        {
            said.Append($"  File system {sig!.Type} found on {device}{(mounted is null ? "" : $" mounted at {mounted}")}.\n");
            if (mounted is null && sig.Type == "xfs")
            {
                said.Append("  File system mount is needed for extend.\n");
                questions.Add(($"{said}Continue with xfs file system extend steps: mount, xfs_growfs? [y/n]: ", () => "", "  File system not extended."));
                said.Clear();
            }
            else if (mounted is null) said.Append("  File system fsck will be run before extend.\n");
        }
        // LVM looks at the filesystem first, and only then for room.
        if (target - lv.Extents > disks.VgFree(vg) && questions.Count == 0)
            return Fail($"{said}  Insufficient free space: {target - lv.Extents} extents needed, but only {disks.VgFree(vg)} available", 5);
        return AskAll(questions, o.Flags.Contains('y'), stdin, asked =>
        {
            if (target - lv.Extents > disks.VgFree(vg)) return Fail($"{asked}  Insufficient free space: {target - lv.Extents} extents needed, but only {disks.VgFree(vg)} available", 5);
            var size = LvmSize(target * extent, true);
            said.Insert(0, asked).Append(target == lv.Extents ? $"  Size of logical volume {device} unchanged from {size} ({target} extents).\n"
                : $"  Size of logical volume {device} changed from {LvmSize(lv.Extents * extent, true)} ({lv.Extents} extents) to {size} ({target} extents).\n");
            disks.Give(vg, lv, target - lv.Extents);
            if (resize)
            {
                var before = sig!.SizeMiB;
                sig.SizeMiB = target * extent / DiskSet.MiB;
                said.Append($"  Extending file system {sig.Type} to {size} ({target * extent} bytes) on {device}...\n");
                if (sig.Type == "xfs") said.Append($"xfs_growfs /dev/{device}\n{(before == sig.SizeMiB ? "" : $"data blocks changed from {before * 256} to {sig.SizeMiB * 256}\n")}xfs_growfs done\n");
                else said.Append(mounted is null ? $"e2fsck /dev/{device}\ne2fsck done\n" : "").Append($"resize2fs /dev/{device}\n{Resized(device, sig, mounted)}resize2fs done\n");
                said.Append($"  Extended file system {sig.Type} on {device}.\n");
            }
            machine.WriteDisks(disks);
            return new Result(said.Append($"  Logical volume {device} successfully resized.\n").ToString());
        });
    }

    // A volume is never made smaller than what it holds: LVM looks for a filesystem first and refuses, or shrinks it with -r.
    private Result Shrink(DiskSet disks, DiskSet.Vg vg, DiskSet.Lv lv, DiskSet.Signature? sig, bool resize, long target, StringBuilder said, LvmOptions o, string stdin)
    {
        var (device, extent) = ($"{vg.Name}/{lv.Name}", vg.ExtentMiB * DiskSet.MiB);
        var mounted = machine.Mounted().LastOrDefault(m => m.Device == device).Folder;
        var wanted = target * extent / DiskSet.MiB;
        var ext = sig?.Type is "ext4" or "ext3";
        if (sig is null && resize) return Fail(said + "  File system not found for --resizefs or --fs options.", 5);
        said.Append(sig is null ? $"  No file system found on /dev/{device}.\n" : $"  File system {sig.Type} found on {device}{(mounted is null ? "" : $" mounted at {mounted}")}.\n");
        var smaller = sig is not null && sig.SizeMiB > wanted;
        var questions = new List<(string, Func<string>, string)>();
        if (smaller)
        {
            said.Append($"  File system size ({LvmSize(sig!.SizeMiB * DiskSet.MiB, true)}) is larger than the requested size ({LvmSize(target * extent, true)}).\n");
            if (!ext) return Fail($"{said}  File system reduce is required and not supported ({sig.Type}).", 5);
            if (!resize) return Fail(said + "  File system reduce is required (see resize2fs or --resizefs.)", 5);
            said.Append("  File system reduce is required using resize2fs.\n").Append(mounted is null ? "" : "  File system unmount is needed for reduce.\n").Append("  File system fsck will be run before reduce.\n");
            if (mounted is not null)
            {
                questions.Add(($"{said}Continue with {sig.Type} file system reduce steps: unmount, fsck, resize2fs? [y/n]: ", () => "", "  File system not reduced."));
                said.Clear();
            }
        }
        return AskAll(questions, o.Flags.Contains('y'), stdin, asked =>
        {
            said.Insert(0, asked);
            if (smaller)
            {
                if (mounted is not null && (Cwd == mounted || Cwd.StartsWith(mounted + "/", StringComparison.Ordinal)))
                    return Fail($"{said}unmount {mounted}\numount: {mounted}: target is busy.\n  Failed to reduce file system with lvresize_fs_helper.", 5);
                said.Append($"  Reducing file system {sig!.Type} to {LvmSize(target * extent, true)} ({target * extent} bytes) on {device}...\n")
                    .Append(mounted is null ? "" : $"unmount {mounted}\nunmount done\n").Append($"e2fsck /dev/{device}\ne2fsck done\nresize2fs /dev/{device} {wanted * 1024}k\n");
                sig.SizeMiB = wanted;
                said.Append(Resized(device, sig, null)).Append("resize2fs done\n").Append(mounted is null ? "" : $"remount /dev/{device} {mounted}\nremount done\n")
                    .Append($"  Reduced file system {sig.Type} on {device}.\n");
            }
            said.Append($"  Size of logical volume {device} changed from {LvmSize(lv.Extents * extent, true)} ({lv.Extents} extents) to {LvmSize(target * extent, true)} ({target} extents).\n");
            DiskSet.Take(lv, lv.Extents - target);
            machine.WriteDisks(disks);
            return new Result(said.Append($"  Logical volume {device} successfully resized.\n").ToString());
        });
    }

    // What resize2fs prints when it has changed a filesystem.
    private static string Resized(string named, DiskSet.Signature sig, string? mounted)
    {
        var path = named.StartsWith('/') ? named : "/dev/" + named;
        var kib = sig.BlockKiB;
        return "resize2fs 1.47.1 (20-May-2024)\n"
            + (mounted is null ? $"Resizing the filesystem on {path} to {sig.SizeMiB * 1024 / kib} ({kib}k) blocks.\n" : $"Filesystem at {path} is mounted on {mounted}; on-line resizing required\nold_desc_blocks = 1, new_desc_blocks = 1\n")
            + $"The filesystem on {path} is now {sig.SizeMiB * 1024 / kib} ({kib}k) blocks long.\n\n";
    }

    private Result LvRemove(DiskSet disks, LvmOptions o, string stdin)
    {
        if (o.Words.Count == 0) return NoSuchSyntax("lvremove", "VG|LV|Tag|Select ...");
        if (NoVolume(disks, o.Words) is { } none) return none;
        var chosen = Volumes(disks, o.Words).ToList();
        if (InUseVolume(chosen) is { } used) return used;
        return AskAll(RemovalQuestions(disks, chosen), o.Flags.Contains('y') || o.Flags.Contains('f'), stdin, said => new Result(said));
    }
}
