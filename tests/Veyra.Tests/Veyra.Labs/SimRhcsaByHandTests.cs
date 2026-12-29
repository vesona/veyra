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
}
