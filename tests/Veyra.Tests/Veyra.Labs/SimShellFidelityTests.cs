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
    // Letters written as numbers: printf takes \101, echo -e wants \0101.
    [InlineData("printf '\\x41\\x2d\\101|'", "A-A|")]
    [InlineData("echo -e '\\x41 \\101 \\0101'", "A \\101 A\n")]
    [InlineData("printf '%b|' '\\101 \\0101 \\x41'", "A A A|")]
    // The special bits, as ls and stat show them.
    [InlineData("touch f; chmod 4755 f; stat -c %A f", "-rwsr-xr-x\n")]
    [InlineData("touch f; chmod 4644 f; stat -c %A f", "-rwSr--r--\n")]
    [InlineData("mkdir d; chmod +t d; stat -c '%a %A' d", "1755 drwxr-xr-t\n")]
    [InlineData("mkdir d; chmod g+s,o+t d; stat -c %a d", "3755\n")]
    [InlineData("touch f; chmod u+s f; chmod u-s f; stat -c %a f", "644\n")]
    [InlineData("chmod -v 600 list.txt", "mode of 'list.txt' changed from 0644 (rw-r--r--) to 0600 (rw-------)\n")]
    [InlineData("chown student:student list.txt && chgrp sudo list.txt && stat -c %G list.txt", "sudo\n")]
    [InlineData("id nobody", "uid=65534(nobody) gid=65534(nogroup) groups=65534(nogroup)\n")]
    [InlineData("getent group nogroup", "nogroup:x:65534:\n")]
    public void A_line_prints_what_a_real_shell_prints(string line, string output) => Run(line).Output.Should().Be(output);

    [Theory]
    [InlineData("shuf list.txt", "shuf: the simulated server does not have this command\n")]
    [InlineData("frobnicate", "frobnicate: command not found\n")]
    public void A_real_command_that_is_missing_is_not_called_unknown(string line, string error)
    {
        SimCommands.Result result = Run(line);

        result.Code.Should().Be(127);
        result.Error.Trim().Should().Be(error.Trim());
    }

    [Fact]
    public void Date_names_the_day_and_month() => Run("date '+%A %B'").Output.Should().MatchRegex(@"\A[A-Z][a-z]+day [A-Z][a-z]+\n\z");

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

    // What the prompt's own reader does not have goes to the whole shell, as on the practice server.
    [Theory]
    [InlineData("v=abc; echo ${#v} ${v:-other} ${v^^}", "3 abc ABC\n")]
    [InlineData("(cd /tmp && pwd)", "/tmp\n")]
    [InlineData("case a in a) echo A;; esac", "A\n")]
    [InlineData("f() { echo in; }; f", "in\n")]
    [InlineData("diff <(echo a) <(echo a) && echo same", "same\n")]
    [InlineData("[[ -d /etc ]] && echo there", "there\n")]
    [InlineData("echo $((2**10))", "1024\n")]
    [InlineData("a=(one two three); echo ${a[1]} ${#a[@]}", "two 3\n")]
    [InlineData("set -u; echo ok", "ok\n")]
    [InlineData("yes | head -1; echo ${PIPESTATUS[*]}", "y\n141 0\n")]
    public void A_typed_line_has_the_rest_of_bash(string line, string output) => Run(line).Output.Should().Be(output);
}
