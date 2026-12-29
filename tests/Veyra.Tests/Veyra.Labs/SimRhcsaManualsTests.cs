using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimRhcsaManualsTests
{
    private static SimMachine Server()
    {
        SimMachine machine = new();
        machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        return machine;
    }

    private static SimCommands Shell() => new(Server()) { Interactive = false };

    [Theory]
    [InlineData("man semanage-fcontext", "semanage-fcontext - SELinux Policy Management file context tool")]
    [InlineData("man nmcli-examples", "nmcli-examples - usage examples of nmcli")]
    [InlineData("man 5 fstab", "FSTAB(5)")]
    [InlineData("man 5 passwd", "passwd - password file")]
    [InlineData("man passwd.5", "passwd - password file")]
    [InlineData("man firewalld.richlanguage", "rich")]
    [InlineData("man systemd.timer", "OnCalendar=")]
    [InlineData("man dracut.cmdline", "rd.break")]
    [InlineData("man cd", "cd [-L|")]
    [InlineData("man xfs_repair", "xfs_repair - repair an XFS filesystem")]
    [InlineData("man chpasswd", "chpasswd - update passwords in batch mode")]
    [InlineData("chpasswd --help", "Usage: chpasswd [options]")]
    [InlineData("dnf install --help", "install")]
    [InlineData("help test", "test: test [expr]")]
    [InlineData("cat /usr/share/doc/sudo/examples/sudoers", "Sample /etc/sudoers file")]
    [InlineData("man namei", "follow a pathname until a terminal point is found")]
    [InlineData("useradd --help", "Usage: useradd [options] LOGIN")]
    [InlineData("semanage fcontext --help", "usage: semanage fcontext")]
    [InlineData("nmcli con mod help", "nmcli connection modify")]
    [InlineData("help umask", "umask: umask")]
    [InlineData("cat /usr/share/doc/at/timespec", "timespec")]
    public void The_real_text_can_be_read(string command, string expected) =>
        Shell().Run(command).Output.Should().Contain(expected);

    [Fact]
    public void A_page_in_a_pipe_has_no_formatting_marks()
    {
        string text = Shell().Run("man 8 useradd").Output;
        text.Should().StartWith("USERADD(8)").And.NotContain("\x01").And.NotContain("\x02").And.NotContain("\b");
        Shell().Run("man useradd | grep -c -- --expiredate").Output.Trim().Should().NotBe("0");
    }

    [Theory]
    [InlineData("man nosuchthing", 16, "No manual entry for nosuchthing\n")]
    [InlineData("man 7 passwd", 16, "No manual entry for passwd in section 7\n")]
    [InlineData("man", 1, "What manual page do you want?\nFor example, try 'man man'.\n")]
    [InlineData("man -k zzzz", 16, "zzzz: nothing appropriate.\n")]
    public void Mistakes_are_answered_as_man_answers_them(string command, int code, string error)
    {
        SimCommands.Result result = Shell().Run(command);
        (result.Code, result.Error).Should().Be((code, error));
    }

    [Fact]
    public void Searching_the_summaries_finds_pages_by_a_word()
    {
        SimCommands shell = Shell();
        shell.Run("man -k passwd").Output.Should().Contain("passwd (5)           - password file\n");
        shell.Run("apropos 'logical volume'").Output.Should().Contain("lvextend (8)");
        shell.Run("man -f passwd").Output.Should().Contain("passwd (1)").And.Contain("passwd (5)");
        shell.Run("man -w 5 fstab").Output.Should().Be("/usr/share/man/man5/fstab.5.gz\n");
        shell.Run("ls /usr/share/doc").Output.Should().Contain("chrony").And.Contain("autofs");
    }

    [Theory]
    [InlineData("apropos -s 5 passwd", "passwd (5)           - password file\n")]
    [InlineData("man -k -s5 passwd", "passwd (5)           - password file\n")]
    [InlineData("man -s 5 -k passwd", "passwd (5)           - password file\n")]
    [InlineData("whatis -s 5 passwd", "passwd (5)           - password file\n")]
    public void A_search_can_keep_to_one_section(string command, string expected)
    {
        Shell().Run(command).Output.Should().Contain(expected).And.NotContain("(1)").And.NotContain("(8)");
    }

    [Theory]
    [InlineData("sudo reboot --help", "Reboot the system.")]
    [InlineData("sudo shutdown --help", "Shut down the system.")]
    [InlineData("su --help", "su [options] [-]")]
    [InlineData("sudo --help", "sudo - execute a command as another user")]
    [InlineData("sudo useradd --help", "Usage: useradd [options] LOGIN")]
    [InlineData("grubby --help", "--update-kernel")]
    [InlineData("vipw --help", "Usage: vipw [options]")]
    [InlineData("cd --help", "Change the shell working directory.")]
    [InlineData("echo --help", "--help\n")]
    public void Asking_for_help_only_prints_help(string command, string expected)
    {
        SimMachine machine = Server();
        int boots = machine.Boots;
        SimCommands shell = new(machine) { Interactive = false };
        shell.Run(command).Output.Should().Contain(expected);
        machine.Boots.Should().Be(boots);
        shell.Run("whoami").Output.Should().Be("student\n");
    }

    [Fact]
    public void Help_waits_for_the_package()
    {
        SimCommands shell = Shell();
        shell.Run("flatpak --help").Code.Should().Be(127);
        shell.Run("sudo dnf install -y flatpak").Code.Should().Be(0);
        shell.Run("flatpak --help").Output.Should().Contain("Builtin Commands:");
    }

    [Fact]
    public void Every_word_can_be_asked_for()
    {
        string either = Shell().Run("apropos logical extend").Output;
        string both = Shell().Run("apropos -a logical space").Output;
        either.Should().Contain("lvcreate (8)");
        both.Should().Contain("lvextend (8)").And.NotContain("lvcreate (8)");
    }

    [Fact]
    public void The_pages_of_a_package_come_with_it()
    {
        SimMachine machine = Server();
        SimCommands shell = new(machine) { Interactive = false };
        shell.Run("man httpd.conf").Error.Should().Be("No manual entry for httpd.conf\n");
        shell.Run("man -k autofs").Code.Should().Be(16);
        shell.Run("sudo dnf install -y autofs httpd").Code.Should().Be(0);
        shell.Run("man auto.master").Output.Should().Contain("Master Map for automounter");
        shell.Run("man httpd.conf").Output.Should().Contain("Configuration files for httpd");
        shell.Run("sudo dnf remove -y httpd").Code.Should().Be(0);
        shell.Run("man httpd.conf").Code.Should().Be(16);
    }

    [Fact]
    public void Every_listed_name_opens_a_page()
    {
        RhcsaManualPages.Names.Should().HaveCountGreaterThan(250);
        foreach (RhcsaManualPages.Name name in RhcsaManualPages.Names)
        {
            RhcsaManualPages.Entry("man/" + name.Page).Should().NotBeNullOrEmpty(name.Word);
        }
    }

    [Fact]
    public void The_pager_moves_searches_and_leaves()
    {
        StringBuilder screen = new();
        SimTerminal terminal = new(Server(), 80, 24, t => screen.Append(t), () => { });
        string Typed(string keys)
        {
            screen.Clear();
            terminal.Write(keys);
            return screen.ToString();
        }

        Typed("man 5 fstab\r").Should().Contain("Manual page fstab(5) line 1 (press h for help or q to quit)");
        Typed(" ").Should().MatchRegex(@"line 24/\d+ \d+%");
        Typed("/fs_passno\r").Should().Contain("\x1b[7mfs_passno\x1b[0m");
        Typed("/qqqqzz\r").Should().Contain("Pattern not found  (press RETURN)");
        Typed("G").Should().Contain("(END)");
        Typed("g").Should().Contain("line 1 (");
        Typed("h").Should().Contain("SUMMARY OF LESS COMMANDS");
        Typed("q").Should().Contain("fstab(5)");
        Typed("q").Should().EndWith("$ ");
        Typed("less /etc/redhat-release\r").Should().Contain("Rocky Linux release 10.3").And.Contain("(END)");
        Typed("q").Should().EndWith("$ ");
    }
}
