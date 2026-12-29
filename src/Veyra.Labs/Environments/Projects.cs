using System.Globalization;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Environments;

/// <summary>Fixed names and files that projects start from and are checked against.</summary>
public static class ProjectNames
{
    public static readonly string[] Units = ["status-page", "nightly-backup", "health-check", "team-report"];
    public const string PageSource = "/srv/incoming/index.html";
    public static string TeamFolder(string team) => $"/srv/teams/{team}";
    public static string PageHeading(string team) => $"{team} status: all systems normal";
    public static string Page(string team) => $"<h1>{PageHeading(team)}</h1>\n";
    public const string SiteUser = "webpage";
    public const string SiteUnitPath = "/etc/systemd/system/status-page.service";
    public static string SiteUnit(string port, string bind) =>
        $"[Unit]\nDescription=Team status page\n\n[Service]\nUser={SiteUser}\nExecStart=/usr/bin/python3 -m http.server --bind {bind} --directory /srv/www {port}\n\n[Install]\nWantedBy=multi-user.target\n";
    public static string Script(string data) => $"/usr/local/bin/backup-{data}.sh";
    public const string LivePage = "/srv/www/index.html";
    /// <summary>Where a backup of the served page goes, and where the copy from the run before is kept.</summary>
    public const string PageCopy = "/var/backups/site/index.html";
    public const string PagePrevious = "/var/backups/site/index.previous.html";
    /// <summary>Where the health check of the status page writes the status codes it got.</summary>
    public const string HealthLog = "/var/log/health/status-page.log";
    public static string Copy(string data) => $"/var/backups/{data}/{data}.csv";
    public static string EarlierCopy(string data) => $"/var/backups/{data}/{data}.previous.csv";
    public static string TeamNotesSource(string team) => $"/srv/incoming/{team}-notes.txt";
    public static string TeamSummarySource(string team) => $"/srv/incoming/{team}-summary.txt";
    public static string TeamNotes(string team) => TeamFolder(team) + "/notes.txt";
    public static string Published(string team) => $"/srv/published/{team}/summary.txt";
    public static string Notes(string team) => $"{team} team notes: ask before restarting anything.\n";
    public static string Summary(string team) => $"{team} team: this week's work, for everyone to read.\n";
}

/// <summary>What a person who left still has on the server: a job that runs as them, a sudo rule and their own files.</summary>
public static class Leaver
{
    public const string Name = "priya";
    public const string Job = "team-report";
    public const string Script = "/usr/local/bin/team-report.sh";
    public const string Output = TeamShare.Folder + "/daily.txt";
    public const string Handover = TeamShare.Folder + "/handover.txt";
    public const string SudoRulePath = "/etc/sudoers.d/priya";
    public const string SudoRule = "# So that priya can restart things while on call.\npriya ALL=(root) NOPASSWD: /usr/bin/systemctl\n";
    public const string OutputText = "Daily summary: all queues are empty.\n";
    public const string HandoverText = "Handover: the daily summary job is mine. Someone has to take it on.\n";
    public const string ScriptText = "#!/bin/sh\necho \"Daily summary: all queues are empty.\" > " + Output + "\n";
    public const string ServiceText = "[Unit]\nDescription=Daily team summary\n\n[Service]\nType=oneshot\nUser=" + Name + "\nExecStart=" + Script + "\n";
    public const string TimerText = "[Unit]\nDescription=Write the team summary every morning\n\n[Timer]\nOnCalendar=*-*-* 07:00:00\n\n[Install]\nWantedBy=timers.target\n";
}

public static partial class OperationCatalog
{
    public const string InstallTeam = "install_team";
    public const string InstallPage = "install_page_source";
    public const string InstallData = "install_data_export";
    /// <summary>The team's page already served by a service, listening where "bind" says.</summary>
    public const string InstallSite = "install_status_site";
    /// <summary>A team's notes and summary, waiting to be put where they belong.</summary>
    public const string InstallTeamFiles = "install_team_files";
    /// <summary>Needs the shared folder to be installed first.</summary>
    public const string InstallLeaver = "install_leaver_leftovers";

    private static bool ValidateProject(StepSpec step)
    {
        switch (step.Op)
        {
            case InstallTeam: case InstallLeaver: break;
            case InstallTeamFiles: Arg(step, "team", TeamPattern()); break;
            case InstallPage: Arg(step, "team", TeamPattern()); break;
            case InstallSite:
                Arg(step, "team", TeamPattern());
                Arg(step, "port", SitePort());
                Arg(step, "bind", SiteBind());
                break;
            case InstallData: Arg(step, "data", DataPattern()); break;
            default: return false;
        }
        return true;
    }

    private static string ProjectScript(StepSpec step) => step.Op switch
    {
        InstallTeam => string.Join('\n', new[] { "set -e" }
            .Concat(TeamShare.People.Select(p => $"id {p} >/dev/null 2>&1 || useradd --user-group --no-create-home --shell /usr/sbin/nologin {p}"))),
        InstallTeamFiles => string.Join('\n', "set -e", "install -d -m 755 /srv/incoming",
            Put(ProjectNames.TeamNotesSource(step.Args["team"]), ProjectNames.Notes(step.Args["team"])),
            Put(ProjectNames.TeamSummarySource(step.Args["team"]), ProjectNames.Summary(step.Args["team"])),
            $"chmod 644 {ProjectNames.TeamNotesSource(step.Args["team"])} {ProjectNames.TeamSummarySource(step.Args["team"])}"),
        InstallLeaver => string.Join('\n', "set -e",
            Put(Leaver.Script, Leaver.ScriptText), $"chmod 755 {Leaver.Script}",
            Put($"/etc/systemd/system/{Leaver.Job}.service", Leaver.ServiceText),
            Put($"/etc/systemd/system/{Leaver.Job}.timer", Leaver.TimerText),
            Put(Leaver.SudoRulePath, Leaver.SudoRule), $"chmod 440 {Leaver.SudoRulePath}",
            Put(Leaver.Handover, Leaver.HandoverText),
            $"chown {Leaver.Name}:{TeamShare.Group} {Leaver.Handover}", $"chmod 600 {Leaver.Handover}",
            "systemctl daemon-reload",
            $"systemctl start {Leaver.Job}.service",
            $"systemctl enable --now {Leaver.Job}.timer"),
        InstallPage => string.Join('\n', "set -e", "install -d -m 755 /srv/incoming",
            Put(ProjectNames.PageSource, ProjectNames.Page(step.Args["team"])), $"chmod 644 {ProjectNames.PageSource}"),
        InstallSite => string.Join('\n', "set -e",
            $"id {ProjectNames.SiteUser} >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin {ProjectNames.SiteUser}",
            "install -d -m 755 /srv/www",
            Put("/srv/www/index.html", ProjectNames.Page(step.Args["team"])), "chmod 644 /srv/www/index.html",
            Put(ProjectNames.SiteUnitPath, ProjectNames.SiteUnit(step.Args["port"], step.Args["bind"])),
            "systemctl daemon-reload", "systemctl enable --now status-page"),
        InstallData => string.Join('\n', "set -e", "install -d -m 755 /srv/data",
            Put(BackupJob.Source(step.Args["data"]), BackupJob.CurrentData), $"chmod 644 {BackupJob.Source(step.Args["data"])}"),
        _ => StorageScript(step),
    };

    [GeneratedRegex(@"\A(design|finance|support)\z")] private static partial Regex TeamPattern();
    [GeneratedRegex(@"\A80[89][0-9]\z")] private static partial Regex SitePort();
    // The IPv6 loopback is the fault of a service that answers one kind of address and not the other. The IPv4 one is a
    // site that works, for a project that builds on it.
    [GeneratedRegex(@"\A(::1|127\.0\.0\.1)\z")] private static partial Regex SiteBind();
}

public static partial class CheckCatalog
{
    // A marked copy stands for the night before. The last run leaves real files in both places again.
    private static CheckProbe KeepsPrevious(string unit, string live, string copy, string previous) =>
        new($"systemctl reset-failed {unit}; sudo systemctl start {unit} && echo {EarlierCopy} | sudo tee {copy} >/dev/null "
            + $"&& sudo systemctl start {unit} && sudo cmp -s {live} {copy} && sudo grep -qx {EarlierCopy} {previous} "
            + $"&& sudo systemctl start {unit} && echo yes", LastYes);

    private static CheckProbe ProjectProbe(ConditionSpec check)
    {
        string Arg(string name, params string[] allowed) => check.Args.GetValueOrDefault(name, "") is var value && allowed.Contains(value)
            ? value : throw new InvalidDataException($"{check.Type} has a missing or unsupported '{name}'.");
        string Person() => Arg("user", TeamShare.People);
        string Team() => Arg("team", "design", "finance", "support");
        string Data() => Arg("data", "orders", "invoices", "customers");
        string Unit() => Arg("unit", ProjectNames.Units);
        string PortArg() => check.Args.GetValueOrDefault("port", "") is var port && Port().IsMatch(port)
            ? port : throw new InvalidDataException($"{check.Type} needs a valid port.");
        static string[] Words(string output) => output.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        static bool Yes(string output) => output.Trim() == "yes";
        // Both members of a new team, and someone who is not one of them.
        static string Members(string test) => $"sudo -u maria bash -c \"{test}\" && sudo -u sam bash -c \"{test}\"";
        static string Outsider(string test) => $"sudo -u {Leaver.Name} bash -c \"{test}\" && echo open";
        // "group mode" as stat prints them, such as "design 2770".
        CheckProbe Folder(Func<string, bool> mode)
        {
            var team = Team();
            return new($"stat -c '%G %a' {ProjectNames.TeamFolder(team)}",
                o => Words(o) is [var group, var bits] && group == team && mode(bits));
        }

        switch (check.Type)
        {
            case "user_in_group":
            {
                var team = Team();
                return new($"id -nG {Person()}", o => Words(o).Contains(team));
            }
            case "user_not_in_group":
            {
                var team = Team();
                // It only means something once the team's group exists.
                return new($"getent group {team} && id -nG {Person()}", o => o.Contains(':') && !Words(o).Skip(1).Contains(team));
            }
            case "team_folder": return Folder(bits => bits.Length >= 3 && bits[^2] == '7' && bits[^1] == '0');
            case "team_folder_setgid": return Folder(bits => bits.Length == 4 && bits[0] is '2' or '3' or '6' or '7');
            case "user_can_add":
                return new($"sudo -u {Person()} bash -c '[ -w {ProjectNames.TeamFolder(Team())} ]' && echo yes", Yes);
            // The team's notes moved in: still there, and theirs to change.
            case "team_notes":
            {
                var team = Team();
                var notes = ProjectNames.TeamNotes(team);
                return new($"bash -c 'grep -qx \"{ProjectNames.Notes(team).TrimEnd('\n')}\" {notes} && {Members($"[ -r {notes} ] && [ -w {notes} ]")} && echo yes'", Yes);
            }
            case "team_notes_private":
            {
                var team = Team();
                // Searched as the outsider, in the places a copy is made: whatever it finds is a copy they can read.
                return new($"sudo -u {Leaver.Name} grep -rlsx \"{ProjectNames.Notes(team).TrimEnd('\n')}\" /srv /tmp /var/tmp; echo checked",
                    o => o.Trim() == "checked");
            }
            // The team writes it, everyone else only reads it and cannot put anything beside it.
            case "team_published":
            {
                var file = ProjectNames.Published(Team());
                var folder = file[..file.LastIndexOf('/')];
                return new($"bash -c '{Members($"[ -w {file} ] && [ -w {folder} ]")} && sudo -u {Leaver.Name} bash -c \"[ -r {file} ]\" && echo yes; "
                    + $"{Outsider($"[ -w {file} ]")}; {Outsider($"[ -w {folder} ]")}'",
                    o => Words(o) is var said && said.Contains("yes") && !said.Contains("open"));
            }
            case "leftover_sudo_gone":
                // Any rule at all counts, not only the one that was left behind.
                return new($"sudo -l -U {Leaver.Name}", o => o.Contains("is not allowed to run sudo", StringComparison.Ordinal));
            // The old output is overwritten, not removed, so it keeps the owner it had.
            case "leftover_job_runs":
                return new($"systemctl reset-failed {Leaver.Job}.service; echo stale | sudo tee {Leaver.Output} >/dev/null; "
                    + $"sudo systemctl start {Leaver.Job}.service && sudo grep -q \"Daily summary\" {Leaver.Output} && echo yes", LastYes);
            case "leftover_job_account":
                return new($"systemctl show -p User --value {Leaver.Job}.service; systemctl show -p DynamicUser --value {Leaver.Job}.service", o =>
                    o.Split('\n') is [var named, var made, ..] && named.Trim() is var user
                    && (user.Length > 0 ? user is not ("root" or "0") && !TeamShare.People.Contains(user) : made.Trim() is "yes" or "true" or "1" or "on"));
            case "leftover_notes_editable":
                return new($"bash -c 'sudo -u maria bash -c \"[ -w {Leaver.Handover} ]\" && sudo -u sam bash -c \"[ -w {Leaver.Handover} ]\" && echo yes'", Yes);
            case "export_copy_previous":
            {
                var data = Data();
                return KeepsPrevious(Unit(), BackupJob.Source(data), ProjectNames.Copy(data), ProjectNames.EarlierCopy(data));
            }
            // With the export emptied the job has to fail and leave the good copy. The export is put back afterwards.
            case "export_copy_kept_when_empty":
            {
                var (data, unit) = (Data(), Unit());
                var (source, copy, held) = (BackupJob.Source(data), ProjectNames.Copy(data), "/tmp/veyra-export.held");
                var (earlier, aside) = (ProjectNames.EarlierCopy(data), "/tmp/veyra-earlier.held");
                return new($"systemctl reset-failed {unit}; sudo systemctl start {unit} && sudo systemctl start {unit} && sudo cp {source} {held} && sudo truncate -s 0 {source}; "
                    // Two good runs come first, so the older copy exists and belongs to the job, not to this check. It is then
                    // marked, so that a job which moves the good one over it before looking is caught, and put back afterwards.
                    + $"sudo cp {earlier} {aside} 2>/dev/null; echo older | sudo tee {earlier} >/dev/null; "
                    + $"sudo systemctl start {unit} || echo refused; systemctl is-active {unit}; sudo cmp -s {held} {copy} && echo kept; sudo grep -qx older {earlier} && echo untouched; "
                    + $"sudo test -s {held} && sudo cp {held} {source}; sudo rm -f {held}; "
                    + $"sudo test -e {aside} && sudo cp {aside} {earlier} || sudo rm -f {earlier}; sudo rm -f {aside}; sudo systemctl reset-failed {unit}",
                    o => Words(o) is var said && said.Contains("refused") && !said.Contains("inactive") && said.Contains("kept") && said.Contains("untouched"));
            }
            case "export_copy_private":
                return new($"stat -c %a /var/backups/{Data()}", o => o.Trim() is { Length: >= 3 } m && m[^1] == '0');
            case "page_published":
            {
                var heading = ProjectNames.PageHeading(Team());
                return new($"curl -s --max-time 5 http://127.0.0.1:{PortArg()}/index.html", o => o.Contains(heading, StringComparison.Ordinal));
            }
            case "page_from_folder":
            {
                var page = ProjectNames.LivePage;
                return new($"sudo cp {page} {HeldPage} && echo '{PageMark}' | sudo tee -a {page} >/dev/null; "
                    + $"curl -s --max-time 5 http://127.0.0.1:{PortArg()}/index.html; sudo test -s {HeldPage} && sudo cp {HeldPage} {page}; sudo rm -f {HeldPage}",
                    o => o.Contains(PageMark, StringComparison.Ordinal));
            }
            // Every listener on the port is on 127.0.0.1, so no other computer can reach it.
            case "listens_locally":
            {
                var port = PortArg();
                return new("ss -ltn", o =>
                {
                    var on = o.Split('\n').Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        .Where(f => f is ["LISTEN", _, _, var local, ..] && local.EndsWith(":" + port, StringComparison.Ordinal))
                        .Select(f => f[3]).ToArray();
                    return on.Length > 0 && on.All(a => a.StartsWith("127.", StringComparison.Ordinal));
                });
            }
            case "page_source_kept":
            {
                var page = ProjectNames.Page(Team()).Trim();
                return new($"cat {ProjectNames.PageSource}", o => o.Trim() == page);
            }
            // Calm means not running, or held to half a processor at most.
            case "runaway_calm":
                return new($"systemctl is-active {Runaway.Unit}; systemctl show -p CPUQuotaPerSecUSec --value {Runaway.Unit}", o =>
                {
                    var lines = o.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    return lines.Length == 0 || lines[0] != "active"
                        || lines.Length > 1 && Regex.Match(lines[^1], @"\A(\d+(\.\d+)?)ms\z") is { Success: true } m && double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) <= 500;
                });
            // The service has to stay installed: deleting it takes it away from whoever owns it.
            case "runaway_calm_at_boot":
                return new($"test -f {Runaway.Path} && echo kept; systemctl is-enabled {Runaway.Unit}; systemctl cat {Runaway.Unit}", o =>
                {
                    var lines = o.Split('\n', StringSplitOptions.TrimEntries);
                    return lines is ["kept", var state, ..] && (state != "enabled" || LastingQuota(o) is <= 50);
                });
            // An old copy is overwritten first, so only what the job does now can pass. Not removed: a report file
            // created for the job and given to its account is a sound fix, and has to stay theirs.
            case "report_written":
                return new($"test -f {ReportJob.Target} && printf stale > {ReportJob.Target}; systemctl start {ReportJob.Unit} && cmp -s {ReportJob.Source} {ReportJob.Target} && echo yes", Yes);
            case "report_account":
                return new($"systemctl show -p User --value {ReportJob.Unit}", o => o.Trim() == ReportJob.User);
            case "report_folder_guarded":
                return new($"stat -c %a {ReportJob.Folder}", o => o.Trim() is { Length: >= 3 } m && m[^1] is '0' or '1' or '4' or '5');
            case "unit_active": return new($"systemctl is-active {Unit()}", o => o.Trim() == "active");
            case "unit_enabled": return new($"systemctl is-enabled {Unit()}", o => o.Trim() == "enabled");
            case "timer_unit_active": return new($"systemctl is-active {Unit()}.timer", o => o.Trim() == "active");
            case "timer_unit_enabled": return new($"systemctl is-enabled {Unit()}.timer", o => o.Trim() == "enabled");
            case "timer_unit_daily": return Nightly($"{Unit()}.timer");
            case "unit_not_root":
                // DynamicUser=yes makes up an account for the service, and then User= may be left out.
                return new($"systemctl show -p User --value {Unit()}; systemctl show -p DynamicUser --value {Unit()}", o => o.Split('\n') is [var named, var made, ..]
                    && named.Trim() is var user && (user.Length > 0 ? user is not ("root" or "0") : made.Trim() is "yes" or "true" or "1" or "on"));
            // An old copy is overwritten, not removed, so it keeps the owner the job gave it. Later commands say sudo
            // themselves, because a whole VM runs only the first one as root.
            // The live page gets one more line for a moment, so that a job which copies the page from anywhere else is caught.
            case "site_copy_runs":
            {
                var (page, copy) = (ProjectNames.LivePage, ProjectNames.PageCopy);
                return new($"systemctl reset-failed {Unit()}; sudo test -f {copy} && echo stale | sudo tee {copy} >/dev/null; "
                    + $"sudo cp {page} {HeldPage} && echo '{PageMark}' | sudo tee -a {page} >/dev/null; "
                    + $"sudo systemctl start {Unit()} && sudo cmp -s {page} {copy} && echo copied; "
                    + $"sudo test -s {HeldPage} && sudo cp {HeldPage} {page}; sudo rm -f {HeldPage}",
                    o => Words(o).Contains("copied"));
            }
            // A marked copy stands for the night before. The last run leaves real pages in both places again.
            case "site_copy_previous":
                return KeepsPrevious(Unit(), ProjectNames.LivePage, ProjectNames.PageCopy, ProjectNames.PagePrevious);
            // The process is really killed. Whatever the outcome, the service is started again for the checks after it.
            // The wait before a restart is read too, so that a simulated server, which has no clock, judges it the same.
            case "site_recovers":
            {
                var unit = Unit();
                return new($"systemctl reset-failed {unit}; sudo systemctl kill --signal=KILL {unit}; sleep 5; systemctl is-active {unit}; "
                    + $"systemctl show -p RestartUSec --value {unit}; sudo systemctl start {unit}",
                    o => o.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is ["active", var wait, ..] && Seconds(wait) is <= 5);
            }
            // The log is emptied without changing whose it is, then the learner's job runs once.
            case "health_records_ok":
                return new($"systemctl reset-failed {Unit()}; {EmptyHealthLog}; sudo systemctl start {Unit()}; sudo cat {ProjectNames.HealthLog}",
                    o => HealthLines(o).Any(l => Ok().IsMatch(l)));
            // With the page stopped the job has to write something, and not claim success. The page is started again after, with a moment to
            // open its port before the next check asks it.
            case "health_records_failure":
                return new($"systemctl stop {ProjectNames.Units[0]}; {EmptyHealthLog}; sudo systemctl reset-failed {Unit()}; sudo systemctl start {Unit()}; "
                    + $"sudo cat {ProjectNames.HealthLog}; sudo systemctl start {ProjectNames.Units[0]}; sleep 2",
                    o => HealthLines(o) is { Length: > 0 } lines && !lines.Any(l => Ok().IsMatch(l)));
            case "timer_unit_often": return new($"systemctl cat {Unit()}.timer", FiresOften);
            case "script_executable": return new($"bash -c '[ -x {ProjectNames.Script(Data())} ]' && echo yes", Yes);
            case "unit_copies":
            {
                var data = Data();
                // An old copy is overwritten, not removed, so that one the job may not replace is noticed here.
                return new($"systemctl reset-failed {Unit()}; sudo test -f {ProjectNames.Copy(data)} && echo stale | sudo tee {ProjectNames.Copy(data)} >/dev/null; "
                    + $"sudo systemctl start {Unit()} && sudo cmp -s {BackupJob.Source(data)} {ProjectNames.Copy(data)} && echo yes", LastYes);
            }
            default: return StorageProbe(check);
        }
    }

    private const string EarlierCopy = "earlier-copy";
    // Where a check keeps the served page while a marked line is in it.
    private const string HeldPage = "/tmp/veyra-page.held";
    private const string PageMark = "<!-- veyra-check -->";
    private static readonly string EmptyHealthLog = $"sudo test -f {ProjectNames.HealthLog} && echo stale | sudo tee {ProjectNames.HealthLog} >/dev/null";

    private static bool LastYes(string output) => output.TrimEnd().Split('\n')[^1].Trim() == "yes";

    private static string[] HealthLines(string output) => output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(l => l != "stale").ToArray();

    [GeneratedRegex(@"\b200\b")] private static partial Regex Ok();

    // What systemd has read, not only what is on disk: an edit without daemon-reload changes nothing yet.
    private static CheckProbe Nightly(string timer) => new($"systemctl show -p NeedDaemonReload --value {timer}; systemctl cat {timer}",
        o => o.TrimStart().StartsWith("no", StringComparison.Ordinal) && RunsDaily(o));

    /// <summary>
    /// Whether a timer runs once every day, at whatever time and however that is written. An extra run on some dates,
    /// such as a monthly one, does not take the nightly run away.
    /// </summary>
    public static bool RunsDaily(string unit)
    {
        var settings = TimerCalendar.Settings(unit);
        var again = settings.Where(s => s.Key is "OnUnitActiveSec" or "OnUnitInactiveSec").Select(s => Seconds(s.Value)).ToArray();
        if (again.Any(s => s is < 86400)) return false;
        var schedules = TimerCalendar.Schedules(settings);
        if (schedules.Count > 0) return Enumerable.Range(0, 7).All(day => TimerCalendar.On(schedules, day).Count == 1);
        // Counted from its own last run, once something has started it the first time.
        return settings.Any(s => s.Key is "OnBootSec" or "OnStartupSec" or "OnActiveSec") && again.Any(s => s == 86400);
    }

    /// <summary>
    /// Whether a timer fires at least every five minutes: by the calendar, or counted from its own last run once something
    /// started it the first time. A timer with only OnUnitActiveSec= never fires, because the service never ran.
    /// </summary>
    public static bool FiresOften(string unit)
    {
        var settings = TimerCalendar.Settings(unit);
        var schedules = TimerCalendar.Schedules(settings);
        if (Enumerable.Range(0, 7).All(day => NoGapOver(300, TimerCalendar.On(schedules, day)))) return true;
        var started = settings.Any(s => s.Key is "OnBootSec" or "OnStartupSec" or "OnActiveSec" or "OnCalendar");
        return started && settings.Any(s => s.Key is "OnUnitActiveSec" or "OnUnitInactiveSec" && Seconds(s.Value) is > 0 and <= 300);
    }

    // Around midnight too.
    private static bool NoGapOver(int seconds, HashSet<int> times)
    {
        if (times.Count == 0) return false;
        var sorted = times.Order().ToArray();
        return sorted.Zip(sorted.Skip(1), (from, to) => to - from).Append(sorted[0] + 86400 - sorted[^1]).All(gap => gap <= seconds);
    }

    /// <summary>A systemd time span such as 90, 5min or "2m 30s", in seconds.</summary>
    private static double? Seconds(string span)
    {
        var total = 0.0;
        var parts = SpanPart().Matches(span);
        if (parts.Count == 0 || string.Concat(parts.Select(p => p.Value)).Replace(" ", "") != span.Replace(" ", "")) return null;
        foreach (Match part in parts)
            total += double.Parse(part.Groups[1].Value, CultureInfo.InvariantCulture) * part.Groups[2].Value switch
            {
                "" or "s" or "sec" or "second" or "seconds" => 1,
                "m" or "min" or "minute" or "minutes" => 60,
                "h" or "hr" or "hour" or "hours" => 3600,
                "d" or "day" or "days" => 86400,
                "ms" or "msec" => 0.001,
                _ => double.NaN,
            };
        return double.IsNaN(total) ? null : total;
    }

    [GeneratedRegex(@"\s*([0-9]+(?:\.[0-9]+)?)\s*([a-z]*)")] private static partial Regex SpanPart();

    /// <summary>
    /// The CPUQuota= percentage that will still be there after a restart, from what "systemctl cat" prints. Files
    /// under /run, where "set-property --runtime" writes, are gone by then.
    /// </summary>
    private static double? LastingQuota(string cat)
    {
        var (temporary, quota) = (false, (double?)null);
        foreach (var line in cat.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("# /", StringComparison.Ordinal)) temporary = line.StartsWith("# /run/", StringComparison.Ordinal);
            else if (!temporary && line.StartsWith("CPUQuota=", StringComparison.Ordinal))
                // systemd writes it back with decimals: CPUQuota=20.00%.
                quota = double.TryParse(line["CPUQuota=".Length..].TrimEnd('%'), CultureInfo.InvariantCulture, out var share) ? share : null;
        }
        return quota;
    }
}
