using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>"The firewall is still on" is judged by what it does with telnet, not by how the rule is typed.</summary>
public sealed class FirewallGuardTests
{
    private static string Rules(string chain) => $"table inet filter {{\n\tchain {chain}\n\t}}\n}}\n";

    private static string Input(string policy, string rule) =>
        Rules($"input {{\n\t\ttype filter hook input priority 0; policy {policy};\n\t\t{rule}");

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("accept", "tcp dport 23 drop")]
    [InlineData("accept", "tcp dport 23 counter drop")]
    [InlineData("accept", "tcp dport telnet drop")]
    [InlineData("accept", "tcp dport { 23 } reject")]
    [InlineData("drop", "tcp dport 22 accept")]
    public void TelnetRefused_Passes(string policy, string rule) => NetworkFaults.StillGuards(Input(policy, rule)).Should().BeTrue();

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("accept", "tcp dport 22 accept")]
    [InlineData("drop", "tcp dport 23 accept")]
    [InlineData("drop", "accept")]
    public void TelnetLetIn_Fails(string policy, string rule) => NetworkFaults.StillGuards(Input(policy, rule)).Should().BeFalse();

    [Fact]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    public void ADropPolicyOnAnotherHook_GuardsNothing() => NetworkFaults
        .StillGuards(Rules("forward {\n\t\ttype filter hook forward priority 0; policy drop;")).Should().BeFalse();
}
