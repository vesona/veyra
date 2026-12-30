namespace Veyra.Labs.Environments;

// Checks of the guided first tasks that no other area already has, as scripts for a real Rocky machine.
public static partial class RhcsaCatalog
{
    // The script is run with one word, and has to say exactly the expected line. A "+" stands for a space.
    internal const string FirstScript = "rhcsa_first_script";

    // The first line of a script names bash. A script without one, or with a mistake in it, can still work when bash starts it.
    internal const string FirstShebang = "rhcsa_first_shebang";

    private static string? FirstCheck(string type, IReadOnlyDictionary<string, string> args) => type switch
    {
        FirstScript => $"test -x {args["path"]} && out=$(runuser -u student -- {args["path"]} {args["arg"]}) && test \"$out\" = \"{args["says"].Replace('+', ' ')}\"",
        FirstShebang => $"head -n 1 {args["path"]} | grep -Eqx \"#! ?((/usr)?/bin/bash|/usr/bin/env bash)( .*)?\"",
        _ => null,
    };
}
