using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimRhcsaEverydayTests
{
    // Types at the practice server's terminal and returns what it showed, without the colours and cursor moves.
    private static string Typed(params string[] keys)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 100, 30, s => shown.Append(s), () => { });
        shown.Clear();
        foreach (string key in keys)
        {
            terminal.Write(key);
        }

        return shown.ToString().Replace("\x1b[K", "");
    }

    [Fact]
    public void A_here_document_asks_for_its_lines_and_writes_the_file()
    {
        string shown = Typed("cat <<EOF > note\r", "hello $USER\r", "EOF\r", "cat note\r");
        shown.Should().Contain("> ").And.Contain("\r\nhello student\r\n");
    }

    [Theory]
    [InlineData("for i in 1 2\rdo\recho n$i\rdone\r", "n1\r\nn2")]
    [InlineData("echo \"abc\rdef\"\r", "abc\r\ndef\r\n")]
    [InlineData("echo a \\\rb\r", "a b\r\n")]
    [InlineData("x=7\rcase $x in\r7) echo seven;;\resac\r", "seven\r\n")]
    public void An_unfinished_command_is_finished_on_the_next_lines(string keys, string printed) =>
        Typed(keys).Should().Contain(printed);

    [Fact]
    public void History_expansion_repeats_what_was_typed()
    {
        string shown = Typed("echo one two\r", "echo !$\r", "!!\r", "!nothing\r", "history | tail -1\r");
        shown.Should().Contain("echo two\r\ntwo").And.Contain("!nothing: event not found").And.Contain("history | tail -1\r\n");
    }

    [Fact]
    public void Ctrl_R_finds_an_earlier_line() =>
        Typed("echo needle\r", "true\r", "\x12", "need", "\r").Should().EndWith("needle\r\n[student@servera ~]$ ");

    [Fact]
    public void Find_nouser_lists_what_a_deleted_account_left_behind()
    {
        string shown = Typed("sudo useradd zed\r", "sudo touch /tmp/left /tmp/mine\r", "sudo chown zed /tmp/left\r", "sudo userdel zed\r",
            "clear\r", "sudo find /tmp /home -nouser\r");
        shown.Should().Contain("\r\n/tmp/left\r\n").And.Contain("\r\n/home/zed\r\n").And.NotContain("\r\n/tmp/mine\r\n");
    }

    [Fact]
    public void Rm_dash_i_asks_and_keeps_the_file_on_no()
    {
        string shown = Typed("echo x > a\r", "rm -i a\r", "n\r", "ls a\r");
        shown.Should().Contain("rm: remove regular file 'a'? ").And.Contain("ls a\r\na\r\n");
    }

    [Theory]
    [InlineData("ll\r", "todo.txt")]
    [InlineData("type ll\r", "ll is aliased to `ls -l --color=auto'")]
    [InlineData("grep -w ssh /etc/services\r", "22/tcp")]
    [InlineData("systemctl status ssh\t", "sshd.service ")]
    [InlineData("ls --almost\t", "--almost-all ")]
    public void Everyday_habits_work(string keys, string printed) => Typed(keys).Should().Contain(printed);

    // The faint suggestion cannot show a command of several lines: it drew over the screen.
    [Fact]
    public void A_here_document_is_not_suggested_and_is_recalled_whole()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 100, 30, s => shown.Append(s), () => { }) { Suggest = () => true };
        foreach (string key in (string[])["cat <<EOF\r", "hi\r", "EOF\r"])
        {
            terminal.Write(key);
        }

        shown.Clear();
        foreach (char key in "cat ")
        {
            terminal.Write(key.ToString());
        }

        shown.ToString().Should().NotContain("EOF");
        shown.Clear();
        terminal.Write("\x1b[A");
        terminal.Write("\x1b[B");
        shown.ToString().Should().Contain("cat <<EOF\r\nhi\r\nEOF").And.Contain("\x1b[2A\r");
    }
}
