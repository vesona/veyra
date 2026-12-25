using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>A sudo rule is too wide however it lets in a root shell or another service.</summary>
public sealed class SudoCheckTests
{
    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("ops_no_root_shell", "", true)]
    [InlineData("ops_no_root_shell", "/usr/bin/su\n", false)]
    [InlineData("ops_no_root_shell", "/usr/bin/sh\n", false)]
    [InlineData("ops_no_other_service", "", true)]
    [InlineData("ops_no_other_service", "/usr/bin/systemctl restart ssh\n", false)]
    public void Narrow_MeansNothingElseIsAllowed(string check, string printed, bool passes) =>
        CheckCatalog.Probe(new ConditionSpec { Type = check }).Passes(printed).Should().Be(passes);
}
