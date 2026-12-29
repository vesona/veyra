using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>The system administration tasks, one file for each area.</summary>
public sealed partial class SimMachine
{
    private void SetUpAdmin()
    {
        SetUpAccounts();
        SetUpSoftware();
        SetUpSystem();
        SetUpSelinux();
        SetUpTools();
    }

    private void BootAdmin()
    {
        BootAccounts();
        BootSoftware();
        BootSystem();
        BootTools();
    }

    private string? StartingAdmin(string unit) => StartingAccounts(unit) ?? StartingSoftware(unit) ?? StartingSystem(unit) ?? StartingSelinux(unit) ?? StartingTools(unit);

    private void StoppedAdmin(string unit)
    {
        StoppedAccounts(unit);
        StoppedSoftware(unit);
        StoppedSystem(unit);
        StoppedSelinux(unit);
        StoppedTools(unit);
    }

    // One line for each group of tasks, so that a new group is one new line.
    private bool ApplyAdminTask(StepSpec step) =>
        ApplyAccountsTask(step)
        || ApplySoftwareTask(step)
        || ApplySystemTask(step)
        || ApplySelinuxTask(step)
        || ApplyToolsTask(step)
        || ApplyCombinedTask(step)
        || ApplyDepthTask(step)
        || ApplyBrokenTask(step)
        || ApplyCoverTask(step)
        || ApplyMockTask(step);

    private bool? AdminHolds(string type, IReadOnlyDictionary<string, string> args) =>
        AccountsHolds(type, args)
        ?? SoftwareHolds(type, args)
        ?? SystemHolds(type, args)
        ?? SelinuxHolds(type, args)
        ?? ToolsHolds(type, args)
        ?? CombinedHolds(type, args)
        ?? DepthHolds(type, args)
        ?? FirstHolds(type, args)
        ?? BrokenHolds(type, args)
        ?? CoverHolds(type, args)
        ?? MockHolds(type, args);
}

public sealed partial class SimCommands
{
    internal static string[] RhcsaAdminNames => [..RhcsaAccountsNames, ..RhcsaSoftwareNames, ..RhcsaSystemNames, ..RhcsaSelinuxNames, ..RhcsaToolsNames];

    private Result? RhcsaAdmin(string command, List<string> args, string stdin, string user) =>
        RhcsaSelinux(command, args, stdin, user)
        ?? RhcsaAccounts(command, args, stdin, user)
        ?? RhcsaSoftware(command, args, stdin, user)
        ?? RhcsaSystem(command, args, stdin, user)
        ?? RhcsaTools(command, args, stdin, user);
}
