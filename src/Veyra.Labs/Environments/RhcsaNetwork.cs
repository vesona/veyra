namespace Veyra.Labs.Environments;

public static partial class RhcsaCatalog
{
    // Scripts for a real Rocky machine. Null when the name is not one of this area's.
    private static string? NetworkScript(string op, IReadOnlyDictionary<string, string> args) => null;
    private static string? NetworkCheck(string type, IReadOnlyDictionary<string, string> args) => null;
}
