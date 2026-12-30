namespace Veyra.Labs.Simulated;

/// <summary>
/// The database engine behind the simulated sqlite3. The program that hosts the simulator supplies it, so this library
/// needs no database of its own. A database file on the simulated server is text: a first line that says so, then the
/// SQL that builds it.
/// </summary>
public static class SimSqlite
{
    public const string Header = "SQLite format 3 (simulated)\n";

    /// <summary>What ".stats vmstep" prints before the work a statement took.</summary>
    public const string Steps = "VM-steps: ";

    /// <summary>Set once at startup. Without it the server has no sqlite3.</summary>
    public static ISimSqlite? Engine { get; set; }
}

/// <summary>Runs one sqlite3 command on a database held in memory, with no way out of it.</summary>
public interface ISimSqlite
{
    /// <summary>
    /// <paramref name="stored"/> is the file's text, or empty for a new one. <paramref name="commands"/> are what
    /// followed the file name; with none, <paramref name="input"/> is read line by line.
    /// </summary>
    SqliteRun Run(string stored, IReadOnlyList<string> options, IReadOnlyList<string> commands, string input);
}

/// <summary>What sqlite3 printed. <paramref name="Saved"/> is the file's new text, when the database changed.</summary>
public sealed record SqliteRun(string Output, string Error, int Code, string? Saved);

public sealed partial class SimCommands
{
    private Result Sqlite(List<string> args, string stdin, string user)
    {
        if (SimSqlite.Engine is not { } engine) return Unknown("sqlite3");
        var options = args.TakeWhile(a => a.StartsWith('-')).ToList();
        var rest = args.Skip(options.Count).ToList();
        if (rest.Count == 0 || rest.Count == 1 && stdin.Length == 0)
            return Fail("The simulated server has no sqlite prompt. Put the query after the file name: sqlite3 FILE 'SELECT ...'");
        var path = Full(rest[0]);
        var (stored, error) = Read(path, user);
        if (error == "No such file or directory") stored = "";
        else if (error is not null) return Fail($"Error: unable to open database \"{rest[0]}\": {error}");
        var commands = rest[1..];
        for (var i = 0; i < commands.Count; i++)
        {
            if (Included(commands[i], user) is not { } read) continue;
            if (read.Error is not null) return new Result("", 1, read.Error);
            commands[i] = read.Text;
        }
        if (commands.Count == 0 && stdin.Contains(".read "))
        {
            var lines = stdin.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (Included(lines[i], user) is not { } read) continue;
                if (read.Error is not null) return new Result("", 1, read.Error);
                lines[i] = read.Text;
            }
            stdin = string.Join('\n', lines);
        }
        var run = engine.Run(stored!, options, commands, stdin);
        if (run.Saved is not null && Write(path, run.Saved, user) is { } why)
            return new Result(run.Output, 8, why == "Permission denied"
                ? "Error: stepping, attempt to write a readonly database (8)\n"
                : $"Error: stepping, {why}\n");
        return new Result(run.Output, run.Code, run.Error);
    }

    /// <summary>What ".read FILE" stands for, or null for any other line.</summary>
    private (string Text, string? Error)? Included(string line, string user)
    {
        if (!line.StartsWith(".read ", StringComparison.Ordinal)) return null;
        var file = line[".read ".Length..].Trim().Trim('\'', '"');
        var (text, error) = Read(Full(file), user);
        return (text ?? "", error is null ? null : $"Error: cannot open \"{file}\"\n");
    }
}
