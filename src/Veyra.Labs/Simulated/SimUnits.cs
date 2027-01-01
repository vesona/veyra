using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>A unit the learner wrote, as systemd last read it: editing the file changes nothing until daemon-reload.</summary>
public sealed record SimUnit(string Text, bool Enabled = false, bool Active = false, bool Failed = false)
{
    /// <summary>What the unit's file held when systemd read it, to tell when it has been edited since.</summary>
    public string? Read { get; init; }
}

/// <summary>Services and timers the learner writes themselves.</summary>
public sealed partial class SimMachine
{
    public const string UnitFolder = "/etc/systemd/system/";

    /// <summary>Where "systemctl set-property" writes its lasting drop-ins.</summary>
    public const string ControlFolder = "/etc/systemd/system.control/";

    /// <summary>Keyed by full unit name, such as status-page.service.</summary>
    public readonly Dictionary<string, SimUnit> Units = new(StringComparer.Ordinal);
    public readonly HashSet<string> NamedGroups = new(StringComparer.Ordinal);

    /// <summary>Journal lines a service printed itself, with its unit: the program's name alone does not say which.</summary>
    internal readonly Dictionary<string, string> PrintedBy = new(StringComparer.Ordinal);

    // The units the exercises install are modelled on their own.
    public static bool IsOwnUnitName(string name) => (name.EndsWith(".service", StringComparison.Ordinal) || name.EndsWith(".timer", StringComparison.Ordinal))
        && !name.StartsWith(LabService.Unit, StringComparison.Ordinal) && !name.StartsWith(BackupJob.Name, StringComparison.Ordinal);

    public void ReloadUnits()
    {
        LoadedTimer = Files.GetValueOrDefault(BackupJob.TimerPath)?.Content;
        var written = Files.Where(f => !f.Value.IsDirectory && f.Key.StartsWith(UnitFolder, StringComparison.Ordinal)
                && IsOwnUnitName(f.Key[UnitFolder.Length..]))
            .ToDictionary(f => f.Key[UnitFolder.Length..], f => f.Value.Content);
        // A masked name points to /dev/null. A unit already running under it keeps running, and no longer starts at boot.
        foreach (var name in written.Keys.Where(n => Files[UnitFolder + n].Link == "/dev/null").ToArray())
        {
            written.Remove(name);
            if (Units.TryGetValue(name, out var held)) Units[name] = held with { Enabled = false };
        }
        foreach (var name in Units.Keys.Where(n => !written.ContainsKey(n) && !(Files.TryGetValue(UnitFolder + n, out var file) && file.Link == "/dev/null")).ToArray())
            Units.Remove(name);
        foreach (var (name, file) in written) Load(name, file);
    }

    /// <summary>
    /// Reads a unit that was written since the last daemon-reload, as systemd does when it is first asked about it. One
    /// that it has already read stays as it was.
    /// </summary>
    public void LoadNewUnit(string name)
    {
        if (!Units.ContainsKey(name) && Files.TryGetValue(UnitFolder + name, out var file) && file is { IsDirectory: false, Link: null }) Load(name, file.Content);
    }

    private void Load(string name, string file)
    {
        // Drop-ins come after the unit, so a later setting wins.
        var text = file + string.Concat(new[] { UnitFolder + name + ".d/", ControlFolder + name + ".d/" }.SelectMany(folder => Files
                .Where(f => !f.Value.IsDirectory && f.Key.StartsWith(folder, StringComparison.Ordinal) && f.Key.EndsWith(".conf", StringComparison.Ordinal))
                .OrderBy(f => f.Key, StringComparer.Ordinal))
            .Select(f => $"\n# {f.Key}\n{f.Value.Content}"));
        Units[name] = (Units.TryGetValue(name, out var unit) ? unit with { Text = text } : new SimUnit(text)) with { Read = file };
    }

    /// <summary>Every ExecStart= line in order. An empty one clears those before it, as in a drop-in.</summary>
    internal static List<string> ExecStarts(SimUnit unit, string key = "ExecStart")
    {
        var lines = new List<string>();
        foreach (var command in Values(unit, key))
            if (command.Length == 0) lines.Clear();
            // %% is how a unit writes a plain %. An unknown one such as %{ is passed on as it is.
            else lines.Add(command.Replace("%%", "%"));
        return lines;
    }

    public static string? Setting(SimUnit unit, string key) => Values(unit, key).LastOrDefault();

    /// <summary>Every value a key is given, in order. As systemd does, a key under the wrong heading is passed over.</summary>
    internal static IEnumerable<string> Values(SimUnit unit, string key)
    {
        var (section, home) = ("", HomeOf(key));
        foreach (var line in unit.Text.Split('\n').Select(l => l.Trim()))
        {
            // The text of each drop-in starts with its path, and has headings of its own.
            if (line.StartsWith("# /", StringComparison.Ordinal) && line.EndsWith(".conf", StringComparison.Ordinal)) section = "";
            else if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1];
            else if (line.StartsWith(key + "=", StringComparison.Ordinal) && (home is null || section == home)) yield return line[(key.Length + 1)..].Trim();
        }
    }

    /// <summary>The heading a key belongs under, for those that are easily put under another.</summary>
    private static string? HomeOf(string key) => key switch
    {
        "LimitNOFILE" or "ExecStart" or "ExecStartPre" or "User" or "Group" or "Type" or "Restart" or "RestartSec" or "WorkingDirectory" => "Service",
        "Wants" or "Requires" or "After" => "Unit",
        "WantedBy" => "Install",
        "OnCalendar" or "OnBootSec" or "OnStartupSec" or "OnActiveSec" or "OnUnitActiveSec" or "OnUnitInactiveSec" => "Timer",
        _ => null,
    };


    /// <summary>What a running web server of the learner's serves, from where.</summary>
    public sealed record WebServer(string Address, int Port, string Directory, string User);

    public IEnumerable<WebServer> WebServers() => Units.Values.Where(u => u.Active).Select(WebServerOf).OfType<WebServer>();

    /// <summary>The account a service runs as. DynamicUser=yes makes one up, which has no more rights than nobody.</summary>
    public static string RunsAs(SimUnit unit) => Setting(unit, "User") is { Length: > 0 } user ? user
        : IsOn(Setting(unit, "DynamicUser")) ? "nobody" : "root";

    internal static bool IsOn(string? setting) => setting is "yes" or "true" or "1" or "on";

    /// <summary>Reads "python3 -m http.server [--bind A] [--directory D] [PORT]", or returns null for any other command.</summary>
    public static WebServer? WebServerOf(SimUnit unit)
    {
        var command = Setting(unit, "ExecStart") ?? "";
        var home = Setting(unit, "WorkingDirectory") ?? "/";
        // "sh -c '...'" and "env python3" start the same server, and "cd DIR &&" before it only says where.
        if (ShellLine().Match(command) is { Success: true } shell)
        {
            command = shell.Groups["line"].Value;
            if (shell.Groups["home"].Success) home = shell.Groups["home"].Value;
        }
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words is ["exec" or "/usr/bin/env" or "/bin/env", ..]) words = words[1..];
        words = [.. words.SelectMany(w => w.StartsWith("--bind=", StringComparison.Ordinal) || w.StartsWith("--directory=", StringComparison.Ordinal) ? w.Split('=', 2) : [w])];
        if (words is not [var python, "-m", "http.server", ..] || python is not ("/usr/bin/python3" or "/bin/python3" or "python3")) return null;
        var (address, port, directory) = ("0.0.0.0", 8000, home);
        for (var i = 3; i < words.Length; i++)
        {
            var next = i + 1 < words.Length ? words[i + 1] : "";
            if (words[i] is "--bind" or "-b") (address, i) = (next, i + 1);
            else if (words[i] is "--directory" or "-d") (directory, i) = (next, i + 1);
            else if (int.TryParse(words[i], out var number)) port = number;
            else return null;
        }
        return new(address, port, directory.TrimEnd('/'), RunsAs(unit));
    }

    /// <summary>GET from one of the learner's web servers, or null when none listens on that port.</summary>
    public (int Status, string Body)? Fetch(string host, int port, string path)
    {
        if (WebServers().FirstOrDefault(s => s.Port == port) is not { } server || Resolve(host) is not { } address || !address.StartsWith("127."))
            return null;
        // Listening on the IPv6 loopback only, it cannot be reached at 127.0.0.1; "localhost" tries both.
        if (server.Address == "::1" && host is not ("localhost" or "::1")) return null;
        var file = server.Directory + (path.EndsWith('/') ? path + "index.html" : path);
        return !file.Contains("..", StringComparison.Ordinal) && CanReach(file, server.User)
            && Files.TryGetValue(file, out var found) && !found.IsDirectory && Allows(found, server.User, 4)
            ? (200, found.Content) : (404, "File not found\n");
    }

    [GeneratedRegex(@"\A(/usr)?/bin/(ba)?sh\s+-c\s+(['""])(?:cd (?<home>/[^\s'"";&|<>$]*) && )?(?<line>[^'"";&|<>$]*)\3\z")]
    private static partial Regex ShellLine();

    public bool CanReach(string path, string user)
    {
        for (var at = path; at.LastIndexOf('/') > 0;)
        {
            at = at[..at.LastIndexOf('/')];
            if (Files.TryGetValue(at, out var folder) && !Allows(folder, user, 1)) return false;
        }
        return true;
    }
}
