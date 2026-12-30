using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

internal sealed class PgColumn
{
    public string Name = "", Type = "text";
    public bool Required;
    /// <summary>The sequence that gives the value when none is given.</summary>
    public string? Sequence;
}

internal sealed class PgTable
{
    public string Name = "", Owner = "";
    public string? Primary;
    public List<PgColumn> Columns = [];
    public List<string?[]> Rows = [];
}

internal sealed class PgDatabase
{
    public string Name = "", Owner = "";
    public List<PgTable> Tables = [];
    /// <summary>The next value of every sequence.</summary>
    public Dictionary<string, long> Sequences = new(StringComparer.Ordinal);
    public PgTable? Table(string name) => Tables.FirstOrDefault(t => t.Name == name);
}

/// <summary>What one statement gave: rows, or the word psql prints for it, or what was wrong.</summary>
internal sealed record PgAnswer(string Tag, string? Error = null)
{
    public List<(string Name, bool Number)>? Columns { get; init; }
    public List<string?[]> Rows { get; init; } = [];
    public string Notice { get; init; } = "";
}

/// <summary>
/// The databases of one PostgreSQL server: enough of it for a small app, for psql, and for a dump to be made and read
/// back with the same mistakes a real server points out. The messages were compared with PostgreSQL 18.7.
/// </summary>
internal sealed partial class PgCluster
{
    public Dictionary<string, string> Roles { get; } = new(StringComparer.Ordinal);
    public List<PgDatabase> Databases { get; } = [];
    /// <summary>Set by POSTGRES_HOST_AUTH_METHOD=trust: nobody is asked for a password.</summary>
    public bool Trusts { get; set; }

    public PgDatabase? Database(string name) => Databases.FirstOrDefault(d => d.Name == name);

    // ---- keeping it in a file ----------------------------------------------------------------

    private const char Mark = '\u001f';

    public string Write()
    {
        var text = new RecordText().Add("trust", Trusts ? "yes" : "").All("role", Roles.Select(r => r.Key + Mark + r.Value));
        foreach (var database in Databases)
        {
            text.Add("database", database.Name + Mark + database.Owner).All("sequence", database.Sequences.Select(s => $"{s.Key}{Mark}{s.Value}"));
            foreach (var table in database.Tables)
            {
                text.Add("table", string.Join(Mark, table.Name, table.Owner, table.Primary));
                text.All("column", table.Columns.Select(c => string.Join(Mark, c.Name, c.Type, c.Required ? "yes" : "", c.Sequence)));
                text.All("row", table.Rows.Select(r => string.Join(Mark, r.Select(v => v ?? "\\N"))));
            }
        }
        return text.ToString();
    }

    public static PgCluster Read(string text)
    {
        var cluster = new PgCluster();
        foreach (var (name, value) in RecordText.Read(text).Lines)
        {
            var part = value.Split(Mark);
            var database = cluster.Databases.LastOrDefault();
            var table = database?.Tables.LastOrDefault();
            if (name == "trust") cluster.Trusts = true;
            else if (name == "role") cluster.Roles[part[0]] = part[1];
            else if (name == "database") cluster.Databases.Add(new() { Name = part[0], Owner = part[1] });
            else if (name == "sequence") database!.Sequences[part[0]] = long.Parse(part[1], CultureInfo.InvariantCulture);
            else if (name == "table") database!.Tables.Add(new() { Name = part[0], Owner = part[1], Primary = part[2].Length > 0 ? part[2] : null });
            else if (name == "column") table!.Columns.Add(new() { Name = part[0], Type = part[1], Required = part[2].Length > 0, Sequence = part[3].Length > 0 ? part[3] : null });
            else if (name == "row") table!.Rows.Add([.. part.Select(v => v == "\\N" ? null : v)]);
        }
        return cluster;
    }

    public void TakeFrom(PgCluster other)
    {
        (Trusts, var roles) = (other.Trusts, other.Roles.ToList());
        Roles.Clear();
        foreach (var (name, password) in roles) Roles[name] = password;
        Databases.Clear();
        Databases.AddRange(other.Databases);
    }

    // ---- a dump ------------------------------------------------------------------------------

    /// <summary>The text pg_dump writes, in the order the real one writes it.</summary>
    public static string Dump(PgDatabase database, string version, string key, bool clean, bool ifExists, bool create, bool owners, bool schema, bool data)
    {
        var text = new StringBuilder($"--\n-- PostgreSQL database dump\n--\n\n\\restrict {key}\n\n-- Dumped from database version {version}\n-- Dumped by pg_dump version {version}\n\n"
            + "SET statement_timeout = 0;\nSET lock_timeout = 0;\nSET idle_in_transaction_session_timeout = 0;\nSET transaction_timeout = 0;\nSET client_encoding = 'UTF8';\nSET standard_conforming_strings = on;\n"
            + "SELECT pg_catalog.set_config('search_path', '', false);\nSET check_function_bodies = false;\nSET xmloption = content;\nSET client_min_messages = warning;\nSET row_security = off;\n\n");
        var exists = ifExists ? "IF EXISTS " : "";
        if (create)
        {
            if (clean) text.Append($"DROP DATABASE {exists}{database.Name};\n");
            text.Append($"--\n-- Name: {database.Name}; Type: DATABASE; Schema: -; Owner: {database.Owner}\n--\n\nCREATE DATABASE {database.Name} WITH TEMPLATE = template0 ENCODING = 'UTF8' LOCALE_PROVIDER = libc LOCALE = 'en_US.utf8';\n\n\n"
                + (owners ? $"ALTER DATABASE {database.Name} OWNER TO {database.Owner};\n\n" : "") + $"\\unrestrict {key}\n\\connect {database.Name}\n\\restrict {key}\n\n");
        }
        else if (clean)
        {
            foreach (var table in database.Tables)
            {
                if (table.Primary is not null) text.Append($"ALTER TABLE {exists}ONLY public.{table.Name} DROP CONSTRAINT {exists}{table.Name}_pkey;\n");
                foreach (var column in table.Columns.Where(c => c.Sequence is not null))
                    text.Append($"ALTER TABLE {exists}public.{table.Name} ALTER COLUMN {column.Name} DROP DEFAULT;\nDROP SEQUENCE {exists}public.{column.Sequence};\n");
                text.Append($"DROP TABLE {exists}public.{table.Name};\n");
            }
        }
        if (schema) text.Append("SET default_tablespace = '';\n\nSET default_table_access_method = heap;\n\n");
        foreach (var table in database.Tables)
        {
            if (!schema) break;
            Title(table.Name, "TABLE", table.Owner);
            text.Append($"CREATE TABLE public.{table.Name} (\n{string.Join(",\n", table.Columns.Select(c => $"    {c.Name} {c.Type}{(c.Required ? " NOT NULL" : "")}"))}\n);\n\n\n");
            if (owners) text.Append($"ALTER TABLE public.{table.Name} OWNER TO {table.Owner};\n\n");
            foreach (var column in table.Columns.Where(c => c.Sequence is not null))
            {
                Title(column.Sequence!, "SEQUENCE", table.Owner);
                text.Append($"CREATE SEQUENCE public.{column.Sequence}\n    AS integer\n    START WITH 1\n    INCREMENT BY 1\n    NO MINVALUE\n    NO MAXVALUE\n    CACHE 1;\n\n\n");
                if (owners) text.Append($"ALTER SEQUENCE public.{column.Sequence} OWNER TO {table.Owner};\n\n");
                Title(column.Sequence!, "SEQUENCE OWNED BY", table.Owner);
                text.Append($"ALTER SEQUENCE public.{column.Sequence} OWNED BY public.{table.Name}.{column.Name};\n\n\n");
            }
        }
        foreach (var table in database.Tables.Where(_ => schema))
            foreach (var column in table.Columns.Where(c => c.Sequence is not null))
            {
                Title($"{table.Name} {column.Name}", "DEFAULT", table.Owner);
                text.Append($"ALTER TABLE ONLY public.{table.Name} ALTER COLUMN {column.Name} SET DEFAULT nextval('public.{column.Sequence}'::regclass);\n\n\n");
            }
        foreach (var table in database.Tables.Where(_ => data))
        {
            text.Append($"--\n-- Data for Name: {table.Name}; Type: TABLE DATA; Schema: public; Owner: {table.Owner}\n--\n\n");
            text.Append($"COPY public.{table.Name} ({string.Join(", ", table.Columns.Select(c => c.Name))}) FROM stdin;\n");
            foreach (var row in table.Rows)
                text.Append(string.Join('\t', row.Select(v => v?.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n") ?? "\\N"))).Append('\n');
            text.Append("\\.\n\n\n");
        }
        foreach (var (name, next) in database.Sequences.Where(_ => data))
        {
            Title(name, "SEQUENCE SET", database.Owner);
            text.Append($"SELECT pg_catalog.setval('public.{name}', {(next > 1 ? $"{next - 1}, true" : "1, false")});\n\n\n");
        }
        foreach (var table in database.Tables.Where(t => schema && t.Primary is not null))
        {
            Title($"{table.Name} {table.Name}_pkey", "CONSTRAINT", table.Owner);
            text.Append($"ALTER TABLE ONLY public.{table.Name}\n    ADD CONSTRAINT {table.Name}_pkey PRIMARY KEY ({table.Primary});\n\n\n");
        }
        return text.Append($"--\n-- PostgreSQL database dump complete\n--\n\n\\unrestrict {key}\n\n").ToString();

        void Title(string name, string type, string owner) => text.Append($"--\n-- Name: {name}; Type: {type}; Schema: public; Owner: {owner}\n--\n\n");
    }
}
