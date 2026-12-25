using System.Linq;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>The starting state of what a leaver leaves and of a team's waiting files.</summary>
public sealed class ProjectCheckTests
{
    private static bool Passes(SimMachine machine, string type, params (string, string)[] args)
    {
        CheckProbe check = CheckCatalog.Probe(new ConditionSpec { Type = type, Args = args.ToDictionary(a => a.Item1, a => a.Item2) });
        return check.Passes(new SimCommands(machine).Run(check.Command).Output);
    }

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("leftover_sudo_gone")]
    [InlineData("leftover_job_account")]
    [InlineData("leftover_notes_editable")]
    public void WhatTheLeaverStillHas_IsFound(string type)
    {
        SimMachine machine = new();
        machine.Apply(new StepSpec { Op = OperationCatalog.InstallShare });
        machine.Apply(new StepSpec { Op = OperationCatalog.InstallLeaver });

        Passes(machine, type).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    public void TheLeaversJob_WorksBeforeAnythingIsChanged()
    {
        SimMachine machine = new();
        machine.Apply(new StepSpec { Op = OperationCatalog.InstallShare });
        machine.Apply(new StepSpec { Op = OperationCatalog.InstallLeaver });

        Passes(machine, "leftover_job_runs").Should().BeTrue();
    }

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("team_notes")]
    [InlineData("team_notes_private")]
    [InlineData("team_published")]
    public void WaitingTeamFiles_AreNotYetInPlace(string type)
    {
        SimMachine machine = new();
        machine.Apply(new StepSpec { Op = OperationCatalog.InstallTeam });
        machine.Apply(new StepSpec { Op = OperationCatalog.InstallTeamFiles, Args = { ["team"] = "design" } });

        Passes(machine, type, ("team", "design")).Should().BeFalse();
    }
}
