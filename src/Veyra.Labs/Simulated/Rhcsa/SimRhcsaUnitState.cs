using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>How a unit last ended: when, since when it had run, and what became of its program.</summary>
internal sealed record UnitEnd(DateTime At, DateTime? Since, string Result, int Pid, string Command, string Status);

/// <summary>
/// What systemd remembers about its units between commands: the text it last read, since when a unit runs, and how it
/// ended. All of it is under /run, so a restart forgets it.
/// </summary>
public sealed partial class SimMachine
{
    private const string LoadedUnits = "/run/veyra/loaded/", EndedUnits = "/run/veyra/ended/";
    private const string AutoRestart = "auto-restart:";

    // Units that Rocky's own rules switch on. "systemctl status" and list-unit-files show it as the preset.
    private static readonly HashSet<string> PresetOn = new(StringComparer.Ordinal)
    {
        "atd.service", "chronyd.service", "crond.service", "firewalld.service", "NetworkManager.service", "rsyslog.service", "sshd.service", "tuned.service",
        "dnf-makecache.timer", "fstrim.timer", "logrotate.timer",
    };

    internal static string PresetOf(string unit) => PresetOn.Contains(unit) || OtherUnits.GetValueOrDefault(unit)?.FileState == "enabled" ? "enabled" : "disabled";

    // ---- the text of a unit --------------------------------------------------------------------

    /// <summary>The drop-in files of a unit, in the order systemd reads them.</summary>
    internal List<string> DropInsOf(string unit) => [.. new[] { VendorUnits, LocalUnits, UnitFolder, ControlFolder }
        .SelectMany(folder => Files.Keys.Where(f => f.StartsWith(folder + unit + ".d/", StringComparison.Ordinal) && f.EndsWith(".conf", StringComparison.Ordinal)).Order(StringComparer.Ordinal))];

    private string UnitTextOnDisk(string unit)
    {
        var text = new StringBuilder(UnitFileOf(unit) is { } path ? Text(path) : "");
        foreach (var drop in DropInsOf(unit)) text.Append('\n').Append(NextFile).Append('\n').Append(Text(drop));
        return text.ToString();
    }

    // Stands between two files of one unit, so that a section ends with its file.
    private const string NextFile = "[]";

    /// <summary>
    /// The settings of a unit in the order they are read: those of one section, such as "[Timer]", or of all.
    /// systemd ignores a line that stands before the first section of its file.
    /// </summary>
    internal List<(string Key, string Value)> UnitLinesOf(string unit, string section = "")
    {
        var lines = new List<(string, string)>();
        var current = NextFile;
        foreach (var line in UnitTextOf(unit).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            if (line[0] == '[') current = line;
            else if (current != NextFile && (section.Length == 0 || current == section) && line[0] is not ('#' or ';') && line.IndexOf('=') is var at and > 0)
                lines.Add((line[..at].Trim(), line[(at + 1)..].Trim()));
        return lines;
    }

    // systemd keeps working with what it read, until it is told to read the files again.
    private string UnitTextOf(string unit) =>
        Files.TryGetValue(LoadedUnits + unit, out var read) && IsUnitLoaded(unit) ? read.Content : UnitTextOnDisk(unit);

    /// <summary>Whether systemd holds the unit: it runs, it failed, something wants it at boot, or a running timer starts it.</summary>
    internal bool IsUnitLoaded(string unit) => IsUnitActive(unit) || IsUnitFailed(unit) || IsUnitEnabled(unit) || IsGenerated(unit) || TimerOf(unit) is not null;

    /// <summary>The running timer that starts this unit, or null.</summary>
    internal string? TimerOf(string unit) => unit.EndsWith(".timer", StringComparison.Ordinal) ? null : ActiveTimers().FirstOrDefault(t => TimerTarget(t) == unit);

    internal bool UnitChangedOnDisk(string unit) => IsGenerated(unit) ? FstabChangedSinceRead() :
        Files.TryGetValue(LoadedUnits + unit, out var read) && IsUnitLoaded(unit) && !IsUnitMasked(unit) && read.Content != UnitTextOnDisk(unit);

    private void ReadUnit(string unit) => Put(LoadedUnits + unit, UnitTextOnDisk(unit));

    /// <summary>What "systemctl daemon-reload" does, and what enabling and masking do as well.</summary>
    internal void ReadUnitsAgain()
    {
        foreach (var path in Files.Keys.Where(f => f.StartsWith(LoadedUnits, StringComparison.Ordinal)).ToList()) Files.Remove(path);
        foreach (var unit in UnitNamesOnDisk().ToList()) ReadUnit(unit);
    }

    // ---- the state of a unit -------------------------------------------------------------------

    internal UnitEnd? LastEnd(string unit)
    {
        if (!Files.TryGetValue(EndedUnits + unit, out var file) || file.Content.Split('\n') is not [var at, var since, var result, var pid, var command, var status, ..]) return null;
        DateTime? Read(string text) => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
        return new UnitEnd(Read(at) ?? Now, Read(since), result, int.TryParse(pid, out var number) ? number : 0, command, status);
    }

    internal bool IsUnitFailed(string unit) => LastEnd(unit) is { Result: not "success" } end && !end.Result.StartsWith(AutoRestart, StringComparison.Ordinal);

    internal DateTime UnitSince(string unit) => ReadTime(ActiveUnits + unit, ReadTime(BootTimeFile, Now));

    /// <summary>The unit is no longer active, and this is how it came to that.</summary>
    internal void EndUnit(string unit, string result, int pid = 0, string command = "", string status = "0/SUCCESS")
    {
        var since = IsUnitActive(unit) ? UnitSince(unit).ToString("s", CultureInfo.InvariantCulture) : "";
        Files.Remove(ActiveUnits + unit);
        Put(EndedUnits + unit, $"{Now:s}\n{since}\n{result}\n{pid}\n{command}\n{status}\n");
    }

    internal void ForgetFailure(string unit)
    {
        if (IsUnitFailed(unit)) Files.Remove(EndedUnits + unit);
    }

    /// <summary>The two words systemctl uses for a unit's state, such as "active" and "running".</summary>
    internal (string Active, string Sub) UnitStateOf(string unit)
    {
        if (UnitFileOf(unit) is null && OtherUnits.TryGetValue(unit, out var other)) return IsOtherUnitActive(unit) ? ("active", other.Sub.Length > 0 ? other.Sub : "active") : ("inactive", "dead");
        if (IsUnitActive(unit))
            return ("active", unit.EndsWith(".timer", StringComparison.Ordinal) ? (NextElapse(unit, Now) is null ? "elapsed" : "waiting") : unit.EndsWith(".mount", StringComparison.Ordinal) ? "mounted" : IsSwapUnit(unit) ? "active"
                : UnitFileOf(unit)?.StartsWith(UnitFolder, StringComparison.Ordinal) == true && UnitSettingsOf(unit).GetValueOrDefault("Type") == "oneshot" ? "exited" : "running");
        if (LastEnd(unit)?.Result.StartsWith(AutoRestart, StringComparison.Ordinal) == true) return ("activating", "auto-restart");
        return IsUnitFailed(unit) ? ("failed", "failed") : ("inactive", "dead");
    }

    /// <summary>What is-enabled says: "static" is a unit without an [Install] section, which something else starts.</summary>
    internal string UnitFileStateOf(string unit) => IsUnitMasked(unit) ? "masked" : KernelMounts.ContainsKey(unit) ? "static"
        : UnitFileOf(unit) is not { } path ? OtherUnits.TryGetValue(unit, out var other) && other.FileState.Length > 0 ? other.FileState : "not-found"
        : path.StartsWith(GeneratedUnits, StringComparison.Ordinal) ? "generated" : IsUnitEnabled(unit) ? "enabled" : IsUnitEnabledForNow(unit) ? "enabled-runtime" : HasInstallSection(path) ? "disabled" : "static";

    private bool HasInstallSection(string path) => Text(path).Split('\n').Select(l => l.Trim())
        .Any(l => l.Split('=', 2) is [("WantedBy" or "RequiredBy" or "UpheldBy" or "Also" or "Alias"), { Length: > 0 }]);

    internal string DescriptionOf(string unit) => UnitSettingsOf(unit).GetValueOrDefault("Description") is { Length: > 0 } text ? text
        : KernelMounts.TryGetValue(unit, out var kernel) ? kernel.Description
        : OtherUnits.TryGetValue(unit, out var other) ? other.Description
        : unit.EndsWith(".mount", StringComparison.Ordinal) && MountPlace(unit).Where is { Length: > 0 } folder ? folder
        : IsSwapUnit(unit) && SwapPlace(unit) is { Length: > 0 } swap ? swap : unit;

    // "sshd.service - OpenSSH server daemon", as the journal and status name a unit.
    internal string NamedUnit(string unit) => DescriptionOf(unit) is var text && text == unit ? unit : $"{unit} - {text}";

    internal const string BadSettingEnding = "has a bad unit file setting.";

    /// <summary>Why systemd refuses the unit as it is written, or null when it can be started.</summary>
    internal string? RefusedUnit(string unit)
    {
        if (UnitFileOf(unit) is not { } path || !path.StartsWith(UnitFolder, StringComparison.Ordinal) || IsUnitMasked(unit)) return null;
        if (unit.EndsWith(".timer", StringComparison.Ordinal))
            return Triggers(unit) is { Calendar.Count: 0, Monotonic.Count: 0 } ? "Timer unit lacks value setting. Refusing." : null;
        if (!unit.EndsWith(".service", StringComparison.Ordinal)) return null;
        var commands = CommandsOf(unit);
        if (commands.Count == 0) return "Service has no ExecStart=, ExecStop=, or SuccessAction=. Refusing.";
        return commands.Count > 1 && UnitSettingsOf(unit).GetValueOrDefault("Type") != "oneshot"
            ? "Service has more than one ExecStart= setting, which is only allowed for Type=oneshot services. Refusing." : null;
    }

    /// <summary>The ExecStart= lines in force. An empty one, as drop-ins use it, throws away those before it.</summary>
    internal List<string> CommandsOf(string unit)
    {
        var commands = new List<string>();
        foreach (var (key, value) in UnitLinesOf(unit, "[Service]"))
            if (key == "ExecStart") { if (value.Length == 0) commands.Clear(); else commands.Add(value); }
        return commands;
    }

    // ---- programs that cannot run --------------------------------------------------------------

    // Programs a unit may well name that have no simulated command of their own.
    private static readonly HashSet<string> OtherPrograms = new(StringComparer.Ordinal)
    {
        "python3", "python", "perl", "node", "java", "ruby", "php", "ncat", "socat", "podman", "nginx", "httpd", "rsync", "stress", "stress-ng", "inotifywait",
    };

    /// <summary>What keeps a program from being started: the status systemd gives it, and what it writes in the journal.</summary>
    private (string Status, string First, string Step, string Reason)? ExecProblem(string unit, string command)
    {
        var settings = UnitSettingsOf(unit);
        if (settings.GetValueOrDefault("WorkingDirectory") is { Length: > 0 } folder && folder[0] == '/' && !(Files.TryGetValue(folder.TrimEnd('/'), out var there) && there.IsDirectory) && folder != "/")
            return ("200/CHDIR", "Changing to the requested working directory failed: No such file or directory", "CHDIR", "No such file or directory");
        if (settings.GetValueOrDefault("User") is { Length: > 0 } user && !UserExists(user))
            return ("217/USER", "Failed to determine user credentials: No such process", "USER", "No such process");
        var program = command.TrimStart('-', '@', '+', '!').Split(' ')[0];
        var name = program[(program.LastIndexOf('/') + 1)..];
        var system = !program.Contains('/') || program[..program.LastIndexOf('/')] is "/usr/bin" or "/bin" or "/usr/sbin" or "/sbin" or "/usr/libexec" or "/usr/lib/systemd";
        string? reason = null;
        if (Files.TryGetValue(program, out var file))
        {
            if (file.Link is not null) return null;
            reason = file.IsDirectory || (file.Mode & 0b001_001_001) == 0 ? "Permission denied"
                : system || file.Content.StartsWith("#!", StringComparison.Ordinal) || file.Content.StartsWith('\x7f') ? null : "Exec format error";
        }
        else if (!system || !SimCommands.IsProgram(name) && !OtherPrograms.Contains(name) && !Daemons.Values.Any(d => d.Contains(program, StringComparison.Ordinal)) && !Holds(program))
            reason = "No such file or directory";
        if (reason is null) return null;
        return ("203/EXEC", reason == "Exec format error" ? $"Failed to execute {program}: {reason}" : $"Unable to locate executable '{program}': {reason}", "EXEC", reason);
    }

    internal (string Program, string Reason)? MissingProgram(string unit, string command) =>
        UnitFileOf(unit)?.StartsWith(UnitFolder, StringComparison.Ordinal) == true && ExecProblem(unit, command) is { Status: "203/EXEC", Reason: not "Exec format error" } problem
            ? (command.TrimStart('-', '@', '+', '!').Split(' ')[0], problem.Reason) : null;

    // A program that belongs to an installed package.
    private bool Holds(string program) => Files.ContainsKey(program.Replace("/bin/", "/usr/bin/", StringComparison.Ordinal))
        || Catalog.Values.Any(p => p.Files.Contains(program) && IsInstalled(p.Name));

    private void NoteProblem(string unit, string command, (string Status, string First, string Step, string Reason) problem)
    {
        var program = command.TrimStart('-', '@', '+', '!').Split(' ')[0];
        // systemd names the process that could not start with the last eight characters of the program's name.
        var file = program[(program.LastIndexOf('/') + 1)..];
        var label = $"({file[^Math.Min(file.Length, 8)..]})[{NextPid()}]";
        Note(label, $"{unit}: {problem.First}", 3, unit);
        Note(label, $"{unit}: Failed at step {problem.Step} spawning {program}: {problem.Reason}", 3, unit);
        NoteExit(unit, problem.Status);
    }

    private void NoteExit(string unit, string status) => Note("systemd[1]", $"{unit}: Main process exited, code=exited, status={status}", 5, unit);

    /// <summary>The names systemd's journal lines give to exit codes. "status" itself only names 0, 1 and those from 200.</summary>
    internal static string ExitName(int code) => code switch
    {
        0 => "SUCCESS", 1 => "FAILURE", 2 => "INVALIDARGUMENT", 3 => "NOTIMPLEMENTED", 4 => "NOPERMISSION", 5 => "NOTINSTALLED", 6 => "NOTCONFIGURED", 7 => "NOTRUNNING",
        _ => "n/a",
    };

    // The program of a service ended by itself. What follows depends on Restart=.
    private void ServiceEnded(string unit, string result, int pid, string command, string status)
    {
        var settings = UnitSettingsOf(unit);
        var restart = settings.GetValueOrDefault("Restart", "no");
        var again = settings.GetValueOrDefault("Type") != "oneshot" && (restart == "always" || result != "success" && restart is "on-failure" || result == "success" && restart == "on-success");
        if (!again) { EndUnit(unit, result, pid, command, status); return; }
        if (Span(settings.GetValueOrDefault("RestartSec", "100ms")) is { TotalSeconds: >= 2 }) { EndUnit(unit, AutoRestart + result, pid, command, status); return; }
        // A program that ends at once is started five times, and then systemd gives up.
        Note("systemd[1]", $"{unit}: Scheduled restart job, restart counter is at 5.", 6, unit);
        Note("systemd[1]", $"{unit}: Start request repeated too quickly.", 4, unit);
        Note("systemd[1]", $"{unit}: Failed with result '{(result == "success" ? "start-limit-hit" : result)}'.", 4, unit);
        Note("systemd[1]", $"Failed to start {NamedUnit(unit)}.", 3, unit);
        EndUnit(unit, result == "success" ? "start-limit-hit" : result, pid, command, status);
    }
}
