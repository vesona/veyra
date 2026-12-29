using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

public sealed partial class SimMachine
{
    private void SetUpNetwork() { }
    private void BootNetwork() { }
    private string? StartingNetwork(string unit) => null;
    private void StoppedNetwork(string unit) { }
    private bool ApplyNetworkTask(StepSpec step) => false;
    private bool? NetworkHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaNetworkNames = [];

    private Result? RhcsaNetwork(string command, List<string> args, string stdin, string user) => null;
}
