using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

public sealed partial class SimMachine
{
    private void SetUpStorage() { }
    private void BootStorage() { }
    private string? StartingStorage(string unit) => null;
    private void StoppedStorage(string unit) { }
    private bool ApplyStorageTask(StepSpec step) => false;
    private bool? StorageHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaStorageNames = [];

    private Result? RhcsaStorage(string command, List<string> args, string stdin, string user) => null;
}
