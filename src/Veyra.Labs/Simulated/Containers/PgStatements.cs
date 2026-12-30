using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>The SQL the simulated PostgreSQL understands: one statement at a time.</summary>
internal sealed partial class PgCluster
{
    // Kind: w word, q quoted name, s 'text', n number, p sign.
    private readonly record struct Piece(char Kind, string Text, int At);

    private sealed class Wrong(string message, int at = -1) : Exception(message)
    {
        public int At { get; } = at;
    }

    [GeneratedRegex("""\s+|--[^\n]*|/\*.*?\*/|(?<s>'(?:[^']|'')*')|(?<q>"[^"]+")|(?<w>[A-Za-z_][A-Za-z0-9_]*)|(?<n>-?\d+(?:\.\d+)?)|(?<p>::|<>|!=|<=|>=|\|\||.)""", RegexOptions.Singleline)]
    private static partial Regex Pieces();

    private static List<Piece> Cut(string sql)
    {
        var pieces = new List<Piece>();
        foreach (Match m in Pieces().Matches(sql))
            if (m.Groups["s"].Success) pieces.Add(new('s', m.Value[1..^1].Replace("''", "'"), m.Index));
            else if (m.Groups["q"].Success) pieces.Add(new('q', m.Value[1..^1], m.Index));
            else if (m.Groups["w"].Success) pieces.Add(new('w', m.Value.ToLowerInvariant(), m.Index));
            else if (m.Groups["n"].Success) pieces.Add(new('n', m.Value, m.Index));
            else if (m.Groups["p"].Success) pieces.Add(new('p', m.Value, m.Index));
        return pieces;
    }

    /// <summary>Walks through the pieces of one statement.</summary>
    private sealed class Reader(List<Piece> pieces, string sql)
    {
        private int _at;
        public Piece Now => _at < pieces.Count ? pieces[_at] : new('e', "", sql.Length);
        public bool End => Now.Kind == 'e' || Now is { Kind: 'p', Text: ";" };
        public Piece Take() { var now = Now; _at++; return now; }
        /// <summary>The word that was read this many words ago.</summary>
        public string Before(int words) => pieces[_at - words].Text;
        public bool Is(params string[] words)
        {
            for (var i = 0; i < words.Length; i++)
                if (_at + i >= pieces.Count || pieces[_at + i].Kind is 's' or 'q' || pieces[_at + i].Text != words[i]) return false;
            _at += words.Length;
            return true;
        }
        public void Need(string word)
        {
            if (!Is(word)) throw Unexpected();
        }
        public Wrong Unexpected() => new(End ? "syntax error at end of input" : $"syntax error at or near \"{(Now.Kind == 's' ? $"'{Now.Text}'" : sql.Substring(Now.At, Math.Min(Now.Text.Length, sql.Length - Now.At)))}\"", Now.At);
        /// <summary>A name, whose "public." is left out.</summary>
        public Piece Name()
        {
            if (Now.Kind is not ('w' or 'q')) throw Unexpected();
            var name = Take();
            return Now is { Kind: 'p', Text: "." } && name.Text is "public" or "pg_catalog" && Is(".") ? Name() : name;
        }
        public void Rest() { while (!End) _at++; }
    }

    public PgAnswer Run(string database, string sql, string user)
    {
        try { return Statement(database, sql, user); }
        catch (Wrong wrong) { return new("", wrong.Message + (wrong.At < 0 ? "" : Pointer(sql, wrong.At))); }
    }

    // "LINE 1: ..." and a mark under the word the server stumbled over.
    private static string Pointer(string sql, int at)
    {
        at = Math.Min(at, sql.Length);
        var line = sql[..at].Count(c => c == '\n');
        var start = at == 0 ? 0 : sql.LastIndexOf('\n', at - 1) + 1;
        var end = sql.IndexOf('\n', at) is >= 0 and var stop ? stop : sql.Length;
        return $"\nLINE {line + 1}: {sql[start..end]}\n{new string(' ', $"LINE {line + 1}: ".Length + at - start)}^";
    }

    private static Wrong NoTable(Piece name) => new($"relation \"{name.Text}\" does not exist", name.At);

    private PgAnswer Statement(string name, string sql, string user)
    {
        var database = Database(name) ?? throw new Wrong($"database \"{name}\" does not exist");
        var read = new Reader(Cut(sql), sql);
        if (read.End) return new("");
        if (read.Is("select")) return Select(database, read, user);
        if (read.Is("insert", "into")) return Insert(database, read);
        if (read.Is("delete", "from"))
        {
            var table = database.Table(read.Name() is var asked ? asked.Text : "") ?? throw NoTable(asked);
            var where = Where(table, read);
            Finished(read);
            return new($"DELETE {table.Rows.RemoveAll(r => where(r))}");
        }
        if (read.Is("update")) return Update(database, read);
        if (read.Is("truncate"))
        {
            read.Is("table");
            read.Is("only");
            var tables = new List<PgTable>();
            do tables.Add(database.Table(read.Name() is var asked ? asked.Text : "") ?? throw NoTable(asked)); while (read.Is(","));
            foreach (var table in tables)
            {
                table.Rows.Clear();
                if (sql.Contains("restart identity", StringComparison.OrdinalIgnoreCase))
                    foreach (var column in table.Columns.Where(c => c.Sequence is not null)) database.Sequences[column.Sequence!] = 1;
            }
            return new("TRUNCATE TABLE");
        }
        if (read.Is("create")) return Create(database, read, user);
        if (read.Is("drop")) return Drop(database, read);
        if (read.Is("alter")) return Alter(database, read, sql);
        foreach (var word in (string[])["set", "begin", "commit", "rollback", "grant", "revoke", "comment", "analyze", "vacuum", "reset", "checkpoint"])
            if (read.Is(word)) return new(word.ToUpperInvariant());
        if (read.Is("start", "transaction")) return new("START TRANSACTION");
        if (read.Is("end")) return new("COMMIT");
        throw read.Now.Text is "with" or "explain" or "show" or "do" or "copy" or "table" or "values" or "merge" or "lock"
            ? new Wrong($"the simulated database does not have {read.Now.Text.ToUpperInvariant()}") : read.Unexpected();
    }

    private static void Finished(Reader read)
    {
        if (!read.End) throw read.Unexpected();
    }

    // ---- reading -----------------------------------------------------------------------------

    private PgAnswer Select(PgDatabase database, Reader read, string user)
    {
        // Each column to show: its heading, whether it is a number, and how it comes out of a row, or of all of them.
        var show = new List<(string Name, bool Number, Func<PgTable?, List<string?[]>, string?[]?, string?> Value, bool Whole)>();
        var shown = new List<string>();
        var all = false;
        do
        {
            if (read.Is("*")) { all = true; continue; }
            var from = read.Now.Text;
            show.Add(Item(database, read, user));
            // max(id) is a number and min(text) is not: it depends on the column.
            shown.Add(show[^1].Name is "max" or "min" ? read.Before(2) : from);
            if (read.Is("as")) show[^1] = show[^1] with { Name = read.Take().Text };
        }
        while (read.Is(","));
        PgTable? table = null;
        List<string?[]> rows = [[]];
        if (read.Is("from"))
        {
            var asked = read.Name();
            // Who is connected is nobody just now: the app opens a connection for each request.
            if (asked.Text == "pg_stat_activity") { read.Rest(); return new("SELECT 0") { Columns = [.. show.Select(s => (s.Name, s.Number))] }; }
            table = database.Table(asked.Text) ?? throw NoTable(asked);
            var where = Where(table, read);
            rows = [.. table.Rows.Where(where)];
            if (read.Is("order", "by"))
            {
                IOrderedEnumerable<string?[]>? sorted = null;
                do
                {
                    var column = Column(table, read.Name());
                    var down = read.Is("desc");
                    if (!down) read.Is("asc");
                    var number = Numeric(table.Columns[column]);
                    Comparer<string?> order = Comparer<string?>.Create((a, b) => Compare(a, b, number));
                    sorted = (sorted, down) switch
                    {
                        (null, false) => rows.OrderBy(r => r[column], order), (null, true) => rows.OrderByDescending(r => r[column], order),
                        (_, false) => sorted.ThenBy(r => r[column], order), _ => sorted.ThenByDescending(r => r[column], order),
                    };
                }
                while (read.Is(","));
                rows = [.. sorted];
            }
            if (read.Is("limit")) rows = [.. rows.Take(int.Parse(read.Take().Text, CultureInfo.InvariantCulture))];
            if (read.Is("offset")) rows = [.. rows.Skip(int.Parse(read.Take().Text, CultureInfo.InvariantCulture))];
        }
        Finished(read);
        for (var i = 0; i < show.Count; i++)
            if (table?.Columns.Find(c => c.Name == shown[i]) is { } known) show[i] = show[i] with { Number = Numeric(known) };
        if (all)
        {
            if (table is null) throw new Wrong("SELECT * with no tables specified is not valid");
            show.InsertRange(0, table.Columns.Select((c, i) => (c.Name, Numeric(c), (Func<PgTable?, List<string?[]>, string?[]?, string?>)((_, _, r) => r![i]), false)));
        }
        var values = show.Exists(s => s.Whole) ? [[.. show.Select(s => s.Value(table, rows, rows.FirstOrDefault()))]] : rows.Select(r => show.Select(s => s.Value(table, rows, r)).ToArray()).ToList();
        return new($"SELECT {values.Count}") { Columns = [.. show.Select(s => (s.Name, s.Number))], Rows = values };
    }

    private (string, bool, Func<PgTable?, List<string?[]>, string?[]?, string?>, bool) Item(PgDatabase database, Reader read, string user)
    {
        if (read.Now.Kind is 'n' or 's')
        {
            var given = read.Take();
            return ("?column?", given.Kind == 'n', (_, _, _) => given.Text, false);
        }
        var name = read.Name();
        if (!read.Is("("))
        {
            if (name.Text is "current_user" or "user") return ("current_user", false, (_, _, _) => user, false);
            return (name.Text, false, (table, _, row) => row![Column(table, name)], false);
        }
        var inside = new List<Piece>();
        while (!read.End && !read.Is(")")) inside.Add(read.Take());
        switch (name.Text)
        {
            case "count": return ("count", true, (_, rows, _) => rows.Count.ToString(CultureInfo.InvariantCulture), true);
            case "max" or "min" when inside.Count == 1:
                return (name.Text, true, (table, rows, _) =>
                {
                    var at = Column(table, inside[0]);
                    var values = rows.Select(r => r[at]).Where(v => v is not null).Order(Comparer<string?>.Create((a, b) => Compare(a, b, Numeric(table!.Columns[at])))).ToList();
                    return name.Text == "max" ? values.LastOrDefault() : values.FirstOrDefault();
                }, true);
            case "version": return ("version", false, (_, _, _) => "PostgreSQL (simulated)", false);
            case "current_database": return ("current_database", false, (_, _, _) => database.Name, false);
            case "now": return ("now", false, (_, _, _) => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.ffffff+00", CultureInfo.InvariantCulture), false);
            case "set_config": return ("set_config", false, (_, _, _) => "", false);
            case "pg_terminate_backend": return ("pg_terminate_backend", false, (_, _, _) => "t", false);
            case "setval" when inside.Count >= 3:
                var sequence = inside[0].Text.Replace("public.", "");
                if (!database.Sequences.ContainsKey(sequence)) throw new Wrong($"relation \"{inside[0].Text}\" does not exist");
                database.Sequences[sequence] = long.Parse(inside[2].Text, CultureInfo.InvariantCulture) + (inside.Count > 4 && inside[4].Text == "false" ? 0 : 1);
                return ("setval", true, (_, _, _) => inside[2].Text, false);
            default: throw new Wrong($"the simulated database does not have the function {name.Text}()");
        }
    }

    private static int Column(PgTable? table, Piece name) =>
        table?.Columns.FindIndex(c => c.Name == name.Text) is >= 0 and var at ? at : throw new Wrong($"column \"{name.Text}\" does not exist", name.At);

    private static bool Numeric(PgColumn column) => column.Type is "integer" or "bigint" or "smallint" or "numeric" or "real" or "double precision";

    private static int Compare(string? a, string? b, bool number) => a is null || b is null ? (a is null).CompareTo(b is null)
        : number && decimal.TryParse(a, CultureInfo.InvariantCulture, out var x) && decimal.TryParse(b, CultureInfo.InvariantCulture, out var y) ? x.CompareTo(y) : string.CompareOrdinal(a, b);

    private static Func<string?[], bool> Where(PgTable table, Reader read)
    {
        if (!read.Is("where")) return _ => true;
        var tests = new List<Func<string?[], bool>>();
        do
        {
            var at = Column(table, read.Name());
            var number = Numeric(table.Columns[at]);
            if (read.Is("is", "not", "null")) { tests.Add(r => r[at] is not null); continue; }
            if (read.Is("is", "null")) { tests.Add(r => r[at] is null); continue; }
            var sign = read.Take().Text;
            if (sign is not ("=" or "<>" or "!=" or "<" or ">" or "<=" or ">=" or "like" or "ilike") || read.Now.Kind is not ('s' or 'n')) throw read.Unexpected();
            var given = read.Take().Text;
            tests.Add(r => r[at] is { } held && sign switch
            {
                "=" => Compare(held, given, number) == 0, "<>" or "!=" => Compare(held, given, number) != 0,
                "<" => Compare(held, given, number) < 0, ">" => Compare(held, given, number) > 0, "<=" => Compare(held, given, number) <= 0, ">=" => Compare(held, given, number) >= 0,
                _ => Regex.IsMatch(held, "\\A" + Regex.Escape(given).Replace("%", ".*").Replace("_", ".") + "\\z", RegexOptions.Singleline | (sign == "ilike" ? RegexOptions.IgnoreCase : 0), SimMachine.LongestMatch),
            });
        }
        while (read.Is("and"));
        return row => tests.TrueForAll(t => t(row));
    }

    // ---- changing rows -----------------------------------------------------------------------

    private static PgAnswer Insert(PgDatabase database, Reader read)
    {
        var asked = read.Name();
        var table = database.Table(asked.Text) ?? throw NoTable(asked);
        var columns = new List<int>();
        if (read.Is("("))
        {
            do columns.Add(Column(table, read.Name() is var each && table.Columns.Exists(c => c.Name == each.Text) ? each
                : throw new Wrong($"column \"{each.Text}\" of relation \"{table.Name}\" does not exist", each.At))); while (read.Is(","));
            read.Need(")");
        }
        else columns = [.. Enumerable.Range(0, table.Columns.Count)];
        read.Need("values");
        var rows = new List<string?[]>();
        do
        {
            read.Need("(");
            var values = new List<string?>();
            var defaults = new List<int>();
            do
            {
                if (read.Is("default")) defaults.Add(values.Count);
                values.Add(read.Now.Kind is 's' or 'n' ? read.Take().Text : read.Is("null") || defaults.Contains(values.Count) ? null : read.Is("true") ? "t" : read.Is("false") ? "f" : throw read.Unexpected());
            }
            while (read.Is(","));
            read.Need(")");
            if (values.Count > columns.Count) throw new Wrong("INSERT has more expressions than target columns");
            var row = new string?[table.Columns.Count];
            for (var i = 0; i < table.Columns.Count; i++)
                if (columns.IndexOf(i) is >= 0 and var given && given < values.Count && !defaults.Contains(given)) row[i] = values[given];
                else if (table.Columns[i].Sequence is { } sequence) row[i] = (database.Sequences[sequence]++).ToString(CultureInfo.InvariantCulture);
            rows.Add(row);
        }
        while (read.Is(","));
        Finished(read);
        AddRows(table, rows);
        return new($"INSERT 0 {rows.Count}");
    }

    // All of them or none, as the server does it.
    private static void AddRows(PgTable table, List<string?[]> rows)
    {
        var key = table.Primary is { } primary ? table.Columns.FindIndex(c => c.Name == primary) : -1;
        var taken = key < 0 ? [] : table.Rows.Select(r => r[key]).ToHashSet();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Length; i++)
            {
                if (row[i] is null && table.Columns[i].Required) throw new Wrong($"null value in column \"{table.Columns[i].Name}\" of relation \"{table.Name}\" violates not-null constraint");
                if (row[i] is { } value && table.Columns[i].Type is "integer" or "bigint" && !long.TryParse(row[i], CultureInfo.InvariantCulture, out _)) throw new Wrong($"invalid input syntax for type {table.Columns[i].Type}: \"{row[i]}\"");
            }
            if (key >= 0 && !taken.Add(row[key])) throw new Wrong($"duplicate key value violates unique constraint \"{table.Name}_pkey\"\nDETAIL:  Key ({table.Primary})=({row[key]}) already exists.");
        }
        table.Rows.AddRange(rows);
    }

    /// <summary>The rows after "COPY table (columns) FROM stdin".</summary>
    public PgAnswer Copy(string database, string sql, List<string> lines)
    {
        try
        {
            var read = new Reader(Cut(sql), sql);
            read.Need("copy");
            var asked = read.Name();
            var table = Database(database)!.Table(asked.Text) ?? throw new Wrong($"relation \"{asked.Text}\" does not exist");
            var columns = new List<int>();
            if (read.Is("(")) do columns.Add(Column(table, read.Name())); while (read.Is(","));
            else columns = [.. Enumerable.Range(0, table.Columns.Count)];
            var rows = new List<string?[]>();
            foreach (var line in lines)
            {
                var values = line.Split('\t');
                if (values.Length != columns.Count) throw new Wrong(values.Length < columns.Count ? $"missing data for column \"{table.Columns[columns[values.Length]].Name}\"" : "extra data after last expected column");
                var row = new string?[table.Columns.Count];
                for (var i = 0; i < values.Length; i++) row[columns[i]] = values[i] == "\\N" ? null : values[i].Replace("\\t", "\t").Replace("\\n", "\n").Replace("\\\\", "\\");
                rows.Add(row);
            }
            try { AddRows(table, rows); }
            catch (Wrong wrong) { throw new Wrong(wrong.Message + $"\nCONTEXT:  COPY {table.Name}, line 1"); }
            return new($"COPY {rows.Count}");
        }
        catch (Wrong wrong) { return new("", wrong.Message); }
    }

    private static PgAnswer Update(PgDatabase database, Reader read)
    {
        var asked = read.Name();
        var table = database.Table(asked.Text) ?? throw NoTable(asked);
        read.Need("set");
        var sets = new List<(int Column, string? Value)>();
        do
        {
            var column = Column(table, read.Name());
            read.Need("=");
            sets.Add((column, read.Is("null") ? null : read.Now.Kind is 's' or 'n' ? read.Take().Text : throw read.Unexpected()));
        }
        while (read.Is(","));
        var where = Where(table, read);
        Finished(read);
        var changed = table.Rows.Where(where).ToList();
        foreach (var row in changed) foreach (var (column, value) in sets) row[column] = value;
        return new($"UPDATE {changed.Count}");
    }

    // ---- making and removing -----------------------------------------------------------------

    private PgAnswer Create(PgDatabase database, Reader read, string user)
    {
        if (read.Is("database"))
        {
            var name = read.Name();
            if (Database(name.Text) is not null) throw new Wrong($"database \"{name.Text}\" already exists");
            var owner = user;
            while (!read.End)
                if (read.Is("owner")) { read.Is("="); owner = read.Name().Text; }
                else read.Take();
            if (!Roles.ContainsKey(owner)) throw new Wrong($"role \"{owner}\" does not exist");
            Databases.Add(new() { Name = name.Text, Owner = owner });
            return new("CREATE DATABASE");
        }
        if (read.Is("user") || read.Is("role"))
        {
            var name = read.Name();
            if (Roles.ContainsKey(name.Text)) throw new Wrong($"role \"{name.Text}\" already exists");
            var password = "";
            while (!read.End)
                if (read.Is("password")) password = read.Take().Text;
                else read.Take();
            Roles[name.Text] = password;
            return new("CREATE ROLE");
        }
        if (read.Is("schema"))
        {
            var anyway = read.Is("if", "not", "exists");
            var name = read.Name();
            if (name.Text != "public") throw new Wrong("the simulated database has only the schema public");
            return anyway || database.Sequences.Remove(NoSchema) ? new("CREATE SCHEMA") : throw new Wrong("schema \"public\" already exists");
        }
        if (read.Is("extension")) { read.Rest(); return new("CREATE EXTENSION"); }
        if (read.Is("sequence"))
        {
            var name = read.Name();
            if (database.Sequences.ContainsKey(name.Text)) throw new Wrong($"relation \"{name.Text}\" already exists");
            database.Sequences[name.Text] = 1;
            return new("CREATE SEQUENCE");
        }
        if (!read.Is("table")) throw read.Now.Text is "index" or "unique" or "view" or "function" or "type" or "trigger" ? new Wrong($"the simulated database does not have CREATE {read.Now.Text.ToUpperInvariant()}") : read.Unexpected();
        var ifMissing = read.Is("if", "not", "exists");
        var called = read.Name();
        if (database.Sequences.ContainsKey(NoSchema)) throw new Wrong("no schema has been selected to create in", called.At);
        if (database.Table(called.Text) is not null)
            return ifMissing ? new("CREATE TABLE") { Notice = $"NOTICE:  relation \"{called.Text}\" already exists, skipping\n" } : throw new Wrong($"relation \"{called.Text}\" already exists");
        var table = new PgTable { Name = called.Text, Owner = user };
        read.Need("(");
        do
        {
            if (read.Is("primary", "key", "(")) { table.Primary = read.Name().Text; read.Need(")"); continue; }
            var column = new PgColumn { Name = read.Name().Text };
            var type = read.Name();
            column.Type = type.Text switch
            {
                "serial" or "int" or "int4" or "integer" => "integer", "bigserial" or "int8" or "bigint" => "bigint", "text" => "text", "bool" or "boolean" => "boolean", "date" => "date",
                "numeric" or "real" or "smallint" or "uuid" or "json" or "jsonb" or "timestamptz" => type.Text, "timestamp" => "timestamp without time zone", "varchar" or "character" => "character varying",
                _ => throw new Wrong($"type \"{type.Text}\" does not exist", type.At),
            };
            if (type.Text is "serial" or "bigserial") (column.Required, column.Sequence) = (true, $"{table.Name}_{column.Name}_seq");
            while (!read.End && read.Now is not { Kind: 'p', Text: "," or ")" })
                if (read.Is("primary", "key")) (table.Primary, column.Required) = (column.Name, true);
                else if (read.Is("not", "null")) column.Required = true;
                else if (read.Is("(")) { while (!read.End && !read.Is(")")) read.Take(); }
                else if (read.Now.Text is "varying" or "null" or "unique" or "with" or "without" or "time" or "zone" or "generated" or "always" or "by" or "as" or "identity" or "default" or "now")
                {
                    if (read.Take().Text == "identity") (column.Required, column.Sequence) = (true, $"{table.Name}_{column.Name}_seq");
                }
                else throw read.Unexpected();
            table.Columns.Add(column);
        }
        while (read.Is(","));
        read.Need(")");
        foreach (var column in table.Columns.Where(c => c.Sequence is not null)) database.Sequences[column.Sequence!] = 1;
        database.Tables.Add(table);
        return new("CREATE TABLE");
    }

    // Kept among the sequences while "DROP SCHEMA public" has taken the only place tables can lie in.
    private const string NoSchema = " no schema";

    private PgAnswer Drop(PgDatabase database, Reader read)
    {
        var what = read.Take().Text;
        if (what is not ("table" or "sequence" or "database" or "schema" or "role" or "user")) throw new Wrong($"the simulated database does not have DROP {what.ToUpperInvariant()}");
        var ifThere = read.Is("if", "exists");
        var names = new List<Piece>();
        do names.Add(read.Name()); while (read.Is(","));
        read.Rest();
        var notice = "";
        foreach (var name in names)
        {
            var gone = false;
            if (what == "table" && database.Table(name.Text) is { } table)
            {
                foreach (var column in table.Columns.Where(c => c.Sequence is not null)) database.Sequences.Remove(column.Sequence!);
                gone = database.Tables.Remove(table);
            }
            else if (what == "sequence" && database.Sequences.ContainsKey(name.Text))
            {
                if (database.Tables.SelectMany(t => t.Columns.Where(c => c.Sequence == name.Text).Select(c => (t, c))).FirstOrDefault() is { t: not null } user)
                    throw new Wrong($"cannot drop sequence {name.Text} because other objects depend on it\nDETAIL:  default value for column {user.c.Name} of table {user.t.Name} depends on sequence {name.Text}\nHINT:  Use DROP ... CASCADE to drop the dependent objects too.");
                gone = database.Sequences.Remove(name.Text);
            }
            else if (what == "database" && Database(name.Text) is { } other)
                gone = other != database ? Databases.Remove(other) : throw new Wrong("cannot drop the currently open database");
            else if (what == "schema" && name.Text == "public" && !database.Sequences.ContainsKey(NoSchema))
            {
                database.Tables.Clear();
                database.Sequences.Clear();
                database.Sequences[NoSchema] = 1;
                gone = true;
            }
            else if (what is "role" or "user") gone = Roles.Remove(name.Text);
            if (gone) continue;
            if (!ifThere) throw new Wrong($"{(what == "user" ? "role" : what)} \"{name.Text}\" does not exist");
            notice += $"NOTICE:  {what} \"{name.Text}\" does not exist, skipping\n";
        }
        return new("DROP " + (what == "user" ? "ROLE" : what.ToUpperInvariant())) { Notice = notice };
    }

    private PgAnswer Alter(PgDatabase database, Reader read, string sql)
    {
        if (read.Is("user") || read.Is("role"))
        {
            var name = read.Name();
            if (!Roles.ContainsKey(name.Text)) throw new Wrong($"role \"{name.Text}\" does not exist");
            while (!read.End)
                if (read.Is("password")) Roles[name.Text] = read.Take().Text;
                else read.Take();
            return new("ALTER ROLE");
        }
        if (read.Is("database")) { read.Rest(); return new("ALTER DATABASE"); }
        if (read.Is("sequence"))
        {
            var name = read.Name();
            if (!database.Sequences.ContainsKey(name.Text)) throw new Wrong($"relation \"{name.Text}\" does not exist");
            read.Rest();
            return new("ALTER SEQUENCE");
        }
        read.Need("table");
        var ifThere = read.Is("if", "exists");
        read.Is("only");
        var asked = read.Name();
        if (database.Table(asked.Text) is not { } table)
            return ifThere ? new("ALTER TABLE") { Notice = $"NOTICE:  relation \"{asked.Text}\" does not exist, skipping\n" } : throw new Wrong($"relation \"{asked.Text}\" does not exist");
        if (read.Is("owner", "to")) table.Owner = Roles.ContainsKey(read.Now.Text) ? read.Take().Text : throw new Wrong($"role \"{read.Now.Text}\" does not exist");
        else if (read.Is("add", "constraint"))
        {
            read.Name();
            if (!read.Is("primary", "key", "(")) throw new Wrong("the simulated database has only PRIMARY KEY here");
            if (table.Primary is not null) throw new Wrong($"multiple primary keys for table \"{table.Name}\" are not allowed");
            table.Primary = read.Name().Text;
        }
        else if (read.Is("drop", "constraint")) table.Primary = null;
        else if (read.Is("alter", "column"))
        {
            var column = table.Columns[Column(table, read.Name())];
            if (read.Is("drop", "default")) column.Sequence = null;
            else if (read.Is("set", "default", "nextval", "(")) column.Sequence = read.Take().Text.Replace("public.", "");
            else throw read.Unexpected();
        }
        else throw new Wrong($"the simulated database does not have this ALTER TABLE: {sql.Trim()}");
        return new("ALTER TABLE");
    }
}
