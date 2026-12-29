using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// essential tools, permissions, links, archives, shell scripts and vim
public sealed partial class SimMachine
{
    private void SetUpTools() { }
    private void BootTools() { }
    private string? StartingTools(string unit) => null;
    private void StoppedTools(string unit) { }
    private bool ApplyToolsTask(StepSpec step) => false;
    private bool? ToolsHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaToolsNames => [];

    private Result? RhcsaTools(string command, List<string> args, string stdin, string user) => null;
}
