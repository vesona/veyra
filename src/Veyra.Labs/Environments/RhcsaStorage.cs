namespace Veyra.Labs.Environments;

/// <summary>
/// Storage tasks on a real Rocky machine with two spare disks, /dev/vdb and /dev/vdc. A check runs after a restart.
/// </summary>
public static partial class RhcsaCatalog
{
    private static string? StorageScript(string op, IReadOnlyDictionary<string, string> a) => op switch
    {
        "rhcsa_storage_volume" => Script(
            $"wipefs -a /dev/{a["disk"]}",
            $"parted -s /dev/{a["disk"]} mklabel gpt mkpart lvm 1MiB {int.Parse(a["pvmib"]) + 1}MiB set 1 lvm on",
            "udevadm settle",
            $"vgcreate -y {a["group"]} /dev/{a["disk"]}1",
            $"lvcreate -y -W y -n {a["volume"]} -L {a["mib"]}M {a["group"]}",
            $"mkfs.{a["fs"]} /dev/{a["group"]}/{a["volume"]}",
            $"mkdir -p {a["folder"]}",
            $"echo '/dev/mapper/{a["group"]}-{a["volume"]} {a["folder"]} {a["fs"]} defaults 0 0' >> /etc/fstab",
            "systemctl daemon-reload",
            $"mount {a["folder"]}",
            $"echo 'Keep this file. It was here before you started.' > {a["folder"]}/{a["file"]}"),
        "rhcsa_storage_bad_fstab" => Script(
            $"cp /etc/fstab {FstabBefore}",
            $"mkdir -p {a["folder"]}",
            $"echo 'UUID={a["uuid"]} {a["folder"]} xfs defaults 0 0' >> /etc/fstab"),
        _ => null,
    };

    /// <summary>The list of file systems as it was before a task put a bad line in it.</summary>
    internal const string FstabBefore = "/var/lib/veyra-fstab";

    private static string? StorageCheck(string type, IReadOnlyDictionary<string, string> a)
    {
        if (!type.StartsWith("rhcsa_storage_", StringComparison.Ordinal)) return null;
        string Between(string bytes) => $"b=$({bytes}); [ -n \"$b\" ] && [ \"$b\" -ge $(({a["min"]} * 1048576)) ] && [ \"$b\" -le $(({a["max"]} * 1048576)) ]";
        var volume = a.ContainsKey("group") && a.ContainsKey("volume") ? $"{a["group"]}/{a["volume"]}" : "";
        var line = a.ContainsKey("folder") ? $"findmnt --fstab -no SOURCE {a["folder"]}" : "";
        return type switch
        {
            "rhcsa_storage_gpt" => $"[ \"$(lsblk -dno PTTYPE /dev/{a["disk"]})\" = gpt ]",
            // "filesystem" takes only the type Linux filesystem, "linux" also the one parted gives a FAT partition.
            "rhcsa_storage_partition" =>
                $"lsblk -bnro SIZE,PARTTYPE,TYPE /dev/{a["disk"]} | {{ while read -r size kind what; do [ \"$what\" = part ] || continue; "
                + $"case {a["type"]}:$kind in linux:ebd0a0a2-*|linux:0xb|linux:0xc|swap:0657fd6d-*|swap:0x82|lvm:e6d6d379-*|lvm:0x8e|linux:0fc63daf-*|linux:0x83|filesystem:0fc63daf-*|filesystem:0x83) ;; *) continue;; esac; "
                + $"[ $size -ge $(({a["min"]} * 1048576)) ] && [ $size -le $(({a["max"]} * 1048576)) ] && exit 0; done; exit 1; }}",
            "rhcsa_storage_partition_count" => $"[ \"$(lsblk -nro TYPE /dev/{a["disk"]} | grep -c part)\" = {a["count"]} ]",
            // The extent size and the disk are each graded only where a task names them.
            "rhcsa_storage_vg" => OnDisk(a)
                // "whole": all of the disk but what the table and the last extent take.
                + (a.GetValueOrDefault("whole") == "yes" ? $"[ $(vgs --noheadings --nosuffix --units b -o vg_size {a["group"]} | tr -d \" \") -ge $(( $(lsblk -bdno SIZE /dev/{a["disk"]}) - 67108864 )) ] && " : "") + (a.TryGetValue("extent", out var extent)
                ? $"[ \"$(vgs --noheadings --nosuffix --units m -o vg_extent_size {a["group"]} | tr -d \" \")\" = {extent}.00 ]" : $"vgs {a["group"]} >/dev/null"),
            "rhcsa_storage_lv" => OnDisk(a) + Between($"lvs --noheadings --nosuffix --units b -o lv_size {volume} | tr -d \" \""),
            "rhcsa_storage_lv_extents" =>
                $"[ $(( $(lvs --noheadings --nosuffix --units b -o lv_size {volume} | tr -d \" \") / $(vgs --noheadings --nosuffix --units b -o vg_extent_size {a["group"]} | tr -d \" \") )) -eq {a["extents"]} ]",
            "rhcsa_storage_mounted" =>
                $"[ \"$(findmnt -no FSTYPE {a["folder"]} | tail -n1)\" = {a["fs"]} ]"
                + (a.TryGetValue("device", out var device) ? $" && [ \"$(readlink -f $(findmnt -no SOURCE {a["folder"]} | tail -n1))\" = \"$(readlink -f /dev/{device})\" ]" : "")
                + (a.TryGetValue("on", out var disk) ? $" && findmnt -no SOURCE {a["folder"]} | grep -q ^/dev/{disk}" : "")
                + $" && {line} >/dev/null"
                // The number of a volume, as in /dev/dm-1, can be another one after the next start.
                + $" && ! {line} | grep -q ^/dev/dm-"
                + (a.TryGetValue("by", out var by) ? $" && {line} | grep -qE \"^({by.ToUpperInvariant()}=|/dev/disk/by-{by}/)\"" : "")
                + (a.TryGetValue("label", out var label) ? $" && [ \"$(lsblk -no LABEL $(findmnt -no SOURCE {a["folder"]}))\" = {label} ]" : ""),
            "rhcsa_storage_fs_size" => $"[ \"$(df -BM --output=size {a["folder"]} | tail -1 | tr -dc 0-9)\" -ge {int.Parse(a["min"]) * 85 / 100} ]"
                // A file system keeps some of its device for itself: up to 100 MiB and 2 in 100 may be missing.
                + $" && [ $(( $(df -B1 --output=size {a["folder"]} | tail -1) * 100 / 98 + 104857600 )) -ge $(lsblk -bdno SIZE $(findmnt -no SOURCE {a["folder"]} | tail -n1)) ]"
                + (a.TryGetValue("max", out var most) ? $" && [ \"$(df -BM --output=size {a["folder"]} | tail -1 | tr -dc 0-9)\" -le {most} ]" : ""),
            "rhcsa_storage_file" => $"grep -q \"^Keep this file\" {a["folder"]}/{a["file"]}",
            // lsblk names every device under the swap area, so a logical volume counts for the disk it lies on.
            "rhcsa_storage_swap" => Between("t=0; for n in $(swapon --show=NAME --noheadings); do lsblk -nslo NAME $n 2>/dev/null | grep -q ^vda && continue; "
                + (a.TryGetValue("path", out var swapFile) ? $"[ $n = {swapFile} ] || continue; " : "")
                + (a.GetValueOrDefault("part") == "yes" ? "[ \"$(lsblk -dno TYPE $n)\" = part ] || continue; " : "")
                + (a.TryGetValue("on", out var holder) ? $"lsblk -nslo NAME $n 2>/dev/null | grep -q ^{holder} || continue; " : "")
                + "t=$((t + $(swapon --show=NAME,SIZE --noheadings --bytes | awk -v n=$n \"\\$1 == n { print \\$2 }\"))); done; echo $t"),
            // The new swap of these tasks lies on a spare disk, so any other swap is the one that was there before.
            "rhcsa_storage_swap_kept" => "( for n in $(swapon --show=NAME --noheadings); do lsblk -nslo NAME $n 2>/dev/null | grep -qE \"^vd[bc]\" || exit 0; done; exit 1 )",
            // Things a task asked to remove: each must still be gone after the restart.
            "rhcsa_storage_no_mount" => $"! findmnt -n {a["folder"]} >/dev/null && ! findmnt --fstab -n {a["folder"]} >/dev/null",
            "rhcsa_storage_no_vg" => $"! vgs {a["group"]} >/dev/null 2>&1",
            // Deleting the partition alone hides its physical volume: the label stays 1 MiB into the disk and comes back with the next partition there.
            "rhcsa_storage_no_pv" => $"! pvs --noheadings -o pv_name 2>/dev/null | grep -q /dev/{a["disk"]} && ! blkid -p -O 1048576 /dev/{a["disk"]} | grep -q LVM2",
            "rhcsa_storage_no_partition" => $"! lsblk -nro TYPE /dev/{a["disk"]} | grep -q part",
            // Not even an empty partition table or a filesystem on the disk itself.
            "rhcsa_storage_disk_untouched" => $"test -b /dev/{a["disk"]} && test -z \"$(lsblk -nro PTTYPE,FSTYPE /dev/{a["disk"]} | tr -d \"[:space:]\")\"",
            // Every other line that was there, without having been made optional.
            "rhcsa_storage_fstab_kept" => "awk \"\\$1 ~ /^#/ || NF < 3 || \\$2 == \\\"" + a["folder"] + "\\\" {next} {k = \\$2 ~ /^\\// ? \\$2 : \\$1} "
                + $"FNR == NR {{had[k]=\\$4; next}} {{has[k]=\\$4}} END {{for (k in had) if (!(k in has) || has[k] ~ /nofail|noauto/ && had[k] !~ /nofail|noauto/) exit 1}}\" {FstabBefore} /etc/fstab",
            // A line with nofail, noauto or x-systemd.automount cannot stop a start, so its disk may be missing. findmnt reads only real files, not a pipe.
            "rhcsa_storage_boots" => "f=$(mktemp); awk \"\\$4 !~ /(^|,)(nofail|noauto|x-systemd.automount)(,|\\$)/\" /etc/fstab > $f; "
                + "findmnt --verify --tab-file $f >/dev/null 2>&1; r=$?; rm -f $f; [ $r = 0 ] && ! systemctl is-active --quiet emergency.target",
            _ => null,
        };
    }

    // When the task says which disk a volume group is to use.
    private static string OnDisk(IReadOnlyDictionary<string, string> a) =>
        a.TryGetValue("disk", out var disk) ? $"[ \"$(vgs --noheadings -o pv_name {a["group"]} | grep -vc /dev/{disk})\" = 0 ] && " : "";

    // One line for each step, stopping at the first that fails.
    private static string Script(params string[] lines) => "set -e\n" + string.Join('\n', lines) + "\n";
}
