using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>The two files the web server writes: who asked for which page, and why a page was refused.</summary>
public sealed partial class SimMachine
{
    private const string HttpdAccessLog = "/var/log/httpd/access_log", HttpdErrorLog = "/var/log/httpd/error_log";
    private const string HttpdZone = "/run/veyra/httpd-zone";

    /// <summary>Writes down a page that was asked for, with the reason when it was refused.</summary>
    internal void LogPage(string method, string path, int status, int bytes, string client)
    {
        var time = HttpdTime().ToString("dd/MMM/yyyy:HH:mm:ss zzz", CultureInfo.InvariantCulture);
        AddToHttpdLog(HttpdAccessLog, $"{client} - - [{time[..^3]}{time[^2..]}] \"{method} {path} HTTP/1.1\" {status} {bytes} \"-\" \"curl/8.12.1\"");
        if (status == 403) HttpdError(WhyRefused(path, client));
    }

    private (string Module, string Message) WhyRefused(string path, string client)
    {
        var from = $"[client {client}:{40000 + Text(HttpdAccessLog).Length % 20000}]";
        var root = HttpdSettings("DocumentRoot").LastOrDefault()?.TrimEnd('/') ?? HttpdRoot;
        var file = root + path.Split('?')[0];
        if (file.EndsWith('/') && !Files.ContainsKey(file + "index.html"))
            return ("autoindex:error", $"{from} AH01276: Cannot serve directory {file}: No matching DirectoryIndex (index.html) found, and server-generated directory index forbidden by Options directive");
        if (file.EndsWith('/')) file += "index.html";
        // The file's own rights are named; a closed folder on the way reads as missing search permissions, and so does
        // SELinux, except for a file that came from /tmp, which real Rocky names like the file's own rights.
        var denied = false;
        SelinuxHttpRead(file, ref denied);
        return ("core:error", denied && TypeOf(file) == "user_tmp_t" || !denied && Files.TryGetValue(file, out var page) && (page.Mode & 4) == 0 && page.Owner != "apache" && page.Group != "apache"
            ? $"(13)Permission denied: {from} AH00132: file permissions deny server access: {file}"
            : $"(13)Permission denied: {from} AH00035: access to {path} denied (filesystem path '{file}') because search permissions are missing on a component of the path");
    }

    // A program keeps the time zone it was started in, so a change shows in the logs after a restart of httpd.
    private DateTimeOffset HttpdTime()
    {
        var now = Clock.GetUtcNow();
        return now.ToOffset(ZoneOffset(Files.GetValueOrDefault(HttpdZone)?.Content ?? ZoneName, now));
    }

    /// <summary>What httpd writes in its own log when it starts.</summary>
    private void LogHttpdStart()
    {
        Put(HttpdZone, ZoneName);
        HttpdError(("suexec:notice", "AH01232: suEXEC mechanism enabled (wrapper: /usr/sbin/suexec)"));
        HttpdError(("lbmethod_heartbeat:notice", "AH02282: No slotmem from mod_heartmonitor"));
        if (!SelinuxDisabled) HttpdError(("systemd:notice", "SELinux policy enabled; httpd running as context system_u:system_r:httpd_t:s0"));
        HttpdError(("mpm_event:notice", "AH00489: Apache/2.4.63 (Rocky Linux) configured -- resuming normal operations"));
        HttpdError(("core:notice", "AH00094: Command line: '/usr/sbin/httpd -D FOREGROUND'"));
    }

    private void HttpdError((string Module, string Message) line)
    {
        var pid = Procs().FirstOrDefault(p => p.Unit == "httpd.service")?.Pid ?? 1200;
        var time = HttpdTime().ToString("ddd MMM dd HH:mm:ss.ffffff yyyy", CultureInfo.InvariantCulture);
        AddToHttpdLog(HttpdErrorLog, $"[{time}] [{line.Module}] [pid {pid}:tid {pid}] {line.Message}");
    }

    private void AddToHttpdLog(string path, string line)
    {
        // Only root may look into the folder.
        if (!Files.ContainsKey("/var/log/httpd")) Files["/var/log/httpd"] = new SimFile { IsDirectory = true, Mode = Octal("700"), Modified = Now };
        foreach (var file in new[] { HttpdAccessLog, HttpdErrorLog })
            if (!Files.ContainsKey(file)) Put(file, "", "root", "root", "644");
        Files[path].Content += line + "\n";
        Files[path].Modified = Now;
    }
}
