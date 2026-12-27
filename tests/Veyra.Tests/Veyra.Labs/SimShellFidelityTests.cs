using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the shell does to a line, compared with bash 5.2 and GNU coreutils 9.4 on Ubuntu 24.04.</summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimShellFidelityTests
{
    private static SimCommands.Result Run(string line)
    {
        var shell = new SimCommands(new SimMachine());
        shell.Run("printf 'alpha\\nbeta\\n' > list.txt");
        return shell.Run(line);
    }

    [Theory]
    [InlineData("echo a{1,2,3}", "a1 a2 a3\n")]
    [InlineData("echo {3..1} {a..c}", "3 2 1 a b c\n")]
    [InlineData("echo file{08..10}.log", "file08.log file09.log file10.log\n")]
    [InlineData("echo {a,b}{1,2}", "a1 a2 b1 b2\n")]
    [InlineData("echo '{a,b}' {} {one}", "{a,b} {} {one}\n")]
    // An unquoted variable is split into words; a quoted one is kept whole.
    [InlineData("v='a  b'; echo $v; echo \"$v\"", "a b\na  b\n")]
    [InlineData("v='a  b'; w=$v; echo \"$w\"", "a  b\n")]
    [InlineData("e=; printf '[%s]' x $e y", "[x][y]")]
    [InlineData("printf '%.2f|%5.1f\\n' 2 3.14159", "2.00|  3.1\n")]
    [InlineData("stat -c '%s %F %h %n' list.txt", "11 regular file 1 list.txt\n")]
    [InlineData("ln list.txt other; stat -c %h list.txt", "2\n")]
    [InlineData("printf 'alpha\\nbeta\\nmore\\n' > longer; cmp list.txt longer", "")]
    public void A_line_prints_what_a_real_shell_prints(string line, string output) => Run(line).Output.Should().Be(output);

    [Fact]
    public void Cmp_says_where_two_files_part() =>
        Run("printf 'alpha\\nbetter\\n' > other; cmp list.txt other").Output.Should().Be("list.txt other differ: byte 10, line 2\n");

    [Fact]
    public void Tee_passes_the_text_on_when_it_cannot_write()
    {
        SimCommands.Result result = Run("tee /etc/x < list.txt");

        result.Code.Should().Be(1);
        result.Output.Should().Be("alpha\nbeta\n");
        result.Error.Should().Be("tee: /etc/x: Permission denied\n");
    }

    [Theory]
    [InlineData("echo ${#v}")]
    [InlineData("echo ${v:-other}")]
    [InlineData("(cd /tmp && ls)")]
    [InlineData("case a in a) echo A;; esac")]
    [InlineData("f() { echo; }; f")]
    [InlineData("cat <<END")]
    [InlineData("diff <(echo a) <(echo b)")]
    public void What_the_simulator_lacks_is_said_and_nothing_made_up(string line)
    {
        SimCommands.Result result = Run(line);

        result.Code.Should().Be(2);
        result.Output.Should().BeEmpty();
        result.Error.Should().StartWith("The simulated server does not have");
    }
}
