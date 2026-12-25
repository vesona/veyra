using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>"Not root" holds for a named account and for one that systemd makes up.</summary>
public sealed class ServiceAccountTests
{
    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("webpage\nno\n", true)]
    [InlineData("\nyes\n", true)]
    [InlineData("\nno\n", false)]
    [InlineData("\n\n", false)]
    [InlineData("root\nno\n", false)]
    [InlineData("root\nyes\n", false)]
    public void TheAccountCheck_AcceptsAnyAccountButRoot(string printed, bool passes) =>
        CheckCatalog.Probe(new ConditionSpec { Type = "unit_not_root", Args = { ["unit"] = "status-page" } })
            .Passes(printed).Should().Be(passes);
}
