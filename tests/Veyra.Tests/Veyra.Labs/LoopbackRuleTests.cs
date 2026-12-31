using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>A rule for the server's own traffic is recognised however it is written.</summary>
public sealed class LoopbackRuleTests
{
    private static string Rules(string rule) =>
        $"table inet filter {{\n\tchain input {{\n\t\ttype filter hook input priority 0; policy drop;\n\t\t{rule}\n\t}}\n}}\n";

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("iif lo accept")]
    [InlineData("iif \"lo\" accept")]
    [InlineData("iifname \"lo\" accept")]
    [InlineData("meta iif lo accept")]
    [InlineData("iif lo counter accept")]
    [InlineData("iif lo counter packets 3 bytes 180 accept")]
    [InlineData("ip saddr 127.0.0.1 accept")]
    [InlineData("ip daddr 127.0.0.0/8 accept")]
    [InlineData("iif \"lo\" tcp dport 8081 accept")]
    [InlineData("ip daddr 127.0.0.1 tcp dport 8081 counter accept")]
    public void ALoopbackRule_LetsTheServerReachItself(string rule) => NetworkFaults.Blocks(Rules(rule), 8081).Should().BeFalse();

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("iif != lo accept comment \"not loopback\"")]
    [InlineData("iif lo tcp dport 22 accept")]
    [InlineData("ip saddr 10.0.0.1 accept")]
    public void AnotherRule_DoesNot(string rule) => NetworkFaults.Blocks(Rules(rule), 8081).Should().BeTrue();
}
