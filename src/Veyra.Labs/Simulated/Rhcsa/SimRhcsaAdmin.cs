using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

public sealed partial class SimMachine
{
    private void SetUpAdmin() { }
    private void BootAdmin() { }
    private string? StartingAdmin(string unit) => null;
    private void StoppedAdmin(string unit) { }
    private bool ApplyAdminTask(StepSpec step) => false;
    private bool? AdminHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaAdminNames = [];

    private Result? RhcsaAdmin(string command, List<string> args, string stdin, string user) => null;
}
