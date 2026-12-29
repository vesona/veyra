using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// SELinux modes, contexts, port labels and booleans
public sealed partial class SimMachine
{
    private void SetUpSelinux() { }
    private void BootSelinux() { }
    private string? StartingSelinux(string unit) => null;
    private void StoppedSelinux(string unit) { }
    private bool ApplySelinuxTask(StepSpec step) => false;
    private bool? SelinuxHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaSelinuxNames => [];

    private Result? RhcsaSelinux(string command, List<string> args, string stdin, string user) => null;
}
