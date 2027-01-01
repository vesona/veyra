using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>The team folder and the backup job on the simulated server.</summary>
public sealed partial class SimMachine
{
    public const int SetGroupId = 0b10_000_000_000; // 2000

    /// <summary>Who belongs to which groups, besides the group named after them.</summary>
    public readonly Dictionary<string, HashSet<string>> Groups = new(StringComparer.Ordinal) { [Learner] = ["sudo"] };
    public readonly Dictionary<string, bool> LockedUsers = new(StringComparer.Ordinal);
    public readonly Dictionary<string, bool> ExpiredUsers = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> UserShells = new(StringComparer.Ordinal);
    /// <summary>The day an account stops working, counted from 1 January 1970 as /etc/shadow keeps it. Expired ones without a day are on day 0.</summary>
    public readonly Dictionary<string, int> AccountExpiry = new(StringComparer.Ordinal);
    public bool TimerEnabled;
    public bool TimerActive;
    public bool BackupFailed;

    /// <summary>Whether the leftover dump still takes the backup disk. Emptying it frees the space, as removing it does.</summary>
    public bool LeftoverFillsDisk => Files.TryGetValue(BackupJob.Leftover, out var dump) && dump.Content.Length > 0;

    public bool UserExists(string name) => Inside is { } box ? box.HasUser(name) : IsRhcsa ? RhcsaUserExists(name) : name is "root" or "nobody" or "www-data" or Learner or LabService.User || Groups.ContainsKey(name)
        || (name == BackupJob.User && Files.ContainsKey(BackupJob.ServicePath));

    public bool GroupExists(string name) => Inside is { } box ? box.HasGroup(name) : IsRhcsa ? RhcsaGroupExists(name) : name == "nogroup" || (name != "nobody" && UserExists(name)) || NamedGroups.Contains(name) || Groups.Values.Any(g => g.Contains(name));

    // Ubuntu gives "nobody" the group "nogroup"; everyone else has a group named after them.
    public IEnumerable<string> GroupsOf(string user) => Inside is { } box ? box.GroupsOf(user) : IsRhcsa ? RhcsaGroupsOf(user) : new[] { PrimaryGroup(user) }.Concat(Groups.GetValueOrDefault(user)?.Order().Where(g => g != PrimaryGroup(user)) ?? Enumerable.Empty<string>());

    internal readonly Dictionary<string, string> PrimaryGroups = new(StringComparer.Ordinal);

    internal string PrimaryGroup(string user) => Inside is { } box ? box.FirstGroup(user) : PrimaryGroups.GetValueOrDefault(user) ?? (user == "nobody" ? "nogroup" : user);

    internal string? LoadedTimer;

    /// <summary>The backup timer as systemd knows it.</summary>
    internal string BackupTimer => LoadedTimer ?? Files.GetValueOrDefault(BackupJob.TimerPath)?.Content ?? "";

    /// <summary>bits: 4 read, 2 write, 1 execute.</summary>
    public bool Allows(SimFile file, string user, int bits)
    {
        // Root may read and write anything, but runs a file only when somebody may.
        if (user == "root") return (bits & 1) == 0 || file.IsDirectory || (file.Mode & 0b001_001_001) != 0;
        if (file.Acl is { } acl && file.Owner != user) return Listed(acl, file, user, bits);
        var shift = file.Owner == user ? 6 : GroupsOf(user).Contains(file.Group) ? 3 : 0;
        return ((file.Mode >> shift) & bits) == bits;
    }

    // As Linux reads a list: an entry for the user decides; else any of their groups that is listed may allow it, and
    // one that is listed but allows too little still keeps "others" out. The mask limits every one of these.
    private bool Listed(SimAcl acl, SimFile file, string user, int bits)
    {
        var mask = (file.Mode >> 3) & 7;
        if (acl.Users.TryGetValue(user, out var own)) return (own & mask & bits) == bits;
        var groups = GroupsOf(user).ToHashSet(StringComparer.Ordinal);
        var listed = acl.Groups.Where(g => groups.Contains(g.Key)).Select(g => g.Value).ToList();
        if (groups.Contains(file.Group)) listed.Add(acl.Group);
        return listed.Count > 0 ? listed.Any(g => (g & mask & bits) == bits) : (file.Mode & bits) == bits;
    }

    private void ApplyFamily(StepSpec step)
    {
        var a = step.Args;
        switch (step.Op)
        {
            case OperationCatalog.InstallTeam:
                foreach (var person in TeamShare.People) Groups.TryAdd(person, []);
                break;
            case OperationCatalog.InstallTeamFiles:
                Put(ProjectNames.TeamNotesSource(a["team"]), ProjectNames.Notes(a["team"]));
                Put(ProjectNames.TeamSummarySource(a["team"]), ProjectNames.Summary(a["team"]));
                break;
            case OperationCatalog.InstallLeaver:
                Put(Leaver.Script, Leaver.ScriptText, mode: "755");
                Put($"/etc/systemd/system/{Leaver.Job}.service", Leaver.ServiceText);
                Put($"/etc/systemd/system/{Leaver.Job}.timer", Leaver.TimerText);
                Put(Leaver.SudoRulePath, Leaver.SudoRule, mode: "440");
                Put(Leaver.Output, Leaver.OutputText, Leaver.Name, TeamShare.Group, "644");
                Put(Leaver.Handover, Leaver.HandoverText, Leaver.Name, TeamShare.Group, "600");
                ReloadUnits();
                Units[Leaver.Job + ".timer"] = Units[Leaver.Job + ".timer"] with { Enabled = true, Active = true };
                break;
            case OperationCatalog.InstallPage:
                Put(ProjectNames.PageSource, ProjectNames.Page(a["team"]));
                break;
            case OperationCatalog.InstallSite:
                Groups.TryAdd(ProjectNames.SiteUser, []);
                Put("/srv/www/index.html", ProjectNames.Page(a["team"]));
                Put(ProjectNames.SiteUnitPath, ProjectNames.SiteUnit(a["port"], a["bind"]));
                ReloadUnits();
                Units["status-page.service"] = Units["status-page.service"] with { Enabled = true, Active = true };
                break;
            case OperationCatalog.InstallData:
                Put(BackupJob.Source(a["data"]), BackupJob.CurrentData);
                break;
            case OperationCatalog.InstallShare:
                foreach (var person in TeamShare.People) Groups[person] = [TeamShare.Group];
                Put($"{TeamShare.File}", "Quarterly summary (practice data).\n", "root", TeamShare.Group, "660");
                (Files[TeamShare.Folder].Group, Files[TeamShare.Folder].Mode) = (TeamShare.Group, Octal("2770"));
                break;
            case OperationCatalog.GroupMember:
                if (a["member"] == "true") Groups[a["user"]].Add(TeamShare.Group);
                else Groups[a["user"]].Remove(TeamShare.Group);
                break;
            case OperationCatalog.FolderAccess:
                (Files[TeamShare.Folder].Group, Files[TeamShare.Folder].Mode) = (a["group"], Octal(a["mode"]));
                break;
            case OperationCatalog.InstallBackup:
                Put(BackupJob.Source(a["data"]), BackupJob.CurrentData);
                Put(BackupJob.Script, BackupJob.ScriptText(a["data"]), mode: "755");
                Put(BackupJob.ServicePath, BackupJob.ServiceText);
                Put(BackupJob.TimerPath, BackupJob.TimerText);
                LoadedTimer = BackupJob.TimerText;
                Put(BackupJob.Destination + "/.keep", "");
                Files.Remove(BackupJob.Destination + "/.keep"); // only the folder is wanted
                var destination = Files[BackupJob.Destination];
                (destination.Owner, destination.Group, destination.Mode) = (BackupJob.User, BackupJob.User, Octal("750"));
                TimerEnabled = TimerActive = true;
                RunBackup(); // one earlier copy, and its trace in the journal
                break;
            case OperationCatalog.TimerState:
                (TimerActive, TimerEnabled) = (a["running"] == "true", a["enabled"] == "true");
                break;
            case OperationCatalog.ScriptMode:
                Files[BackupJob.Script].Mode = Octal(a["mode"]);
                break;
            case OperationCatalog.ReportMode:
                Files[TeamShare.File].Mode = Octal(a["mode"]);
                break;
            case OperationCatalog.TimerSchedule:
                Files[BackupJob.TimerPath].Content = a["when"] == "monthly" ? BackupJob.MonthlyTimerText : BackupJob.TimerText;
                LoadedTimer = Files[BackupJob.TimerPath].Content;
                break;
            case OperationCatalog.ScriptSource:
                Put(BackupJob.OldSource(a["data"]), BackupJob.OldData);
                Files[BackupJob.Script].Content = OperationCatalog.SourceScript(a["data"], a["source"]);
                RunBackup();
                break;
            case OperationCatalog.BackupMode:
                Files[BackupJob.Destination].Mode = Octal(a["mode"]);
                break;
            case OperationCatalog.BackupOwner:
                (Files[BackupJob.Destination].Owner, Files[BackupJob.Destination].Group) = (a["owner"], a["owner"]);
                break;
            case OperationCatalog.FillBackupDisk:
                Put(BackupJob.Leftover, new string('0', 64));
                RunBackup(); // so the job's last run is the failed one the ticket speaks of
                break;
            case OperationCatalog.RunBackupJob:
                RunBackup();
                break;
            case OperationCatalog.InstallLabUser:
                string labUser = a["user"];
                string labGroup = a["group"];
                NamedGroups.Add(labGroup);
                Groups.TryAdd(labUser, []);
                Groups[labUser].Add(labGroup);
                LockedUsers[labUser] = false;
                ExpiredUsers[labUser] = false;
                AccountExpiry.Remove(labUser);
                UserShells[labUser] = LabUser.BashShell;
                Put($"/home/{labUser}/.keep", "");
                Files.Remove($"/home/{labUser}/.keep");
                if (Files.TryGetValue($"/home/{labUser}", out SimFile? homeDir))
                {
                    (homeDir.Owner, homeDir.Group, homeDir.Mode) = (labUser, labUser, Octal("750"));
                }
                break;
            case OperationCatalog.SetUserLocked:
                LockedUsers[a["user"]] = a["locked"] == "true";
                break;
            case OperationCatalog.SetUserExpired:
                ExpiredUsers[a["user"]] = a["expired"] == "true";
                if (a["expired"] != "true") AccountExpiry.Remove(a["user"]);
                else AccountExpiry[a["user"]] = a.TryGetValue("daysAgo", out var days)
                    ? (int)(Now.Date.AddDays(-int.Parse(days, CultureInfo.InvariantCulture)) - DateTime.UnixEpoch).TotalDays
                    : 0;
                if (a.GetValueOrDefault("refused") == "true") RecordRefusedSignIn(a["user"]);
                break;
            case OperationCatalog.SetUserShell:
                UserShells[a["user"]] = a["shell"];
                break;
            case OperationCatalog.SetLabUserGroup:
                if (a["member"] == "true") Groups[a["user"]].Add(a["group"]);
                else Groups[a["user"]].Remove(a["group"]);
                break;
            default:
                ApplyStorage(step);
                break;
        }
    }

    // The two paths of the script's "cp" line, whatever options it is given.
    private static string[] Copied(string script) => script.Split('\n').Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .FirstOrDefault(w => w is ["cp" or "/bin/cp" or "/usr/bin/cp", ..])?.Skip(1).Where(w => !w.StartsWith('-')).ToArray() ?? [];

    /// <summary>One run of the backup service. Returns whether it succeeded.</summary>
    public bool RunBackup()
    {
        const string unit = BackupJob.Name + ".service";
        const string source = BackupJob.Name + "[1508]";
        Log("systemd[1]", $"Starting {unit} - Nightly data backup...");
        var script = Files.GetValueOrDefault(BackupJob.Script);
        string? fault = null;
        // A shell named in ExecStart= only has to read the script, not to execute it.
        var start = Files.Where(f => f.Key == BackupJob.ServicePath || f.Key.StartsWith(BackupJob.ServicePath + ".d/", StringComparison.Ordinal))
            .OrderBy(f => f.Key, StringComparer.Ordinal).SelectMany(f => f.Value.Content.Split('\n')).Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith("ExecStart=", StringComparison.Ordinal) && l.Length > 10)?[10..] ?? "";
        var needed = start.Split(' ')[0] is "/bin/sh" or "/bin/bash" or "/usr/bin/bash" ? 4 : 5;
        if (script is null || !Allows(script, BackupJob.User, needed))
            fault = $"Failed at step EXEC spawning {BackupJob.Script}: Permission denied";
        else if (Copied(script.Content) is not [var from, var to]
                 || !Files.TryGetValue(new SimCommands(this).Follow(from), out var data) || !Allows(data, BackupJob.User, 4))
            fault = "cp: the source could not be read";
        else if (!Files.TryGetValue(BackupJob.Destination, out var folder) || !Allows(folder, BackupJob.User, 3)
                 || (Files.TryGetValue(to, out var old) && !Allows(old, BackupJob.User, 2)))
            fault = $"cp: cannot create regular file '{to}': Permission denied";
        else if (LeftoverFillsDisk) fault = $"cp: error writing '{to}': No space left on device";
        else Put(to, data.Content, BackupJob.User, BackupJob.User);

        BackupFailed = fault is not null;
        if (fault is null) Log("systemd[1]", $"Finished {unit} - Nightly data backup.");
        else
        {
            Log(source, fault);
            Log("systemd[1]", $"{unit}: Failed with result 'exit-code'.");
            LogFailedStart(unit);
        }
        return fault is null;
    }

    // A sign-in turned away a few minutes ago, in the journal and in /var/log/auth.log as Ubuntu keeps both.
    private void RecordRefusedSignIn(string user)
    {
        var at = Now.AddMinutes(-25);
        string[] messages = [OperationCatalog.RefusedSignIn(user), $"fatal: Access denied for user {user} by PAM account configuration [preauth]"];
        foreach (var message in messages) LogAt(at, "sshd[2214]", message);
        var stamp = at.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "+00:00";
        Put("/var/log/auth.log", string.Concat(messages.Select(m => $"{stamp} {Name} sshd[2214]: {m}\n")), "syslog", "adm", "640");
    }
}
