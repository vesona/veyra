using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Where an app finds its database, and as whom.</summary>
internal sealed record DatabaseAddress(string Host, int Port, string Name, string User, string Password)
{
    public string Written(string host, string port) => string.Join('\u001f', "board-database", host, port, Host, Name, User, Password);
    public static DatabaseAddress Read(string[] serves) => new(serves[3], 5432, serves[4], serves[5], serves[6]);
}

/// <summary>PostgreSQL in a container: its start, and the programs that talk to it.</summary>
public sealed partial class SimCommands
{
    private const string PgSocket = "/var/run/postgresql/.s.PGSQL.5432";

    /// <summary>An open connection, or why there is none.</summary>
    private sealed record DatabaseLink(PgCluster? Cluster, string Path, string? Problem, SimCommands? Keeper = null);

    // Databases that are setting themselves up for the first time while the command that started them still runs.
    private readonly HashSet<string> _warmingUp = new(StringComparer.Ordinal);

    // ---- starting ----------------------------------------------------------------------------

    private static string DataFolder(Container c) => (c.Setting("PGDATA") ?? "/var/lib/postgresql/data").TrimEnd('/');

    /// <summary>Where a file of a container lies on the server: in a volume, a shared folder or the container's own layer.</summary>
    private string PlaceOf(Container c, string path) => c.Mounts.Where(m => ContainerInside.Under(path, m.Target)).MaxBy(m => m.Target.Length) is { } mount
        ? SourceOf(mount) + path[TargetOf(mount).Length..] : DiffOf(c.Id) + path;

    private string ClusterPath(Container c) => PlaceOf(c, DataFolder(c) + "/base/cluster");

    private Result StartPostgres(List<string> args, string user)
    {
        var place = machine.Inside!;
        if (args is ["--version" or "-V"]) return new Result($"postgres (PostgreSQL) {PgVersion(place.Image)}\n");
        if (!place.MayServe) return Fail("The simulated server stopped this: the database goes on running, and only the program a container was made for may.");
        var data = (Setting("PGDATA") ?? "/var/lib/postgresql/data").TrimEnd('/');
        var major = place.Image.Setting("PG_MAJOR") ?? "18";
        if (major != "17" && place.Mounts.Any(m => TargetOf(m) == "/var/lib/postgresql/data")) return Fail(PgOldMount);
        if (machine.Files.TryGetValue(data + "/PG_VERSION", out var version))
        {
            if (version.Content.Trim() != major)
                return Fail($"\nPostgreSQL Database directory appears to contain a database; Skipping initialization\n\n{PgStamp()} [1] FATAL:  database files are incompatible with server\n"
                    + $"{PgStamp()} [1] DETAIL:  The data directory was initialized by PostgreSQL version {version.Content.Trim()}, which is not compatible with this version {PgVersion(place.Image)}.");
            return Serve("postgres", $"\nPostgreSQL Database directory appears to contain a database; Skipping initialization\n\n{PgStarted(place.Image)}");
        }
        // Every setting may also be given as a file that holds it.
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in (string[])["POSTGRES_PASSWORD", "POSTGRES_USER", "POSTGRES_DB"])
        {
            if (Setting(name + "_FILE") is { Length: > 0 } file)
            {
                if (Setting(name) is { Length: > 0 }) return Fail($"error: both {name} and {name}_FILE are set (but are exclusive)");
                var (text, unread) = Read(Full(file), user);
                if (text is null) return Fail($"/usr/local/bin/docker-entrypoint.sh: line 21: {file}: {unread}");
                given[name] = text.TrimEnd('\n');
            }
            else given[name] = Setting(name) ?? "";
        }
        var trusts = Setting("POSTGRES_HOST_AUTH_METHOD") == "trust";
        if (given["POSTGRES_PASSWORD"].Length == 0 && !trusts) return Fail(PgNoPassword);
        if (machine.Files.Keys.Any(k => Parent(k) == data)) return Fail($"initdb: error: directory \"{data}\" exists but is not empty\ninitdb: hint: If you want to create a new database system, either remove or empty the directory \"{data}\" or run initdb with an argument other than \"{data}\".");
        var owner = given["POSTGRES_USER"].Length > 0 ? given["POSTGRES_USER"] : "postgres";
        var cluster = new PgCluster { Trusts = trusts };
        cluster.Roles[owner] = given["POSTGRES_PASSWORD"];
        cluster.Databases.Add(new() { Name = "postgres", Owner = owner });
        var first = given["POSTGRES_DB"].Length > 0 ? given["POSTGRES_DB"] : owner;
        if (cluster.Database(first) is null) cluster.Databases.Add(new() { Name = first, Owner = owner });
        var said = new StringBuilder(PgInit(data));
        // Files put here run once, while the database is made.
        foreach (var file in Children("/docker-entrypoint-initdb.d").ToList())
        {
            if (!file.EndsWith(".sql", StringComparison.Ordinal)) { said.Append($"/usr/local/bin/docker-entrypoint.sh: the simulated server runs only .sql files here, not {file}\n"); continue; }
            said.Append($"/usr/local/bin/docker-entrypoint.sh: running {file}\n");
            var ran = new PgSession(cluster, first, owner) { StopOnError = true }.Script(machine.Files[file].Content, "psql:" + file);
            said.Append(ran.Output);
            if (ran.Code != 0) return new Result(said.ToString(), ran.Code, ran.Error);
        }
        machine.Put(data + "/PG_VERSION", major + "\n");
        machine.Put(data + "/postgresql.conf", "listen_addresses = '*'\nmax_connections = 100\nshared_buffers = 128MB\n");
        machine.Put(data + "/pg_hba.conf", $"local   all             all                                     trust\nhost    all             all             127.0.0.1/32            trust\nhost all all all {(trusts ? "trust" : "scram-sha-256")}\n");
        machine.Put(data + "/base/cluster", cluster.Write());
        machine.Files[data + "/base/cluster"].Size = 40_000_000;
        foreach (var path in machine.Files.Keys.Where(k => k == data || k.StartsWith(data + "/", StringComparison.Ordinal)))
            (machine.Files[path].Owner, machine.Files[path].Group, machine.Files[path].Mode) = ("postgres", "postgres", SimMachine.Octal(machine.Files[path].IsDirectory ? "700" : "600"));
        Server!._warmingUp.Add(place.Container!.Id);
        said.Append($"\nPostgreSQL init process complete; ready for start up.\n\n{PgStarted(place.Image)}");
        return Serve("postgres", said.ToString());
    }

    private static string PgVersion(ContainerImage image) => (image.Setting("PG_VERSION") ?? "18.7").Split('-')[0];

    private string PgStamp() => machine.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " UTC";

    private string PgStarted(ContainerImage image) =>
        $"{PgStamp()} [1] LOG:  starting PostgreSQL {PgVersion(image)} on x86_64-pc-linux-{(image.Alpine ? "musl" : "gnu")}, 64-bit\n{PgStamp()} [1] LOG:  listening on IPv4 address \"0.0.0.0\", port 5432\n"
        + $"{PgStamp()} [1] LOG:  listening on Unix socket \"{PgSocket}\"\n{PgStamp()} [1] LOG:  database system is ready to accept connections\n";

    private static string PgInit(string data) =>
        "The files belonging to this database system will be owned by user \"postgres\".\nThis user must also own the server process.\n\nThe database cluster will be initialized with locale \"en_US.utf8\".\n\n"
        + $"fixing permissions on existing directory {data} ... ok\ncreating configuration files ... ok\nrunning bootstrap script ... ok\nperforming post-bootstrap initialization ... ok\nsyncing data to disk ... ok\n\n\nSuccess. You can now start the database server using:\n\n    pg_ctl -D {data} -l logfile start\n\n";

    private const string PgNoPassword = "Error: Database is uninitialized and superuser password is not specified.\n       You must specify POSTGRES_PASSWORD to a non-empty value for the\n       superuser. For example, \"-e POSTGRES_PASSWORD=password\" on \"docker run\".\n\n"
        + "       You may also use \"POSTGRES_HOST_AUTH_METHOD=trust\" to allow all\n       connections without a password. This is *not* recommended.\n\n       See PostgreSQL documentation about \"trust\":\n       https://www.postgresql.org/docs/current/auth-trust.html";

    private const string PgOldMount = "Error: in 18+, these Docker images are configured to store database data in a\n       format which is compatible with \"pg_ctlcluster\" (specifically, using\n       major-version-specific directory names).  This better reflects how\n       PostgreSQL itself works, and how upgrades are to be performed.\n\n"
        + "       See also https://github.com/docker-library/postgres/pull/1259\n\n       Counter to that, there appears to be PostgreSQL data in:\n         /var/lib/postgresql/data (unused mount/volume)\n\n"
        + "       This is usually the result of upgrading the Docker image without\n       upgrading the underlying database using \"pg_upgrade\" (which requires both\n       versions).\n\n"
        + "       The suggested container configuration for 18+ is to place a single mount\n       at /var/lib/postgresql which will then place PostgreSQL data in a\n       subdirectory, allowing usage of \"pg_upgrade --link\" without mount point\n       boundary issues.\n\n"
        + "       See https://github.com/docker-library/postgres/issues/37 for a (long)\n       discussion around this process, and suggestions for how to do so.";

    // ---- connecting --------------------------------------------------------------------------

    /// <summary>A connection as an app opens one, with the words psycopg has for what goes wrong.</summary>
    private DatabaseLink Connect(Container? from, DatabaseAddress to)
    {
        var (link, problem, resolved) = ReachDatabase(from, to);
        if (link is not null) return link;
        return new(null, "", resolved ? "connection failed: " + problem : $"failed to resolve host '{to.Host}': [Errno -2] Name or service not known");
    }

    // The words of the database's own library, which psql and pg_dump print as they are.
    private (DatabaseLink? Link, string? Problem, bool Resolved) ReachDatabase(Container? from, DatabaseAddress to)
    {
        var local = to.Host.Length == 0 || to.Host.StartsWith('/') || to.Host is "localhost" or "127.0.0.1";
        var socket = local && to.Host is not ("localhost" or "127.0.0.1");
        // A machine of the open bench asks over its cables, and its own published ports answer on localhost.
        if (from is null && machine.Wire is not null && BenchDatabase(to) is { } over) return over;
        var c = local ? from : from is null ? null : PeerNamed(from, to.Host);
        if (c is null && !local) return (null, $"could not translate host name \"{to.Host}\" to address: Name or service not known", false);
        var where = socket ? $"connection to server on socket \"{PgSocket}\" failed: " : $"connection to server at \"{(local ? "127.0.0.1" : AddressOf(c!))}\", port {to.Port} failed: ";
        if (c is null || to.Port != 5432)
            return (null, where + (socket ? "No such file or directory\n\tIs the server running locally and accepting connections on that socket?" : "Connection refused\n\tIs the server running on that host and accepting TCP/IP connections?"), true);
        return Admit(c, to, where, local, socket);
    }

    // The container that answers on a published port of this server.
    private Container? PublishedDatabase(int port)
    {
        if (machine.Files.ContainsKey(DockerDown)) return null;
        Settle();
        return Containers().Where(c => c.Running && c.Serves == "postgres")
            .FirstOrDefault(c => c.Networks.Contains("host") && port == 5432 || c.Ports.Exists(p => p.Outside == port && p.Inside == 5432));
    }

    // Whether the database in this container lets the connection in.
    private (DatabaseLink? Link, string? Problem, bool Resolved) Admit(Container c, DatabaseAddress to, string where, bool local, bool socket = false)
    {
        if (!c.Running || c.Serves != "postgres" || _warmingUp.Contains(c.Id) || !machine.Files.TryGetValue(ClusterPath(c), out var file))
            return (null, where + (socket ? "No such file or directory\n\tIs the server running locally and accepting connections on that socket?" : "Connection refused\n\tIs the server running on that host and accepting TCP/IP connections?"), true);
        var cluster = PgCluster.Read(file.Content);
        string? refused = null;
        if (!local && !cluster.Trusts)
        {
            if (to.Password.Length == 0) return (null, where + "fe_sendauth: no password supplied", true);
            if (!cluster.Roles.TryGetValue(to.User, out var password) || password != to.Password) refused = $"password authentication failed for user \"{to.User}\"";
        }
        refused ??= !cluster.Roles.ContainsKey(to.User) ? $"role \"{to.User}\" does not exist" : cluster.Database(to.Name) is null ? $"database \"{to.Name}\" does not exist" : null;
        if (refused is null) return (new(cluster, ClusterPath(c), null), null, true);
        AddToLog(c, $"{PgStamp()} [{100 + ContainerLog(c).Length % 900}] FATAL:  {refused}\n");
        return (null, $"{where}FATAL:  {refused}", true);
    }

    private void SaveCluster(DatabaseLink link)
    {
        var on = (link.Keeper ?? this).machine;
        if (on.Files.TryGetValue(link.Path, out var file)) (file.Content, file.Modified) = (link.Cluster!.Write(), on.Now);
    }

    // ---- psql and its companions -------------------------------------------------------------

    private Result PostgresTool(string tool, List<string> args, string stdin, string user)
    {
        string? host = Setting("PGHOST"), port = Setting("PGPORT"), name = null, role = null, file = null, output = null, format = "p";
        var password = Setting("PGPASSWORD") ?? _databasePassword ?? "";
        bool clean = false, ifExists = false, create = false, noOwner = false, once = false, stop = false, quiet = false, bare = false, unaligned = false, dataOnly = false, schemaOnly = false, force = false;
        var commands = new List<string>();
        var words = new List<string>();
        // The letters that take a value, for each of the programs.
        var valued = tool switch { "psql" => "cfUdhpvFoR", "pg_dump" => "fUdhpFtTnNZjE", "pg_restore" => "UdhpFftnj", "pg_isready" => "UdhptT", _ => "UhpOTE" };
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i];
            if (word.Length < 2 || word[0] != '-') { words.Add(word); continue; }
            string option;
            string? value = null;
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                var parts = word[2..].Split('=', 2);
                (option, value) = (parts[0], parts.Length > 1 ? parts[1] : null);
                if (value is null && option is "command" or "file" or "username" or "dbname" or "host" or "port" or "set" or "variable" or "format" or "table" or "owner" or "timeout" or "jobs" or "maintenance-db") value = i + 1 < args.Count ? args[++i] : "";
            }
            else
            {
                option = word[1..2];
                if (valued.Contains(option)) value = word.Length > 2 ? word[2..] : i + 1 < args.Count ? args[++i] : null;
                // Letters may be written together, as in -tA.
                else if (word.Length > 2) args[i--] = "-" + word[2..];
                if (valued.Contains(option) && value is null) return Fail($"{tool}: option requires an argument -- '{option}'\n{tool}: hint: Try \"{tool} --help\" for more information.");
            }
            switch (option)
            {
                case "U" or "username": role = value; break;
                case "d" or "dbname": name = value; break;
                case "h" or "host": host = value; break;
                case "p" or "port": port = value; break;
                case "c" or "command" when tool == "psql": commands.Add(value!); break;
                case "f" or "file" when tool == "psql": file = value; break;
                case "f" or "file": output = value; break;
                case "o" or "output" when tool == "psql": output = value; break;
                case "v" or "set" or "variable" when tool == "psql": stop |= value is "ON_ERROR_STOP=1" or "ON_ERROR_STOP=on" or "ON_ERROR_STOP=true"; break;
                case "F" or "format" when tool != "psql": format = value![..1]; break;
                case "c" or "clean": clean = true; break;
                case "if-exists": ifExists = true; break;
                case "C" or "create": create = true; break;
                case "O" or "no-owner" when tool.StartsWith("pg_", StringComparison.Ordinal): noOwner = true; break;
                case "1" or "single-transaction": once = true; break;
                case "e" or "exit-on-error" when tool == "pg_restore": stop = true; break;
                case "t" or "tuples-only" when tool == "psql": bare = true; break;
                case "A" or "no-align": unaligned = true; break;
                case "a" or "data-only": dataOnly = true; break;
                case "s" or "schema-only": schemaOnly = true; break;
                case "q" or "quiet": quiet = true; break;
                case "force" when tool == "dropdb": force = true; break;
                case "maintenance-db": break;
                case "if-exists-db": break;
                case "V" or "version": return new Result($"{tool} (PostgreSQL) {(machine.Inside is { } at ? PgVersion(at.Image) : BenchPostgresVersion)}\n");
                case "X" or "w" or "W" or "x" or "no-psqlrc" or "no-password" or "no-privileges" or "no-acl" or "v" or "verbose" or "i" or "O" or "owner" or "T" or "E" or "e" or "echo" or "l" or "Z" or "j" or "jobs" or "timeout" or "n" or "b" or "large-objects": break;
                default: return Fail($"{tool}: {(word.StartsWith("--", StringComparison.Ordinal) ? $"unrecognized option '{word}'" : $"invalid option -- '{option}'")}\n{tool}: hint: Try \"{tool} --help\" for more information.");
            }
        }
        role ??= Setting("PGUSER");
        // One word is the database for psql and pg_dump, and a second one the user.
        string? operand = words.FirstOrDefault();
        if (tool is "psql" or "pg_dump") (name, role) = (name ?? operand, role ?? words.ElementAtOrDefault(1));
        if (name is not null && name.StartsWith("postgres", StringComparison.Ordinal) && name.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(name, UriKind.Absolute, out var uri))
        {
            var who = uri.UserInfo.Split(':', 2);
            (host, port, name) = (uri.Host, uri.Port > 0 ? uri.Port.ToString(CultureInfo.InvariantCulture) : null, uri.AbsolutePath.Trim('/'));
            if (who[0].Length > 0) role = who[0];
            if (who.Length > 1) password = Uri.UnescapeDataString(who[1]);
        }
        var given = role is not null;
        role ??= user;
        host ??= "";
        var number = int.TryParse(port, out var asked) ? asked : 5432;
        var own = machine.Inside?.Container;
        // On a bench machine there is no container around the command, and the machine itself looks up the database.
        var server = Server ?? this;
        if (tool == "pg_isready")
        {
            var (_, trouble, resolved) = server.ReachDatabase(own, new(host, number, name ?? role, role, "x"));
            var answers = trouble is null || trouble.Contains("FATAL", StringComparison.Ordinal);
            return new Result(quiet ? "" : $"{(host.Length == 0 ? "/var/run/postgresql" : host)}:{number} - {(answers ? "accepting connections" : "no response")}\n", answers ? 0 : 2);
        }
        if (tool == "pg_restore" && name is null && output is null) return Fail("pg_restore: error: one of -d/--dbname and -f/--file must be specified");
        string? archive = null;
        if (tool == "pg_restore")
        {
            var (text, unread) = operand is null ? (stdin, null) : Read(Full(operand), user);
            if (text is null) return Fail($"pg_restore: error: could not open input file \"{operand}\": {unread}");
            if (text.Length < 5) return Fail($"pg_restore: error: input file is too short (read {text.Length}, expected 5)");
            if (text.StartsWith("PGDMP", StringComparison.Ordinal) && !text.EndsWith(PgArchiveEnd, StringComparison.Ordinal))
                return Fail("pg_restore: error: could not read from input file: end of file");
            if (!text.StartsWith(PgArchive, StringComparison.Ordinal))
                return Fail(text.Contains("PostgreSQL database dump", StringComparison.Ordinal) ? "pg_restore: error: input file appears to be a text format dump. Please use psql." : "pg_restore: error: input file does not appear to be a valid archive");
            archive = text;
        }
        var target = new DatabaseAddress(host, number, tool is "createdb" or "dropdb" || tool == "pg_restore" && create && name is null ? "postgres" : name ?? Setting("PGDATABASE") ?? role, role, password);
        var (link, problem, _) = server.ReachDatabase(own, target);
        if (link is null)
        {
            // With a name, libpq shows the name and the address it stands for.
            if (host.Length > 0 && host != "localhost" && problem!.Contains(" at \"", StringComparison.Ordinal) && (own is null ? null : server.PeerNamed(own, host)) is { } peer) problem = problem.Replace($"at \"{server.AddressOf(peer)}\"", $"at \"{host}\" ({server.AddressOf(peer)})");
            else if (host == "localhost") problem = problem!.Replace("at \"127.0.0.1\"", "at \"localhost\" (127.0.0.1)");
            return Fail($"{tool}: error: {problem}", tool == "psql" ? 2 : 1);
        }
        var cluster = link.Cluster!;
        switch (tool)
        {
            case "createdb" or "dropdb":
                var which = operand ?? (tool == "createdb" ? role : null);
                if (which is null) return Fail("dropdb: error: missing required argument database name\ndropdb: hint: Try \"dropdb --help\" for more information.");
                var ran = cluster.Run("postgres", $"{(tool == "createdb" ? "CREATE" : ifExists ? "DROP" : "DROP")} DATABASE {(ifExists ? "IF EXISTS " : "")}\"{which}\"{(force ? " WITH (FORCE)" : "")}", role);
                if (ran.Error is not null) return Fail($"{tool}: error: database {(tool == "createdb" ? "creation" : "removal")} failed: ERROR:  {ran.Error}");
                server.SaveCluster(link);
                return new Result("", 0, ran.Notice);
            case "pg_dump":
                if (format is not ("p" or "c")) return Fail("pg_dump: the simulated server has the formats plain and custom");
                var key = SimMachine.Sha256($"{machine.Now.Ticks}")[..32];
                var version = (machine.Inside is { } boxed ? PgVersion(boxed.Image) : BenchPostgresVersion);
                var dump = PgCluster.Dump(cluster.Database(target.Name)!, version, key, clean && format == "p", ifExists, create, !noOwner, !dataOnly, !schemaOnly);
                if (format == "c") dump = PgArchive + dump + PgArchiveEnd;
                if (output is null) return new Result(dump);
                return Write(Full(output), dump, user) is { } why ? Fail($"pg_dump: error: could not open output file \"{output}\": {why}") : new Result("");
            case "pg_restore":
                return Restore(link, target, archive![PgArchive.Length..^PgArchiveEnd.Length], clean, ifExists, create, noOwner, once, stop, output, user);
        }
        var session = new PgSession(cluster, target.Name, role) { StopOnError = stop, Quiet = quiet, Bare = bare, Unaligned = unaligned, Version = (machine.Inside is { } spot ? PgVersion(spot.Image) : BenchPostgresVersion) };
        if (machine.Inside is null && tool == "psql" && commands.Count == 0 && file is null && stdin.Length == 0 && CanAsk) return OpenBenchPsql(link, target.Name, role);
        Result said;
        if (commands.Count > 0)
        {
            var before = cluster.Write();
            said = session.Commands(commands);
            if (once && said.Code != 0) cluster.TakeFrom(PgCluster.Read(before));
        }
        else
        {
            var text = stdin;
            if (file is not null && file != "-")
            {
                (var read, var unread) = Read(Full(file), user);
                if (read is null) return Fail($"psql: error: {file}: {unread}");
                text = read;
            }
            if (text.StartsWith(PgArchive, StringComparison.Ordinal))
                return Fail("The input is a PostgreSQL custom-format dump.\nUse the pg_restore command-line client to restore this dump to a database.\n");
            var before = cluster.Write();
            said = session.Script(text, file is null or "-" ? "" : $"psql:{file}");
            if (once && (said.Code != 0 || said.Error.Contains("ERROR:", StringComparison.Ordinal))) cluster.TakeFrom(PgCluster.Read(before));
        }
        server.SaveCluster(link);
        if (output is not null && Write(Full(output), said.Output, user) is null) return said with { Output = "" };
        return said;
    }

    private const string PgArchive = "PGDMP (simulated custom format)\n";
    // The real format knows how long it is, so a file that was cut short is noticed.
    private const string PgArchiveEnd = "(end of archive)\n";

    private Result Restore(DatabaseLink link, DatabaseAddress target, string plain, bool clean, bool ifExists, bool create, bool noOwner, bool once, bool stop, string? output, string user)
    {
        if (output is not null) return output == "-" ? new Result(plain) : Write(Full(output), plain, user) is { } why ? Fail($"pg_restore: error: could not open output file \"{output}\": {why}") : new Result("");
        var cluster = link.Cluster!;
        // The archive's own content decides what is dropped first, so it is loaded once to be written out again.
        var scratch = new PgCluster();
        foreach (var (name, password) in cluster.Roles) scratch.Roles[name] = password;
        foreach (var owner in plain.Split('\n').Where(l => l.Contains(" OWNER TO ", StringComparison.Ordinal)).Select(l => l[(l.LastIndexOf(' ') + 1)..].TrimEnd(';'))) scratch.Roles.TryAdd(owner, "");
        scratch.Databases.Add(new() { Name = target.Name, Owner = target.User });
        new PgSession(scratch, target.Name, target.User).Script(plain, "");
        var database = target.Name;
        if (create)
        {
            database = plain.Split('\n').FirstOrDefault(l => l.StartsWith("-- Name: ", StringComparison.Ordinal) && l.Contains("Type: DATABASE", StringComparison.Ordinal))?[9..].Split(';')[0] ?? target.User;
            if (clean && cluster.Run("postgres", $"DROP DATABASE IF EXISTS {database}", target.User).Error is { } kept) return Fail($"pg_restore: error: could not execute query: ERROR:  {kept}");
            if (cluster.Run("postgres", $"CREATE DATABASE {database}", target.User).Error is { } made && !clean) return Fail($"pg_restore: error: could not execute query: ERROR:  {made}\nCommand was: CREATE DATABASE {database};");
        }
        var text = PgCluster.Dump(scratch.Databases[0], "18", "x", clean && !create, ifExists, create: false, !noOwner, schema: true, data: true);
        var before = cluster.Write();
        var session = new PgSession(cluster, database, target.User) { StopOnError = stop || once };
        session.Script(text, "");
        var errors = new StringBuilder();
        foreach (var (wrong, statement) in session.Mistakes)
            errors.Append(statement.StartsWith("COPY", StringComparison.Ordinal) ? $"pg_restore: error: COPY failed for table \"{statement.Split(' ')[1].Replace("public.", "")}\": ERROR:  {wrong}\n"
                : $"pg_restore: error: could not execute query: ERROR:  {wrong}\nCommand was: {statement.Trim()};\n\n");
        if (session.Mistakes.Count > 0 && once) cluster.TakeFrom(PgCluster.Read(before));
        else if (session.Mistakes.Count > 0 && !stop) errors.Append($"pg_restore: warning: errors ignored on restore: {session.Mistakes.Count}\n");
        Server!.SaveCluster(link);
        return new Result("", session.Mistakes.Count > 0 ? 1 : 0, errors.ToString());
    }
}
