namespace Veyra.Labs.Environments;

public static partial class RhcsaCatalog
{
    // One line for each group of tasks, so that a new group is one new line.
    private static string? AdminScript(string op, IReadOnlyDictionary<string, string> args) =>
        AccountsScript(op, args)
        ?? SoftwareScript(op, args)
        ?? SystemScript(op, args)
        ?? SelinuxScript(op, args)
        ?? ToolsScript(op, args)
        ?? CombinedScript(op, args)
        ?? DepthScript(op, args)
        ?? BrokenScript(op, args)
        ?? CoverScript(op, args)
        ?? MockScript(op, args);

    private static string? AdminCheck(string type, IReadOnlyDictionary<string, string> args) =>
        AccountsCheck(type, args)
        ?? SoftwareCheck(type, args)
        ?? SystemCheck(type, args)
        ?? SelinuxCheck(type, args)
        ?? ToolsCheck(type, args)
        ?? CombinedCheck(type, args)
        ?? DepthCheck(type, args)
        ?? FirstCheck(type, args)
        ?? BrokenCheck(type, args)
        ?? CoverCheck(type, args)
        ?? MockCheck(type, args);
}
