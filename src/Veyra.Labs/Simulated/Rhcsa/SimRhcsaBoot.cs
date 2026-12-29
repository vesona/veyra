using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

public sealed partial class SimMachine
{
    private void SetUpBoot() { }
    // The last step of every start. It may stop at a stage of its own with SetBootStage.
    private void BootRecovery() { }
    private bool ApplyBootTask(StepSpec step) => false;
    private bool? BootHolds(string type, IReadOnlyDictionary<string, string> args) => null;
}

public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaBootNames = [];

    // What is said when a start stops at a stage of this area's own. While it lasts, this area's command answers every line.
    private string BootMessage() => "";


    private Result? RhcsaBoot(string command, List<string> args, string stdin, string user) => null;
}
