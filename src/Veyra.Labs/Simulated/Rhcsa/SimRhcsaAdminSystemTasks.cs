using System.Globalization;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// How the tasks set the server up, and how they are graded.
public sealed partial class SimMachine
{
    private const string ProgramFolder = "/usr/local/bin/";

    private bool ApplySystemTask(StepSpec step)
    {
        string Arg(string name, string other = "") => step.Args.GetValueOrDefault(name) ?? other;
        switch (step.Op)
        {
            case "rhcsa_system_user":
                AddRhcsaUser(Arg("name"));
                return true;
            case "rhcsa_system_program":
                InstallProgram(Arg("name"), Arg("kind"), Arg("start", "service"), Arg("user", "root"), Arg("notes") == "yes");
                return true;
            case "rhcsa_system_errors":
                var errors = Arg("name");
                Put(ProgramFolder + errors, RhcsaCatalog.ErrorScript(errors, Arg("code")), mode: "755");
                Put($"{UnitFolder}{errors}.service", RhcsaCatalog.OneShotUnit(errors));
                EnableUnit(errors + ".service", true);
                StartUnit(errors + ".service");
                if (Arg("other").Length > 0) Note("disk-watch", RhcsaCatalog.OtherError(Arg("other")), 3);
                return true;
            case "rhcsa_system_volatile_journal":
                Put("/etc/systemd/journald.conf", "[Journal]\nStorage=volatile\n");
                foreach (var old in Files.Keys.Where(k => k.StartsWith("/var/log/journal/", StringComparison.Ordinal)).ToList()) Files.Remove(old);
                DecideJournal();
                return true;
            case "rhcsa_system_script":
                Put(ProgramFolder + Arg("name"), RhcsaCatalog.JobScript(Arg("name")), mode: "755");
                return true;
            case "rhcsa_system_crontab":
                Put(CronSpool + Arg("user", "root"), "15 4 * * 0 /usr/bin/find /tmp -name \"*.tmp\" -delete\n", Arg("user", "root"), Arg("user", "root"), "600");
                return true;
            case "rhcsa_system_stopped":
                EnableUnit(Arg("unit"), false);
                StopUnit(Arg("unit"));
                return true;
            case "rhcsa_system_tuned":
                Put(TunedActive, Arg("profile") + "\n");
                Put("/etc/tuned/profile_mode", "manual\n");
                Put("/run/veyra/tuned", Arg("profile") + "\n");
                return true;
            default: return false;
        }
    }

    private void InstallProgram(string name, string kind, string start, string user, bool notes)
    {
        var path = ProgramFolder + name;
        Put(path, RhcsaCatalog.ProgramScript(name, kind, notes), mode: "755");
        if (kind == "signal") MakeFolder("/var/lib/" + name, user, user);
        if (start == "service")
        {
            Put($"{UnitFolder}{name}.service", RhcsaCatalog.ProgramUnit(name, user));
            EnableUnit(name + ".service", true);
            StartUnit(name + ".service");
        }
        else
        {
            var table = CronSpool + user;
            Put(table, Text(table) + $"@reboot {path}\n", user, user, "600");
            Spawn([path], user);
        }
    }

    // What a program that notes its starts has written: the start of the server, and its process number.
    private List<(string Boot, string Pid)> StartsOf(string name) =>
        [.. Text($"/var/lib/{name}.starts").Split('\n').Select(l => l.Split(' ')).Where(w => w.Length == 2).Select(w => (w[0], w[1]))];

    private bool? SystemHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        string Arg(string name) => args.GetValueOrDefault(name) ?? "";
        switch (type)
        {
            case "rhcsa_system_unit_off": return UnitFileOf(Arg("unit")) is null || IsUnitMasked(Arg("unit")) || !IsUnitActive(Arg("unit")) && !IsUnitEnabled(Arg("unit"));
            case "rhcsa_system_unit_on": return IsUnitActive(Arg("unit")) && IsUnitEnabled(Arg("unit"));
            case "rhcsa_system_no_process": return Procs().All(p => !p.Args.Contains(ProgramFolder + Arg("name"), StringComparison.Ordinal) && p.Comm != Arg("name"))
                && (Arg("user").Length == 0 || !Files.ContainsKey(ProgramFolder + Arg("name")) || !CronLines().Any(l => l.User == Arg("user") && l.Line.Contains(Arg("name"), StringComparison.Ordinal)));
            case "rhcsa_system_not_restarted":
                return StartsOf(Arg("name")) is { Count: > 0 } starts && starts.Select(s => s.Boot).Distinct().Count() == starts.Count;
            case "rhcsa_system_file_has":
                return Text(Arg("path")).Contains(Arg("text").Replace('+', ' '), StringComparison.Ordinal) && (Arg("owner").Length == 0 || Files[Arg("path")].Owner == Arg("owner"));
            case "rhcsa_system_file_lacks": return Files.ContainsKey(Arg("path")) && Text(Arg("path")).Length > 0 && !Arg("text").Replace('+', ' ').Split(',').Any(t => Text(Arg("path")).Contains(t, StringComparison.Ordinal));
            case "rhcsa_system_file_names":
                return Text(Arg("path")).Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var named]
                    && Regex.IsMatch(named, $"^{RhcsaCatalog.NamesProgram(Regex.Escape(Arg("text"))).Replace("[[:space:]]", "\\s", StringComparison.Ordinal)}$", RegexOptions.None, TimeSpan.FromSeconds(1));
            case "rhcsa_system_nice":
                var found = Procs().Where(p => p.Args.Contains(ProgramFolder + Arg("name"), StringComparison.Ordinal) || p.Comm == Arg("name")).ToList();
                return found.Count > 0 && found.All(p => p.Nice.ToString(CultureInfo.InvariantCulture) == Arg("nice"));
            case "rhcsa_system_nice_report":
                var numbers = StartsOf(Arg("name")).Select(s => s.Pid).ToHashSet();
                return Text(Arg("path")).Split('\n').Select(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                    .Any(words => words.Any(numbers.Contains) && words.Contains(Arg("nice")));
            case "rhcsa_system_tuned":
                return IsUnitActive("tuned.service") && IsUnitEnabled("tuned.service") && Text("/run/veyra/tuned").Trim() == (Arg("profile") == "recommended" ? RecommendedProfile : Arg("profile"));
            case "rhcsa_system_journal_persistent": return JournalPersists && IsUnitActive("systemd-journald.service");
            case "rhcsa_system_cron": return CronMatches(Arg("user"), Arg("path"), Numbers(Arg("minute")), Numbers(Arg("hour")), WeekDays(Arg("days")));
            case "rhcsa_system_cron_line":
                return (Arg("runs") != "yes" || IsUnitActive("crond.service") && IsUnitEnabled("crond.service")) && CronLines().Any(l => l.User == Arg("user") && l.Line.Contains(Arg("path"), StringComparison.Ordinal))
                    && (Arg("minute").Length == 0 || LinesGive(Arg("user"), Arg("path"), Numbers(Arg("minute")), Numbers(Arg("hour")), WeekDays(Arg("days"))));
            case "rhcsa_system_at":
                bool Runs(string user, string time, string commands) => user == Arg("user") && time == Arg("time") && (commands.Contains(Arg("path"), StringComparison.Ordinal)
                    || string.Join('\n', Text(Arg("path")).Split('\n').Where(l => !l.StartsWith("#!", StringComparison.Ordinal))).Trim() is { Length: > 0 } body && commands.Contains(body, StringComparison.Ordinal));
                return IsUnitActive("atd.service") && IsUnitEnabled("atd.service")
                    && (AtJobs().Any(j => (Arg("within") != "day" || j.At <= Now.AddDays(1)) && CanReach(j.Folder + "/.", j.User) && Runs(j.User, j.At.ToString("HH:mm", CultureInfo.InvariantCulture), j.Commands))
                        || Text(AtDone).Split('\n').Any(l => l.Split('\t') is [var user, var time, var commands] && Runs(user, time, commands)));
            case "rhcsa_system_timer": return TimerEvery(Arg("path"), int.Parse(Arg("minutes"), CultureInfo.InvariantCulture), Arg("user"));
            case "rhcsa_system_chrony":
                return IsUnitActive("chronyd.service") && IsUnitEnabled("chronyd.service") && ChronyRunning() is [var only] && only.Name == Arg("server")
                    && (Arg("dhcp") != "no" || !TakesTimeFromDhcp);
            case "rhcsa_system_timezone": return ZoneName == Arg("zone");
            case "rhcsa_system_only_may":
                return Files.ContainsKey($"/etc/{Arg("tool")}.allow") && Text($"/etc/{Arg("tool")}.allow").Split('\n').All(l => l is "" or "root" || l == Arg("user"));
            case "rhcsa_system_may": return MaySchedule(Arg("user"), Arg("tool") == "at" ? "at" : "cron") == (Arg("allowed") == "yes");
            default: return null;
        }
    }

    // PEERNTP=no stops NetworkManager from writing down the servers that DHCP offers.
    private bool TakesTimeFromDhcp => ChronyLines().Any(l => l[2] == "sourcedir" && l[3].TrimEnd('/') == "/run/chrony-dhcp")
        && !Text("/etc/sysconfig/network").Split('\n').Any(l => l.Trim().Replace("\"", "").Replace("'", "") == "PEERNTP=no");

    // Every line for this program together must give exactly these times of day, on exactly these days.
    private bool CronMatches(string user, string path, int[] minutes, int[] hours, Func<DateTime, bool> on) =>
        IsUnitActive("crond.service") && IsUnitEnabled("crond.service") && CronStarts(user, path) && LinesGive(user, path, minutes, hours, on);

    // The program itself, not one whose name only begins like it, and not its name printed.
    private bool CronStarts(string user, string path) => CronLines().Where(l => l.User == user && l.Line.Contains(path, StringComparison.Ordinal))
        .All(l => System.Text.RegularExpressions.Regex.IsMatch(l.Line, System.Text.RegularExpressions.Regex.Escape(path) + @"([^\w.-]|$)")
            && !System.Text.RegularExpressions.Regex.IsMatch(l.Line, @"echo\s+[^;&|]*" + System.Text.RegularExpressions.Regex.Escape(path)));

    private bool LinesGive(string user, string path, int[] minutes, int[] hours, Func<DateTime, bool> on)
    {
        var lines = CronLines().Where(l => l.User == user && l.Line.Contains(path, StringComparison.Ordinal)).Select(l => l.Line).ToList();
        if (lines.Count == 0) return false;
        // Four whole weeks from a Sunday, checked at the times that could matter.
        var sunday = new DateTime(2027, 1, 3);
        var due = new HashSet<DateTime>();
        foreach (var line in lines)
        {
            if (!SimCommands.CronReads(line)) return false;
            var words = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            for (var day = 0; day < 364; day++)
                for (var m = 0; m < 1440; m++)
                {
                    // The hour and minute fields are the same every day, so most minutes are skipped at once.
                    if (!line.StartsWith('@') && (!SimCommands.CronField(words[0], m % 60, 0) || !SimCommands.CronField(words[1], m / 60, 1))) continue;
                    var at = sunday.AddDays(day).AddMinutes(m);
                    if (SimCommands.CronDue(line, at) is not null) due.Add(at);
                    if (due.Count > 366 * minutes.Length * hours.Length) return false;
                }
        }
        var wanted = Enumerable.Range(0, 364).Select(d => sunday.AddDays(d)).Where(on)
            .SelectMany(d => hours.SelectMany(h => minutes.Select(m => d.AddMinutes(h * 60 + m)))).ToHashSet();
        return due.SetEquals(wanted);
    }

    // Whether a timer is there after every start of the server, with a service that ends and can so be started again.
    private bool StartsAgain(string timer) => UnitFileStateOf(timer) == "enabled"
        && UnitSettingsOf(TimerTarget(timer)).GetValueOrDefault("RemainAfterExit") is not ("yes" or "true" or "1" or "on");

    private bool TimerEvery(string path, int minutes, string user = "") => ActiveTimers().Where(StartsAgain).Any(timer =>
    {
        var target = TimerTarget(timer);
        var service = UnitSettingsOf(target);
        if (!service.GetValueOrDefault("ExecStart", "").Contains(path, StringComparison.Ordinal)) return false;
        // A service that names no account runs as root.
        var runsAs = service.GetValueOrDefault("User", "") is { Length: > 0 } named ? named : "root";
        if (user.Length > 0 && runsAs != user) return false;
        var (calendar, monotonic, _) = Triggers(timer);
        var every = TimeSpan.FromMinutes(minutes);
        // Counted from the last run, it needs something to set it off the first time.
        if (calendar.Count == 0)
            return (monotonic.GetValueOrDefault("OnUnitActiveSec") == every || monotonic.GetValueOrDefault("OnUnitInactiveSec") == every)
                && (monotonic.ContainsKey("OnBootSec") || monotonic.ContainsKey("OnActiveSec") || monotonic.ContainsKey("OnStartupSec"));
        if (monotonic.Count > 0 || !calendar.All(c => c.EveryDay)) return false;
        var times = calendar.SelectMany(c => c.TimesOfDay()).Distinct().Order().ToList();
        return times.Count == 1440 / minutes && times.Zip(times.Skip(1)).All(p => p.Second - p.First == minutes * 60);
    });
}
