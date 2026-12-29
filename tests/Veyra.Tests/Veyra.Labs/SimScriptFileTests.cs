using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>"bash FILE" and "./FILE", run by the interpreter against the simulated server.</summary>
public sealed class SimScriptFileTests
{
    private static SimCommands.Result Run(string script, string command = "bash s.sh")
    {
        SimMachine machine = new();
        machine.Put("/home/student/s.sh", script, SimMachine.Learner, SimMachine.Learner, "755");
        return new SimCommands(machine).Run(command);
    }

    [Theory]
    [InlineData("n=0; while [ $n -lt 3 ]; do n=$((n+1)); done; echo $n", "3\n")]
    [InlineData("f() { case $1 in a*) echo yes;; *) echo no;; esac; }; f apple; f pear", "yes\nno\n")]
    [InlineData("x=$(echo hi | tr a-z A-Z); echo \"$x\"", "HI\n")]
    [InlineData("false | true; echo $?", "0\n")]
    [InlineData("set -o pipefail; false | true; echo $?", "1\n")]
    [InlineData("echo a > f; echo b >> f; cat f", "a\nb\n")]
    [InlineData("printf 'x\\ny\\n' > l; while read -r n; do grep -c . l; done < l", "2\n2\n")]
    [InlineData("echo one two | awk '{ for (i = 1; i <= NF; i++) print $i }'", "one\ntwo\n")]
    public void Runs_as_bash_does(string script, string printed) => Run(script).Output.Should().Be(printed);

    [Fact]
    public void Takes_arguments_and_knows_its_name() =>
        Run("#!/bin/bash\necho \"$0 $# $1\"", "./s.sh 'it''s here' two").Output.Should().Be("./s.sh 2 its here\n");

    [Fact]
    public void Uses_the_accounts_of_the_server()
    {
        SimMachine machine = new();
        machine.Put("/home/student/s.sh", "groupadd ops; useradd -m -G ops lee; id -nG lee; test -d /home/lee && echo home", "student", "student");
        new SimCommands(machine).Run("sudo bash s.sh").Output.Should().Be("lee ops\nhome\n");
    }

    [Theory]
    [InlineData("while true; do :; done", "too long")]
    [InlineData("while true; do echo yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy; done", "printed too much")]
    [InlineData("while true; do ls; done", "too many commands")]
    public void Stops_a_script_that_would_not_end(string script, string why)
    {
        // At the prompt, what goes to both streams is shown together, in the order it came.
        SimCommands.Result result = Run(script);
        (result.Output + result.Error).Should().Contain("The script was stopped: ").And.Contain(why);
    }

    // The terminal shows both streams in order, and the reason a script was stopped must be among them.
    [Fact]
    public void Shows_why_it_stopped_a_script_at_the_terminal() =>
        Run("echo start; nosuch; while true; do ls; done").Mixed.Should().StartWith("start\n").And.Contain("nosuch: command not found").And.Contain("too many commands");

    [Fact]
    public void Never_reaches_past_the_simulated_server()
    {
        SimCommands.Result result = Run("cat /proc/version; curl --version > /dev/null; python3 -c 1; echo done");
        (result.Output + result.Error).Should().Contain("No such file").And.Contain("python3: command not found on the simulated server")
            .And.EndWith("done\n");
    }

    [Fact]
    public void Runs_text_that_is_no_file_as_root() =>
        new SimCommands(new SimMachine()).RunSource("whoami; sudo -u student whoami").Output.Should().Be("root\nstudent\n");
}
