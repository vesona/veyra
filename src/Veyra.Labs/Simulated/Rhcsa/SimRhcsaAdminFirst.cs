using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// How the guided first tasks' own checks look at the simulated server.
public sealed partial class SimMachine
{
    private bool? FirstHolds(string type, IReadOnlyDictionary<string, string> args) => type switch
    {
        RhcsaCatalog.FirstScript => Runnable(args["path"]) && RunAs($"{args["path"]} {args["arg"]}", "nobody") is { Code: 0 } said
            && said.Output.TrimEnd('\n') == args["says"].Replace('+', ' '),
        RhcsaCatalog.FirstShebang => NamesBash().IsMatch(Text(args["path"]).Split('\n')[0]),
        _ => null,
    };

    [GeneratedRegex(@"\A#! ?((/usr)?/bin/bash|/usr/bin/env bash)( .*)?\z")]
    private static partial Regex NamesBash();
}
