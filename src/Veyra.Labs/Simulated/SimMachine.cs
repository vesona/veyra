using System.Security.Cryptography;
using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

public sealed class SimFile
{
    public string Content = "";
    public string Owner = "root";
    public string Group = "root";
    public int Mode = 0b110_100_100; // 644
    public bool IsDirectory;
    /// <summary>For a symbolic link, the path it points to, as it was written.</summary>
    public string? Link;
    /// <summary>When the content last changed, as ls -l and find -mmin see it.</summary>
    public DateTime Modified = DateTime.UtcNow;
    /// <summary>Its number as ls -i shows it, given out when first asked for. Names that share it are hard links.</summary>
    internal int Inode;
    /// <summary>The SELinux type, when it is not the one the file's place gives it.</summary>
    public string? Label;
    /// <summary>The length of a file whose bytes are not kept, such as one made by dd.</summary>
    internal long Size;
    /// <summary>The attributes chattr sets, as lsattr names them.</summary>
    internal string Attributes = "";
    /// <summary>The entries setfacl added. With them, the group bits of the mode are the mask.</summary>
    public SimAcl? Acl;
    /// <summary>On a folder, the entries new files in it start with.</summary>
    public SimAcl? DefaultAcl;
}

public sealed record SimFileState(string Content, string Owner, string Group, int Mode, bool IsDirectory,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Link = null,
    DateTime? Modified = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Label = null)
{
    /// <summary>Kept on the practice server, so that hard links are still one file after a save.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Inode { get; init; }
    /// <summary>The length of a file whose bytes are not kept.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? Size { get; init; }

    /// <summary>The attributes chattr set.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Attributes { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SimAcl? Acl { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SimAcl? DefaultAcl { get; init; }
}

/// <summary>Everything about a simulated machine, so an unfinished problem survives a restart of the app.</summary>
public sealed record SimState(Dictionary<string, SimFileState> Files, string[] Journal, bool Enabled, bool Active, bool Failed, int ListeningPort, string DbHost,
    Dictionary<string, string[]>? Groups = null, bool TimerEnabled = false, bool TimerActive = false, bool BackupFailed = false,
    Dictionary<string, SimUnit>? Units = null, string[]? NamedGroups = null,
    Dictionary<string, bool>? LockedUsers = null, Dictionary<string, bool>? ExpiredUsers = null, Dictionary<string, string>? UserShells = null,
    Dictionary<string, int>? AccountExpiry = null)
{
    /// <summary>The other machines on the practice network.</summary>
    public Dictionary<string, SimState>? Peers { get; init; }
    public Dictionary<string, string>? PrintedBy { get; init; }
    public string? MachineName { get; init; }
    /// <summary>Primary groups that usermod -g has changed. Everyone else has the group named after them.</summary>
    public Dictionary<string, string>? PrimaryGroups { get; init; }
    /// <summary>The backup timer as systemd last read it, which an edit does not change until daemon-reload.</summary>
    public string? LoadedTimer { get; init; }
}

/// <summary>
/// A small in-memory model of an Ubuntu server: files with owners and modes, one systemd service,
/// hosts-file resolution. It is a teaching simulation, never a claim about a real machine.
/// </summary>
public sealed partial class SimMachine
{
    public const string HostName = "veyra-sim";
    public const string Learner = "student";

    /// <summary>
    /// How long one pattern may take on one text. It is only there to stop patterns that never end. The time is counted by the
    /// clock, so a short limit would also stop good ones, and grade right work as wrong, whenever the computer is busy.
    /// </summary>
    internal static readonly TimeSpan LongestMatch = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How many services are starting one another just now. A service whose own script starts it again would go on until
    /// the stack is used up, which ends the whole app.
    /// </summary>
    internal int ServicesInside;
    internal const int MostServicesInside = 8;
    /// <summary>A job of a pipeline is at work here. What it does starts no other pipeline, or they could go on for ever.</summary>
    internal bool PipelineAtWork;

    /// <summary>What this machine calls itself: in the prompt, to hostname and in its journal.</summary>
    public string Name { get; private set; } = HostName;

    /// <summary>A container is called by the start of its number.</summary>
    internal void NameContainer(string name) => Name = name;

    /// <summary>Gives the machine the name it goes by where it stands, such as web-01.</summary>
    public void Rename(string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-z][a-z0-9-]{0,30}\z")) throw new ArgumentException("Not a host name: " + name, nameof(name));
        lock (_gate)
        {
            if (name == Name) return;
            if (Files.TryGetValue("/etc/hosts", out var hosts))
                hosts.Content = hosts.Content.Replace($"127.0.1.1 {Name}\n", $"127.0.1.1 {name}\n", StringComparison.Ordinal);
            if (Files.TryGetValue("/etc/hostname", out var file) && file.Content == Name + "\n") file.Content = name + "\n";
            Name = name;
        }
    }

    public readonly Dictionary<string, SimFile> Files = new(StringComparer.Ordinal);
    public readonly List<string> Journal = [];
    public bool Enabled;
    public bool Active;
    public bool Failed;
    public int ListeningPort;
    private string _dbHost = "";
    private Lock _gate = new();

    public Lock Gate => _gate;

    /// <summary>
    /// A server this one needs and cannot reach, set by whoever runs several machines together. Not part of the saved state.
    /// </summary>
    public string? CutOffFrom { get; set; }

    /// <summary>
    /// Where the machine's time comes from. The real clock unless a test or a scenario gives another. Its zone is UTC
    /// whatever the computer's is, as on a freshly installed server, and timedatectl changes it from there.
    /// </summary>
    public TimeProvider Clock { get; }

    /// <summary>The time on the machine, as its own zone reads it.</summary>
    public DateTime Now => IsRhcsa ? RhcsaNow : Clock.GetLocalNow().DateTime + Ahead;

    /// <summary>How far "sleep" has moved the clock on a copy that is being checked. The learner's own server never waits.</summary>
    internal TimeSpan Ahead { get; set; }
    internal bool SleepMovesClock { get; init; }

    // The same moments as the clock it is given, read in UTC.
    private sealed class InUtc(TimeProvider real) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => real.GetUtcNow();
        public override long TimestampFrequency => real.TimestampFrequency;
        public override long GetTimestamp() => real.GetTimestamp();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => real.CreateTimer(callback, state, dueTime, period);
    }

    public SimMachine(TimeProvider? clock = null)
    {
        Clock = clock as InUtc ?? new InUtc(clock ?? TimeProvider.System);
        CronRanTo = Now;
        foreach (var dir in new[] { "/", "/etc", "/etc/systemd", "/etc/systemd/system", "/opt", "/home", "/var", "/var/log", "/var/backups", "/srv", "/usr", "/usr/local", "/usr/local/bin", "/tmp", "/var/tmp", "/root" })
            Files[dir] = new SimFile { IsDirectory = true, Mode = Octal("755"), Modified = Now };
        Files["/tmp"].Mode = Files["/var/tmp"].Mode = Octal("1777");
        Files["/root"].Mode = Octal("700");
        Files[$"/home/{Learner}"] = new SimFile { IsDirectory = true, Owner = Learner, Group = Learner, Mode = Octal("750"), Modified = Now };
        Put("/etc/hostname", HostName + "\n");
        Put("/etc/hosts", $"127.0.0.1 localhost\n127.0.1.1 {HostName}\n");
        Put("/etc/os-release", "PRETTY_NAME=\"Ubuntu Server (simulated)\"\nID=ubuntu\n");
        SetUpSystemCron();
        SettleIn();
    }

    // A few everyday files, so that the home folder looks lived in. No problem reads them and none of them is a clue.
    private void SettleIn()
    {
        var home = $"/home/{Learner}";
        Files[$"{home}/Documents"] = new SimFile { IsDirectory = true, Owner = Learner, Group = Learner, Mode = Octal("755"), Modified = Now };
        Put($"{home}/todo.txt", "- Label the spare patch cables\n- Book a time for the next updates\n- Tidy the shared drive\n", Learner, Learner);
        Put($"{home}/Documents/on-call.txt", "On call this week\n\nMonday to Wednesday: Sam\nThursday and Friday: Priya\n", Learner, Learner);
        Put($"{home}/Documents/handover.txt", "Toner for the front desk printer is ordered.\nThe meeting room screen needs a new cable.\n", Learner, Learner);
    }

    // Both take the gate: the app saves and resets from its own threads while a terminal may be changing the machine.
    public SimState Export()
    {
        lock (_gate)
        {
            return Snapshot();
        }
    }

    private SimState Snapshot() => new(
        NumberHardLinks().ToDictionary(f => f.Key, f => new SimFileState(f.Value.Content, f.Value.Owner, f.Value.Group, f.Value.Mode, f.Value.IsDirectory, f.Value.Link, f.Value.Modified, f.Value.Label)
        { Inode = IsRhcsa && f.Value.Inode > 0 ? f.Value.Inode : null, Size = f.Value.Size > 0 ? f.Value.Size : null,
            Attributes = f.Value.Attributes.Length > 0 ? f.Value.Attributes : null,
            Acl = f.Value.Acl?.Copy(), DefaultAcl = f.Value.DefaultAcl?.Copy() }),
        [.. Journal], Enabled, Active, Failed, ListeningPort, _dbHost,
        Groups.ToDictionary(g => g.Key, g => g.Value.ToArray()), TimerEnabled, TimerActive, BackupFailed,
        new(Units), [.. NamedGroups],
        new(LockedUsers), new(ExpiredUsers), new(UserShells), new(AccountExpiry))
    {
        Peers = Peers.Count == 0 ? null : Peers.ToDictionary(p => p.Key, p => p.Value.Export()),
        MachineName = IsRhcsa ? Name : null,
        PrimaryGroups = PrimaryGroups.Count == 0 ? null : new(PrimaryGroups),
        LoadedTimer = LoadedTimer,
        PrintedBy = PrintedBy.Count == 0 ? null : new(PrintedBy),
    };

    public void Import(SimState state)
    {
        lock (_gate)
        {
            Replace(state);
        }
    }

    private void Replace(SimState state)
    {
        Peers.Clear();
        foreach (var (name, saved) in state.Peers ?? [])
        {
            var peer = new SimMachine(Clock);
            peer.Import(saved);
            AddPeer(name, peer);
        }
        if (state.MachineName is { } called) Name = called;
        Files.Clear();
        var linked = new Dictionary<int, SimFile>();
        foreach (var (path, f) in state.Files)
        {
            if (f.Inode is { } number && linked.TryGetValue(number, out var same)) { Files[path] = same; continue; }
            Files[path] = new SimFile { Content = f.Content, Owner = f.Owner, Group = f.Group, Mode = f.Mode, IsDirectory = f.IsDirectory, Link = f.Link, Modified = f.Modified ?? Now, Inode = f.Inode ?? 0, Label = f.Label, Size = f.Size ?? 0, Attributes = f.Attributes ?? "" , Acl = f.Acl?.Copy(), DefaultAcl = f.DefaultAcl?.Copy() };
            if (f.Inode is { } first) linked[first] = Files[path];
        }
        Journal.Clear();
        Journal.AddRange(state.Journal);
        (Enabled, Active, Failed, ListeningPort, _dbHost) = (state.Enabled, state.Active, state.Failed, state.ListeningPort, state.DbHost);
        (TimerEnabled, TimerActive, BackupFailed) = (state.TimerEnabled, state.TimerActive, state.BackupFailed);
        Units.Clear();
        foreach (var (name, unit) in state.Units ?? []) Units[name] = unit;
        PrimaryGroups.Clear();
        foreach (var (u, g) in state.PrimaryGroups ?? []) PrimaryGroups[u] = g;
        LoadedTimer = state.LoadedTimer;
        PrintedBy.Clear();
        foreach (var (line, unit) in state.PrintedBy ?? []) PrintedBy[line] = unit;
        NamedGroups.Clear();
        NamedGroups.UnionWith(state.NamedGroups ?? []);
        LockedUsers.Clear();
        foreach (var (u, v) in state.LockedUsers ?? []) LockedUsers[u] = v;
        ExpiredUsers.Clear();
        foreach (var (u, v) in state.ExpiredUsers ?? []) ExpiredUsers[u] = v;
        UserShells.Clear();
        foreach (var (u, v) in state.UserShells ?? []) UserShells[u] = v;
        AccountExpiry.Clear();
        foreach (var (u, v) in state.AccountExpiry ?? []) AccountExpiry[u] = v;
        // A machine saved before there were groups keeps the ones a new machine has.
        if (state.Groups is null) return;
        Groups.Clear();
        foreach (var (user, groups) in state.Groups) Groups[user] = [.. groups];
    }

    public static int Octal(string mode) => Convert.ToInt32(mode, 8);

    /// <summary>As on Linux. Each folder on the way is kept under its whole path, so a very long one would fill the memory.</summary>
    internal const int LongestPath = 4096;

    public void Put(string path, string content, string owner = "root", string group = "root", string mode = "644")
    {
        if (path.Length > LongestPath) throw new PathTooLongException();
        var parent = path[..path.LastIndexOf('/')];
        for (var i = 1; i <= parent.Length; i++)
            if ((i == parent.Length || parent[i] == '/') && !Files.ContainsKey(parent[..i]))
                Files[parent[..i]] = new SimFile { IsDirectory = true, Mode = Octal("755"), Modified = Now };
        // Writing over a file leaves its label.
        Files[path] = new SimFile { Content = content, Owner = owner, Group = group, Mode = Octal(mode), Modified = Now, Label = Files.GetValueOrDefault(path)?.Label };
    }

    /// <summary>A file of the learner's own. Folders made on the way to it are theirs too.</summary>
    private void PutInHome(string path, string content)
    {
        var full = $"/home/{Learner}";
        foreach (var part in path.Split('/')[..^1])
        {
            full += "/" + part;
            if (!Files.ContainsKey(full))
                Files[full] = new SimFile { IsDirectory = true, Owner = Learner, Group = Learner, Mode = Octal("755"), Modified = Now };
        }
        Put($"/home/{Learner}/{path}", content, Learner, Learner);
    }

    public void Apply(StepSpec step)
    {
        if (step.Op.StartsWith(RhcsaCatalog.Prefix, StringComparison.Ordinal))
        {
            ApplyRhcsa(step);
            return;
        }
        if (step.Op == Environments.RockyCatalog.WrongZone)
        {
            Environments.RockyCatalog.Instance.ValidateOperation(step);
            SetUpRocky(int.Parse(step.Args["port"]));
            return;
        }
        OperationCatalog.Validate(step);
        var a = step.Args;
        switch (step.Op)
        {
            case OperationCatalog.RouteNetwork:
                ApplyRoutes(step);
                break;
            case OperationCatalog.BootDataDisk or OperationCatalog.BootTarget:
                ApplyBoot(step);
                break;
            case OperationCatalog.InstallTeamGit:
                ApplyTeamGit(step);
                break;
            case OperationCatalog.InstallBoard:
                ApplyBoard(step);
                break;
            case OperationCatalog.InstallHomeFile:
                PutInHome(a["path"], a["text"]);
                break;
            case OperationCatalog.InstallHomeDatabase:
                var made = (SimSqlite.Engine ?? throw new InvalidOperationException("The host supplies no database engine.")).Run("", [], [a["sql"]], "");
                PutInHome(a["path"], made.Saved ?? throw new InvalidOperationException($"The database could not be made: {made.Error}"));
                break;
            case OperationCatalog.InstallService:
                Put(LabService.ProgramPath, LabService.Program);
                Put(LabService.ConfigPath, LabService.Config(int.Parse(a["port"])), "root", LabService.User, "640");
                Put(LabService.UnitPath, LabService.UnitFile);
                SetHost(LabService.DbHost, "127.0.0.1");
                Enabled = true;
                Start();
                break;
            case OperationCatalog.ConfigAccess:
                var config = Files[LabService.ConfigPath];
                (config.Owner, config.Group, config.Mode) = (a["owner"], a["group"], Octal(a["mode"]));
                break;
            case OperationCatalog.ServiceState:
                Enabled = a["enabled"] == "true";
                if (a["running"] == "true") Start();
                else Stop();
                break;
            case OperationCatalog.HostsEntry:
                SetHost(a["name"], a["address"]);
                break;
            case OperationCatalog.ConfigValue:
                var settings = Files[LabService.ConfigPath];
                settings.Content = string.Join('\n', settings.Content.Split('\n')
                    .Select(l => l.StartsWith(a["key"] + "=", StringComparison.Ordinal) ? $"{a["key"]}={a["value"]}" : l));
                break;
            case OperationCatalog.InstallRunaway:
                Put(Runaway.Path, Runaway.Text);
                ReloadUnits();
                Units[Runaway.Unit] = Units[Runaway.Unit] with { Enabled = true, Active = true };
                break;
            case OperationCatalog.InstallReport:
                Groups.TryAdd(ReportJob.User, []);
                Put(ReportJob.Source, BackupJob.CurrentData);
                Put(ReportJob.Folder + "/.keep", "");
                Put(ReportJob.Script, ReportJob.ScriptText, mode: "755");
                Put(ReportJob.UnitPath, ReportJob.UnitText);
                ReloadUnits();
                Units[ReportJob.Unit] = Units[ReportJob.Unit] with { Failed = true };
                Put(ReportJob.Log, $"cp: cannot create regular file '{ReportJob.Target}': Permission denied\n");
                Log("systemd[1]", $"{ReportJob.Unit}: Failed with result 'exit-code'.");
                LogFailedStart(ReportJob.Unit);
                break;
            case OperationCatalog.InstallRival:
                Stop();
                Put(UnitFaults.RivalPath, UnitFaults.Rival(int.Parse(a["port"])));
                ReloadUnits();
                Units[UnitFaults.RivalUnit] = Units[UnitFaults.RivalUnit] with { Enabled = true, Active = true };
                Log("systemd[1]", $"Started {UnitFaults.RivalUnit} - Old inventory pages.");
                break;
            case OperationCatalog.NameSources:
                Put(NetworkFaults.NameServicePath, $"passwd:         files systemd\ngroup:          files systemd\nshadow:         files\nhosts:          {a["sources"]}\nnetworks:       files\n", "root", "root", "644");
                break;
            case OperationCatalog.Firewall:
                var rules = NetworkFaults.Ruleset(int.Parse(a["port"]), a["mode"]);
                Put(NetworkFaults.ConfigPath, rules, "root", "root", "755");
                EnableFirewall(true);
                LoadRules(rules);
                break;
            case OperationCatalog.UnitDropIn:
                Put(UnitFaults.DropInPath, UnitFaults.DropIn(a["user"]));
                break;
            case OperationCatalog.UnitProgram:
                Put(LabService.UnitPath, UnitFaults.UnitWithProgram(a["program"]));
                break;
            case OperationCatalog.UnitSetting:
                Stop();
                Put(UnitSettings.Path(a["setting"]), UnitSettings.DropIn(a["setting"]));
                Start();
                break;
            case OperationCatalog.ProgramAccess:
                Files[LabService.ProgramPath].Mode = Octal(a["mode"]);
                break;
            default:
                if (!ApplyAccess(step)) ApplyFamily(step);
                break;
        }
    }

    public void SetHost(string name, string address)
    {
        var hosts = Files["/etc/hosts"];
        var lines = hosts.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.Split(' ', '\t').Skip(1).Contains(name)).ToList();
        lines.Add($"{address} {name}");
        hosts.Content = string.Join('\n', lines) + "\n";
    }

    public string? Resolve(string name, bool ipv4Only = false)
    {
        if (System.Net.IPAddress.TryParse(name, out _)) return name;
        // Without "files" on the hosts line, /etc/hosts is never read.
        var sources = Files.GetValueOrDefault(NetworkFaults.NameServicePath)?.Content.Split('\n')
            .LastOrDefault(l => l.StartsWith("hosts:", StringComparison.Ordinal));
        if (sources is not null && !sources.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Contains("files")) return null;
        foreach (var line in Files.GetValueOrDefault("/etc/hosts")?.Content.Split('\n') ?? [])
        {
            var parts = line.Split('#')[0].Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1 && parts.Skip(1).Contains(name) && !(ipv4Only && parts[0].Contains(':'))) return parts[0];
        }
        // On the bench the router knows the other machines by name.
        return Wire?.NameServer(name);
    }

    public void Log(string source, string message) => LogAt(Now, source, message);

    // What systemd writes at "err" when a job that runs once fails, so that "journalctl -p err" finds it.
    private void LogFailedStart(string unit) =>
        Log("systemd[1]", $"Failed to start {unit} - {(Units.TryGetValue(unit, out var found) ? Setting(found, "Description") : null) ?? unit}.");

    internal void LogAt(DateTime at, string source, string message) => Journal.Add($"{at:MMM dd HH:mm:ss} {Name} {source}: {message}");

    /// <summary>The last minute whose cron jobs have been run.</summary>
    internal DateTime CronRanTo { get; set; }

    public void Stop()
    {
        if (Active) Log("systemd[1]", "Stopped veyra-inventory.service - Veyra inventory API.");
        Active = Failed = false;
        ListeningPort = 0;
    }

    public void Start()
    {
        StartError = null;
        if (!Files.ContainsKey(LabService.UnitPath)) { Stop(); return; }
        // Refused before anything happens: a service already running stays as it is.
        if (MissingRequirement() is { } missing)
        {
            StartError = $"Failed to start {LabService.Unit}.service: Unit {missing} not found.";
            return;
        }
        Stop();
        Log("systemd[1]", "Started veyra-inventory.service - Veyra inventory API.");
        var unit = ServiceSettings();
        var user = unit.GetValueOrDefault("User", "root");

        string? Fault()
        {
            var path = unit.GetValueOrDefault("ExecStart", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            if (!Files.TryGetValue(path, out var program))
                return $"python3: can't open file '{path}': [Errno 2] No such file or directory";
            if (!Allows(program, user, 4))
                return $"python3: can't open file '{path}': [Errno 13] Permission denied";
            if (!Files.TryGetValue(LabService.ConfigPath, out var config))
                return $"FileNotFoundError: [Errno 2] No such file or directory: '{LabService.ConfigPath}'";
            if (!Allows(config, user, 4))
                return $"PermissionError: [Errno 13] Permission denied: '{LabService.ConfigPath}'";
            var settings = Parse(config.Content);
            if (!int.TryParse(settings.GetValueOrDefault("PORT"), out var port)) return "KeyError: 'PORT'";
            if (!settings.TryGetValue("DB_HOST", out var db)) return "KeyError: 'DB_HOST'";
            if (WebServers().Any(s => s.Port == port)) return "OSError: [Errno 98] Address already in use";
            (ListeningPort, _dbHost) = (port, db);
            return null;
        }

        if (SetupFails(unit)) return;
        if (Fault() is { } fault)
        {
            Failed = true;
            Log("python3[1412]", "Traceback (most recent call last):");
            Log("python3[1412]", fault);
            Log("systemd[1]", "veyra-inventory.service: Main process exited, code=exited, status=1/FAILURE");
            Log("systemd[1]", "veyra-inventory.service: Failed with result 'exit-code'.");
            return;
        }
        Active = true;
        Log("python3[1412]", $"listening on {ListeningPort}");
    }

    /// <summary>Returns the HTTP status and body of GET url, or status 0 when nothing answers.</summary>
    public (int Status, string Body) Get(string host, int port)
    {
        var address = Resolve(host);
        if (!Active || port != ListeningPort || address is null || !address.StartsWith("127.")) return (0, "");
        if (CutOffFrom is { } other)
        {
            Log("python3[1412]", $"database on {other} unreachable: timed out");
            return (503, "database unreachable\n");
        }
        if (Resolve(_dbHost, ipv4Only: true)?.StartsWith("127.") == true) return (200, "ok\n");
        Log("python3[1412]", $"database {_dbHost} unreachable: timed out");
        return (503, "database unreachable\n");
    }

    public static string Sha256(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static Dictionary<string, string> Parse(string text) => text.Split('\n')
        .Where(l => l.Contains('=') && !l.StartsWith('#'))
        .Select(l => l.Split('=', 2))
        .GroupBy(p => p[0].Trim())
        .ToDictionary(g => g.Key, g => g.Last()[1].Trim());
}
