using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Loops and read, compared with Ubuntu 24.04.</summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimEverydayToolsTests
{
    private static SimCommands.Result Run(string line) => new SimCommands(new SimMachine()).Run(line);

    [Theory]
    [InlineData("i=0; while [ $i -lt 3 ]; do echo $i; i=$((i+1)); done", "0\n1\n2\n")]
    [InlineData("i=0; until [ $i -ge 2 ]; do i=$((i+1)); echo $i; done", "1\n2\n")]
    [InlineData("while false; do echo never; done; echo $?", "0\n")]
    [InlineData("for n in 1 2 3 4; do if [ $n = 2 ]; then continue; fi; if [ $n = 4 ]; then break; fi; echo $n; done", "1\n3\n")]
    [InlineData("printf 'a\\nb\\n' > f; while read -r line; do echo \"<$line>\"; done < f", "<a>\n<b>\n")]
    [InlineData("printf 'x:1\\n' | while IFS=: read -r name n; do echo \"$n $name\"; done", "1 x\n")]
    [InlineData("v=before; echo after | while read v; do :; done; echo $v", "before\n")]
    public void Loops_run_as_in_bash(string line, string output) => Run(line).Output.Should().Be(output);

    [Fact]
    public void A_loop_that_never_ends_is_stopped_and_says_so() =>
        Run("while true; do :; done").Error.Should().Contain("until you press Ctrl+C");
}
