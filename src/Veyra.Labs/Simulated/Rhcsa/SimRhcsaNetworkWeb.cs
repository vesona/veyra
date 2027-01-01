using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>The web server, curl and ss.</summary>
public sealed partial class SimMachine
{
    internal const string WebConf = "/etc/httpd/conf/httpd.conf";
    private const string HttpdPorts = "/run/veyra/httpd-ports";
    private const string HttpdRoot = "/var/www/html";

    partial void SelinuxHttpRead(string path, ref bool denied);

    /// <summary>Puts the httpd package on the machine. The unit is neither enabled nor started.</summary>
    internal void InstallHttpd()
    {
        if (Files.ContainsKey(WebConf) && Files.ContainsKey(HttpdRoot)) return;
        foreach (var path in new[] { WebConf, "/etc/httpd/conf.d/welcome.conf" }) Put(path, PackagedText("httpd-core", path));
        Put("/var/www/html/.keep", "");
        Files.Remove("/var/www/html/.keep");
        Put(VendorUnits + "httpd.service", PackagedText("httpd", VendorUnits + "httpd.service"));
    }

    private IEnumerable<string> HttpdSettings(string name) => Files.Keys
        .Where(p => p == WebConf || p.StartsWith("/etc/httpd/conf.d/", StringComparison.Ordinal) && p.EndsWith(".conf", StringComparison.Ordinal))
        .OrderBy(p => p == WebConf ? 0 : 1).ThenBy(p => p, StringComparer.Ordinal)
        .SelectMany(p => Regex.Matches(Files[p].Content, $"^\\s*{name}\\s+\"?([^\"\\n]+?)\"?\\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        .Select(m => m.Groups[1].Value);

    private string? StartingHttpd()
    {
        const string Failed = "Job for httpd.service failed because the control process exited with error code.\n"
            + "See \"systemctl status httpd.service\" and \"journalctl -xeu httpd.service\" for details.";
        if (HttpdFault() is { } fault)
        {
            var process = $"httpd[{NextPid()}]";
            foreach (var line in fault.Split('\n')) Note(process, line, 3, "httpd.service");
            return Failed;
        }
        var ports = HttpdSettings("Listen").Select(v => int.TryParse(v[(v.LastIndexOf(':') + 1)..].Split(' ')[0], out var p) ? p : 0).Distinct().ToList();
        if (ports.Count == 0 || ports.Contains(0))
        {
            Note($"httpd[{NextPid()}]", "no listening sockets available, shutting down", 3, "httpd.service");
            return Failed;
        }
        foreach (var port in ports)
        {
            var denied = false;
            SelinuxBind("httpd", port, ref denied);
            if (!denied) continue;
            var process = $"httpd[{NextPid()}]";
            foreach (var line in (string[])[$"(13)Permission denied: AH00072: make_sock: could not bind to address [::]:{port}",
                $"(13)Permission denied: AH00072: make_sock: could not bind to address 0.0.0.0:{port}", "no listening sockets available, shutting down", "AH00015: Unable to open logs"])
                Note(process, line, 3, "httpd.service");
            return Failed;
        }
        Put(HttpdPorts, string.Join('\n', ports) + "\n");
        LogHttpdStart();
        return null;
    }

    /// <summary>The status and text of a page, as httpd would answer.</summary>
    internal (int Status, string Body) HttpPage(string path)
    {
        var root = HttpdSettings("DocumentRoot").LastOrDefault()?.TrimEnd('/') ?? HttpdRoot;
        var file = root + (path.Contains("..", StringComparison.Ordinal) ? "/" : path.Split('?')[0]);
        if (file.EndsWith('/')) file += "index.html";
        var denied = false;
        SelinuxHttpRead(file, ref denied);
        if (denied) return (403, Error(403, "Forbidden", "You don't have permission to access this resource."));
        // apache reads as others do, or as the owner or a member of the group.
        for (var at = file; at.Length > 0; at = at[..at.LastIndexOf('/')])
            if (Files.TryGetValue(at, out var item) && (item.Mode & (at == file ? 4 : 1)) == 0 && item.Owner != "apache" && item.Group != "apache")
                return (403, Error(403, "Forbidden", "You don't have permission to access this resource."));
        if (Files.TryGetValue(file, out var page) && !page.IsDirectory) return (200, page.Content);
        return path is "/" or "" ? (403, Error(403, "Forbidden", "You don't have permission to access this resource."))
            : (404, Error(404, "Not Found", "The requested URL was not found on this server."));

        static string Error(int code, string title, string text) =>
            $"<!DOCTYPE HTML PUBLIC \"-//IETF//DTD HTML 2.0//EN\">\n<html><head>\n<title>{code} {title}</title>\n</head><body>\n<h1>{title}</h1>\n<p>{text}</p>\n</body></html>\n";
    }

    private bool ApplyWebTask(StepSpec step)
    {
        if (step.Op != "rhcsa_network_web") return false;
        Give("httpd");
        var port = step.Args.GetValueOrDefault("port", "80");
        Files[WebConf].Content = Files[WebConf].Content.Replace("\nListen 80\n", $"\nListen {port}\n", StringComparison.Ordinal);
        Put($"{HttpdRoot}/index.html", step.Args.GetValueOrDefault("page", "intranet") + "\n");
        EnableUnit("httpd.service", true);
        StartUnit("httpd.service");
        return true;
    }

    private bool? WebHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        if (type != "rhcsa_network_web") return null;
        var port = int.Parse(args.GetValueOrDefault("port", "80"), CultureInfo.InvariantCulture);
        var from = args.GetValueOrDefault("from", "172.25.250.11");
        return (!args.TryGetValue("closed", out var old) || !Listens("httpd", int.Parse(old, CultureInfo.InvariantCulture))) && Listens("httpd", port) && FirewallLets(from, port) && HttpPage("/" + args.GetValueOrDefault("file", "")) is (200, var body) && body.Contains(args.GetValueOrDefault("page", ""), StringComparison.Ordinal);
    }
}

public sealed partial class SimMachine
{
    /// <summary>What the lab's package server shows at a path: a file, or a list for a folder. Null when it has nothing there.</summary>
    internal string? LabPage(string path)
    {
        var at = LabWeb + path.TrimEnd('/');
        if (SourceTo("172.25.250.254") is null) return null;
        if (Files.TryGetValue(at, out var file) && !file.IsDirectory) return file.Content;
        var inside = Files.Keys.Where(p => p.StartsWith(at + "/", StringComparison.Ordinal)).Select(p => p[(at.Length + 1)..].Split('/')[0]).Distinct().Order(StringComparer.Ordinal).ToList();
        return inside.Count == 0 ? null : $"<h1>Index of {path}</h1>\n" + string.Concat(inside.Select(n => $"<a href=\"{n}\">{n}</a>\n"));
    }
}

public sealed partial class SimCommands
{
    private Result CurlCommand(List<string> args)
    {
        var (head, verbose, include) = (false, false, false);
        string? output = null, url = null, after = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-o" or "--output" && i + 1 < args.Count) output = args[++i];
            else if (args[i] is "-w" or "--write-out" && i + 1 < args.Count) after = args[++i];
            else if (args[i] is "-m" or "--max-time" or "--connect-timeout" && i + 1 < args.Count) i++;
            else if (args[i].StartsWith('-'))
            {
                var letters = args[i].Length > 1 && args[i][1] != '-' ? args[i] : "";
                head |= args[i] == "--head" || letters.Contains('I');
                verbose |= args[i] == "--verbose" || letters.Contains('v');
                include |= args[i] is "--include" or "--show-headers" || letters.Contains('i');
            }
            else url = args[i];
        if (url is null) return Fail("curl: try 'curl --help' for more information", 2);
        var address = url.Contains("://", StringComparison.Ordinal) ? url : "http://" + url;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "http") return Fail($"curl: (3) URL rejected or protocol not on this practice server: {url}", 3);
        var host = uri.Host.Trim('[', ']');
        if (host == SimMachine.LabHost && machine.LabPage(uri.AbsolutePath) is { } published) return output is null ? new Result(published) : Write(Full(output), published, User) is { } full ? Fail($"curl: (23) {full}", 23) : new Result("");
        if (machine.Lookup(host) is not { } found) return Fail($"curl: (6) Could not resolve host: {host}", 6);
        var self = found.Address.StartsWith("127.", StringComparison.Ordinal) || found.Address == "::1" || machine.OwnAddresses().Contains(found.Address);
        var server = self ? machine : machine.PeerAt(found.Address);
        var no = $"curl: (7) Failed to connect to {host} port {uri.Port} after 1 ms: Could not connect to server";
        // What -v tells about the way there goes to the error side, as curl's does.
        var trying = verbose ? $"*   Trying {found.Address}:{uri.Port}...\n" : "";
        Result Refused() => new("", 7, (verbose ? $"{trying}* connect to {found.Address} port {uri.Port} failed: Connection refused\n" : "") + no + "\n");
        if (server is null) return Refused();
        // Apache, or else a folder served by python. One bound to the loopback address is heard by this machine only.
        var folder = server.Listens("httpd", uri.Port) ? null : server.FolderServer(uri.Port) is { } one && (self || !one.Server.Address.StartsWith("127.", StringComparison.Ordinal)) ? one : ((string Unit, SimMachine.WebServer Server)?)null;
        if (folder is null && !server.Listens("httpd", uri.Port)) return Refused();
        if (!self && !server.FirewallLets(machine.SourceTo(found.Address)!, uri.Port)) return Refused();
        var asking = self ? found.Address : machine.SourceTo(found.Address)!;
        var (status, body) = folder is { } served ? server.FolderPage(served.Unit, served.Server, uri.AbsolutePath, asking) : server.HttpPage(uri.AbsolutePath);
        if (folder is null) server.LogPage(head ? "HEAD" : "GET", uri.AbsolutePath, status, body.Length, asking);
        string[] headers = [$"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 403 ? "Forbidden" : "Not Found")}", folder is null ? "Server: Apache/2.4.63 (Rocky Linux)" : "Server: SimpleHTTP/0.6 Python/3.12.16",
            $"Content-Length: {body.Length}", "Content-Type: text/html; charset=UTF-8", ""];
        var talk = !verbose ? "" : $"{trying}* Connected to {host} ({found.Address}) port {uri.Port}\n> {(head ? "HEAD" : "GET")} {uri.AbsolutePath} HTTP/1.1\n"
            + $"> Host: {uri.Authority}\n> User-Agent: curl/8.12.1\n> Accept: */*\n> \n"
            + string.Concat(headers.Select(h => $"< {h}\n"));
        var shown = head || include ? string.Concat(headers.Select(h => h + "\n")) : "";
        if (head) return Told(shown);
        // -w adds its own line after the page, with the status in it.
        var said = after?.Replace("%{http_code}", status.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("\\n", "\n", StringComparison.Ordinal) ?? "";
        if (output is null) return Told(shown + body + said);
        return Write(Full(output), shown + body, User) is { } why ? Fail($"curl: (23) {why}", 23) : Told(said);

        // The talk of -v comes before the page.
        Result Told(string text) => new(text, 0, talk) { Mixed = talk.Length > 0 ? talk + text : null };
    }

    private Result Sockets(List<string> args, string user)
    {
        var flags = string.Concat(args.Where(a => a.StartsWith('-')));
        var process = flags.Contains('p') && user == "root";
        var said = new StringBuilder($"State  Recv-Q Send-Q Local Address:Port  Peer Address:Port{(flags.Contains('p') ? "Process" : "")}\n");
        foreach (var (unit, name) in new[] { ("sshd", "sshd"), ("httpd", "httpd") })
        {
            if (!machine.IsUnitActive(unit + ".service")) continue;
            foreach (var port in machine.PortsOf(unit))
                said.Append($"LISTEN 0      {(unit == "sshd" ? 128 : 511),-6} {(unit == "sshd" ? "0.0.0.0" : "*"),18}:{port,-6}{(unit == "sshd" ? "0.0.0.0:*" : "*:*"),15}{(process ? $"    users:((\"{name}\",pid={MainProcessOf(unit + ".service")?.Pid ?? 800 + port % 97},fd=4))" : "")}\n");
        }
        foreach (var (unit, web) in machine.FolderServers())
            said.Append($"LISTEN 0      {5,-6} {web.Address,18}:{web.Port,-6}{"0.0.0.0:*",15}{(process ? $"    users:((\"python3\",pid={machine.Procs().FirstOrDefault(p => p.Unit == unit)?.Pid},fd=3))" : "")}\n");
        return new Result(said.ToString());
    }
}
