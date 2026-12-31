using Veyra.Labs.Bench;

namespace Veyra.Labs.Simulated;

/// <summary>
/// A database asked from another machine of the open bench: the way there is the rack's, and what answers is the
/// PostgreSQL container that has published the port over there.
/// </summary>
public sealed partial class SimCommands
{
    // Asked for at the prompt, for the one command that is running again with it.
    private string? _databasePassword;

    private (DatabaseLink? Link, string? Problem, bool Resolved)? BenchDatabase(DatabaseAddress to)
    {
        if (to.Host.Length == 0 || to.Host.StartsWith('/')) return null;
        var local = to.Host is "localhost" or "127.0.0.1";
        var address = local ? "127.0.0.1" : BenchResolve(to.Host);
        if (address is null) return (null, $"could not translate host name \"{to.Host}\" to address: {NoSuchName()}", false);
        var here = local || StaysHere(address);
        var where = $"connection to server at \"{address}\", port {to.Port} failed: ";
        const string running = "\n\tIs the server running on that host and accepting TCP/IP connections?";
        var target = machine;
        if (!here)
        {
            var (knock, route) = KnockOn(address, to.Port);
            if (knock != Knock.Outside) NoteKnock((knock, route), address, to.Port);
            if (knock != Knock.Open || route.Machine is null)
                return (null, where + knock switch
                {
                    Knock.Refused => "Connection refused",
                    Knock.Rejected or Knock.NoHost => "No route to host",
                    Knock.NoRoute => "Network is unreachable",
                    _ => "Connection timed out",
                } + running, true);
            target = route.Machine;
        }
        var server = new SimCommands(target);
        if (server.PublishedDatabase(to.Port) is not { } container)
            return (null, where + (here ? "Connection refused" + running : "server closed the connection unexpectedly\n\tThis probably means the server terminated abnormally\n\tbefore or while processing the request."), true);
        var (link, problem, resolved) = server.Admit(container, to, where, local: false);
        return (link is null ? null : link with { Keeper = server }, problem, resolved);
    }

    /// <summary>psql and pg_isready on a bench machine itself, which has PostgreSQL's client programs.</summary>
    private Result? BenchPsql(string command, List<string> args, string stdin, string user)
    {
        var result = PostgresTool(command, args, stdin, user);
        if (!result.Error.Contains("fe_sendauth: no password supplied", StringComparison.Ordinal) || !CanAsk || args.Contains("-w")) return result;
        var named = args.SkipWhile(a => a is not ("-U" or "--username")).Skip(1).FirstOrDefault() ?? user;
        return Ask($"Password for user {named}: ", true, typed =>
        {
            _databasePassword = typed;
            try { return PostgresTool(command, args, stdin, user); }
            finally { _databasePassword = null; }
        });
    }

    // psql with nothing to read is a prompt of its own, on the machine where it was started.
    private Result OpenBenchPsql(DatabaseLink link, string database, string role)
    {
        var keeper = link.Keeper ?? this;
        var typed = "";
        Wait($"{database}=# ", Line);
        return new Result($"psql ({BenchPostgresVersion})\nType \"help\" for help.\n\n");

        Result Line(string line)
        {
            if (!keeper.machine.Files.TryGetValue(link.Path, out var file)) { EndWait(); return new Result("", 2, "server closed the connection unexpectedly\n"); }
            if (typed.Length == 0 && line.Trim() is "exit" or "quit" or "\\q") { EndWait(); return new Result(""); }
            typed += (typed.Length > 0 ? "\n" : "") + line;
            if (typed.Trim().Length == 0) { typed = ""; return new Result(""); }
            if (!typed.TrimStart().StartsWith('\\') && !typed.TrimEnd().EndsWith(';')) { Wait($"{database}-# ", Line); return new Result(""); }
            var cluster = PgCluster.Read(file.Content);
            var session = new PgSession(cluster, database, role);
            var (said, over) = session.Typed(typed);
            (typed, database) = ("", session.Database);
            (file.Content, file.Modified) = (cluster.Write(), keeper.machine.Now);
            if (over) EndWait(); else Wait($"{database}=# ", Line);
            return new Result(said);
        }
    }

    private const string BenchPostgresVersion = "17.6";
}
