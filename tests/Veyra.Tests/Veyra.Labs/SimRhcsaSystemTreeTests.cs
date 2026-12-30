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

    [Fact]
    public void What_a_person_makes_and_what_came_with_the_system_have_other_owners_in_their_labels() =>
        Root("touch /srv/mine /etc/mine.conf; stat -c '%C %n' /srv /srv/mine /etc/mine.conf /etc/fstab /home/student").Should().Be(
            "system_u:object_r:var_t:s0 /srv\nunconfined_u:object_r:var_t:s0 /srv/mine\nunconfined_u:object_r:etc_t:s0 /etc/mine.conf\n"
            + "system_u:object_r:etc_t:s0 /etc/fstab\nunconfined_u:object_r:user_home_dir_t:s0 /home/student\n");

    [Fact]
    public void Files_of_a_filesystem_on_mnt_have_no_default_label()
    {
        Root("mkfs.xfs -q /dev/vdb; mkdir /mnt/disk; mount /dev/vdb /mnt/disk; touch /mnt/disk/file; restorecon -Rv /mnt/disk").Should().Be(
            "Relabeled /mnt/disk from system_u:object_r:unlabeled_t:s0 to system_u:object_r:mnt_t:s0\n");
        Root("restorecon -v /mnt/disk/file; echo $?").Should().Be("0\nWarning no default label for /mnt/disk/file\n");
        Root("matchpathcon /mnt/disk /mnt/disk/file /tmp/a").Should().Be("/mnt/disk\tsystem_u:object_r:mnt_t:s0\n/mnt/disk/file\t<<none>>\n/tmp/a\t<<none>>\n");
        Root("semanage fcontext -a -t httpd_sys_content_t '/mnt/disk(/.*)?'; restorecon -R /mnt/disk; ls -Z /mnt/disk").Should().Be("unconfined_u:object_r:httpd_sys_content_t:s0 file\n");
    }

    [Theory]
    [InlineData("mkfs.xfs -qf /dev/vdb; mkfs.xfs -qfL two /dev/vdb; blkid -s LABEL -o value /dev/vdb", "two\n")]
    [InlineData("mkfs.ext4 -qFLdata /dev/vdb; blkid -s LABEL -o value /dev/vdb", "data\n")]
    [InlineData("mkfs -t ext4 -n /dev/vdb > /dev/null 2>&1; mkfs.xfs -N /dev/vdb > /dev/null; blkid /dev/vdb; echo $?", "2\n")]
    [InlineData("mkfs.xfs -y /dev/vdb 2>&1 | head -1; mkfs.ext4 -y /dev/vdb 2>&1 | head -1; blkid /dev/vdb; echo $?", "mkfs.xfs: invalid option -- 'y'\nmkfs.ext4: invalid option -- 'y'\n2\n")]
    [InlineData("dnf -y -q install tree; dnf -y -q install tree; dnf -y -q remove tree", "\nInstalled:\n  tree-2.1.0-8.el10.x86_64\n\n\nRemoved:\n  tree-2.1.0-8.el10.x86_64\n\n")]
    public void Options_of_mkfs_and_dnf_are_read_as_on_the_real_server(string line, string answer) => Root("rpm --import /etc/pki/rpm-gpg/RPM-GPG-KEY-Rocky-10", line).Should().Be(answer);

    [Fact]
    public void Ps_lists_what_it_is_piped_to_and_kill_as_a_program_speaks_for_itself()
    {
        SimCommands shell = new(_lab.Machine);
        string Learner(string line) => shell.Run(line, "student") is var r ? r.Output + r.Error : "";
        Learner("ps -ef | grep crond > /tmp/x; cut -c53- /tmp/x").Should().Be("/usr/sbin/crond -n\ngrep --color=auto crond\n");
        Learner("ps | tail -n 2").Should().MatchRegex(@"\A +\d+ pts/0    00:00:00 ps\n +\d+ pts/0    00:00:00 tail\n\z");
        Learner("ps -l").Should().StartWith("F S   UID     PID    PPID  C PRI  NI ADDR SZ WCHAN  TTY          TIME CMD\n").And.Contain(" 80   0 - ").And.EndWith(" ps\n");
        Learner("echo 99999 | xargs kill; echo $?").Should().Be("123\nkill: sending signal to 99999 failed: No such process\n");
        Learner("kill 99999").Should().Be("bash: kill: (99999) - No such process\n");
        Learner("sleep 600 &");
        Learner("/usr/bin/kill %1").Should().Be("kill: cannot find process \"%1\"\n");
        Learner("jobs").Should().Contain("Running").And.Contain("sleep 600");
        Learner("sudo kill sleep; jobs").Should().NotContain("Running");
    }

    [Fact]
    public void Swap_has_a_unit_from_fstab_or_one_named_after_its_device()
    {
        Root("mkswap /dev/vdb; swapon /dev/vdb; systemctl list-units -t swap | grep -c vdb").Should().EndWith("\n1\n");
        Root("systemctl status dev-vdb.swap").Should().Contain("Loaded: loaded\n     Active: active since").And.Contain("What: /dev/vdb\n");
        Root("swapoff /dev/vdb; systemctl status dev-vdb.swap").Should().Be("Unit dev-vdb.swap could not be found.\n");
        Root("echo '/dev/vdb none swap defaults 0 0' >> /etc/fstab; echo 'UUID=1234 none swap defaults 0 0' >> /etc/fstab; systemctl daemon-reload; systemctl is-active dev-vdb.swap").Should().Be("inactive\n");
        Root("systemctl start dev-vdb.swap; swapon --show=NAME --noheadings; systemctl is-active dev-vdb.swap").Should().Be("/dev/vda3\n/dev/vdb\nactive\n");
        Root("systemctl stop dev-vdb.swap; swapon --show=NAME --noheadings").Should().Be("/dev/vda3\n");
        Root(@"systemctl start 'dev-disk-by\x2duuid-1234.swap'").Should().Be("A dependency job for dev-disk-by\\x2duuid-1234.swap failed. See 'journalctl -xe' for details.\n");
        Root("wipefs -qa /dev/vdb; systemctl start dev-vdb.swap").Should().Be("Job failed. See \"journalctl -xe\" for details.\n");
        Root("systemctl --failed").Should().Contain("● dev-vdb.swap loaded failed failed /dev/vdb");
    }

    [Theory]
    [InlineData("systemctl list-units -t socket", "  dbus.socket                     loaded active running   D-Bus System Message Bus Socket\n")]
    [InlineData("systemctl list-units --type=target", "  multi-user.target        loaded active active Multi-User System\n")]
    [InlineData("systemctl list-units --type=target", "22 loaded units listed. Pass --all to see loaded but inactive units, too.\n")]
    [InlineData("systemctl list-units -t slice", "  user.slice                  loaded active active User and Session Slice\n")]
    [InlineData("systemctl list-units -t nosuch", "Unknown unit type or load state 'nosuch'.\nUse -t help to see a list of allowed values.\n")]
    [InlineData("systemctl list-sockets", "/run/dbus/system_bus_socket                dbus.socket                     dbus-broker.service\n")]
    [InlineData("systemctl list-unit-files -t target", "ctrl-alt-del.target           alias    -\n")]
    [InlineData("systemctl status multi-user.target", "● multi-user.target - Multi-User System\n     Loaded: loaded (/usr/lib/systemd/system/multi-user.target; indirect; preset: disabled)\n     Active: active since")]
    [InlineData("systemctl status graphical.target; echo $?", "     Active: inactive (dead)\n")]
    [InlineData("systemctl is-active sockets.target dbus.socket graphical.target", "active\nactive\ninactive\n")]
    public void Systemctl_lists_the_units_that_are_no_services(string line, string answer) => Root(line).Should().Contain(answer);

    [Theory]
    [InlineData("sudo bash -c 'umask 077; runuser -u student -- bash -c umask; runuser -l student -c umask; sudo -iu student bash -c umask'", "0077\n0077\n0077\n")]
    [InlineData("sudo bash -c 'umask 077; su student -c umask; su - student -c umask'", "0022\n0022\n")]
    [InlineData("umask 0; sudo -i bash -c umask; echo 'umask 027' >> /home/student/.bashrc; su student -c umask; su - student -c umask", "0022\n0022\n0027\n")]
    public void Sudo_and_runuser_keep_the_callers_umask_and_su_starts_afresh(string line, string answer) => Root(line).Should().Be(answer);
}
