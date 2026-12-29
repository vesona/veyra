namespace Veyra.Labs.Simulated;

/// <summary>Where things are on the disks: which extents a volume has, and what a deleted partition or volume left behind.</summary>
internal sealed partial class DiskSet
{
    /// <summary>
    /// Filesystems whose partition or volume was deleted, by the place they start at ("vdb@2048"). Deleting changes only
    /// the table, so a new partition that starts in the same place has the old filesystem and its files again.
    /// </summary>
    public readonly Dictionary<string, Signature> Traces = new(StringComparer.Ordinal);

    /// <summary>Filesystems overwritten since the disks were read. Their files go when the disks are written.</summary>
    public readonly List<string> Overwritten = [];

    // ---- volumes on physical volumes -----------------------------------------------------------

    // A physical volume knows its size from when it was made or last resized, in the size of its signature.
    public long PvBytes(string pv) => Signatures.GetValueOrDefault(pv) is { Type: "LVM2_member", SizeMiB: > 0 } made ? Math.Min(made.SizeMiB * MiB, Size(pv)) : Size(pv);

    public long PvUsed(Vg vg, string pv) => vg.Lvs.Sum(l => l.Runs.Where(r => r.Pv == pv).Sum(r => r.Count));

    public long PvFree(Vg vg, string pv) => PvExtents(pv, vg.ExtentMiB) - PvUsed(vg, pv);

    // The free stretches of one physical volume, from its start.
    private List<Run> Gaps(Vg vg, string pv)
    {
        var gaps = new List<Run>();
        long at = 0;
        foreach (var run in vg.Lvs.SelectMany(l => l.Runs).Where(r => r.Pv == pv).OrderBy(r => r.Start))
        {
            if (run.Start > at) gaps.Add(new(pv, at, run.Start - at));
            at = run.Start + run.Count;
        }
        var end = PvExtents(pv, vg.ExtentMiB);
        if (end > at) gaps.Add(new(pv, at, end - at));
        return gaps;
    }

    /// <summary>
    /// Gives a volume more extents, in the places Rocky Linux 10.3 chose in our tries: right after its last ones, then on
    /// the disks it is on already, then the first disk with one stretch that is long enough, then the longest stretches.
    /// </summary>
    public void Give(Vg vg, Lv lv, long extents)
    {
        lv.Extents += extents;
        while (extents > 0)
        {
            var gaps = vg.Pvs.SelectMany(p => Gaps(vg, p)).ToList();
            if (gaps.Count == 0) return;
            var next = gaps.FirstOrDefault(g => lv.Runs.LastOrDefault() is { } last && g.Pv == last.Pv && g.Start == last.Start + last.Count && g.Count >= extents)
                ?? gaps.Where(g => lv.Runs.Any(r => r.Pv == g.Pv)).OrderByDescending(g => g.Count >= extents).ThenByDescending(g => g.Count).FirstOrDefault()
                ?? gaps.Where(g => g.Count >= extents).GroupBy(g => g.Pv).FirstOrDefault()?.MinBy(g => g.Count)
                ?? gaps.MaxBy(g => g.Count)!;
            var taken = Math.Min(extents, next.Count);
            extents -= taken;
            if (lv.Runs.LastOrDefault() is { } end && end.Pv == next.Pv && end.Start + end.Count == next.Start) lv.Runs[^1] = end with { Count = end.Count + taken };
            else lv.Runs.Add(next with { Count = taken });
        }
    }

    /// <summary>Takes extents off the end of a volume.</summary>
    public static void Take(Lv lv, long extents)
    {
        lv.Extents -= extents;
        while (extents > 0 && lv.Runs.Count > 0)
        {
            var last = lv.Runs[^1];
            var taken = Math.Min(extents, last.Count);
            extents -= taken;
            if (taken == last.Count) lv.Runs.RemoveAt(lv.Runs.Count - 1);
            else lv.Runs[^1] = last with { Count = last.Count - taken };
        }
    }

    /// <summary>Moves what is on one physical volume to others of its group. False when they have no room.</summary>
    public bool MoveOff(Vg vg, string pv, List<string> to)
    {
        var used = PvUsed(vg, pv);
        if (to.Sum(p => PvFree(vg, p)) < used) return false;
        foreach (var lv in vg.Lvs)
            for (var i = 0; i < lv.Runs.Count; i++)
            {
                if (lv.Runs[i].Pv != pv) continue;
                var left = lv.Runs[i].Count;
                lv.Runs.RemoveAt(i);
                while (left > 0)
                {
                    var gaps = to.SelectMany(p => Gaps(vg, p)).ToList();
                    var gap = gaps.FirstOrDefault(g => g.Count >= left) ?? gaps.MaxBy(g => g.Count)!;
                    var moved = Math.Min(left, gap.Count);
                    lv.Runs.Insert(i++, gap with { Count = moved });
                    left -= moved;
                }
                i--;
            }
        return true;
    }

    // ---- what is left behind -------------------------------------------------------------------

    /// <summary>The disk and first sector of a partition or volume, as "vdb@2048".</summary>
    public string Place(string device)
    {
        if (FindPart(device) is { } part) return $"{device[..3]}@{part.Start}";
        if (FindLv(device) is var (vg, lv) && lv.Runs.Count > 0)
        {
            var before = FindPart(lv.Runs[0].Pv)?.Start ?? 0;
            return $"{lv.Runs[0].Pv[..3]}@{before + SectorsPerMiB + lv.Runs[0].Start * vg.ExtentMiB * SectorsPerMiB}";
        }
        return $"{device}@0";
    }

    /// <summary>Call before a partition or volume goes away: what it held stays on the disk.</summary>
    public void Leave(string device)
    {
        if (!Signatures.Remove(device, out var held)) return;
        var place = Place(device);
        if (Traces.Remove(place, out var older)) Overwritten.Add(older.Uuid);
        Traces[place] = held;
    }

    /// <summary>Call after a partition was made: it has what was there before, when it starts in the same place.</summary>
    public void Find(string device)
    {
        if (Traces.Remove(Place(device), out var held)) Signatures[device] = held;
    }

    /// <summary>Forgets what a device holds. With <paramref name="whole"/> everything inside it is gone too, as after mkfs.</summary>
    public void Overwrite(string device, bool whole)
    {
        if (Signatures.Remove(device, out var held)) Overwritten.Add(held.Uuid);
        var place = Place(device).Split('@');
        var from = long.Parse(place[1], System.Globalization.CultureInfo.InvariantCulture);
        var to = whole ? from + Size(device) / Sector : from + 1;
        foreach (var trace in Traces.Keys.Where(t => t.Split('@') is [var disk, var at] && disk == place[0]
            && long.Parse(at, System.Globalization.CultureInfo.InvariantCulture) is var sector && sector >= from && sector < to).ToList())
        {
            Overwritten.Add(Traces[trace].Uuid);
            Traces.Remove(trace);
        }
    }
}
