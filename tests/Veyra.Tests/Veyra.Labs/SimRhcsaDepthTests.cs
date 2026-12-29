using System.Collections.Generic;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the deeper RHCSA tasks ask of the practice server.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaDepthTests
{
    private static readonly StepSpec _share = new() { Op = "rhcsa_network_export", Args = new Dictionary<string, string> { ["path"] = "/shares/docs" } };

    private static readonly StepSpec _data = new()
    {
        Op = "rhcsa_storage_volume",
        Args = new Dictionary<string, string>
        {
            ["disk"] = "vdb", ["pvmib"] = "1024", ["group"] = "vg0", ["volume"] = "data", ["mib"] = "600", ["fs"] = "xfs", ["folder"] = "/data", ["file"] = "report.txt",
        },
    };

    private static SimCommands Shell(params StepSpec[] setup)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        foreach (StepSpec step in setup)
        {
            lab.Machine.Apply(step);
        }

        return new SimCommands(lab.Machine);
    }

    [Fact]
    public void A_share_is_mounted_shown_and_unmounted_at_the_terminal()
    {
        SimCommands shell = Shell(_share);
        shell.Run("sudo mkdir /mnt/docs");
        shell.Run("echo 'serverb:/shares/docs /mnt/docs nfs ro 0 0' | sudo tee -a /etc/fstab");
        shell.Run("sudo mount -a").Code.Should().Be(0);
        shell.Run("findmnt -no SOURCE,FSTYPE /mnt/docs").Output.Should().Contain("serverb:/shares/docs").And.Contain("nfs");
        shell.Run("sudo umount /mnt/docs").Code.Should().Be(0);
        shell.Run("findmnt /mnt/docs").Code.Should().Be(1);
    }

    [Fact]
    public void An_autofs_package_installed_by_hand_mounts_on_demand()
    {
        SimCommands shell = Shell(_share);
        shell.Run("sudo dnf install -y autofs").Code.Should().Be(0);
        shell.Run("echo '/- /etc/auto.docs' | sudo tee /etc/auto.master.d/docs.autofs");
        shell.Run("echo '/mnt/docs -ro serverb:/shares/docs' | sudo tee /etc/auto.docs");
        shell.Run("sudo systemctl enable --now autofs");
        shell.Run("ls /mnt/docs").Output.Should().Contain("readme");
    }

    [Fact]
    public void Data_moves_from_one_disk_of_a_group_to_another()
    {
        SimCommands shell = Shell(_data);
        shell.Run("sudo vgs --noheadings -o vg_free_count vg0").Output.Trim().Should().Be("105");
        shell.Run("sudo pvmove /dev/vdb1").Code.Should().NotBe(0, "the group has no other disk");
        shell.Run("sudo vgextend vg0 /dev/vdc");
        shell.Run("sudo vgreduce vg0 /dev/vdb1").Code.Should().NotBe(0, "the disk is still in use");
        shell.Run("sudo pvmove /dev/vdb1").Output.Should().Contain("Moved: 100.00%");
        shell.Run("sudo vgreduce vg0 /dev/vdb1").Code.Should().Be(0);
        shell.Run("cat /data/report.txt").Output.Should().Contain("Keep this file");
    }

    [Fact]
    public void Quiet_questions_about_a_unit_answer_with_the_exit_status_only()
    {
        SimCommands shell = Shell();
        shell.Run("systemctl is-active --quiet crond").Should().Match<SimCommands.Result>(r => r.Code == 0 && r.Output == "");
        shell.Run("systemctl is-active --quiet nosuch").Should().Match<SimCommands.Result>(r => r.Code == 4 && r.Output == "" && r.Error == "");
        shell.Run("systemctl is-active nosuch crond").Should().Match<SimCommands.Result>(r => r.Code == 0 && r.Output == "inactive\nactive\n");
        shell.Run("systemctl is-enabled nosuch").Should().Match<SimCommands.Result>(r => r.Code == 4 && r.Output == "not-found\n");
    }

    [Fact]
    public void Root_cannot_run_a_file_nobody_may_run()
    {
        SimCommands shell = Shell();
        shell.Run("echo 'echo hi' > /tmp/a");
        shell.Run("sudo /tmp/a").Code.Should().NotBe(0);
        shell.Run("chmod u+x /tmp/a");
        shell.Run("sudo /tmp/a").Output.Should().Be("hi\n");
    }

    [Fact]
    public void Sudo_does_not_look_in_usr_local_bin()
    {
        SimCommands shell = Shell();
        shell.Run("sudo cp /etc/hostname /usr/local/bin/hello");
        shell.Run("echo 'echo hi' | sudo tee /usr/local/bin/hello");
        shell.Run("sudo chmod 755 /usr/local/bin/hello");
        shell.Run("hello").Output.Should().Be("hi\n");
        shell.Run("sudo hello").Code.Should().Be(1);
        shell.Run("sudo sh -c hello").Code.Should().Be(127);
        shell.Run("sudo /usr/local/bin/hello").Output.Should().Be("hi\n");
        shell.Run("sudo su - -c hello").Output.Should().Be("hi\n", "a login sets the path afresh");
    }

    [Fact]
    public void Undoing_a_group_install_takes_the_group_off_too()
    {
        SimCommands shell = Shell();
        shell.Run("sudo dnf group install -y 'Security Tools'").Code.Should().Be(0);
        shell.Run("dnf -q group list --installed").Output.Should().Contain("Security Tools");
        shell.Run("sudo dnf history undo -y last").Code.Should().Be(0);
        shell.Run("dnf -q group list --installed").Output.Should().NotContain("Security Tools");
    }
}
