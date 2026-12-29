using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// dnf, rpm and flatpak
public sealed partial class SimMachine
{
    private void SetUpSoftware() { }
    private void BootSoftware() { }
    private string? StartingSoftware(string unit) => null;
    private void StoppedSoftware(string unit) { }
    private bool ApplySoftwareTask(StepSpec step) => false;
    private bool? SoftwareHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaSoftwareNames => [];

    private Result? RhcsaSoftware(string command, List<string> args, string stdin, string user) => null;
}
