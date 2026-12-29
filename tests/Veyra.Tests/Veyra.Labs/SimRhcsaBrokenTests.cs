using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>How a start goes wrong, and how a disk is emptied, as seen on Rocky 10.3.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaBrokenTests
{
    private static SimulatedLab Server()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        lab.Machine.Apply(new StepSpec
        {
            Op = "rhcsa_storage_volume",
            Args = new() { ["disk"] = "vdb", ["pvmib"] = "1024", ["group"] = "vg0", ["volume"] = "data", ["mib"] = "600", ["fs"] = "xfs", ["folder"] = "/data", ["file"] = "a.txt" },
        });
        return lab;
    }

    private static SimCommands.Result Run(SimulatedLab lab, string line) => new SimCommands(lab.Machine).Run("sudo " + line);

    [Fact]
    public void A_start_makes_a_missing_mount_folder_and_mount_does_not()
    {
        SimulatedLab lab = Server();
        Run(lab, "sed -i 's| /data | /srv/new/deep |' /etc/fstab");
        Run(lab, "umount /data");
        Run(lab, "mount -a").Error.Should().Contain("mount point does not exist");
        Run(lab, "systemctl reboot");
        Run(lab, "ls /srv/new/deep").Output.Should().Contain("a.txt");
    }

    [Fact]
    public void Swap_that_is_missing_does_not_stop_the_start()
    {
        SimulatedLab lab = Server();
        Run(lab, "sed -i '$ a UUID=1111-2222 none swap defaults 0 0' /etc/fstab");
        Run(lab, "systemctl reboot");
        Run(lab, "systemctl is-active sshd").Output.Trim().Should().Be("active");
    }

    [Fact]
    public void The_kernel_line_can_switch_enforcing_off_against_the_configuration()
    {
        SimulatedLab lab = Server();
        Run(lab, "grubby --update-kernel=ALL --args=enforcing=0");
        Run(lab, "systemctl reboot");
        Run(lab, "getenforce").Output.Trim().Should().Be("Permissive");
        Run(lab, "grubby --update-kernel=ALL --remove-args=enforcing=0");
        Run(lab, "systemctl reboot");
        Run(lab, "getenforce").Output.Trim().Should().Be("Enforcing");
    }

    [Fact]
    public void A_disk_is_emptied_while_its_volume_is_in_use()
    {
        SimulatedLab lab = Server();
        Run(lab, "pvmove /dev/vdb1").Error.Should().Contain("No extents available for allocation");
        Run(lab, "vgextend vg0 /dev/vdc");
        Run(lab, "vgreduce vg0 /dev/vdb1").Error.Should().Contain("still in use");
        Run(lab, "pvmove /dev/vdb1").Output.Should().Contain("Moved: 100.00%");
        Run(lab, "pvmove /dev/vdb1").Error.Should().Contain("No data to move for vg0");
        Run(lab, "vgreduce vg0 /dev/vdb1").Code.Should().Be(0);
        Run(lab, "pvremove /dev/vdb1").Code.Should().Be(0);
        Run(lab, "cat /data/a.txt").Output.Should().Contain("Keep this file");
    }
}
