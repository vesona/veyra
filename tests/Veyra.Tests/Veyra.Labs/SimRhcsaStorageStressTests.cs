using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>
/// Differences that long random runs of storage commands found between the practice server and a real Rocky Linux 10.3
/// server. Every expected line here was read off the real one.
/// </summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaStorageStressTests
{
    private const string TwoPartitions = "parted -s /dev/vdb mklabel gpt mkpart a 1MiB 1025MiB mkpart b 1025MiB 2049MiB";
    private const string GroupOnBoth = "vgcreate -y data /dev/vdb /dev/vdc";

    private static SimulatedLab Server(params string[] lines)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        AsRoot(lab, lines);
        return lab;
    }

    // Types at the terminal as root and returns what was shown.
    private static string AsRoot(SimulatedLab lab, params string[] lines)
    {
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 200, 50, s => shown.Append(s), () => { });
        terminal.Write("sudo -i\r");
        shown.Clear();
        foreach (string line in lines)
        {
            terminal.Write(line + "\r");
        }

        return shown.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    // What one command prints, with every run of spaces made one.
    private static string Said(SimulatedLab lab, string line) =>
        Regex.Replace(string.Join('\n', AsRoot(lab, line).Split('\n').Skip(1).SkipLast(1)), " +", " ");

    // ---- files are not lost ---------------------------------------------------------------------

    [Fact]
    public void A_folder_with_another_filesystem_below_it_cannot_be_unmounted()
    {
        SimulatedLab lab = Server(TwoPartitions, "mkfs.xfs /dev/vdb1", "mkfs.xfs /dev/vdb2", "mkdir /top", "mount /dev/vdb1 /top", "mkdir /top/in", "mount /dev/vdb2 /top/in", "echo kept > /top/in/note");
        Said(lab, "umount /top").Should().Contain("umount: /top: target is busy.");
        AsRoot(lab, "umount /top/in", "umount /top", "mount /dev/vdb2 /mnt");
        Said(lab, "cat /mnt/note").Should().Contain("kept");
    }

    [Fact]
    public void Umount_with_R_takes_everything_below_it_off_and_keeps_the_files()
    {
        SimulatedLab lab = Server(TwoPartitions, "mkfs.xfs /dev/vdb1", "mkfs.xfs /dev/vdb2", "mkdir /top", "mount /dev/vdb1 /top", "mkdir /top/in", "mount /dev/vdb2 /top/in", "echo kept > /top/in/note", "umount -R /top");
        Said(lab, "df -T").Should().NotContain("/top");
        Said(lab, "mount /dev/vdb2 /mnt; cat /mnt/note").Should().Contain("kept");
    }

    [Theory]
    [InlineData("mkswap /dev/vdb1", "swapon /dev/vdb1")]
    [InlineData("mkfs.xfs /dev/vdb1", "mount /dev/vdb1 /mnt")]
    [InlineData("pvcreate /dev/vdb1", "vgcreate data /dev/vdb1")]
    public void Wipefs_leaves_a_disk_alone_while_a_partition_is_in_use(string make, string use)
    {
        SimulatedLab lab = Server(TwoPartitions, make, use);
        Said(lab, "wipefs -a /dev/vdb").Should().Contain("wipefs: error: /dev/vdb: probing initialization failed: Device or resource busy");
        Said(lab, "wipefs -a /dev/vdb1").Should().Contain("Device or resource busy");
        Said(lab, "lsblk /dev/vdb").Should().Contain("vdb1").And.Contain("vdb2");
    }

    [Fact]
    public void Removing_a_group_with_a_mounted_volume_changes_nothing()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 500M -n one data", "lvcreate -L 500M -n two data", "mkfs.xfs /dev/data/two", "mount /dev/data/two /mnt", "echo kept > /mnt/note");
        Said(lab, "vgremove -f data").Should().Contain("Logical volume data/two contains a filesystem in use.");
        Said(lab, "lvremove -y data/one data/two").Should().Contain("contains a filesystem in use.");
        Said(lab, "lvs --noheadings -o lv_name").Should().Contain("one").And.Contain("two");
        Said(lab, "cat /mnt/note").Should().Contain("kept");
    }

    [Fact]
    public void A_volume_used_as_swap_cannot_be_removed()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 500M -n swap data", "mkswap /dev/data/swap", "swapon /dev/data/swap");
        Said(lab, "lvremove -y data/swap").Should().Contain("Logical volume data/swap in use.");
        Said(lab, "swapon --show").Should().Contain("/dev/dm-0 partition 500M");
    }

    [Fact]
    public void Swap_keeps_its_size_when_its_volume_grows_until_it_is_made_again()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 500M -n swap data", "mkswap /dev/data/swap", "lvextend -L 1G data/swap", "swapon /dev/data/swap");
        Said(lab, "swapon --show").Should().Contain("/dev/dm-0 partition 500M");
        AsRoot(lab, "swapoff /dev/data/swap", "mkswap /dev/data/swap", "swapon /dev/data/swap");
        Said(lab, "swapon --show").Should().Contain("/dev/dm-0 partition 1G");
    }

    [Fact]
    public void Lvremove_takes_several_names()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 100M -n one data", "lvcreate -L 100M -n two data", "lvremove -y data/one data/two");
        Said(lab, "lvs").Should().NotContain("one").And.NotContain("two");
    }

    [Fact]
    public void A_deleted_partition_leaves_its_filesystem_for_a_new_one_in_the_same_place()
    {
        SimulatedLab lab = Server(TwoPartitions, "mkfs.xfs -L keep /dev/vdb1", "mount /dev/vdb1 /mnt", "echo kept > /mnt/note", "umount /mnt", "parted -s /dev/vdb rm 1");
        Said(lab, "blkid").Should().NotContain("keep");
        AsRoot(lab, "parted -s /dev/vdb mkpart a 1MiB 1025MiB", "mount /dev/vdb1 /mnt");
        Said(lab, "cat /mnt/note").Should().Contain("kept");
        // mkfs does end it.
        AsRoot(lab, "umount /mnt", "mkfs.xfs -f /dev/vdb1", "mount /dev/vdb1 /mnt");
        Said(lab, "ls /mnt").Should().NotContain("note");
    }

    // ---- where volumes are ----------------------------------------------------------------------

    [Fact]
    public void A_volume_is_shown_under_the_disks_it_is_on_with_one_number()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 4G -n one data", "lvcreate -l 100%FREE -n two data");
        Regex.Matches(Said(lab, "lsblk /dev/vdb"), "data-(one|two)").Select(m => m.Value).Should().Equal("data-one", "data-two");
        string second = Said(lab, "lsblk /dev/vdc");
        second.Should().NotContain("data-one").And.Contain("data-two 253:1 0 6G 0 lvm");
        Said(lab, "lsblk /dev/data/one").Should().Contain("data-one 253:0 0 4G 0 lvm");
        Said(lab, "lsblk /dev/vda4").Should().Contain("vda4 252:4").And.NotContain("vda3");
    }

    [Fact]
    public void Free_space_is_counted_on_each_disk_and_a_used_one_cannot_leave_its_group()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 1G -n one data");
        string shown = Said(lab, "pvs");
        shown.Should().Contain("/dev/vdb data lvm2 a-- <5.00g <4.00g").And.Contain("/dev/vdc data lvm2 a-- <5.00g <5.00g");
        Said(lab, "vgreduce data /dev/vdb").Should().Contain("still in use");
        Said(lab, "pvmove /dev/vdb; vgreduce data /dev/vdb").Should().Contain("Removed \"/dev/vdb\" from volume group \"data\"");
        Said(lab, "lsblk /dev/vdc").Should().Contain("data-one");
    }

    [Fact]
    public void A_larger_partition_is_only_used_after_pvresize()
    {
        SimulatedLab lab = Server("parted -s /dev/vdb mklabel gpt mkpart a 1MiB 1025MiB", "vgcreate -y data /dev/vdb1", "parted -s /dev/vdb resizepart 1 3073MiB");
        Said(lab, "vgs data").Should().Contain("1020.00m 1020.00m");
        AsRoot(lab, "pvresize /dev/vdb1");
        Said(lab, "vgs data").Should().Contain("<3.00g <3.00g");
    }

    [Fact]
    public void Renaming_keeps_a_mounted_volume_mounted()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 500M -n one data", "mkfs.xfs /dev/data/one", "mount /dev/data/one /mnt", "echo kept > /mnt/note");
        Said(lab, "lvrename data one first").Should().Contain("Renamed \"one\" to \"first\" in volume group \"data\"");
        Said(lab, "vgrename data more").Should().Contain("Volume group \"data\" successfully renamed to \"more\"");
        Said(lab, "df -T /mnt").Should().Contain("/dev/mapper/more-first xfs");
        AsRoot(lab, "umount /mnt", "mount /dev/more/first /mnt");
        Said(lab, "cat /mnt/note").Should().Contain("kept");
    }

    [Fact]
    public void The_reports_show_the_columns_that_were_asked_for()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 500M -n one data");
        Said(lab, "lvs --noheadings -o lv_name,lv_size data/one").Trim().Should().Be("one 500.00m");
        Said(lab, "vgs -o vg_name,vg_extent_size --units m --nosuffix data").Should().Contain("VG Ext").And.Contain("data 4.00");
    }

    // ---- filesystems ----------------------------------------------------------------------------

    [Fact]
    public void A_filesystem_is_not_made_over_one_in_use()
    {
        SimulatedLab lab = Server(TwoPartitions, "mkfs.ext4 /dev/vdb1", "mount /dev/vdb1 /mnt", "mkswap /dev/vdb2", "swapon /dev/vdb2");
        Said(lab, "mkfs.ext4 /dev/vdb1").Should().Contain("/dev/vdb1 is mounted; will not make a filesystem here!");
        Said(lab, "mkfs.xfs -f /dev/vdb1").Should().Contain("mkfs.xfs: /dev/vdb1 contains a mounted filesystem");
        Said(lab, "mkswap /dev/vdb1").Should().Contain("mkswap: error: /dev/vdb1 is mounted; will not make swapspace");
        Said(lab, "mkfs.xfs -f /dev/vdb2").Should().Contain("mkfs.xfs: cannot open /dev/vdb2: Device or resource busy");
    }

    [Fact]
    public void Mkfs_ext4_asks_before_it_writes_over_a_filesystem()
    {
        SimulatedLab lab = Server(TwoPartitions, "mkfs.xfs -L old /dev/vdb1");
        AsRoot(lab, "mkfs.ext4 /dev/vdb1", "n").Should().Contain("/dev/vdb1 contains a xfs file system labelled 'old'").And.Contain("Proceed anyway? (y,N)");
        Said(lab, "blkid /dev/vdb1").Should().Contain("TYPE=\"xfs\"");
        AsRoot(lab, "mkfs.ext4 /dev/vdb1", "y");
        Said(lab, "blkid /dev/vdb1").Should().Contain("BLOCK_SIZE=\"4096\" TYPE=\"ext4\"");
    }

    [Fact]
    public void Shrinking_ext4_needs_a_check_first_and_no_mount()
    {
        SimulatedLab lab = Server(TwoPartitions, "mkfs.ext4 /dev/vdb1", "mount /dev/vdb1 /mnt", "echo kept > /mnt/note");
        Said(lab, "resize2fs /dev/vdb1 600M").Should().Contain("On-line shrinking not supported");
        AsRoot(lab, "umount /mnt");
        Said(lab, "resize2fs /dev/vdb1 600M").Should().Contain("Please run 'e2fsck -f /dev/vdb1' first.");
        Said(lab, "e2fsck -f /dev/vdb1; resize2fs /dev/vdb1 600M").Should().Contain("Pass 5: Checking group summary information").And.Contain("The filesystem on /dev/vdb1 is now 153600 (4k) blocks long.");
        Said(lab, "resize2fs /dev/vdb1 2G").Should().Contain("The containing partition (or device) is only 262144 (4k) blocks.");
        Said(lab, "mount /dev/vdb1 /mnt; cat /mnt/note").Should().Contain("kept");
    }

    [Theory]
    [InlineData("mkfs.xfs", 1000, "958464 51424 907040 6%")]
    [InlineData("mkfs.xfs", 300, "241664 20304 221360 9%")]
    [InlineData("mkfs.ext4", 1000, "989032 24 921424 1%")]
    [InlineData("mkfs.ext4", 100, "90333 14 83151 1%")]
    public void Df_shows_the_space_a_real_filesystem_of_that_size_has(string make, int mib, string expected)
    {
        SimulatedLab lab = Server($"parted -s /dev/vdb mklabel gpt mkpart a 1MiB {mib + 1}MiB", $"{make} /dev/vdb1", "mount /dev/vdb1 /mnt");
        Said(lab, "df /mnt").Should().Contain(expected);
    }

    [Fact]
    public void Blkid_and_lsblk_name_what_is_there()
    {
        SimulatedLab lab = Server("parted -s /dev/vdb mklabel gpt mkpart a 1MiB 301MiB mkpart b 301MiB 501MiB mkpart c 501MiB 601MiB", "mkfs.ext4 /dev/vdb1", "mkfs.vfat /dev/vdb2", "pvcreate /dev/vdc");
        Said(lab, "blkid").Should().Contain("BLOCK_SIZE=\"1024\" TYPE=\"ext4\"").And.Contain("SEC_TYPE=\"msdos\"").And.Contain("/dev/vdb3: PARTLABEL=\"c\" PARTUUID=").And.NotContain("PTTYPE");
        Said(lab, "blkid /dev/vdb").Should().Contain("PTTYPE=\"gpt\"");
        Said(lab, "lsblk -f").Should().Contain("vfat FAT16").And.Contain("LVM2_member LVM2 001");
        Said(lab, "lsblk -no FSTYPE,SIZE /dev/vdb1").Should().Contain("ext4 300M");
    }

    [Fact]
    public void Swapoff_of_what_is_not_in_use_ends_with_code_4()
    {
        SimulatedLab lab = Server("mkswap /dev/vdc");
        Said(lab, "swapoff /dev/vdc; echo \"code $?\"").Should().Contain("swapoff: /dev/vdc: swapoff failed: Invalid argument").And.Contain("code 4");
    }

    // ---- mounting -------------------------------------------------------------------------------

    [Fact]
    public void A_mount_unit_mounts_its_folder_and_does_so_again_after_a_restart()
    {
        SimulatedLab lab = Server("mkfs.xfs /dev/vdb",
            "printf '[Mount]\\nWhat=/dev/vdb\\nWhere=/srv/files\\nType=xfs\\n[Install]\\nWantedBy=multi-user.target\\n' > /etc/systemd/system/srv-files.mount", "systemctl daemon-reload", "systemctl enable --now srv-files.mount", "echo kept > /srv/files/note");
        Said(lab, "df -T /srv/files").Should().Contain("/dev/vdb xfs");
        AsRoot(lab, "reboot");
        Said(lab, "cat /srv/files/note; df -T /srv/files").Should().Contain("kept").And.Contain("/dev/vdb xfs");
        AsRoot(lab, "umount /srv/files");
        Said(lab, "systemctl is-active srv-files.mount").Should().Contain("inactive");
    }

    [Fact]
    public void A_mount_unit_with_the_wrong_name_is_refused()
    {
        SimulatedLab lab = Server("mkfs.xfs /dev/vdb", "printf '[Mount]\\nWhat=/dev/vdb\\nWhere=/srv/files\\n' > /etc/systemd/system/files.mount", "systemctl daemon-reload");
        Said(lab, "systemctl start files.mount").Should().Contain("Failed to start files.mount: Unit files.mount has a bad unit file setting.");
    }

    [Fact]
    public void A_filesystem_mounted_in_two_places_shows_the_same_files()
    {
        SimulatedLab lab = Server("mkfs.xfs /dev/vdb", "mkdir /one /two", "mount /dev/vdb /one", "echo kept > /one/note", "mount /dev/vdb /two");
        Said(lab, "cat /two/note").Should().Contain("kept");
        AsRoot(lab, "echo new > /two/more", "umount /two");
        Said(lab, "cat /one/more /one/note").Should().Contain("new").And.Contain("kept");
    }

    [Fact]
    public void Mount_reminds_of_daemon_reload_after_fstab_was_changed()
    {
        SimulatedLab lab = Server("mkfs.xfs /dev/vdb", "echo '/dev/vdb /mnt xfs defaults 0 0' >> /etc/fstab");
        Said(lab, "mount /mnt").Should().Contain("mount: (hint) your fstab has been modified, but systemd still uses");
        Said(lab, "umount /mnt; systemctl daemon-reload; mount /mnt").Should().NotContain("(hint)");
    }

    [Fact]
    public void Mounting_says_what_is_on_the_device_when_it_is_no_filesystem()
    {
        SimulatedLab lab = Server("mkswap /dev/vdb", "pvcreate /dev/vdc");
        Said(lab, "mount /dev/vdb /mnt").Should().Contain("mount: /mnt: unknown filesystem type 'swap'.");
        Said(lab, "mount /dev/vdc /mnt").Should().Contain("mount: /mnt: unknown filesystem type 'LVM2_member'.");
    }

    // ---- fdisk and parted -----------------------------------------------------------------------

    [Fact]
    public void Fdisk_offers_free_numbers_and_free_sectors()
    {
        SimulatedLab lab = Server("printf 'g\\nn\\n\\n\\n+500M\\nw\\n' | fdisk /dev/vdb");
        AsRoot(lab, "fdisk /dev/vdb", "n", "").Should().Contain("Partition number (2-128, default 2)").And.Contain("First sector (1026048-10485726, default 1026048)");
    }

    [Fact]
    public void Parted_grows_a_partition_and_refuses_one_that_overlaps()
    {
        SimulatedLab lab = Server(TwoPartitions);
        Said(lab, "parted -s /dev/vdb mkpart c 1500MiB 2500MiB").Should().Contain("Error: You requested a partition from 1573MB to 2621MB").And.Contain("The closest location we can manage is 2149MB to 2621MB");
        AsRoot(lab, "parted -s /dev/vdb resizepart 2 3073MiB");
        Said(lab, "lsblk /dev/vdb2").Should().Contain("vdb2 252:18 0 2G 0 part");
    }

    [Fact]
    public void A_volume_is_the_same_device_by_each_of_its_names()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 200M -n one data", "lvcreate -L 200M -n two data", "mkswap /dev/data/two", "swapon /dev/data/two");
        Said(lab, "swapon --show").Should().Contain("/dev/dm-1");
        Said(lab, "readlink -f /dev/data/two /dev/mapper/data-two").Should().Contain("/dev/dm-1\n/dev/dm-1");
        Said(lab, "cat /proc/partitions").Should().Contain("253 1 204800 dm-1");
        Said(lab, "swapoff /dev/dm-1; swapon --show").Should().NotContain("dm-1 partition");
        Said(lab, "lvremove -y data/one; ls /dev/mapper; readlink -f /dev/data/two").Should().NotContain("data-one").And.Contain("/dev/dm-0");
    }

    [Theory]
    [InlineData("gpt", "10483711s")]
    [InlineData("msdos", "10485759s")]
    public void A_partition_to_the_end_of_the_disk_ends_where_its_table_allows(string table, string end)
    {
        SimulatedLab lab = Server($"parted -s /dev/vdb mklabel {table}", "parted -s /dev/vdb mkpart primary 1MiB 100%");
        Said(lab, "parted -s /dev/vdb unit s print").Should().Contain(end);
    }

    [Fact]
    public void Parted_lists_every_disk_and_only_a_script_fails_on_an_empty_one()
    {
        SimulatedLab lab = Server();
        Said(lab, "parted -l").Should().Contain("Disk /dev/vda: 21.5GB").And.Contain("Error: /dev/vdc: unrecognised disk label");
        Said(lab, "parted /dev/vdb print > /dev/null; echo code $?").Should().Contain("code 0");
        Said(lab, "parted -s /dev/vdb print > /dev/null; echo code $?").Should().Contain("code 1");
    }

    [Fact]
    public void A_server_saved_before_volumes_had_places_still_loads()
    {
        SimulatedLab lab = Server(GroupOnBoth, "lvcreate -L 1G -n one data");
        // The older save has no "run" lines.
        AsRoot(lab, "sed -i '/^run/d' /var/lib/veyralab/disks");
        Said(lab, "pvs /dev/vdb").Should().Contain("<5.00g <4.00g");
        Said(lab, "lsblk /dev/vdb").Should().Contain("data-one");
    }
}
