using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>New files belong to the team only when the folder hands them to the team's group.</summary>
public sealed class TeamFolderCheckTests
{
    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("2770 reports\n", true)]
    [InlineData("3770 reports\n", true)]
    [InlineData("2770 maria\n", false)]
    [InlineData("2700 reports\n", false)]
    [InlineData("2750 reports\n", false)]
    [InlineData("770 reports\n", false)]
    public void SetGroupId_NeedsTheTeamsGroup(string printed, bool passes) =>
        CheckCatalog.Probe(new ConditionSpec { Type = "folder_setgid" }).Passes(printed).Should().Be(passes);
}
