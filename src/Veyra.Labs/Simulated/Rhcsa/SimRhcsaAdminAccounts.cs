using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// users, groups, password aging, sudo
public sealed partial class SimMachine
{
    private void SetUpAccounts() { }
    private void BootAccounts() { }
    private string? StartingAccounts(string unit) => null;
    private void StoppedAccounts(string unit) { }
    private bool ApplyAccountsTask(StepSpec step) => false;
    private bool? AccountsHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaAccountsNames => [];

    private Result? RhcsaAccounts(string command, List<string> args, string stdin, string user) => null;
}
