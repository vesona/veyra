using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// How the guided first tasks' own checks look at the simulated server.
public sealed partial class SimMachine
{
    private bool? FirstHolds(string type, IReadOnlyDictionary<string, string> args) => type == RhcsaCatalog.FirstScript
        ? Runnable(args["path"]) && RunAs($"{args["path"]} {args["arg"]}", Learner) is { Code: 0 } said
            && said.Output.TrimEnd('\n') == args["says"].Replace('+', ' ')
        : null;
}
