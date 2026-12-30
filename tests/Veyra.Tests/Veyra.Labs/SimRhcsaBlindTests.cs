using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Right ways to work that people used on a real Rocky 10.3 server and the simulated one did not take.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaBlindTests
{
    private const string EndOfInput = "\x04";

    private static SimulatedLab Server()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        return lab;
    }

    // Types keys as the learner "student" and returns what was shown. A line ends with "\r".
    private static string Type(SimulatedLab lab, params string[] keys)
    {
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 200, 40, s => shown.Append(s), () => { });
        foreach (string key in keys)
        {
            terminal.Write(key);
        }

        return shown.ToString();
    }

    [Fact]
    public void Chpasswd_takes_the_lines_typed_after_it()
    {
        SimulatedLab lab = Server();
        Type(lab, "sudo useradd kim; sudo useradd lee\r", "sudo chpasswd\r", "kim:Orbit-1-Lantern\r", "lee:Orbit-2-Lantern\r", EndOfInput, "echo next > /tmp/next\r");
        lab.Machine.PasswordMatches("kim", "Orbit-1-Lantern").Should().BeTrue();
        lab.Machine.PasswordMatches("lee", "Orbit-2-Lantern").Should().BeTrue();
        new SimCommands(lab.Machine).Run("cat /tmp/next").Output.Should().Be("next\n");
    }

    [Fact]
    public void Lines_given_up_with_control_c_change_nothing()
    {
        SimulatedLab lab = Server();
        Type(lab, "sudo useradd kim\r", "sudo chpasswd\r", "kim:Orbit-1-Lantern\r", "\x03");
        lab.Machine.PasswordMatches("kim", "Orbit-1-Lantern").Should().BeFalse();
    }

    [Theory]
    [InlineData("tee /tmp/x\r", "one\r\none\r\n")]
    [InlineData("cat\r", "one\r\none\r\n")]
    [InlineData("wc -l\r", "one\r\n1\r\n")]
    [InlineData("sudo tee /tmp/x > /dev/null\r", "one\r\n[student")]
    public void A_command_without_a_file_reads_the_keyboard(string line, string shown) =>
        Type(Server(), line, "one\r", EndOfInput).Should().Contain(shown);

    [Fact]
    public void A_command_later_in_the_line_reads_the_keyboard_too()
    {
        SimulatedLab lab = Server();
        Type(lab, "sudo useradd kim; echo made && sudo chpasswd; echo \"code $?\"\r", "kim:Orbit-1-Lantern\r", EndOfInput).Should().Contain("made\r\nkim:Orbit-1-Lantern\r\ncode 0\r\n");
        lab.Machine.PasswordMatches("kim", "Orbit-1-Lantern").Should().BeTrue();

        // Nothing waits when the command is not reached.
        Type(lab, "ls /nosuch && cat > /tmp/x || echo skipped\r", "echo next\r").Should().Contain("skipped\r\n").And.Contain("\r\nnext\r\n");
    }

    [Theory]
    [InlineData("chpasswd\r", "chpasswd: Permission denied.")]
    [InlineData("cat /etc/hostname\r", "servera")]
    [InlineData("echo a | tee /tmp/x\r", "a\r\n")]
    [InlineData("tee --help\r", "tee")]
    public void Other_commands_do_not_wait_for_the_keyboard(string line, string shown) =>
        Type(Server(), line, "echo went on\r").Should().Contain(shown).And.Contain("\r\nwent on\r\n");

    [Fact]
    public void Sudo_takes_settings_in_front_of_a_command()
    {
        SimCommands shell = new(Server().Machine);
        shell.Run("sudo A=5 B='x y' bash -c 'echo \"$A $B\"'").Output.Should().Be("5 x y\n");
        shell.Run("A=7 sudo bash -c 'echo \"[$A]\"'").Output.Should().Be("[]\n");
        shell.Run("export A=8; sudo -E bash -c 'echo \"[$A]\"'").Output.Should().Be("[8]\n");
        shell.Run("sudo A=5 nosuch").Error.Should().Be("sudo: nosuch: command not found\n");
    }

    [Fact]
    public void A_rule_for_one_command_does_not_let_the_caller_set_variables()
    {
        SimCommands shell = new(Server().Machine);
        shell.Run("sudo useradd kim; echo 'kim ALL=(root) NOPASSWD: /usr/bin/id' | sudo tee /etc/sudoers.d/kim");
        shell.Run("sudo -iu kim sudo -n A=1 id").Error.Should().Contain("not allowed to set the following environment variables: A");
        shell.Run("sudo -iu kim sudo -n LANG=C id").Output.Should().StartWith("uid=0(root)");
        shell.Run("echo 'kim ALL=(root) NOPASSWD: SETENV: /usr/bin/id' | sudo tee /etc/sudoers.d/kim; sudo -iu kim sudo -n A=1 id").Output.Should().Contain("uid=0(root)");
    }

    [Fact]
    public void Visudo_uses_the_editor_it_is_given()
    {
        SimulatedLab lab = Server();
        SimCommands shell = new(lab.Machine);
        shell.Run("echo 'kim ALL=(root) /usr/bin/id' | sudo EDITOR=tee visudo -f /etc/sudoers.d/kim").Code.Should().Be(0);
        shell.Run("echo 'kim ALL=(root) /usr/bin/ls' | sudo EDITOR='tee -a' visudo -f /etc/sudoers.d/kim").Code.Should().Be(0);
        const string Rules = "kim ALL=(root) /usr/bin/id\nkim ALL=(root) /usr/bin/ls\n";
        shell.Run("sudo cat /etc/sudoers.d/kim").Output.Should().Be(Rules);

        // A rule with a mistake is refused, and the file stays as it was.
        shell.Run("echo 'kim ALL=(root /usr/bin/w' | sudo EDITOR='tee -a' visudo -f /etc/sudoers.d/kim").Error.Should().Contain("syntax error").And.Contain("What now?");
        shell.Run("sudo cat /etc/sudoers.d/kim; sudo ls -1 /etc/sudoers.d").Output.Should().Be(Rules + "kim\nstudent\n");
    }

    [Fact]
    public void An_editor_named_for_sudo_is_the_one_that_opens()
    {
        Type(Server(), "sudo EDITOR=nano visudo -f /etc/sudoers.d/x\r").Should().Contain("^X");
        Type(Server(), "export EDITOR=nano\r", "sudo visudo -f /etc/sudoers.d/x\r").Should().NotContain("^X");
        Type(Server(), "sudo EDITOR=nano crontab -e\r").Should().Contain("^X");
        Type(Server(), "EDITOR=nano crontab -e\r").Should().Contain("^X");
        Type(Server(), "crontab -e\r").Should().NotContain("^X");
    }

    [Fact]
    public void A_new_rules_file_from_visudo_is_not_yet_what_the_check_wants()
    {
        SimulatedLab lab = Server();
        Type(lab, "sudo visudo -f /etc/sudoers.d/x\r", "i", "sam ALL=(ALL) ALL", "\x1b", ":wq\r");
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo stat -c %a /etc/sudoers.d/x").Output.Should().Be("640\n");
        SimCommands.Result check = shell.Run("sudo visudo -c");
        check.Code.Should().Be(1);
        check.Error.Should().Be("/etc/sudoers.d/x: bad permissions, should be mode 0440\n");
        check.Output.Should().Contain("/etc/sudoers: parsed OK\n").And.NotContain("/etc/sudoers.d/x");
    }

    [Fact]
    public void Mount_tells_about_every_line_of_fstab_when_asked()
    {
        SimulatedLab lab = Server();
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo mkfs.xfs -f /dev/vdb; sudo mkdir /data /more; echo '/dev/vdb /data xfs defaults 0 0' | sudo tee -a /etc/fstab");
        shell.Run("sudo mount -av").Output.Should().StartWith("/                        : ignored\n").And.Contain("/boot/efi                : already mounted\n").And.Contain("none                     : ignored\n")
            .And.Contain("mount: (hint) your fstab has been modified").And.EndWith("/data                    : successfully mounted\n");
        shell.Run("sudo mount -va").Output.Should().EndWith("/data                    : already mounted\n").And.NotContain("hint");
        shell.Run("sudo umount /data; sudo mount -vo ro /dev/vdb /data").Output.Should().Be("mount: /dev/vdb mounted on /data.\n");

        // Some worked and some did not.
        shell.Run("sudo umount /data; echo '/dev/vdz /more xfs defaults 0 0' | sudo tee -a /etc/fstab");
        shell.Run("sudo mount -a").Code.Should().Be(64);
        shell.Run("sudo mount -a").Code.Should().Be(32);
    }

    [Fact]
    public void Small_commands_work_beside_others()
    {
        SimCommands shell = new(Server().Machine);
        shell.Run("clear; sync; echo done").Output.Should().EndWith("done\n");
        shell.Run("ls -ln /etc/hosts").Output.Should().StartWith("-rw-r--r--. 1 0 0 ");
        shell.Run("ls -ldn ~").Output.Should().Contain(" 1000 1000 ");
    }
}
