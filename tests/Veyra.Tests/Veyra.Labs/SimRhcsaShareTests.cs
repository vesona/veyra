using System.Collections.Generic;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Folders that serverb shares, mounted by hand, from /etc/fstab and by autofs.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaShareTests
{
    private const string Share = "serverb:/shares/docs";

    // A root shell on a practice server, with one share waiting on serverb.
    private static SimCommands Root()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        lab.Machine.Apply(new StepSpec { Op = "rhcsa_network_export", Args = new Dictionary<string, string> { ["path"] = "/shares/docs" } });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        return shell;
    }

    // Runs lines that all have to work, and returns what the last one printed.
    private static string Works(SimCommands shell, params string[] lines)
    {
        string shown = "";
        foreach (string line in lines)
        {
            SimCommands.Result result = shell.Run(line);
            result.Error.Should().BeEmpty(line);
            result.Code.Should().Be(0, line);
            shown = result.Output;
        }

        return shown;
    }

    [Fact]
    public void A_start_makes_the_missing_folder_of_a_share_and_mount_does_not()
    {
        SimCommands shell = Root();
        Works(shell, $"echo '{Share} /srv/docs nfs defaults 0 0' >> /etc/fstab");
        shell.Run("mount -a").Error.Should().Contain("mount point");
        shell.Run("reboot");
        shell.Run("cat /srv/docs/readme").Output.Should().EndWith("shared-files\n");
    }

    [Theory]
    [InlineData("/srv/docs", "srv-docs.mount", "Type=nfs\\n")]
    [InlineData("/srv/my-docs", "srv-my\\x2ddocs.mount", "")]
    public void A_mount_unit_for_a_share_mounts_it_at_once_and_after_a_restart(string folder, string unit, string type)
    {
        SimCommands shell = Root();
        string file = $"'/etc/systemd/system/{unit}'";
        Works(shell, $"printf '[Mount]\\nWhat={Share}\\nWhere={folder}\\n{type}Options=ro\\n[Install]\\nWantedBy=multi-user.target\\n' > {file}", "systemctl daemon-reload");
        shell.Run($"systemctl enable --now '{unit}'").Code.Should().Be(0);
        Works(shell, $"cat {folder}/readme").Should().Be("shared-files\n");
        Works(shell, $"systemctl status '{unit}'").Should().Contain("active (mounted)");
        shell.Run("reboot");
        shell.Run($"findmnt -n -o OPTIONS {folder}").Output.Should().Contain("ro,");
        shell.Run("sudo -i");
        Works(shell, $"systemctl stop '{unit}'", $"ls {folder}").Should().BeEmpty();
        Works(shell, $"systemctl start '{unit}'", $"umount {folder}");
        shell.Run($"systemctl is-active '{unit}'").Output.Should().EndWith("inactive\n");
    }

    [Fact]
    public void A_share_mounted_by_hand_shows_everywhere_until_it_is_unmounted()
    {
        SimCommands shell = Root();
        Works(shell, "mkdir /srv/docs", $"mount {Share} /srv/docs", "cat /srv/docs/readme").Should().Be("shared-files\n");
        Works(shell, "mount").Should().Contain($"{Share} on /srv/docs type nfs4 (rw,");
        Works(shell, "findmnt /srv/docs").Should().Contain(Share);
        Works(shell, "findmnt -t nfs4 -n -o TARGET").Should().Be("/srv/docs\n");
        Works(shell, "df -h /srv/docs").Should().Contain(Share);
        Works(shell, "df -t nfs4").Should().Contain(Share).And.NotContain("/dev/vda4");

        shell.Run($"mount -t nfs {Share} /srv/docs").Error.Should().Be("mount.nfs: /srv/docs is busy or already mounted\n");
        shell.Run("cd /srv/docs; umount /srv/docs").Error.Should().Be("umount.nfs4: /srv/docs: device is busy\n");
        Works(shell, "cd /", $"umount {Share}", "ls /srv/docs").Should().BeEmpty();
        shell.Run("findmnt /srv/docs").Code.Should().Be(1);
        shell.Run("df -t nfs4").Error.Should().Be("df: no file systems processed\n");
    }

    [Fact]
    public void Mount_a_takes_the_shares_and_the_disks_of_fstab_and_can_be_repeated()
    {
        SimCommands shell = Root();
        Works(shell, "mkdir /srv/docs /data", "mkfs.xfs /dev/vdb");
        Works(shell, $"echo '{Share} /srv/docs nfs defaults 0 0' >> /etc/fstab", "echo '/dev/vdb /data xfs defaults 0 0' >> /etc/fstab");
        Works(shell, "mount -a", "mount -a", "findmnt -n -o TARGET").Should().Be("/\n/boot/efi\n/dev/shm\n/data\n/srv/docs\n");
        Works(shell, "umount /srv/docs /data", "mount /srv/docs", "findmnt -n -o TARGET").Should().Be("/\n/boot/efi\n/dev/shm\n/srv/docs\n");
    }

    [Fact]
    public void A_share_that_fails_does_not_stop_the_disks_after_it()
    {
        SimCommands shell = Root();
        Works(shell, "mkdir /srv/docs /data", "mkfs.xfs /dev/vdb");
        Works(shell, "echo 'serverb:/shares/none /srv/docs nfs defaults 0 0' >> /etc/fstab", "echo '/dev/vdb /data xfs defaults 0 0' >> /etc/fstab");
        SimCommands.Result result = shell.Run("mount -a");
        // 64: one line failed and another worked.
        result.Code.Should().Be(64);
        result.Error.Should().Be("mount.nfs: mounting serverb:/shares/none failed, reason given by server: No such file or directory\n");
        Works(shell, "findmnt -n -o SOURCE /data").Should().Be("/dev/vdb\n");
    }

    [Fact]
    public void Only_root_mounts_and_unmounts_a_share()
    {
        SimCommands shell = Root();
        Works(shell, "mkdir /srv/docs", $"mount {Share} /srv/docs");
        shell.Run("su - student");
        shell.Run($"mount {Share} /srv/docs").Error.Should().Be("mount: /srv/docs: must be superuser to use mount.\n");
        shell.Run("umount /srv/docs").Error.Should().Be("umount: /srv/docs: must be superuser to unmount.\n");
    }

    [Fact]
    public void An_autofs_share_shows_in_the_lists_once_a_command_names_its_folder()
    {
        SimCommands shell = Root();
        Works(shell, "dnf -q -y install autofs", "echo '/remote /etc/auto.remote' > /etc/auto.master.d/remote.autofs", $"echo 'docs -rw {Share}' > /etc/auto.remote");
        shell.Run("systemctl enable --now autofs").Code.Should().Be(0);
        shell.Run("findmnt -t nfs4").Code.Should().Be(1);
        Works(shell, "df /remote/docs").Should().Contain(Share);
        Works(shell, "findmnt -t nfs4 -n -o TARGET").Should().Be("/remote/docs\n");
    }
}
