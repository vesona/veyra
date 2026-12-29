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

    [Fact]
    public void Rpm_names_the_files_that_were_changed_since_the_package_came()
    {
        SimCommands shell = Root();
        shell.Run("dnf -y install httpd autofs");
        shell.Run("rpm -Va").Output.Should().BeEmpty();

        shell.Run("echo '# mine' >> /etc/auto.master; chmod 600 /etc/autofs.conf; rm -f /etc/auto.misc; sed -i 's/Listen 80/Listen 81/' /etc/httpd/conf/httpd.conf");
        shell.Run("rpm -Va").Output.Should().Be(
            "S.5....T.  c /etc/auto.master\n"
            + "missing    c /etc/auto.misc\n"
            + ".M.......  c /etc/autofs.conf\n"
            + "..5....T.  c /etc/httpd/conf/httpd.conf\n");
    }

    [Fact]
    public void Removing_a_package_takes_its_service_and_keeps_an_edited_settings_file()
    {
        SimCommands shell = Root();
        shell.Run("dnf -y install httpd");
        shell.Run("echo '# mine' >> /etc/httpd/conf/httpd.conf; systemctl enable --now httpd");
        shell.Run("dnf -y remove httpd").Output.Should().Contain("httpd.conf saved as /etc/httpd/conf/httpd.conf.rpmsave");
        shell.Run("systemctl status httpd").Code.Should().Be(4);
        shell.Run("tail -1 /etc/httpd/conf/httpd.conf.rpmsave").Output.Should().Be("# mine\n");
    }
}
