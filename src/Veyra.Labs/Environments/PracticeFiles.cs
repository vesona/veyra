using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Veyra.Labs.Simulated;

namespace Veyra.Labs.Environments;

/// <summary>
/// Small files in the home folder of the person practising, for problems about files and folders. Paths are given from
/// that home folder, so one problem works on the simulated server and on a real lab VM, whose homes differ.
/// </summary>
public static class PracticeHome
{
    /// <summary>Who the terminal of a real lab VM signs in as (see the lab setup script).</summary>
    public const string VmUser = "veyralab";
    public const string VmHome = "/home/" + VmUser;
}

public static partial class OperationCatalog
{
    public const string InstallHomeFile = "install_home_file";

    /// <summary>A database made by SQL, for one with more rows than an exercise file should hold. Simulated server only.</summary>
    public const string InstallHomeDatabase = "install_home_database";

    private static bool ValidatePracticeFile(StepSpec step)
    {
        if (step.Op == InstallHomeDatabase)
        {
            Arg(step, "path", HomePathPattern());
            Arg(step, "sql", DatabaseTextPattern());
            return true;
        }
        if (step.Op != InstallHomeFile) return false;
        Arg(step, "path", HomePathPattern());
        Arg(step, "text", FileTextPattern());
        return true;
    }

    private static string HomeFileScript(StepSpec step)
    {
        var path = step.Args["path"];
        var parts = path.Split('/');
        var lines = new List<string> { "set -e" };
        // Each folder in turn, so that all of them belong to the learner and not only the last.
        for (var i = 1; i < parts.Length; i++)
            lines.Add($"install -d -m 755 -o {PracticeHome.VmUser} -g {PracticeHome.VmUser} {PracticeHome.VmHome}/{string.Join('/', parts[..i])}");
        var file = $"{PracticeHome.VmHome}/{path}";
        lines.Add(Put(file, step.Args["text"]));
        lines.Add($"chown {PracticeHome.VmUser}:{PracticeHome.VmUser} {file}");
        lines.Add($"chmod 644 {file}");
        return string.Join('\n', lines);
    }

    // Up to four names, none starting with a dot, so a path cannot leave the home folder.
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,40}(/[A-Za-z0-9][A-Za-z0-9._-]{0,40}){0,3}\z")] private static partial Regex HomePathPattern();
    // Plain printable text and new lines. It reaches a VM as base64, so no shell ever reads it.
    [GeneratedRegex(@"\A[ -~\n]{0,2000}\z")] private static partial Regex FileTextPattern();
    [GeneratedRegex(@"\A[ -~\n]{1,6000}\z")] private static partial Regex DatabaseTextPattern();
}

public static partial class OperationCatalog
{
    internal static bool IsHomePath(string path) => HomePathPattern().IsMatch(path);
}

public static partial class CheckCatalog
{
    private static CheckProbe? PracticeFileProbe(ConditionSpec check)
    {
        if (check.Type is not ("home_path_exists" or "home_path_gone" or "home_file_has_line" or "home_file_lacks_line" or "home_json_true" or "home_sql_true" or "home_sql_fast")) return null;
        var path = check.Args.GetValueOrDefault("path", "");
        if (!OperationCatalog.IsHomePath(path)) throw new InvalidDataException($"{check.Type} needs a path inside the home folder.");
        var full = $"{PracticeHome.VmHome}/{path}";
        if (check.Type == "home_path_exists") return new($"test -e {full} && echo yes", o => o.Trim() == "yes");
        if (check.Type == "home_path_gone") return new($"test -e {full} || echo yes", o => o.Trim() == "yes");
        if (check.Type == "home_json_true")
        {
            // The question is a jq filter written with the problem. It is asked of what the file means, so any layout passes.
            var ask = JqFilter.Compile(check.Args.GetValueOrDefault("filter", ""));
            return new($"cat {full}", o => Holds(o, ask));
        }
        if (check.Type == "home_sql_true")
        {
            // As above, with a query that answers 1 when the database is as it should be.
            var query = check.Args.GetValueOrDefault("query", "");
            return new($"cat {full}", o => SimSqlite.Engine?.Run(o, [], [query], "") is { Code: 0 } run && run.Output.Trim() == "1");
        }
        if (check.Type == "home_sql_fast") return FastQuery(check, full);
        var line = check.Args.GetValueOrDefault("line", "").Trim();
        if (line.Length == 0) throw new InvalidDataException($"{check.Type} needs a line.");
        // Where the program reading the file does not mind capitals, "ignoreCase" says so.
        var same = check.Args.GetValueOrDefault("ignoreCase") == "true" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Has(string output, string wanted) => output.Split('\n').Any(l => string.Equals(l.Trim(), wanted, same));
        // Read whole and compared here, so the line never reaches a shell. Spaces around it do not matter.
        if (check.Type == "home_file_has_line")
        {
            // "without" is a line that must not be there as well, so that one check can say both.
            var without = check.Args.GetValueOrDefault("without", "").Trim();
            return new($"cat {full}", o => Has(o, line) && (without.Length == 0 || !Has(o, without)));
        }
        // A missing or emptied file prints nothing, and does not pass for having had the line taken out.
        return new($"cat {full} 2>/dev/null", o => o.Trim().Length > 0 && !Has(o, line));
    }

    /// <summary>
    /// A query gives the right rows with little work, whichever index or wording makes it so. "query" is the SQL, or "file"
    /// is a file of the learner's that holds it. "answer" is a query with the right rows, "most" the steps it may take, and
    /// "before" may change the data first, so that an answer written down in advance does not pass. The database itself stays as it was.
    /// </summary>
    private static CheckProbe FastQuery(ConditionSpec check, string database)
    {
        string Arg(string name) => check.Args.GetValueOrDefault(name, "");
        var file = Arg("file");
        if (file.Length > 0 ? !OperationCatalog.IsHomePath(file) : Arg("query").Length == 0) throw new InvalidDataException("home_sql_fast needs a query, or a file inside the home folder.");
        if (Arg("answer").Length == 0 || !long.TryParse(Arg("most"), out var most)) throw new InvalidDataException("home_sql_fast needs an answer and the most steps.");
        string[] before = Arg("before") is { Length: > 0 } change ? [change] : [];
        if (file.Length == 0) return new($"cat {database}", stored => Fast(stored, Arg("query")));
        // The query comes first, and the first line of the database ends it.
        return new($"cat {PracticeHome.VmHome}/{file} && echo && cat {database}", o => o.IndexOf("\n" + SimSqlite.Header, StringComparison.Ordinal) is >= 0 and var at && Fast(o[(at + 1)..], o[..at]));

        bool Fast(string stored, string query)
        {
            if (SimSqlite.Engine is not { } engine) return false;
            var right = engine.Run(stored, [], [.. before, Arg("answer")], "");
            var run = engine.Run(stored, [], [.. before, ".stats vmstep", query], "");
            if (right.Code != 0 || run.Code != 0) return false;
            var lines = run.Output.Split('\n');
            var steps = lines.Where(l => l.StartsWith(SimSqlite.Steps, StringComparison.Ordinal)).Sum(l => long.Parse(l[SimSqlite.Steps.Length..]));
            return string.Join('\n', lines.Where(l => !l.StartsWith(SimSqlite.Steps, StringComparison.Ordinal))) == right.Output && steps <= most;
        }
    }

    // A file that is not sound JSON, or that the question does not fit, does not pass.
    private static bool Holds(string json, Func<JsonNode?, IEnumerable<JsonNode?>> ask)
    {
        if (JsonMistake.Find(json) is not null) return false;
        try
        {
            var answers = ask(JsonNode.Parse(json)).ToList();
            return answers.Count > 0 && answers.All(JqFilter.Truthy);
        }
        catch (Exception fault) when (fault is JqException or JsonException) { return false; }
    }
}
