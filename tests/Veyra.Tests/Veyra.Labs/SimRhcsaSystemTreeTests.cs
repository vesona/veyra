using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;
using Result = Veyra.Labs.Simulated.SimCommands.Result;

namespace Veyra.Tests.Labs;

/// <summary>The practice server's own programs, the links of its folder tree and its mount units, as seen on Rocky Linux 10.3.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaSystemTreeTests
{
    private readonly SimulatedLab _lab = new();

    public SimRhcsaSystemTreeTests() => _lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });

    private string Root(params string[] lines)
    {
        SimCommands shell = new(_lab.Machine);
        Result last = new("");
        foreach (string line in lines)
        {
            last = shell.Run(line, "root");
        }

        return last.Output + last.Error;
    }

    [Theory]
    [InlineData("[ -x /bin/bash ] && [ -x /usr/bin/ls ] && [ ! -e /bin/nothing ] && echo yes", "yes\n")]
    [InlineData("ls -l /bin/sh /usr/bin/bash | cut -d' ' -f1,3,4", "lrwxrwxrwx. root root\n-rwxr-xr-x. root root\n")]
    [InlineData("ls -d /bin /sbin /lib /lib64", "/bin  /lib  /lib64  /sbin\n")]
    [InlineData("stat -c %s /bin/ls", "141232\n")]
    [InlineData("find /bin/ -name ls; find /bin -name ls", "/bin/ls\n")]
    [InlineData("cp /usr/bin/id /tmp/mine; /tmp/mine -un", "root\n")]
    [InlineData("yes no | head -2", "no\nno\n")]
    [InlineData("type -a echo; type -t if cd; type -P ls", "echo is a shell builtin\necho is /usr/bin/echo\nkeyword\nbuiltin\n/usr/bin/ls\n")]
    public void Programs_are_files_that_ls_and_find_and_test_see(string line, string answer) => Root(line).Should().Be(answer);

    [Fact]
    public void A_script_may_test_for_a_program_by_its_older_path() =>
        Root("printf '#!/bin/bash\\nif [ -x /bin/bash ] && [ -s /sbin/lvm ]; then echo there; fi\\n' > /root/a.sh; bash /root/a.sh").Should().Be("there\n");

    [Fact]
    public void A_program_named_in_full_keeps_its_own_command_line() =>
        Root("/usr/bin/sleep 300 &", "ps -ef").Should().Contain(" /usr/bin/sleep 300\n").And.NotContain("bash /usr/bin/sleep");

    [Fact]
    public void Removing_a_package_takes_its_programs_away() =>
        Root("rpm -e --nodeps lsof 2> /dev/null; dnf remove -y -q bzip2; ls /usr/bin/bzip2").Should().Contain("cannot access '/usr/bin/bzip2'");

    [Theory]
    [InlineData("pwd", "/tmp/e\n")]
    [InlineData("pwd -P", "/etc\n")]
    [InlineData("cd ..; pwd", "/tmp\n")]
    [InlineData("cd ssh; pwd; cd -", "/tmp/e/ssh\n/tmp/e\n")]
    [InlineData("cd -P /tmp/e; pwd", "/etc\n")]
    public void The_folder_keeps_the_name_it_was_entered_by(string line, string answer) => Root("ln -s /etc /tmp/e", "cd /tmp/e", line).Should().Be(answer);

    [Fact]
    public void A_line_in_fstab_is_a_unit_after_daemon_reload()
    {
        Root("mkfs.xfs -q /dev/vdb; echo '/dev/vdb /srv/one-two xfs defaults 0 0' >> /etc/fstab");
        const string Unit = @"'srv-one\x2dtwo.mount'";
        Root($"systemctl start {Unit}").Should().Contain("not found.");
        Root($"systemctl daemon-reload; systemctl start {Unit}; findmnt -no SOURCE /srv/one-two").Should().Be("/dev/vdb\n");
        Root($"systemctl status {Unit}").Should().Contain("Loaded: loaded (/etc/fstab; generated)\n     Active: active (mounted) since").And.Contain("Mounted srv-one\\x2dtwo.mount - /srv/one-two.");
        Root("umount /srv/one-two", $"systemctl is-active {Unit}").Should().Be("inactive\n");
        Root($"systemctl enable {Unit}").Should().Be("Failed to enable unit: Unit /run/systemd/generator/srv-one\\x2dtwo.mount is transient or generated\n");
        Root("systemctl reboot; sleep 1");
        Root($"systemctl is-active {Unit}; systemctl is-enabled {Unit}").Should().Be("active\ngenerated\n");
    }

    [Fact]
    public void A_folder_mounted_by_hand_is_a_unit_while_it_is_mounted()
    {
        Root("mkfs.xfs -q /dev/vdb; mkdir /mnt/hand; mount /dev/vdb /mnt/hand");
        Root("systemctl status mnt-hand.mount").Should().Contain("Loaded: loaded (/proc/self/mountinfo)");
        Root("systemctl list-units -t mount").Should().Contain("mnt-hand.mount").And.Contain("-.mount ").And.Contain("Root Mount");
        Root("umount /mnt/hand; systemctl status mnt-hand.mount").Should().Be("Unit mnt-hand.mount could not be found.\n");
    }

    [Fact]
    public void A_mount_that_fails_is_told_apart_from_one_whose_disk_is_missing()
    {
        Root("mkfs.xfs -q /dev/vdb; echo '/dev/vdb /srv/wrong ext4 nofail 0 0' >> /etc/fstab; echo 'LABEL=none /srv/lost xfs nofail 0 0' >> /etc/fstab; systemctl daemon-reload");
        Root("systemctl start srv-wrong.mount").Should().Be("Job failed. See \"journalctl -xe\" for details.\n");
        Root("systemctl start srv-lost.mount").Should().Be("A dependency job for srv-lost.mount failed. See 'journalctl -xe' for details.\n");
        Root("systemctl --failed").Should().Contain("● srv-wrong.mount loaded failed failed /srv/wrong").And.NotContain("srv-lost");
        Root("systemctl status srv-lost.mount").Should().Contain("Active: inactive (dead)").And.Contain("Dependency failed for srv-lost.mount - /srv/lost.");
    }
}
