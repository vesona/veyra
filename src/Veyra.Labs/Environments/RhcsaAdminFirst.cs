namespace Veyra.Labs.Environments;

// Checks of the guided first tasks that no other area already has, as scripts for a real Rocky machine.
public static partial class RhcsaCatalog
{
    // The script is run with one word, and has to say exactly the expected line. A "+" stands for a space.
    internal const string FirstScript = "rhcsa_first_script";

    private static string? FirstCheck(string type, IReadOnlyDictionary<string, string> args) => type == FirstScript
        ? $"test -x {args["path"]} && out=$(runuser -u student -- {args["path"]} {args["arg"]}) && test \"$out\" = \"{args["says"].Replace('+', ' ')}\""
        : null;
}
