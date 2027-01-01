using System.Text;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>The shells of init=/bin/bash and rd.break have the server's usual commands, as tried on a real Rocky Linux 10.3.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaRecoveryTests
{
    private const string Password = "Copper-Lantern-27";

    private static SimMachine Locked()
    {
        SimMachine machine = new SimulatedLab().Machine;
        machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        machine.Apply(new StepSpec { Op = "rhcsa_systems_lock_root" });
        return machine;
    }

    private static SimCommands At(params string[] lines)
    {
        SimCommands shell = new(Locked());
        foreach (string line in lines)
        {
            shell.Run(line);
        }

        return shell;
    }

    private static SimCommands AtInit() => At("reboot", "e", "init=/bin/bash", "boot");

    private static string Said(SimCommands.Result result) => result.Output + result.Error;

    [Fact]
    public void The_usual_commands_work_and_nothing_can_be_written_at_first()
    {
        SimCommands shell = AtInit();
        Assert.Equal("hello\n", Said(shell.Run("echo hello")));
        Assert.Equal("/\n", Said(shell.Run("pwd")));
        Assert.Contains("root:x:0:0", Said(shell.Run("cat /etc/passwd | grep root")));
        Assert.Contains("sudoers.d", Said(shell.Run("ls /etc")));
        Assert.Contains("Read-only file system", Said(shell.Run("echo a > /etc/new")));
        Assert.Contains("Read-only file system", Said(shell.Run("touch /.autorelabel")));
        Assert.Contains("(ro,", Said(shell.Run("mount")));
        shell.Run("mount -o remount,rw /");
        Assert.Contains("(rw,", Said(shell.Run("mount | grep ' / '")));
        Assert.Equal("a\n", Said(shell.Run("echo a > /etc/new; cat /etc/new")));
        shell.Run("cd /etc");
        Assert.Equal("/etc\n", Said(shell.Run("pwd")));
    }

    [Theory]
    [InlineData("visudo -c", "visudo: command not found")]
    [InlineData("getenforce", "getenforce: command not found")]
    [InlineData("reboot", "reboot: command not found")]
    [InlineData("/usr/sbin/visudo -c", "/etc/sudoers: parsed OK")]
    [InlineData("/usr/sbin/getenforce", "Disabled")]
    [InlineData("systemctl status sshd", "System has not been booted with systemd")]
    [InlineData("systemctl get-default", "multi-user.target")]
    [InlineData("echo $PATH; umask", "/usr/local/bin:/usr/bin\n0000")]
    public void The_shell_of_init_has_no_sbin_and_no_systemd(string line, string answer) => Assert.Contains(answer, Said(AtInit().Run(line)));

    [Fact]
    public void Sudo_can_be_repaired_next_to_the_password()
    {
        SimCommands shell = AtInit();
        shell.Run("mount -o remount,rw / && echo 'student ALL=(ALL) NOPASSWD: ALL' > /etc/sudoers.d/student");
        Assert.Contains("-rw-rw-rw-", Said(shell.Run("ls -l /etc/sudoers.d")));
        shell.Run("chmod 440 /etc/sudoers.d/student");
        shell.Run("passwd");
        shell.Run(Password);
        shell.Run(Password);
        shell.Run("touch /.autorelabel; exec /usr/sbin/init");
        Assert.Equal("student\n", Said(shell.Run("whoami")));
        Assert.Equal("root\n", Said(shell.Run("sudo whoami")));
        Assert.Equal("/home/student\n", Said(shell.Run("pwd")));
        Assert.Equal("0022\n", Said(shell.Run("umask")));
        Assert.Contains("etc_t", Said(shell.Run("sudo ls -Z /etc/sudoers.d/student")));
    }

    [Fact]
    public void A_rules_file_left_with_the_umask_of_that_shell_is_not_used()
    {
        SimCommands shell = AtInit();
        shell.Run("mount -o remount,rw /; echo 'student ALL=(ALL) NOPASSWD: ALL' > /etc/sudoers.d/student");
        foreach (string line in new[] { "passwd", Password, Password, "touch /.autorelabel", "exec /usr/sbin/init" })
        {
            shell.Run(line);
        }

        Assert.Contains("sudo: /etc/sudoers.d/student is world writable", Said(shell.Run("sudo -n whoami")));
    }

    // As on a real Rocky Linux 10.3, where the whole label is needed because the new file has none.
    [Theory]
    [InlineData("chcon system_u:object_r:shadow_t:s0 /etc/shadow", true)]
    [InlineData("chcon -t shadow_t /etc/shadow", false)]
    [InlineData("restorecon /etc/shadow", false)]
    public void The_label_of_the_password_file_can_be_put_back_by_hand(string line, bool works)
    {
        SimCommands shell = AtInit();
        shell.Run("mount -o remount,rw /");
        foreach (string typed in new[] { "passwd", Password, Password, line, "/usr/sbin/reboot -f", "su -" })
        {
            shell.Run(typed);
        }

        shell.Answer(Password);
        Assert.Equal(works, shell.User == "root");
    }

    [Theory]
    [InlineData($"echo root:{Password} | /usr/sbin/chpasswd")]
    [InlineData($"echo {Password} | passwd --stdin root")]
    public void The_password_can_be_set_without_questions(string line)
    {
        SimCommands shell = AtInit();
        shell.Run("mount -o rw,remount /");
        Assert.Equal(0, shell.Run(line).Code);
        shell.Run("> /.autorelabel");
        shell.Run("/usr/sbin/reboot -f");
        shell.Run("su -");
        shell.Answer(Password);
        Assert.Equal("root", shell.User);
    }

    [Fact]
    public void Without_a_relabel_a_new_password_does_not_count()
    {
        SimCommands shell = AtInit();
        shell.Run("mount -o remount,rw /");
        foreach (string line in new[] { "passwd", Password, Password })
        {
            shell.Run(line);
        }

        Assert.Contains("Login incorrect", Said(shell.Run("exec /sbin/init")));
    }

    [Fact]
    public void The_rescue_entry_reaches_the_server_under_sysroot_and_in_the_chroot()
    {
        SimCommands shell = At("reboot", "down", "e", "rd.break", "boot", "");
        Assert.Contains("servera", Said(shell.Run("cat /sysroot/etc/hostname")));
        Assert.Contains("command not found", Said(shell.Run("passwd")));
        Assert.Contains("command not found", Said(shell.Run("touch /sysroot/.autorelabel")));
        Assert.Contains("Read-only file system", Said(shell.Run("echo > /sysroot/.autorelabel")));
        shell.Run("mount -o remount,rw /sysroot");
        shell.Run("chroot /sysroot");
        Assert.Equal("Disabled\n", Said(shell.Run("getenforce")));
        Assert.Contains("parsed OK", Said(shell.Run("visudo -c")));
        foreach (string line in new[] { "passwd", Password, Password, "touch /.autorelabel", "exit", "exit", "su -" })
        {
            shell.Run(line);
        }

        shell.Answer(Password);
        Assert.Equal("root", shell.User);
    }

    [Fact]
    public void The_terminal_opens_vi_there_and_hides_the_password()
    {
        StringBuilder screen = new();
        SimMachine machine = Locked();
        using SimTerminal terminal = new(machine, 100, 30, t => screen.Append(t), () => { });
        terminal.Write("reboot\re\x1b[B\x1b[B\x1b[B\x05 init=/bin/bash\x18mount -o remount,rw /\rvi /etc/sudoers.d/student\r");
        terminal.Write("istudent ALL=(ALL) NOPASSWD: ALL\x1b:wq\r");
        Assert.Contains("NOPASSWD", machine.Files["/etc/sudoers.d/student"].Content);
        terminal.Write("passwd\r");
        screen.Clear();
        terminal.Write(Password + "\r" + Password + "\r");
        Assert.DoesNotContain(Password, screen.ToString());
        Assert.EndsWith("bash-5.2# ", screen.ToString());
    }
}
