using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>
/// "python3 -m http.server" as a service of the practice server. It stays running, answers curl and shows in ss.
/// SELinux does not confine a program started this way, so it may use any port and read what its account may.
/// </summary>
public sealed partial class SimMachine
{
    /// <summary>The server of a running unit that answers on a port, or null.</summary>
    internal (string Unit, WebServer Server)? FolderServer(int port) => FolderServers().Cast<(string Unit, WebServer Server)?>().FirstOrDefault(s => s!.Value.Server.Port == port);

    // Read from the unit in force, drop-ins and all, as the running process was started from it.
    private WebServer? FolderServerOf(string unit)
    {
        var settings = UnitSettingsOf(unit);
        return WebServerOf(new SimUnit("[Service]\n" + string.Concat(new[] { "ExecStart", "User", "WorkingDirectory", "DynamicUser" }
            .Where(settings.ContainsKey).Select(k => $"{k}={settings[k]}\n"))));
    }

    internal IEnumerable<(string Unit, WebServer Server)> FolderServers() => Procs().Where(p => p.Unit.EndsWith(".service", StringComparison.Ordinal) && p.Args.Contains("http.server", StringComparison.Ordinal))
        .Select(p => p.Unit).Distinct().Order(StringComparer.Ordinal)
        .Select(u => (Unit: u, Server: FolderServerOf(u))).Where(u => u.Server is not null).Select(u => (u.Unit, u.Server!));

    private void ServeFolder(string unit, string user, int nice, string[] words, WebServer web)
    {
        var fault = web.Port < 1024 && user != "root" ? "PermissionError: [Errno 13] Permission denied"
            : Listens("sshd", web.Port) || Listens("httpd", web.Port) || FolderServers().Any(s => s.Unit != unit && s.Server.Port == web.Port) ? "OSError: [Errno 98] Address already in use"
            : null;
        if (fault is null)
        {
            Spawn(words, user, nice, unit);
            return;
        }
        Note($"python3[{NextPid()}]", fault, 6, unit);
        NoteExit(unit, "1/FAILURE");
        Note("systemd[1]", $"{unit}: Failed with result 'exit-code'.", 4, unit);
        ServiceEnded(unit, "exit-code", LastPid, string.Join(' ', words), "1/FAILURE");
    }

    /// <summary>What the server answers for a path: a file, the folder's own list, or 404.</summary>
    internal (int Status, string Body) FolderPage(string unit, WebServer web, string path, string from)
    {
        var file = web.Directory + path;
        if (path.EndsWith('/') && Files.ContainsKey(file + "index.html")) file += "index.html";
        var readable = !file.Contains("..", StringComparison.Ordinal) && CanReach(file, web.User);
        var answer = (Status: 404, Body: "Error response: 404 File not found\n");
        if (readable && Files.TryGetValue(file, out var found) && !found.IsDirectory)
        {
            if (Allows(found, web.User, 4)) answer = (200, found.Content);
        }
        else if (readable && path.EndsWith('/') && Files.TryGetValue(file.Length > 1 ? file.TrimEnd('/') : file, out var folder) && folder.IsDirectory && Allows(folder, web.User, 4))
            answer = (200, $"Directory listing for {path}\n" + string.Concat(Files.Keys.Where(k => k.Length > file.Length && k.StartsWith(file, StringComparison.Ordinal)
                && k.IndexOf('/', file.Length) < 0).Order(StringComparer.Ordinal).Select(k => k[file.Length..] + "\n")));
        Note($"python3[{Procs().FirstOrDefault(p => p.Unit == unit)?.Pid}]", $"{from} - - [{Now.ToString("dd/MMM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)}] \"GET {path} HTTP/1.1\" {answer.Status} -", 6, unit);
        return answer;
    }
}
