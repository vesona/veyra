using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The RHCSA practice server: a simulated Rocky Linux 10 machine that can be restarted. What is meant to last is kept
/// in files outside /run, and everything that is only true until the next start is kept under /run. A restart removes
/// /run and builds it again from the rest, so a change that was not made permanent is lost, as on a real machine.
/// </summary>
public sealed partial class SimMachine
{
    internal const string RhcsaMarker = "/etc/veyra-rhcsa";
    internal const string VendorUnits = "/usr/lib/systemd/system/";
    internal const string ActiveUnits = "/run/veyra/active/";

    // Units whose program went wrong the last time, with systemd's word for how: exit-code or signal.
    private const string FailedUnits = "/run/veyra/failed/";

    /// <summary>Present while the machine has not started properly. It holds why: "emergency", or a stage of an area's own.</summary>
    internal const string BootStageFile = "/var/lib/veyralab/boot-stage";

    /// <summary>Present while nobody may become root, for tasks about getting back in.</summary>
    internal const string RootLockedFile = "/var/lib/veyralab/root-locked";

    public bool IsRhcsa => Files.ContainsKey(RhcsaMarker);

    /// <summary>Other machines this one can reach over the network, by name. Saved and restored with it.</summary>
    internal Dictionary<string, SimMachine> Peers { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the server is at its boot menu or in a recovery shell, where typed lines are not ordinary commands.</summary>
    public bool Recovering => BootStage.Length > 0;

    internal string BootStage => Files.GetValueOrDefault(BootStageFile)?.Content.Trim() ?? "";

    internal void SetBootStage(string stage)
    {
        if (stage.Length == 0) Files.Remove(BootStageFile);
        else Put(BootStageFile, stage + "\n");
    }

    private void ApplyRhcsa(StepSpec step)
    {
        RhcsaCatalog.ToScript(step);
        if (!IsRhcsa) SetUpRhcsa();
        if (step.Op != RhcsaCatalog.Server && !(ApplyStorageTask(step) || ApplyNetworkTask(step) || ApplyBootTask(step) || ApplyAdminTask(step) || ApplyExam4Task(step) || ApplyExamTask(step)))
            throw new InvalidDataException($"'{step.Op}' is not an approved operation.");
        // What a task wrote to /etc/fstab is what the server started with.
        SystemdReadFstab();
    }

    private void SetUpRhcsa()
    {
        Rename("servera");
        Put(RhcsaMarker, "Simulated RHCSA practice server\n");
        Put("/etc/os-release", "NAME=\"Rocky Linux\"\nVERSION=\"10.3 (Red Quartz)\"\nID=\"rocky\"\nID_LIKE=\"rhel centos fedora\"\n"
            + "VERSION_ID=\"10.3\"\nPLATFORM_ID=\"platform:el10\"\nPRETTY_NAME=\"Rocky Linux 10.3 (Red Quartz)\"\n");
        Put("/etc/rocky-release", "Rocky Linux release 10.3 (Red Quartz)\n");
        foreach (var link in (string[])["/etc/redhat-release", "/etc/system-release"])
        {
            Put(link, "", mode: "777");
            Files[link].Link = "rocky-release";
        }
        Put("/etc/hostname", "servera\n");
        Put("/etc/selinux/config", "SELINUX=enforcing\nSELINUXTYPE=targeted\n");
        foreach (var dir in new[] { "/mnt", "/media", "/run", "/var/log/journal", "/usr/lib/systemd/system", "/var/lib/veyralab" })
            if (!Files.ContainsKey(dir))
            {
                Put(dir + "/.keep", "");
                Files.Remove(dir + "/.keep");
            }
        DefineUnit("sshd.service", "OpenSSH server daemon", enabled: true);
        DefineUnit("crond.service", "Command Scheduler", enabled: true);
        SetDefaultTarget("multi-user.target");
        SetUpStorage();
        SetUpNetwork();
        SetUpBoot();
        SetUpAdmin();
        SetUpDocuments();
        SetUpEveryday();
        // Anyone may make files there, and only takes away their own.
        foreach (var folder in (string[])["/tmp", "/var/tmp"])
        {
            if (!Files.ContainsKey(folder)) Put(folder + "/.keep", "");
            Files.Remove(folder + "/.keep");
            Files[folder].Mode = Octal("1777");
        }
        // Programs that run as their owner or group, which the permission lessons look at.
        foreach (var (program, group, mode, size) in ((string, string, string, long)[])
            [("passwd", "root", "4755", 91424), ("su", "root", "4755", 57344), ("sudo", "root", "4111", 297736), ("crontab", "root", "4755", 57520), ("write", "tty", "2755", 24160)])
        {
            var path = "/usr/bin/" + program;
            if (Files.ContainsKey(path)) continue;
            Put(path, "\x7f" + "ELF", "root", group, mode);
            Files[path].Size = size;
        }
        Reboot();
        Files.Remove("/var/lib/veyralab/boots");
    }

    // The small readable files of /usr/share/doc are ordinary files, so that ls, cat, grep and find work on them.
    private void SetUpDocuments()
    {
        foreach (var (key, text) in RhcsaManualPages.Documents())
        {
            var path = "/usr/share/" + key.TrimEnd('/');
            if (!key.EndsWith('/')) Put(path, text);
            else
            {
                Put(path + "/.keep", "");
                Files.Remove(path + "/.keep");
            }
        }
    }

    /// <summary>How many times the machine has been restarted since it was handed over.</summary>
    internal int Boots => int.TryParse(Files.GetValueOrDefault("/var/lib/veyralab/boots")?.Content.Trim(), out var n) ? n : 0;

    /// <summary>Restarts the practice server. "stopAt" is the target named for this one start in the boot menu.</summary>
    internal void Reboot(string? stopAt = null)
    {
        stopAt ??= SavedRescue();
        var boots = Boots + 1;
        RememberMounts();
        UnmountAllNetwork();
        foreach (var path in Files.Keys.Where(p => p.StartsWith("/run/", StringComparison.Ordinal)).ToList()) Files.Remove(path);
        SetBootStage("");
        Put("/var/lib/veyralab/boots", $"{boots}\n");
        var config = Files.GetValueOrDefault("/etc/selinux/config")?.Content ?? "";
        if (config.Split('\n').Any(l => l.StartsWith("SELINUX=permissive", StringComparison.Ordinal))
            // The kernel's own setting wins over the file.
            || KernelArgs().Split(' ').Contains("enforcing=0")) Put(Permissive, "");
        Log("kernel", KernelStart);
        // The filesystems come first: nothing else starts on a machine that could not mount them.
        BootStorage();
        BootSelinux();
        var repair = stopAt is "rescue.target" or "emergency.target";
        if (BootStage.Length == 0 && !repair) StartServices();
        BootRecovery();
        if (BootStage.Length == 0 && repair) StopAtRescue(stopAt!);
    }

    /// <summary>The last part of a start: what is enabled, the network, and jobs for the start.</summary>
    private void StartServices()
    {
        BootTmpfiles();
        foreach (var unit in UnitNamesOnDisk().Where(IsUnitEnabled).ToList()) StartUnit(unit);
        BootNetwork();
        BootAdmin();
    }

    // ---- services, sockets and the like --------------------------------------------------------

    /// <summary>A unit that comes with the system.</summary>
    internal static string UnitText(string description, string body = "") => $"[Unit]\nDescription={description}\n{body}\n[Install]\nWantedBy=multi-user.target\n";

    internal void DefineUnit(string name, string description, bool enabled = false, string body = "")
    {
        Put(VendorUnits + name, UnitText(description, body));
        if (enabled) EnableUnit(name, true);
    }

    internal IEnumerable<string> UnitNamesOnDisk() => Files.Keys
        .Where(p => (p.StartsWith(VendorUnits, StringComparison.Ordinal) && p.IndexOf('/', VendorUnits.Length) < 0)
            || (p.StartsWith(UnitFolder, StringComparison.Ordinal) && p.IndexOf('/', UnitFolder.Length) < 0 && Files[p].Link is null && !Files[p].IsDirectory))
        .Select(p => p[(p.LastIndexOf('/') + 1)..]).Distinct().Order(StringComparer.Ordinal);

    /// <summary>The unit's file, the administrator's own before the system's. Null when there is no such unit.</summary>
    internal string? UnitFileOf(string name) =>
        Files.ContainsKey(UnitFolder + name) ? UnitFolder + name : Files.ContainsKey(VendorUnits + name) ? VendorUnits + name : null;

    /// <summary>systemctl mask --runtime puts its link here, and a restart empties /run.</summary>
    internal const string RuntimeUnits = "/run/systemd/system/";

    internal bool IsUnitMasked(string name) => new[] { UnitFolder, RuntimeUnits }.Any(f => Files.TryGetValue(f + name, out var file) && file.Link == "/dev/null");

    internal bool IsUnitActive(string name) => Files.ContainsKey(ActiveUnits + name);

    /// <summary>How a unit failed: exit-code or signal. Null when it did not.</summary>
    internal string? UnitFailure(string name) => Files.ContainsKey(FailedUnits + name) ? Text(FailedUnits + name) : null;

    internal void MarkFailed(string name, string how)
    {
        Files.Remove(ActiveUnits + name);
        Put(FailedUnits + name, how);
    }

    internal void ForgetFailure(string name) => Files.Remove(FailedUnits + name);

    private static string JobFailed(string unit) =>
        $"Job for {unit} failed because the control process exited with error code.\nSee \"systemctl status {unit}\" and \"journalctl -xeu {unit}\" for details.";

    internal bool IsUnitEnabled(string name) => Files.Keys.Any(p => p.StartsWith(UnitFolder, StringComparison.Ordinal) && p.EndsWith(".wants/" + name, StringComparison.Ordinal));

    internal void EnableUnit(string name, bool on)
    {
        foreach (var path in Files.Keys.Where(p => p.StartsWith(UnitFolder, StringComparison.Ordinal) && p.EndsWith(".wants/" + name, StringComparison.Ordinal)).ToList())
            Files.Remove(path);
        if (!on) return;
        var wanted = name.EndsWith(".timer", StringComparison.Ordinal) ? "timers.target"
            : (Files.GetValueOrDefault(UnitFileOf(name) ?? "")?.Content.Split('\n').FirstOrDefault(l => l.StartsWith("WantedBy=", StringComparison.Ordinal))?[9..].Trim() is { Length: > 0 } target ? target : "multi-user.target");
        Put($"{UnitFolder}{wanted}.wants/{name}", "");
        Files[$"{UnitFolder}{wanted}.wants/{name}"].Link = UnitFileOf(name) ?? VendorUnits + name;
    }

    /// <summary>Starts a unit. Null, or what systemd would say about why it did not.</summary>
    internal string? StartUnit(string name)
    {
        if (IsUnitMasked(name)) return $"Failed to start {name}: Unit {name} is masked.";
        if (UnitFileOf(name) is null) return $"Failed to start {name}: Unit {name} not found.";
        ForgetFailure(name);
        var error = StartingStorage(name) ?? StartingNetwork(name) ?? StartingAdmin(name);
        if (error is not null)
        {
            Log("systemd[1]", $"{name}: Failed with result 'exit-code'.");
            Files.Remove(ActiveUnits + name);
            // "Job for ... failed" is said of a program that ran. A unit file with a mistake in it was never started.
            if (error.StartsWith("Job for ", StringComparison.Ordinal)) MarkFailed(name, "exit-code");
            return error;
        }
        Put(ActiveUnits + name, "");
        Log("systemd[1]", $"Started {name}.");
        StartedSystem(name);
        // systemctl waits for the program of a one-off service, so it knows when that one went wrong.
        return UnitFailure(name) is not null && IsOneshot(name) ? JobFailed(name) : null;
    }

    internal void StopUnit(string name)
    {
        if (!Files.Remove(ActiveUnits + name)) return;
        StoppedStorage(name);
        StoppedNetwork(name);
        StoppedAdmin(name);
        Log("systemd[1]", $"Stopped {name}.");
    }

    // ---- grading -------------------------------------------------------------------------------

    /// <summary>Answers a check on a machine that was just restarted, which the caller does.</summary>
    internal bool RhcsaHolds(string command) => RhcsaCatalog.Read(command) is var (type, args) && BootStage.Length == 0
        && (StorageHolds(type, args) ?? NetworkHolds(type, args) ?? BootHolds(type, args) ?? AdminHolds(type, args) ?? ManualsHolds(type, args) ?? Exam4Holds(type, args) ?? ExamHolds(type, args) ?? false);
}
