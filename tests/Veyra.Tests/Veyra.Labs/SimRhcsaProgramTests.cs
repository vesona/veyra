using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Which package a program of the practice server comes from, and which folder it is in.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaProgramTests
{
    private static SimCommands Root()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        shell.Run("unalias -a");
        return shell;
    }

    // The packages and folders are the ones of the Rocky Linux 10 repositories.
    [Theory]
    [InlineData("ls", "/usr/bin/ls", "coreutils-single")]
    [InlineData("systemctl", "/usr/bin/systemctl", "systemd")]
    [InlineData("lvdisplay", "/usr/sbin/lvdisplay", "lvm2")]
    [InlineData("partprobe", "/usr/sbin/partprobe", "parted")]
    [InlineData("tune2fs", "/usr/sbin/tune2fs", "e2fsprogs")]
    [InlineData("mkfs.vfat", "/usr/sbin/mkfs.vfat", "dosfstools")]
    [InlineData("grubby", "/usr/sbin/grubby", "grubby")]
    [InlineData("udevadm", "/usr/sbin/udevadm", "systemd-udev")]
    public void Which_and_rpm_agree_on_where_a_program_comes_from(string name, string path, string package)
    {
        SimCommands shell = Root();
        shell.Run($"which {name}").Output.Should().Be(path + "\n");
        shell.Run($"rpm -qf {path}").Output.Should().StartWith(package + "-");
        shell.Run($"dnf provides {path}").Output.Should().Contain(package + "-");
    }

    [Fact]
    public void Which_finds_no_builtin_and_no_program_that_is_not_installed()
    {
        SimCommands shell = Root();
        shell.Run("which export").Code.Should().Be(1);
        shell.Run("which tree").Code.Should().Be(1);
        shell.Run("tree /etc/dnf").Error.Should().Be("bash: tree: command not found\n");

        shell.Run("dnf -y install tree");
        shell.Run("which tree").Output.Should().Be("/usr/bin/tree\n");
        shell.Run("tree /etc/dnf").Code.Should().Be(0);
    }
}
