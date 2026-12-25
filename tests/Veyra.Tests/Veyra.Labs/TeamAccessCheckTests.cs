using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Access for the team means everyone in it.</summary>
public sealed class TeamAccessCheckTests
{
    private static (SimCommands Shell, CheckProbe Check) Folder(string type)
    {
        SimMachine machine = new();
        machine.Apply(new StepSpec { Op = OperationCatalog.InstallShare });
        return (new SimCommands(machine), CheckCatalog.Probe(new ConditionSpec { Type = type }));
    }

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("team_can_write")]
    [InlineData("team_report_editable")]
    public void AFolderTheTeamCanUse_Passes(string type)
    {
        (SimCommands shell, CheckProbe check) = Folder(type);

        check.Passes(shell.Run(check.Command).Output).Should().BeTrue();
    }

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("team_can_write")]
    [InlineData("team_report_editable")]
    public void OnePersonLeftOut_Fails(string type)
    {
        (SimCommands shell, CheckProbe check) = Folder(type);
        shell.Run("sudo gpasswd -d priya reports").Code.Should().Be(0);

        check.Passes(shell.Run(check.Command).Output).Should().BeFalse();
    }
}
