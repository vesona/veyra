namespace Veyra.Labs.Simulated;

/// <summary>
/// Lines the practice server's own prompt cannot read, such as a here-document or "case", run by the same bash
/// interpreter that runs script files. What they change on the server stays; a "cd" or variable inside them does not.
/// </summary>
public sealed partial class SimCommands
{
    /// <summary>What has been typed at the terminal, which "history" shows.</summary>
    internal IReadOnlyList<string> TypedLines { get; set; } = [];

    private Result HistoryCommand(List<string> args)
    {
        var last = args is [var number] && int.TryParse(number, out var n) && n >= 0 ? n : TypedLines.Count;
        var skip = Math.Max(0, TypedLines.Count - last);
        return new Result(string.Concat(TypedLines.Skip(skip).Select((h, i) => $"{skip + i + 1,5}  {h}\n")));
    }

    private Result? FullShell(string line, string user)
    {
        var needed = BashInput.HasHereDocument(line)
            || Statements(line).Any(s => Lacking(s) is { } lacking && lacking != "functions")
            || ChangedParameter().IsMatch(Quoted().Replace(line, "''"));
        if (!needed || Nesting > 0) return null;

        var home = HomeOf(user);
        var variables = string.Concat(_variables.Select(v => $"{v.Key}={ShellQuote(v.Value)}; "));
        var opening = $"cd {ShellQuote(Cwd)}; export HOME={ShellQuote(home)} USER={ShellQuote(user)}; {variables}";
        var host = new SimScriptHost(machine, Child(), user, "", Spent);
        var run = host.Run(opening + line);
        _status = run.Code;
        return new Result(run.Output, run.Code, run.Error) { Mixed = run.Error.Length > 0 ? host.InOrder : null };
    }

    private static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";
}
