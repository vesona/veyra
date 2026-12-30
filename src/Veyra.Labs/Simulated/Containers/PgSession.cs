using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>One psql session: statements, its own commands that start with a backslash, and how it prints an answer.</summary>
internal sealed class PgSession(PgCluster cluster, string database, string user)
{
    public bool StopOnError { get; init; }
    public bool Quiet { get; init; }
    public bool Bare { get; init; }
    public bool Unaligned { get; init; }
    public string Version { get; init; } = "18.7";
    public string Database { get; private set; } = database;
    /// <summary>What went wrong, each with the statement it went wrong in.</summary>
    public List<(string Error, string Statement)> Mistakes { get; } = [];

    private readonly StringBuilder _output = new(), _errors = new(), _both = new();
    // The state to go back to, while a transaction is open, and whether something in it failed.
    private string? _before;
    private bool _broken;

    private void Say(string text) { _output.Append(text); _both.Append(text); }
    private void Complain(string text) { _errors.Append(text); _both.Append(text); }

    private SimCommands.Result Done(int code)
    {
        // A transaction left open is not kept.
        if (_before is not null) cluster.TakeFrom(PgCluster.Read(_before));
        return new(_output.ToString(), code, _errors.ToString()) { Mixed = _errors.Length > 0 ? _both.ToString() : null };
    }

    /// <summary>"psql -c", once or several times. The exit status is that of the last one.</summary>
    public SimCommands.Result Commands(List<string> commands)
    {
        var code = 0;
        foreach (var command in commands)
        {
            code = 0;
            if (command.TrimStart().StartsWith('\\')) { if (!Own(command.Trim(), "")) code = 1; }
            else
            {
                // Several statements in one -c are one transaction: all of them or none.
                var before = cluster.Write();
                foreach (var statement in Statements(command))
                    if (!One(statement, "")) { cluster.TakeFrom(PgCluster.Read(before)); code = 1; break; }
            }
            if (code != 0 && StopOnError) break;
        }
        return Done(code);
    }

    /// <summary>A whole script. Unless it is told to stop, psql goes on after an error and still ends well.</summary>
    /// <param name="named">"psql:file.sql" when it is a file, for the messages.</param>
    public SimCommands.Result Script(string text, string named)
    {
        var lines = text.Split('\n');
        var statement = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var place = named.Length > 0 ? $"{named}:{i + 1}: " : "";
            if (!quoted && statement.ToString().Trim().Length == 0 && line.TrimStart().StartsWith('\\'))
            {
                if (!Own(line.Trim(), place) && StopOnError) return Done(3);
                if (_quit) break;
                continue;
            }
            if (!quoted && statement.ToString().Trim().Length == 0 && (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal))) continue;
            statement.Append(line).Append('\n');
            foreach (var letter in line.Split("--")[0]) if (letter == '\'') quoted = !quoted;
            if (quoted || !line.TrimEnd().EndsWith(';')) continue;
            foreach (var each in Statements(statement.ToString()))
            {
                bool fine;
                if (each.TrimStart().StartsWith("COPY ", StringComparison.OrdinalIgnoreCase) && each.Contains("FROM stdin", StringComparison.OrdinalIgnoreCase))
                {
                    var rows = new List<string>();
                    // A file that was cut short ends here without "\.", and psql takes the rows it has.
                    while (++i < lines.Length && lines[i].TrimEnd('\r') != "\\." && !(i == lines.Length - 1 && lines[i].Length == 0)) rows.Add(lines[i].TrimEnd('\r'));
                    fine = Told(cluster.Copy(Database, each, rows), each, named.Length > 0 ? $"{named}:{i + 1}: " : "");
                }
                else fine = One(each, place);
                if (!fine && StopOnError) return Done(3);
            }
            statement.Clear();
        }
        foreach (var each in Statements(statement.ToString()))
            if (!One(each, "") && StopOnError) return Done(3);
        return Done(0);
    }

    private bool _quit;

    /// <summary>What was typed at the prompt, once it ends in a semicolon.</summary>
    public (string Said, bool Over) Typed(string text)
    {
        _output.Clear(); _errors.Clear(); _both.Clear();
        if (text.TrimStart().StartsWith('\\')) Own(text.Trim(), "");
        else foreach (var each in Statements(text)) One(each, "");
        return (_both.ToString(), _quit);
    }

    // Parted at the semicolons that are not inside quotes.
    private static List<string> Statements(string text)
    {
        var all = new List<string>();
        var (start, quoted) = (0, false);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\'') quoted = !quoted;
            else if (!quoted && text[i] == '-' && i + 1 < text.Length && text[i + 1] == '-') { i = text.IndexOf('\n', i) is >= 0 and var end ? end : text.Length; continue; }
            if (quoted || text[i] != ';') continue;
            all.Add(text[start..i]);
            start = i + 1;
        }
        if (start < text.Length) all.Add(text[start..]);
        return [.. all.Where(s => s.Trim().Length > 0).Select(s => s.TrimStart())];
    }

    private bool One(string statement, string place)
    {
        var word = statement.Trim().ToLowerInvariant();
        if (word is "commit" or "end" or "rollback" && _before is not null)
        {
            if (word == "rollback" || _broken) cluster.TakeFrom(PgCluster.Read(_before));
            Say(word == "rollback" || _broken ? "ROLLBACK\n" : "COMMIT\n");
            (_before, _broken) = (null, false);
            return true;
        }
        if (_broken) return Told(new("", "current transaction is aborted, commands ignored until end of transaction block"), statement, place);
        if (word is "begin" or "start transaction" or "begin transaction") _before ??= cluster.Write();
        return Told(cluster.Run(Database, statement, user), statement, place);
    }

    private bool Told(PgAnswer answer, string statement, string place)
    {
        if (answer.Error is { } wrong)
        {
            Mistakes.Add((wrong, statement));
            Complain($"{place}ERROR:  {wrong}\n");
            _broken = _before is not null;
            return false;
        }
        if (answer.Notice.Length > 0) Complain(place + answer.Notice);
        if (answer.Columns is not null) Say(Table(answer));
        else if (answer.Tag.Length > 0 && !Quiet) Say(answer.Tag + "\n");
        return true;
    }

    private string Table(PgAnswer answer)
    {
        var columns = answer.Columns!;
        if (Unaligned)
            return (Bare ? "" : string.Join('|', columns.Select(c => c.Name)) + "\n") + string.Concat(answer.Rows.Select(r => string.Join('|', r.Select(v => v ?? "")) + "\n"))
                + (Bare ? "" : $"({answer.Rows.Count} row{(answer.Rows.Count == 1 ? "" : "s")})\n");
        var wide = columns.Select((c, i) => Math.Max(c.Name.Length, answer.Rows.Select(r => r[i]?.Length ?? 0).DefaultIfEmpty(0).Max())).ToList();
        var text = new StringBuilder();
        if (!Bare)
        {
            text.Append(string.Join('|', columns.Select((c, i) => $" {Centred(c.Name, wide[i])} "))).Append('\n').Append(string.Join('+', wide.Select(w => new string('-', w + 2)))).Append('\n');
        }
        foreach (var row in answer.Rows)
            text.Append(string.Join('|', row.Select((v, i) => columns[i].Number ? $" {(v ?? "").PadLeft(wide[i])} " : i == row.Length - 1 ? $" {v}" : $" {(v ?? "").PadRight(wide[i])} ")).TrimEnd('\n') + "\n");
        return text.Append(Bare ? "\n" : $"({answer.Rows.Count} row{(answer.Rows.Count == 1 ? "" : "s")})\n\n").ToString();
    }

    private static string Centred(string text, int wide) => (new string(' ', (wide - text.Length) / 2) + text).PadRight(wide);

    // The commands of psql itself.
    private bool Own(string line, string place)
    {
        var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var name = words.ElementAtOrDefault(1)?.TrimEnd(';').Replace("public.", "");
        var held = cluster.Database(Database)!;
        switch (words[0].TrimEnd(';', '+'))
        {
            case "\\restrict" or "\\unrestrict" or "\\set" or "\\pset" or "\\timing" or "\\x" or "\\encoding" or "\\echo": return true;
            case "\\q": _quit = true; return true;
            case "\\c" or "\\connect":
                if (name is null) Say($"You are now connected to database \"{Database}\" as user \"{user}\".\n");
                else if (cluster.Database(name) is null) { Complain($"{place}\\connect: connection to server on socket \"/var/run/postgresql/.s.PGSQL.5432\" failed: FATAL:  database \"{name}\" does not exist\n"); return false; }
                else { Database = name; Say($"You are now connected to database \"{name}\" as user \"{user}\".\n"); }
                return true;
            case "\\dt" or "\\d" when name is null:
                List<string?[]> rows = [.. held.Tables.Select(t => new[] { "public", t.Name, "table", t.Owner })];
                if (words[0].StartsWith("\\d", StringComparison.Ordinal) && !words[0].StartsWith("\\dt", StringComparison.Ordinal)) rows.AddRange(held.Sequences.Keys.Where(s => s[0] != ' ').Select(s => new[] { "public", s, "sequence", held.Owner }));
                if (rows.Count == 0) { Complain(words[0].StartsWith("\\dt", StringComparison.Ordinal) ? "Did not find any tables.\n" : "Did not find any relations.\n"); return true; }
                Titled(words[0].StartsWith("\\dt", StringComparison.Ordinal) ? "List of tables" : "List of relations", ["Schema", "Name", "Type", "Owner"], rows);
                return true;
            case "\\d" or "\\dt":
                if (held.Table(name!) is not { } table) { Complain($"Did not find any relation named \"{name}\".\n"); return false; }
                Titled($"Table \"public.{table.Name}\"", ["Column", "Type", "Collation", "Nullable", "Default"], [.. table.Columns.Select(c => new[] { c.Name, c.Type, "", c.Required ? "not null" : "", c.Sequence is null ? "" : $"nextval('{c.Sequence}'::regclass)" })], count: false);
                if (table.Primary is not null) Say($"Indexes:\n    \"{table.Name}_pkey\" PRIMARY KEY, btree ({table.Primary})\n");
                Say("\n");
                return true;
            case "\\l":
                Titled("List of databases", ["Name", "Owner", "Encoding", "Locale Provider", "Collate", "Ctype"],
                    [.. cluster.Databases.Select(d => (d.Name, d.Owner)).Concat([("template0", cluster.Databases[0].Owner), ("template1", cluster.Databases[0].Owner)]).OrderBy(d => d.Item1, StringComparer.Ordinal).Select(d => new[] { d.Item1, d.Item2, "UTF8", "libc", "en_US.utf8", "en_US.utf8" })]);
                return true;
            case "\\du" or "\\dg":
                Titled("List of roles", ["Role name", "Attributes"], [.. cluster.Roles.Keys.Select((r, i) => new[] { r, i == 0 ? "Superuser, Create role, Create DB, Replication, Bypass RLS" : "" })], count: false);
                Say("\n");
                return true;
            case "\\conninfo": Say($"You are connected to database \"{Database}\" as user \"{user}\" via socket in \"/var/run/postgresql\" at port \"5432\".\n"); return true;
            case "\\?": Say("The simulated psql has \\dt, \\d NAME, \\l, \\du, \\c NAME, \\conninfo and \\q, and SQL that ends in a semicolon.\n"); return true;
            default: Complain($"{place}invalid command {words[0]}\nTry \\? for help.\n"); return false;
        }
    }

    private void Titled(string title, string[] columns, List<string?[]> rows, bool count = true)
    {
        var table = Table(new("") { Columns = [.. columns.Select(c => (c, false))], Rows = rows });
        if (!Bare && !Unaligned)
        {
            var wide = table.Split('\n')[0].Length;
            Say((title.Length < wide ? new string(' ', (wide - title.Length) / 2) + title : title) + "\n");
        }
        if (!count) table = table[..(table.TrimEnd().LastIndexOf('\n') + 1)];
        Say(table);
    }
}
