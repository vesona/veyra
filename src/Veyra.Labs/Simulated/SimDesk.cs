namespace Veyra.Labs.Simulated;

/// <summary>What the machine's desktop shows. It is read from the same places the shell's commands read.</summary>
public sealed record DeskProcess(int Pid, string User, string Name, string Command, double Cpu, int Kib, string? Unit);
public sealed record DeskUnit(string Name, string Description, string Active, string Sub, string Enabled);
public sealed record DeskDisk(string Device, string Folder, long Kib, long UsedKib);
public sealed record DeskUser(string Name, int Uid, string Home, string Shell, string[] Groups, bool Locked);
public sealed record DeskListener(string Address, int Port, string Program, int Pid);
public sealed record DeskNetwork(string Interface, string Address, string Gateway, DeskListener[] Listening);
public sealed record DeskMachine(string Name, string System, string Kernel, long UpSeconds, string Load, double CpuPercent,
    long MemoryKib, long UsedKib, long AvailableKib, long SwapKib, DeskProcess[] Processes, DeskUnit[] Units, DeskDisk[] Disks,
    DeskUser[] Users, string[] Groups, DeskNetwork Network, string[] Journal,
    int FileStamp);

/// <summary>One file or folder. Open says whether this user may list a folder.</summary>
public sealed record DeskFile(string Path, bool Folder, bool Open, string Permissions, int Mode, string Owner, string Group, long Size, DateTime Modified, string? Link);
public sealed record DeskText(string Path, string? Text, string? Error);

public sealed partial class SimCommands
{
    /// <summary>How the whole machine stands, seen by an administrator.</summary>
    public DeskMachine Desk()
    {
        lock (machine.Gate)
        {
            var rocky = machine.IsRocky;
            var processes = Processes("root").Select(p => new DeskProcess(p.Pid, p.User, p.Name, p.CommandLine, p.Cpu, p.Kib, p.Unit)).ToList();
            var listening = machine.IsRhcsa && machine.Wire is not null ? BenchListening().ToList()
                : Sockets().Select(s => new DeskListener(s.Address, s.Port, s.Program.Split(':')[0], s.Pid)).ToList();
            // A Rocky machine of the open bench keeps its units as systemctl there does.
            var units = machine.IsRhcsa && machine.Wire is not null
                ? [.. machine.UnitNamesOnDisk().Where(u => u.EndsWith(".service", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Select(u => new DeskUnit(u, u,
                    machine.IsUnitFailed(u) ? "failed" : machine.IsUnitActive(u) ? "active" : "inactive", machine.IsUnitActive(u) ? "running" : "dead",
                    machine.IsUnitEnabled(u) ? "enabled" : "disabled"))]
                : rocky
                ? new[] { RockyUnit("firewalld", "firewalld - dynamic firewall daemon", SimMachine.FirewalldRunning), RockyUnit("httpd", "The Apache HTTP Server", SimMachine.HttpdRunning) }
                : AllUnits().Select(u => new DeskUnit(u.Name, u.Description, u.Active, u.Sub, u.Enabled)).ToArray();
            var users = Getent(["passwd"]).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(':'))
                .Select(w => new DeskUser(w[0], int.Parse(w[2], System.Globalization.CultureInfo.InvariantCulture), w[5], w[6],
                    [.. machine.GroupsOf(w[0])], machine.LockedUsers.GetValueOrDefault(w[0]))).ToArray();
            // On the open bench the card says what the rack gave it, whatever the system is.
            var network = machine.Wire?.Address is { } card ? new DeskNetwork("enp0s3", card.Address is null ? "" : $"{card.Address}/{card.Prefix}", card.Gateway ?? "", [.. listening])
                : rocky ? new DeskNetwork(SimMachine.Nic, SimMachine.Address + "/24", "192.168.56.1", [.. listening])
                : new DeskNetwork("enp0s3", OwnAddress + "/24", Gateway, [.. listening]);
            return new(machine.Name, rocky ? "Rocky Linux" : "Ubuntu Server", rocky ? "6.12.0-124.el10.x86_64" : Kernel,
                (long)UpFor.TotalSeconds, Load, Busy ? RunawayCpu : 0.3, Memory[0], Memory[1], Memory[5], Swap,
                [.. processes], units, [.. Filesystems().Select(f => new DeskDisk(f.Source, f.Target, f.Kib, f.UsedKib))],
                users, [.. AllGroups()], network, [.. machine.Journal.TakeLast(400)], FileStamp());
        }
    }

    // A Rocky machine of the bench, by the services that run on it, as its "ss" and the other machines find them.
    private IEnumerable<DeskListener> BenchListening()
    {
        foreach (var (unit, program) in new[] { ("sshd", "sshd"), ("httpd", "httpd") })
            if (machine.IsUnitActive(unit + ".service"))
                foreach (var port in machine.PortsOf(unit))
                    yield return new("0.0.0.0", port, program, MainProcessOf(unit + ".service")?.Pid ?? 0);
        foreach (var (unit, web) in machine.FolderServers())
            yield return new(web.Address, web.Port, "python3", machine.Procs().FirstOrDefault(p => p.Unit == unit)?.Pid ?? 0);
        if (machine.IsUnitActive("nfs-server.service")) yield return new("0.0.0.0", 2049, "nfsd", 0);
    }

    private DeskUnit RockyUnit(string name, string description, string running)
    {
        var active = machine.Files.ContainsKey(running);
        return new(name + ".service", description, active ? "active" : "inactive", active ? "running" : "dead",
            machine.Files.ContainsKey(SimMachine.UnitLink(name)) ? "enabled" : "disabled");
    }

    private int FileStamp() => machine.Files.Aggregate(0, (sum, f) =>
        unchecked(sum + HashCode.Combine(f.Key, f.Value.Content, f.Value.Mode, f.Value.Owner, f.Value.Group, f.Value.Modified)));

    /// <summary>Every file and folder this user could find by listing folders from the top.</summary>
    public DeskFile[] DeskFiles(string user)
    {
        lock (machine.Gate)
        {
            bool Lists(string path) => machine.Files.TryGetValue(path, out var dir) && machine.Allows(dir, user, 4) && machine.Allows(dir, user, 1);
            bool Seen(string path)
            {
                for (var at = Parent(path); ; at = Parent(at))
                {
                    if (!Lists(at)) return false;
                    if (at == "/") return true;
                }
            }
            return [.. machine.Files.Where(f => f.Key != "/" && Seen(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal).Select(f =>
            {
                var (path, file) = (f.Key, f.Value);
                var target = file.Link is null ? file : machine.Files.GetValueOrDefault(Resolve(path, followLast: true));
                return new DeskFile(path, target is { IsDirectory: true }, Lists(path), Symbolic(file), file.Mode, file.Owner, file.Group,
                    file.IsDirectory ? 4096 : System.Text.Encoding.UTF8.GetByteCount(file.Content), file.Modified, file.Link);
            })];
        }
    }

    /// <summary>A file's text, or why this user cannot read it.</summary>
    public DeskText DeskRead(string file, string user)
    {
        lock (machine.Gate)
        {
            var path = Full(file);
            var (text, error) = Read(path, user);
            return new(path, text, error);
        }
    }
}
