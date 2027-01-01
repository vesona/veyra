using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// processes, tuned, logs, at, cron, timers and time
public sealed partial class SimMachine
{
    private const string RanTo = "/var/lib/veyralab/ran-to";
    internal const string BootTimeFile = "/run/veyra/boot-time";

    /// <summary>Set while a job, timer or service is running its own commands, so that they do not start the scheduler again.</summary>
    internal bool Scheduling { get; set; }

    /// <summary>The unit whose command is running now: what it logs belongs to it.</summary>
    internal string RunningUnit { get; set; } = "";

    // While RunDue catches up, the minute whose jobs are running. They must see their own time, not the time of the next command.
    private DateTime? _replayed;

    /// <summary>The time on the practice server, read in the zone /etc/localtime points to.</summary>
    internal DateTime RhcsaNow
    {
        get
        {
            if (_replayed is { } minute) return minute;
            return Clock.GetUtcNow().UtcDateTime + AheadOfUtc;
        }
    }

    /// <summary>How far the server's own time is ahead of the real UTC time: its zone, and what was set by hand.</summary>
    internal TimeSpan AheadOfUtc => ZoneOffset(ZoneName, Clock.GetUtcNow()) + SetByHand();

    // What timedatectl set-time moved the clock by, in seconds. It counts while nothing keeps the clock in step.
    private const string ClockMoved = "/var/lib/veyralab/clock-moved";

    private TimeSpan SetByHand() => Files.TryGetValue(ClockMoved, out var moved) && !IsUnitActive("chronyd.service")
        && long.TryParse(moved.Content, CultureInfo.InvariantCulture, out var seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;

    /// <summary>A file time of this machine as another one reads it: the same moment, in that machine's own time.</summary>
    internal DateTime ReadOn(SimMachine other, DateTime time) => time - AheadOfUtc + other.AheadOfUtc;

    /// <summary>Sets the clock to a time read in the machine's own zone.</summary>
    internal void SetClock(DateTime wanted)
    {
        var utc = Clock.GetUtcNow();
        var seconds = (long)(wanted - (utc.UtcDateTime + ZoneOffset(ZoneName, utc))).TotalSeconds;
        Put(ClockMoved, seconds.ToString(CultureInfo.InvariantCulture));
    }

    internal void ForgetSetClock() => Files.Remove(ClockMoved);

    /// <summary>Times are kept as the zone reads them, so a change of zone moves what was already written down.</summary>
    internal void ShiftTimes(TimeSpan by, bool written)
    {
        foreach (var process in Procs())
        {
            process.Started += by;
            // "Never ends" is read back a fraction short of the last moment there is.
            if (process.Ends.Year < 9999) process.Ends += by;
            Keep(process);
        }
        // Moments kept in files, such as when the machine started and when a timer last ran.
        foreach (var file in Files.Where(f => f.Key == BootTimeFile || f.Key == RanTo || f.Key.StartsWith("/run/veyra/timer/", StringComparison.Ordinal)
            || f.Key.StartsWith(ActiveUnits, StringComparison.Ordinal) || f.Key.StartsWith(EndedUnits, StringComparison.Ordinal)).Select(f => f.Value))
            file.Content = string.Join('\n', file.Content.Split('\n').Select(l => DateTime.TryParseExact(l, "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                ? (at + by).ToString("s", CultureInfo.InvariantCulture) : l));
        if (!written) return;
        string Moved(string line) => line.Length > 15
            && DateTime.TryParseExact($"{Now.Year} {line[..15]}", "yyyy MMM dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? (at + by).ToString("MMM dd HH:mm:ss", CultureInfo.InvariantCulture) + line[15..] : line;
        for (var i = 0; i < Journal.Count; i++) Journal[i] = Moved(Journal[i]);
        if (Files.TryGetValue(JournalMeta, out var meta))
            meta.Content = string.Concat(meta.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Split('\t', 4) is [var level, var unit, var facility, var said] ? $"{level}\t{unit}\t{facility}\t{Moved(said)}\n" : l + "\n"));
        foreach (var file in Files.Values) file.Modified += by;
    }

    internal string ZoneName => Files.GetValueOrDefault("/etc/localtime")?.Link is { } link && link.IndexOf("zoneinfo/", StringComparison.Ordinal) is var at and >= 0
        ? link[(at + 9)..] : "Etc/UTC";

    /// <summary>The zone the machine is set to: on the practice server the one timedatectl chose.</summary>
    internal TimeZoneInfo LocalZone => IsRhcsa && TimeZoneInfo.TryFindSystemTimeZoneById(ZoneName, out var chosen) ? chosen : Clock.LocalTimeZone;

    internal static TimeSpan ZoneOffset(string zone, DateTimeOffset at) =>
        zone is "UTC" or "Etc/UTC" || !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var found) ? TimeSpan.Zero : found.GetUtcOffset(at);


    private void SetUpSystem()
    {
        DefineUnit("systemd-journald.service", "Journal Service", enabled: true);
        // Packaged like the others, but only the rescue target starts it.
        Put(VendorUnits + "rescue.service", UnitText("rescue.service", "Rescue Shell", ""));
        DefineUnit("rsyslog.service", "System Logging Service", enabled: true);
        DefineUnit("atd.service", "Deferred execution scheduler", enabled: true);
        DefineUnit("chronyd.service", "NTP client/server", enabled: true);
        DefineUnit("tuned.service", "Dynamic System Tuning Daemon", enabled: true);
        SetUpTimeAndTuning();
        SetUpLogs();
        SetUpSchedules();
        SetUpOwnTimers();
        SetUpTmpfiles();
    }

    // Called by Reboot() once the enabled units have started.
    private void BootSystem()
    {
        var now = Now;
        Put(BootTimeFile, now.ToString("s", CultureInfo.InvariantCulture));
        BootJournal();
        BootProcesses();
        BootSchedules();
        Put(RanTo, now.ToString("s", CultureInfo.InvariantCulture));
    }

    internal DateTime ReadTime(string path, DateTime fallback) =>
        DateTime.TryParse(Text(path).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : fallback;

    private string? StartingSystem(string unit) => unit switch
    {
        "chronyd.service" => StartingChrony(),
        _ when unit.EndsWith(".timer", StringComparison.Ordinal) => StartingTimer(unit),
        _ => StartingService(unit),
    };

    private string? StartedSystem(string unit)
    {
        switch (unit)
        {
            case "systemd-journald.service": DecideJournal(); break;
            case "tuned.service": Put("/run/veyra/tuned", Text(TunedActive)); break;
            case "chronyd.service": StartChrony(); break;
        }
        if (unit.EndsWith(".timer", StringComparison.Ordinal)) StartedTimer(unit);
        return unit.EndsWith(".service", StringComparison.Ordinal) ? StartedService(unit) : null;
    }

    private void StoppedSystem(string unit)
    {
        foreach (var process in Procs().Where(p => p.Unit == unit)) Files.Remove(ProcFolder + process.Pid);
        Files.Remove(TimerState + unit);
    }
}

public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaSystemNames =>
    [
        "at", "atq", "atrm", "bg", "chronyc", "chronyd", "chrt", "crontab", "disown", "fg", "jobs", "journalctl", "killall", "logger", "nice",
        "nohup", "renice", "systemd-analyze", "systemd-tmpfiles", "timedatectl", "tuned-adm",
    ];

    private Result? RhcsaSystem(string command, List<string> args, string stdin, string user) => command switch
    {
        "ps" => RhcsaPs(args, user),
        "top" => RhcsaTop(args, user),
        "pgrep" or "pkill" => RhcsaPgrep(command, args, user),
        "pidof" => RhcsaPidof(args),
        "kill" => RhcsaKill(args, user, program: _byPath),
        "killall" => RhcsaKillall(args, user),
        "nice" => Nice(args, stdin, user),
        "renice" => Renice(args, user),
        "chrt" => Chrt(args, user),
        "nohup" => args.Count == 0 ? Fail("nohup: missing operand", 125) : Execute(args, stdin, user),
        "jobs" => Jobs(args),
        "bg" => Background(args),
        "fg" => Fail("fg: the simulated server cannot bring a job to the foreground. Commands here finish at once; use bg, kill %1 or jobs.", 1),
        "disown" => Disown(args),
        "uptime" => RhcsaUptime(args),
        "free" => RhcsaFree(args),
        "journalctl" => RhcsaJournalctl(args, user),
        "logger" => Logger(args, stdin, user),
        "crontab" => RhcsaCrontab(args, stdin, user),
        "at" => At(args, stdin, user),
        "atq" => Atq(user),
        "atrm" => Atrm(args, user),
        "tuned-adm" => Tuned(args, user),
        "systemd-tmpfiles" => SystemdTmpfiles(args, user),
        "timedatectl" => Timedatectl(args, user),
        "chronyc" => Chronyc(args, user),
        "chronyd" => Chronyd(args),
        "systemd-analyze" => Analyze(args),
        "systemctl" => SystemdExtras(args, stdin, user),
        "date" when args.Count == 0 => new Result(machine.Now.ToString("ddd MMM ", CultureInfo.InvariantCulture) + $"{machine.Now.Day,2} "
            + machine.Now.ToString("HH:mm:ss ", CultureInfo.InvariantCulture) + ZoneLabel() + machine.Now.ToString(" yyyy", CultureInfo.InvariantCulture) + "\n"),
        _ => null,
    };

    private string ZoneLabel() => SimMachine.ZoneAbbreviation(machine.ZoneName, machine.Clock.GetUtcNow());

    // A shell that runs what the machine itself starts: a job, a timer's service or a signal handler.
    // systemd and cron start with a umask of 022. UMASK in login.defs is only for people who log in.
    internal SimCommands Unattended(string user, string? path = null, int? mask = null)
    {
        var shell = new SimCommands(machine) { Interactive = false, Cwd = HomeOf(user), JobPath = path };
        if (path is null) return shell;
        shell._loginUser = user;
        shell.KeepMask(user, mask ?? SimMachine.Octal("022"));
        return shell;
    }
}
