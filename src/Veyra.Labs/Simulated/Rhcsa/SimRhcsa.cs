using System.Globalization;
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
    /// <summary>For programs an administrator installs without a package. systemd reads it before the vendor's folder.</summary>
    internal const string LocalUnits = "/usr/local/lib/systemd/system/";
    internal const string ActiveUnits = "/run/veyra/active/";

    /// <summary>Present while the machine has not started properly. It holds why: "emergency", or a stage of an area's own.</summary>
    internal const string BootStageFile = "/var/lib/veyralab/boot-stage";

    /// <summary>Present while nobody may become root, for tasks about getting back in.</summary>
    internal const string RootLockedFile = "/var/lib/veyralab/root-locked";

    public bool IsRhcsa => Files.ContainsKey(RhcsaMarker);

    /// <summary>Other machines this one can reach over the network, by name. Saved and restored with it.</summary>
    internal Dictionary<string, SimMachine> Peers { get; } = new(StringComparer.Ordinal);

    /// <summary>On the second server: the one the learner works on. It is not saved with the state, only set again.</summary>
    internal SimMachine? FirstServer { get; private set; }

    private void AddPeer(string name, SimMachine peer)
    {
        peer.FirstServer = this;
        Peers[name] = peer;
    }

    /// <summary>Whether the server is at its boot menu or in a recovery shell, where typed lines are not ordinary commands.</summary>
    public bool Recovering => BootStage.Length > 0;

    internal string BootStage => Files.GetValueOrDefault(BootStageFile)?.Content.Trim() ?? "";

    /// <summary>Whether a recovery shell still has the root file system the way the kernel mounted it.</summary>
    internal bool RootIsReadOnly => BootStage.Split(' ') is ["init" or "rd", .. var done] && !done.Contains("rw");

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
        Put(SelinuxConfig, SelinuxConfigText("enforcing"));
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
        foreach (var folder in (string[])["/tmp", "/var/tmp", "/dev/shm"])
        {
            if (!Files.ContainsKey(folder)) Put(folder + "/.keep", "");
            Files.Remove(folder + "/.keep");
            Files[folder].Mode = Octal("1777");
        }
        SetUpPrograms();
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
        // Both are kept in memory only.
        foreach (var path in Files.Keys.Where(p => p.StartsWith("/run/", StringComparison.Ordinal) || p.StartsWith("/dev/shm/", StringComparison.Ordinal)).ToList()) Files.Remove(path);
        SetBootStage("");
        Put("/var/lib/veyralab/boots", $"{boots}\n");
        var config = Files.GetValueOrDefault("/etc/selinux/config")?.Content ?? "";
        if (config.Split('\n').Any(l => l.StartsWith("SELINUX=permissive", StringComparison.Ordinal))
            // The kernel's own setting wins over the file.
            || KernelArgs().Split(' ').Contains("enforcing=0")) Put(Permissive, "");
        Log("kernel", KernelStart);
        Log("kernel", $"Command line: BOOT_IMAGE=(hd0,gpt2)/vmlinuz-{Kernel} {KernelArgs()}");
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
        // Shares wait for the network.
        var shares = NfsUnits().Select(u => u.Unit).ToHashSet();
        foreach (var unit in UnitNamesOnDisk().Where(u => !shares.Contains(u)).Where(u => IsUnitEnabled(u) || Files.ContainsKey($"{VendorUnits}sysinit.target.wants/{u}")).ToList()) StartUnit(unit);
        ReadUnitsAgain();
        BootNetwork();
        BootAdmin();
    }

    // ---- services, sockets and the like --------------------------------------------------------

    /// <summary>The text of a unit that comes with the system: Rocky's own where it is known here.</summary>
    internal static string UnitText(string name, string description, string body = "") => VendorUnitText.TryGetValue(name, out var known)
        ? known.ReplaceLineEndings("\n") + "\n" + body : $"[Unit]\nDescription={description}\n{body}\n[Install]\nWantedBy=multi-user.target\n";

    internal void DefineUnit(string name, string description, bool enabled = false, string body = "")
    {
        var text = UnitText(name, description, body);
        Put(VendorUnits + name, text);
        if (!text.Contains("[Install]", StringComparison.Ordinal))
        {
            StartWithSystem(name);
        }
        else if (enabled) EnableUnit(name, true);
    }

    // A part of the system itself: it starts at every boot and cannot be switched off with "disable".
    private void StartWithSystem(string name)
    {
        Put($"{VendorUnits}sysinit.target.wants/{name}", "");
        Files[$"{VendorUnits}sysinit.target.wants/{name}"].Link = "../" + name;
    }

    internal IEnumerable<string> UnitNamesOnDisk() => Files.Keys
        .Where(p => (p.StartsWith(VendorUnits, StringComparison.Ordinal) && p.IndexOf('/', VendorUnits.Length) < 0 && !Files[p].IsDirectory)
            || p.StartsWith(GeneratedUnits, StringComparison.Ordinal)
            || (p.StartsWith(LocalUnits, StringComparison.Ordinal) && p.IndexOf('/', LocalUnits.Length) < 0 && !Files[p].IsDirectory)
            || (p.StartsWith(UnitFolder, StringComparison.Ordinal) && p.IndexOf('/', UnitFolder.Length) < 0 && Files[p].Link is null && !Files[p].IsDirectory))
        .Select(p => p[(p.LastIndexOf('/') + 1)..]).Distinct().Order(StringComparer.Ordinal);

    /// <summary>The unit's file, the administrator's own before the system's. Null when there is no such unit.</summary>
    internal string? UnitFileOf(string name) =>
        new[] { UnitFolder, LocalUnits, VendorUnits, GeneratedUnits }.Select(folder => folder + name).FirstOrDefault(Files.ContainsKey);

    /// <summary>systemctl mask --runtime puts its link here, and a restart empties /run.</summary>
    internal const string RuntimeUnits = "/run/systemd/system/";

    internal bool IsUnitMasked(string name) => IsUnitMaskedIn(UnitFolder, name) || IsUnitMaskedIn(RuntimeUnits, name);

    internal bool IsUnitMaskedIn(string folder, string name) => Files.TryGetValue(folder + name, out var file) && file.Link == "/dev/null";

    internal bool IsUnitActive(string name) => Files.ContainsKey(ActiveUnits + name);

    internal bool IsUnitEnabled(string name) => Files.Keys.Any(p => p.StartsWith(UnitFolder, StringComparison.Ordinal) && p.EndsWith(".wants/" + name, StringComparison.Ordinal));

    /// <summary>Enabled with --runtime: gone after a restart.</summary>
    internal bool IsUnitEnabledForNow(string name) => Files.Keys.Any(p => p.StartsWith(RuntimeUnits, StringComparison.Ordinal) && p.EndsWith(".wants/" + name, StringComparison.Ordinal));

    internal void EnableUnit(string name, bool on, string folder = UnitFolder)
    {
        foreach (var path in Files.Keys.Where(p => (p.StartsWith(UnitFolder, StringComparison.Ordinal) || p.StartsWith(RuntimeUnits, StringComparison.Ordinal)) && p.EndsWith(".wants/" + name, StringComparison.Ordinal)).ToList())
            Files.Remove(path);
        if (!on) return;
        var wanted = name.EndsWith(".timer", StringComparison.Ordinal) ? "timers.target"
            : (Files.GetValueOrDefault(UnitFileOf(name) ?? "")?.Content.Split('\n').FirstOrDefault(l => l.StartsWith("WantedBy=", StringComparison.Ordinal))?[9..].Trim() is { Length: > 0 } target ? target : "multi-user.target");
        Put($"{folder}{wanted}.wants/{name}", "");
        Files[$"{folder}{wanted}.wants/{name}"].Link = UnitFileOf(name) ?? VendorUnits + name;
        ReadUnitsAgain();
    }

    /// <summary>Starts a unit. Null, or what systemd would say about why it did not.</summary>
    internal string? StartUnit(string name)
    {
        if (IsUnitMasked(name)) return $"Failed to start {name}: Unit {name} is masked.";
        if (UnitFileOf(name) is null) return $"Failed to start {name}: Unit {name} not found.";
        if (!IsUnitLoaded(name) || !Files.ContainsKey(LoadedUnits + name)) ReadUnit(name);
        if (RefusedUnit(name) is { } refused)
        {
            Note("systemd[1]", $"{name}: {refused}", 3, name);
            return $"Failed to start {name}: Unit {name} {BadSettingEnding}\nSee system logs and 'systemctl status {name}' for details.";
        }
        if (StartingNeeded(name) is { } lacking) return lacking;
        var oneshot = UnitSettingsOf(name).GetValueOrDefault("Type") == "oneshot";
        Files.Remove(EndedUnits + name);
        var (mount, swap) = (name.EndsWith(".mount", StringComparison.Ordinal), IsSwapUnit(name));
        if (mount || swap ? !LacksDevice(name) : IsSlowToStart(name)) Note("systemd[1]", $"{(mount ? "Mounting" : swap ? "Activating swap" : "Starting")} {NamedUnit(name)}...", 6, name);
        var error = StartingStorage(name) ?? StartingNetwork(name) ?? StartingAdmin(name);
        if (error is null)
        {
            Put(ActiveUnits + name, Now.ToString("s", CultureInfo.InvariantCulture) + "\n");
            if (!oneshot) Note("systemd[1]", $"{(mount ? "Mounted" : swap ? "Activated swap" : "Started")} {NamedUnit(name)}.", 6, name);
            error = StartedSystem(name);
            if (error is null)
            {
                if (oneshot) Note("systemd[1]", $"Finished {NamedUnit(name)}.", 6, name);
                if (name.EndsWith(".timer", StringComparison.Ordinal) && !Files.ContainsKey(LoadedUnits + TimerTarget(name))) ReadUnit(TimerTarget(name));
                return null;
            }
        }
        if (!error.StartsWith("Job for ", StringComparison.Ordinal)) { Files.Remove(ActiveUnits + name); return error; }
        if (!IsUnitFailed(name))
        {
            NoteExit(name, "1/FAILURE");
            EndUnit(name, "exit-code", NextPid(), CommandsOf(name).FirstOrDefault() ?? "", "1/FAILURE");
        }
        Note("systemd[1]", $"{name}: Failed with result 'exit-code'.", 4, name);
        Note("systemd[1]", $"Failed to start {NamedUnit(name)}.", 3, name);
        return error;
    }

    // The units on the way up, so that two that want each other do not go round for ever.
    private readonly HashSet<string> _starting = new(StringComparer.Ordinal);

    // Starts what a unit somebody wrote Wants= and Requires=. A wanted unit may fail or be missing. A required one that
    // cannot be loaded stops the start, and so does one that fails when After= makes this unit wait for it.
    private string? StartingNeeded(string name)
    {
        if (!Files.ContainsKey(UnitFolder + name) || !_starting.Add(name)) return null;
        try
        {
            var lines = UnitLinesOf(name, "[Unit]").ToList();
            IEnumerable<string> Named(string key) => lines.Where(l => l.Key == key).SelectMany(l => l.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            foreach (var (key, needed) in new[] { ("Requires", true), ("Wants", false) })
                foreach (var other in Named(key).Where(u => !u.EndsWith(".target", StringComparison.Ordinal) && !_starting.Contains(u) && !IsUnitActive(u)))
                {
                    var error = StartUnit(other);
                    if (!needed || error is null && !IsUnitFailed(other)) continue;
                    if (IsUnitMasked(other) || UnitFileOf(other) is null)
                        return $"Failed to start {name}: Unit {other} {(IsUnitMasked(other) ? "is masked" : "not found")}.";
                    if (!Named("After").Contains(other)) continue;
                    Note("systemd[1]", $"Dependency failed for {NamedUnit(name)}.", 4, name);
                    Note("systemd[1]", $"{name}: Job {name}/start failed with result 'dependency'.", 4, name);
                    return $"A dependency job for {name} failed. See 'journalctl -xe' for details.";
                }
            return null;
        }
        finally { _starting.Remove(name); }
    }

    // Units that say when they are ready are announced before and after.
    private bool IsSlowToStart(string name) => name.EndsWith(".service", StringComparison.Ordinal)
        && UnitSettingsOf(name).GetValueOrDefault("Type") is "oneshot" or "notify" or "notify-reload" or "forking" or "dbus";

    internal void StopUnit(string name)
    {
        if (!IsUnitActive(name)) return;
        var (named, pid) = (NamedUnit(name), Procs().FirstOrDefault(p => p.Unit == name)?.Pid ?? 0);
        var (mount, swap) = (name.EndsWith(".mount", StringComparison.Ordinal), IsSwapUnit(name));
        if (mount || swap || name.EndsWith(".service", StringComparison.Ordinal)) Note("systemd[1]", $"{(mount ? "Unmounting" : swap ? "Deactivating swap" : "Stopping")} {named}...", 6, name);
        EndUnit(name, "success", pid);
        StoppedStorage(name);
        StoppedNetwork(name);
        StoppedAdmin(name);
        Note("systemd[1]", $"{name}: Deactivated successfully.", 6, name);
        Note("systemd[1]", $"{(mount ? "Unmounted" : swap ? "Deactivated swap" : "Stopped")} {named}.", 6, name);
    }

    // ---- grading -------------------------------------------------------------------------------

    /// <summary>Answers a check on a machine that was just restarted, which the caller does.</summary>
    internal bool RhcsaHolds(string command) => RhcsaCatalog.Read(command) is var (type, args) && BootStage.Length == 0
        && (StorageHolds(type, args) ?? NetworkHolds(type, args) ?? BootHolds(type, args) ?? AdminHolds(type, args) ?? ManualsHolds(type, args) ?? Exam4Holds(type, args) ?? ExamHolds(type, args) ?? false);
}
