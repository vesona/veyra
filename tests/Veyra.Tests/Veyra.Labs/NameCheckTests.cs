using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>An IPv6 line beside the right IPv4 one does no harm.</summary>
public sealed class NameCheckTests
{
    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("127.0.0.1 db.veyra.internal", true)]
    [InlineData("::1 db.veyra.internal\n127.0.0.1 db.veyra.internal", true)]
    [InlineData("::1 db.veyra.internal", false)]
    [InlineData("10.0.0.9 db.veyra.internal", false)]
    public void TheNameNeedsAnIpv4AddressOfThisServer(string hosts, bool passes)
    {
        SimMachine machine = new();
        machine.Put("/etc/hosts", hosts + "\n");
        CheckProbe check = CheckCatalog.Probe(new ConditionSpec { Type = "name_resolves_locally" });

        check.Passes(new SimCommands(machine).Run(check.Command).Output).Should().Be(passes);
    }
}
