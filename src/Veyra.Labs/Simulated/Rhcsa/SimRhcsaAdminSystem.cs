using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// processes, tuned, logs, at, cron, timers and time
public sealed partial class SimMachine
{
    private void SetUpSystem() { }
    private void BootSystem() { }
    private string? StartingSystem(string unit) => null;
    private void StoppedSystem(string unit) { }
    private bool ApplySystemTask(StepSpec step) => false;
    private bool? SystemHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaSystemNames => [];

    private Result? RhcsaSystem(string command, List<string> args, string stdin, string user) => null;
}
