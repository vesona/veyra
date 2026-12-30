using System.Linq;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What an administrator tries by hand on the practice server, beyond what the grading needs.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaByHandTests
{
    private static SimulatedLab Server(params StepSpec[] steps)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        foreach (StepSpec step in steps)
        {
            lab.Machine.Apply(step);
        }

        return lab;
    }

    private static StepSpec Step(string op, params (string Key, string Value)[] args) => new() { Op = op, Args = args.ToDictionary(a => a.Key, a => a.Value) };

    // Types as root and returns what was printed, errors included.
    private static string AsRoot(SimulatedLab lab, params string[] lines)
    {
        SimCommands shell = new(lab.Machine) { Interactive = false };
        return string.Concat(lines.Select(l => shell.Run(l, "root")).Select(r => r.Output + r.Error));
    }

    [Fact]
    public void A_share_is_mounted_shown_and_unmounted_by_hand()
    {
        SimulatedLab lab = Server(Step("rhcsa_network_export", ("path", "/shares/forms")));
        AsRoot(lab, "mkdir /mnt/forms", "mount -o ro serverb:/shares/forms /mnt/forms", "findmnt -n -o SOURCE,OPTIONS /mnt/forms", "df -h /mnt/forms", "ls /mnt/forms")
            .Should().Contain("serverb:/shares/forms ro,").And.Contain("% /mnt/forms").And.Contain("readme").And.NotContain("does not exist");
        AsRoot(lab, "umount /mnt/forms", "findmnt /mnt/forms", "echo 'serverb:/shares/forms /mnt/forms nfs defaults 0 0' >> /etc/fstab", "mount /mnt/forms", "umount /mnt/forms").Should().BeEmpty();
        AsRoot(lab, "mount -a", "mount").Should().Contain("serverb:/shares/forms on /mnt/forms type nfs4 (rw,");
        AsRoot(lab, "echo 'serverb:/shares/none /mnt/forms nfs defaults 0 0' > /tmp/t", "umount /mnt/forms", "mount -a -T /tmp/t").Should().Contain("No such file or directory");
    }

    [Fact]
    public void The_options_of_a_mount_are_shown()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "mkfs.xfs /dev/vdb", "mkdir /mnt/a", "mount -o noatime,nosuid,nofail /dev/vdb /mnt/a", "findmnt -n -o OPTIONS /mnt/a").Should().Contain("rw,nosuid,noatime,seclabel").And.NotContain("nofail");
    }

    [Fact]
    public void A_transient_host_name_is_gone_after_a_restart()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "hostnamectl set-hostname --transient guest7", "hostname", "cat /etc/hostname").Should().Be("guest7\nservera.lab.example\n");
        AsRoot(lab, "reboot");
        AsRoot(lab, "hostname").Should().Be("servera.lab.example\n");
    }

    [Fact]
    public void An_autofs_map_may_name_the_file_system_type()
    {
        SimulatedLab lab = Server(Step("rhcsa_network_export", ("path", "/shares/forms")), Step("rhcsa_network_autofs_installed"));
        AsRoot(lab, "echo '/- /etc/auto.direct' >> /etc/auto.master", "echo '/data/forms -fstype=nfs4,ro serverb:/shares/forms' > /etc/auto.direct", "systemctl restart autofs", "ls /data/forms", "findmnt /data/forms")
            .Should().Contain("readme").And.Contain("ro,");
    }

    [Fact]
    public void An_archive_can_be_tested()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "tar -czf /root/a.tar.gz /etc/hosts", "gzip -t /root/a.tar.gz", "bzip2 -t /root/a.tar.gz").Should().Contain("bzip2: /root/a.tar.gz: not in bzip2 format").And.NotContain("invalid option");
    }

    [Fact]
    public void A_job_can_be_added_to_a_crontab_through_a_pipe()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "echo '1 1 * * * /usr/bin/one' | crontab -u student -", "(crontab -u student -l; echo '2 2 * * * /usr/bin/two') | crontab -u student -",
            "{ crontab -u student -l; echo '3 3 * * * /usr/bin/three'; } | crontab -u student -", "crontab -u student -l")
            .Should().Be("1 1 * * * /usr/bin/one\n2 2 * * * /usr/bin/two\n3 3 * * * /usr/bin/three\n");
    }

    [Fact]
    public void The_LVM_lists_show_the_columns_asked_for()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "pvcreate /dev/vdb", "vgcreate vgdocs /dev/vdb", "lvcreate -n notes -L 512M vgdocs");
        AsRoot(lab, "lvs --noheadings -o vg_name,lv_size /dev/vgdocs/notes").Trim().Should().Be("vgdocs 512.00m");
        AsRoot(lab, "vgs --noheadings -o pv_name vgdocs").Trim().Should().Be("/dev/vdb");
        AsRoot(lab, "vgs -o +pv_name").Should().Contain("#PV").And.Contain("/dev/vdb");
        AsRoot(lab, "pvs -o pv_name,pv_used", "lvs -o size_of_it").Should().Contain("512.00m").And.Contain("Unrecognised field: size_of_it");
    }

    [Fact]
    public void A_volume_goes_by_the_kernels_own_name_too()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "vgcreate vgdocs /dev/vdb", "lvcreate -n pages -L 512M vgdocs", "mkswap /dev/vgdocs/pages", "swapon /dev/vgdocs/pages");
        AsRoot(lab, "readlink -f /dev/vgdocs/pages").Should().Contain("/dev/dm-0");
        AsRoot(lab, "swapon --show=NAME --noheadings").Should().Contain("/dev/dm-0");
        AsRoot(lab, "blkid -s TYPE -o value /dev/dm-0").Should().Contain("swap");
    }

    [Fact]
    public void Partitions_are_made_with_fdisk_from_a_script_and_listed_with_their_paths()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "printf 'g\\nn\\n\\n\\n+300M\\nw\\n' | fdisk -W always /dev/vdb").Should().Contain("Created a new partition 1");
        AsRoot(lab, "lsblk -bnrpo NAME,SIZE,TYPE /dev/vdb").Should().Contain("/dev/vdb1 314572800 part");
        // With a partition in the middle, the largest free stretch is offered, and any other free sector is taken too.
        AsRoot(lab, "parted -s /dev/vdc mklabel gpt mkpart old 801MiB 1301MiB");
        AsRoot(lab, "printf 'n\\n\\n\\n+650M\\nn\\n\\n1700000\\n2048\\n+700M\\nw\\n' | fdisk /dev/vdc")
            .Should().Contain("First sector (34-10485726, default 2664448)").And.Contain("Sector 1700000 already used.").And.Contain("has been altered");
        AsRoot(lab, "lsblk -no SIZE /dev/vdc").Should().Contain("650M").And.Contain("700M");
    }

    [Fact]
    public void A_one_off_service_that_fails_says_so_until_that_is_forgotten()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "printf '#!/bin/bash\\necho no list >&2\\nexit 3\\n' > /usr/local/bin/sync-once", "chmod 755 /usr/local/bin/sync-once",
            "printf '[Service]\\nType=oneshot\\nExecStart=/usr/local/bin/sync-once\\n' > /etc/systemd/system/sync-once.service", "systemctl daemon-reload", "systemctl start sync-once")
            .Should().Contain("Job for sync-once.service failed because the control process exited with error code.");
        AsRoot(lab, "systemctl is-active sync-once", "systemctl status sync-once", "systemctl --failed").Should().Contain("failed (Result: exit-code)").And.Contain("1 loaded units listed.");
        AsRoot(lab, "systemctl reset-failed sync-once", "systemctl is-active sync-once").Should().Be("inactive\n");
    }

    [Fact]
    public void Labels_are_put_right_at_the_next_start_with_fixfiles()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "chcon -t tmp_t /etc/hosts", "fixfiles onboot").Should().Contain("System will relabel on next boot");
        AsRoot(lab, "reboot");
        AsRoot(lab, "ls -Z /etc/hosts").Should().NotContain("tmp_t");
    }

    [Fact]
    public void Find_can_write_its_list_to_a_file()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "mkdir /srv/lists", "touch /srv/lists/a /srv/lists/b", "find /srv/lists -type f -fprint /root/found.txt").Should().BeEmpty();
        AsRoot(lab, "sort /root/found.txt").Should().Be("/srv/lists/a\n/srv/lists/b\n");
    }
}
