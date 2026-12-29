using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// NFS and autofs. While a share is mounted, the server's files appear under the mount point here; what was changed is
/// written back to the server when it is unmounted or the machine restarts.
/// </summary>
public sealed partial class SimMachine
{
    private const string NfsMounts = "/run/veyra/nfs/";
    private const string AutofsState = "/run/veyra/autofs.conf";
    private const string Exports = "/etc/exports";

    internal const string AutofsBinary = "/usr/sbin/automount";

    /// <summary>Puts the autofs package on the machine, with the files it comes with.</summary>
    internal void InstallAutofs()
    {
        if (Files.ContainsKey(AutofsBinary)) return;
        Put(AutofsBinary, "", mode: "755");
        Put("/etc/auto.master", "# The master map: a mount point, and the map that fills it.\n/misc\t/etc/auto.misc\n+dir:/etc/auto.master.d\n+auto.master\n");
        Put("/etc/auto.misc", "# Entries here are relative to /misc.\ncd\t-fstype=iso9660,ro,nosuid,nodev\t:/dev/cdrom\n");
        Put("/etc/auto.master.d/.keep", "");
        Files.Remove("/etc/auto.master.d/.keep");
        DefineUnit("autofs.service", "Automounts filesystems on demand");
    }

    internal IEnumerable<(string Target, string Source, string Type, string Options)> NetworkMounts() => Files.Keys
        .Where(p => p.StartsWith(NfsMounts, StringComparison.Ordinal)).Order(StringComparer.Ordinal)
        .Select(p => Files[p].Content.TrimEnd('\n').Split('\t')).Select(w => (w[0], w[1], w[2], w[3]));

    private static string MountRecord(string target) => NfsMounts + target.Replace('/', '%');

    // The export line that holds a path, when the server shares it.
    private (string Root, bool ReadOnly)? ExportOf(string path)
    {
        foreach (var line in (Files.GetValueOrDefault(Exports)?.Content ?? "").Split('\n'))
        {
            var words = line.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            var root = words[0].TrimEnd('/');
            if (path == root || path.StartsWith(root + "/", StringComparison.Ordinal)) return (root, !line.Contains("(rw", StringComparison.Ordinal));
        }
        return null;
    }

    /// <summary>Mounts server:/path on a folder. Null, or what mount.nfs would say.</summary>
    internal string? MountNfs(string source, string target, string options)
    {
        var colon = source.IndexOf(':');
        if (colon <= 0) return $"mount.nfs: remote share not in 'host:dir' format";
        var (host, path) = (source[..colon], source[(colon + 1)..].TrimEnd('/'));
        if (!Files.TryGetValue(target, out var folder) || !folder.IsDirectory) return $"mount.nfs: mount point {target} does not exist";
        if (NetworkMounts().Any(m => m.Target == target)) return $"mount.nfs: {target} is busy or already mounted";
        // A word mount does not know stops the whole line, as on a real server.
        if (options.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(o => !NfsOption(o)) is { } unknown)
            return $"mount.nfs: an incorrect mount option was specified: {unknown}";
        if (Lookup(host) is not { } found) return $"mount.nfs: Failed to resolve server {host}: Name or service not known";
        if (PeerAt(found.Address) is not { } server) return $"mount.nfs: No route to host for {source} on {target}";
        if (!server.IsUnitActive("nfs-server.service")) return $"mount.nfs: Connection refused for {source} on {target}";
        if (server.ExportOf(path) is not { } export || !server.Files.TryGetValue(path, out var remote) || !remote.IsDirectory)
            return $"mount.nfs: mounting {source} failed, reason given by server: No such file or directory";
        // The server's files are shown under the mount point. What was in the folder is hidden until the share goes.
        var hidden = Files.Keys.Where(p => p.StartsWith(target + "/", StringComparison.Ordinal)).ToList();
        foreach (var file in hidden)
        {
            Files[$"/var/lib/veyralab/hidden{file}"] = Files[file];
            Files.Remove(file);
        }
        foreach (var file in server.Files.Keys.Where(p => p.StartsWith(path + "/", StringComparison.Ordinal)).ToList())
            Files[target + file[path.Length..]] = Clone(server.Files[file]);
        Put($"/var/lib/veyralab/was{target.Replace('/', '%')}", $"{Convert.ToString(folder.Mode, 8)} {folder.Owner} {folder.Group} {folder.Label}\n");
        (folder.Mode, folder.Owner, folder.Group) = (remote.Mode, remote.Owner, remote.Group);
        // A share brings no labels along. Everything in it has one type: nfs_t, or the one the context option names.
        folder.Label = options.Split(',').FirstOrDefault(o => o.StartsWith("context=", StringComparison.Ordinal))?.Trim('"').Split(':').ElementAtOrDefault(2) ?? "nfs_t";
        var readOnly = export.ReadOnly || options.Split(',').Contains("ro");
        Put(MountRecord(target), $"{target}\t{source}\tnfs4\t{(readOnly ? "ro" : "rw")},relatime,vers=4.2,hard,proto=tcp,sec=sys\n");
        return null;
    }

    private static SimFile Clone(SimFile file) => new()
    { Content = file.Content, Owner = file.Owner, Group = file.Group, Mode = file.Mode, IsDirectory = file.IsDirectory, Link = file.Link, Modified = file.Modified };

    internal bool UnmountNfs(string target)
    {
        if (NetworkMounts().FirstOrDefault(m => m.Target == target) is not { Target: not null } mount) return false;
        var path = mount.Source[(mount.Source.IndexOf(':') + 1)..].TrimEnd('/');
        var mine = Files.Keys.Where(p => p.StartsWith(target + "/", StringComparison.Ordinal)).ToList();
        var host = mount.Source.Split(':')[0];
        var server = Lookup(host) is { } found ? Peers.Values.FirstOrDefault(p => p.OwnAddresses().Contains(found.Address)) : null;
        if (server is not null && mount.Options.StartsWith("rw", StringComparison.Ordinal))
        {
            foreach (var file in server.Files.Keys.Where(p => p.StartsWith(path + "/", StringComparison.Ordinal)).ToList()) server.Files.Remove(file);
            foreach (var file in mine) server.Files[path + file[target.Length..]] = Clone(Files[file]);
        }
        foreach (var file in mine) Files.Remove(file);
        var under = $"/var/lib/veyralab/hidden{target}/";
        foreach (var file in Files.Keys.Where(p => p.StartsWith(under, StringComparison.Ordinal)).ToList())
        {
            Files[file["/var/lib/veyralab/hidden".Length..]] = Files[file];
            Files.Remove(file);
        }
        var was = $"/var/lib/veyralab/was{target.Replace('/', '%')}";
        if (Files.TryGetValue(was, out var note) && Files.TryGetValue(target, out var folder) && note.Content.Split() is [var mode, var owner, var group, ..])
        {
            (folder.Mode, folder.Owner, folder.Group) = (Octal(mode), owner, group);
            folder.Label = note.Content.Split().ElementAtOrDefault(3) is { Length: > 0 } label ? label : null;
        }
        Files.Remove(was);
        Files.Remove(MountRecord(target));
        return true;
    }

    /// <summary>Takes every share off, before a restart.</summary>
    internal void UnmountAllNetwork()
    {
        foreach (var mount in NetworkMounts().Reverse().ToList()) UnmountNfs(mount.Target);
    }

    /// <summary>The NFS lines of /etc/fstab, as (source, folder, options).</summary>
    internal IEnumerable<(string Source, string Target, string Options)> NfsFstab() => (Files.GetValueOrDefault("/etc/fstab")?.Content ?? "").Split('\n')
        .Select(l => l.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Where(w => w.Length >= 3 && w[2] is "nfs" or "nfs4").Select(w => (w[0], w[1].TrimEnd('/'), w.Length > 3 ? w[3] : "defaults"));

    private static bool NfsOption(string option) => option.Split('=')[0] is "defaults" or "ro" or "rw" or "noexec" or "exec" or "nosuid" or "suid"
        or "nodev" or "dev" or "noatime" or "atime" or "relatime" or "nodiratime" or "sync" or "async" or "nofail" or "noauto" or "auto" or "_netdev"
        or "user" or "users" or "nouser" or "vers" or "nfsvers" or "minorversion" or "sec" or "soft" or "softerr" or "hard" or "rsize" or "wsize"
        or "timeo" or "retrans" or "retry" or "proto" or "tcp" or "port" or "intr" or "nointr" or "ac" or "noac" or "acregmin" or "acregmax"
        or "lookupcache" or "nosharecache" or "fsc" or "bg" or "fg" or "lock" or "nolock" or "context"
        || option.StartsWith("x-", StringComparison.Ordinal);

    // The NFS shares that systemd mount units name. A unit is called after the folder it mounts.
    private IEnumerable<(string Unit, string Source, string Target, string Options)> NfsUnits()
    {
        foreach (var unit in UnitNamesOnDisk().Where(u => u.EndsWith(".mount", StringComparison.Ordinal)))
        {
            var lines = (Files.GetValueOrDefault(UnitFileOf(unit) ?? "")?.Content ?? "").Split('\n').Select(l => l.Trim().Split('=', 2))
                .Where(w => w.Length == 2).GroupBy(w => w[0].Trim()).ToDictionary(g => g.Key, g => g.Last()[1].Trim());
            var target = lines.GetValueOrDefault("Where", "").TrimEnd('/');
            if (lines.GetValueOrDefault("Type") is "nfs" or "nfs4" && unit == target.TrimStart('/').Replace('/', '-') + ".mount")
                yield return (unit, lines.GetValueOrDefault("What", ""), target, lines.GetValueOrDefault("Options", "defaults"));
        }
    }

    // What a start does with shares: the ones in /etc/fstab, once the network is up.
    private void BootRemoteMounts()
    {
        foreach (var (source, target, options) in NfsFstab().ToList())
            if (!options.Split(',').Contains("noauto") && NetworkMounts().All(m => m.Target != target) && MountNfs(source, target, options) is { } why)
                Log("mount", why);
        foreach (var (unit, source, target, options) in NfsUnits().Where(u => IsUnitEnabled(u.Unit)).ToList())
        {
            // systemd makes the folder a mount unit names.
            if (!Files.ContainsKey(target)) Files[target] = new SimFile { IsDirectory = true, Owner = "root", Group = "root", Mode = Octal("755"), Modified = Now };
            if (NetworkMounts().All(m => m.Target != target) && MountNfs(source, target, options) is { } why) Log("mount", why);
        }
        // autofs started before the network; its mount points are made now.
        if (IsUnitActive("autofs.service")) StartAutofs();
    }

    // ---- autofs --------------------------------------------------------------------------------

    private IEnumerable<string[]> MapLines(string path) => (Files.GetValueOrDefault(path)?.Content ?? "").Split('\n')
        .Select(l => l.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Length > 0);

    /// <summary>The mount points autofs watches, as (folder, map file), read from the master map when it started.</summary>
    internal IEnumerable<(string Folder, string Map)> AutofsPoints() => (Files.GetValueOrDefault(AutofsState)?.Content ?? "")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).Select(w => (w[0], w[1]));

    internal string? StartAutofs()
    {
        var master = MapLines("/etc/auto.master").ToList();
        if (master.Any(w => w[0] == "+dir:/etc/auto.master.d"))
            foreach (var path in Files.Keys.Where(p => p.StartsWith("/etc/auto.master.d/", StringComparison.Ordinal) && p.EndsWith(".autofs", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
                master.AddRange(MapLines(path));
        var state = new StringBuilder();
        foreach (var words in master.Where(w => w[0].StartsWith('/') && w.Length > 1))
        {
            var map = words[1].StartsWith("file:", StringComparison.Ordinal) ? words[1][5..] : words[1];
            if (!map.StartsWith('/')) map = "/etc/" + map;
            if (!Files.ContainsKey(map))
            {
                Log("automount", $"syntax or lookup error in map {map} for {words[0]}");
                continue;
            }
            var folder = words[0].Length > 2 ? words[0].TrimEnd('/') : words[0];
            state.Append($"{folder}\t{map}\n");
            // autofs makes the folders it watches.
            foreach (var made in folder == "/-" ? MapLines(map).Where(w => w[0].StartsWith('/')).Select(w => w[0].TrimEnd('/')) : [folder])
                if (!Files.ContainsKey(made))
                {
                    Put(made + "/.keep", "");
                    Files.Remove(made + "/.keep");
                }
        }
        Put(AutofsState, state.ToString());
        return null;
    }

    private void StopAutofs()
    {
        foreach (var (folder, map) in AutofsPoints().ToList())
            foreach (var mount in NetworkMounts().ToList())
                if (folder == "/-" ? MapLines(map).Any(w => w[0].TrimEnd('/') == mount.Target) : mount.Target.StartsWith(folder + "/", StringComparison.Ordinal))
                {
                    UnmountNfs(mount.Target);
                    if (folder != "/-") Files.Remove(mount.Target);
                }
        Files.Remove(AutofsState);
    }

    /// <summary>Mounts what autofs would when a path is used.</summary>
    internal void Automount(string path)
    {
        if (!IsUnitActive("autofs.service")) return;
        foreach (var (folder, map) in AutofsPoints().ToList())
        {
            foreach (var words in MapLines(map).Where(w => w.Length > 1))
            {
                string target;
                string key;
                if (folder == "/-")
                {
                    target = words[0].TrimEnd('/');
                    if (path != target && !path.StartsWith(target + "/", StringComparison.Ordinal)) continue;
                    key = target;
                }
                else
                {
                    if (!path.StartsWith(folder + "/", StringComparison.Ordinal)) break;
                    key = path[(folder.Length + 1)..].Split('/')[0];
                    if (words[0] != "*" && words[0] != key) continue;
                    target = $"{folder}/{key}";
                }
                if (NetworkMounts().Any(m => m.Target == target)) return;
                // "-fstype=nfs4" is for automount itself and not handed to mount.
                var options = words[1].StartsWith('-') ? string.Join(',', words[1][1..].Split(',').Where(o => !o.StartsWith("fstype=", StringComparison.Ordinal))) : "";
                var source = words[^1].Replace("&", key, StringComparison.Ordinal);
                var made = !Files.ContainsKey(target);
                if (made) Files[target] = new SimFile { IsDirectory = true, Mode = Octal("755"), Modified = Now };
                if (MountNfs(source, target, options) is { } why)
                {
                    Log("automount", why);
                    if (made) Files.Remove(target);
                }
                return;
            }
        }
    }

    private bool ApplyShareTask(StepSpec step)
    {
        var args = step.Args;
        var peer = Peers.GetValueOrDefault(PeerName);
        switch (step.Op)
        {
            case "rhcsa_network_export":
                var path = args["path"];
                peer!.DefineUnit("nfs-server.service", "NFS server and services", enabled: true);
                peer.Put($"{path}/{args.GetValueOrDefault("file", "readme")}", args.GetValueOrDefault("text", "shared-files") + "\n");
                peer.Files[path].Mode = Octal(args.GetValueOrDefault("mode", "777"));
                if (!peer.Files.ContainsKey(Exports)) peer.Put(Exports, "");
                if (peer.ExportOf(path) is null) peer.Files[Exports].Content += $"{path} 172.25.250.0/24({args.GetValueOrDefault("access", "rw")},sync)\n";
                peer.StartUnit("nfs-server.service");
                return true;
            case "rhcsa_network_remote_home":
                // A user whose home folder is on serverb, to be mounted here by autofs under the same name.
                var user = args["user"];
                var there = $"{args["base"]}/{user}";
                peer!.AddNetworkUser(user, there);
                peer.Put($"{there}/welcome.txt", $"home of {user}\n", user, user);
                AddNetworkUser(user, $"/rhome/{user}");
                foreach (var file in Files.Keys.Where(p => p == $"/rhome/{user}" || p.StartsWith($"/rhome/{user}/", StringComparison.Ordinal)).ToList()) Files.Remove(file);
                return true;
            case "rhcsa_network_autofs_installed":
                InstallAutofs();
                return true;
            default:
                return false;
        }
    }

    private bool? ShareHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        if (type is not ("rhcsa_network_mounted" or "rhcsa_network_automounted")) return null;
        var target = args["target"];
        bool From(string source) => SameShare(source, args["source"]);
        if (type == "rhcsa_network_mounted")
            return NetworkMounts().Any(m => m.Target == target && From(m.Source))
                && (NfsFstab().Any(f => f.Target == target && From(f.Source)) || NfsUnits().Any(u => u.Target == target && From(u.Source) && IsUnitEnabled(u.Unit)));
        // After a restart nothing is mounted until it is used.
        if (!IsUnitEnabled("autofs.service") || NfsFstab().Any(f => f.Target == target) || NetworkMounts().Any(m => m.Target == target)) return false;
        Automount(target + "/.");
        return NetworkMounts().Any(m => m.Target == target && From(m.Source));
    }

    // "serverb:/share" and "serverb.lab.example:/share/" are the same share.
    private bool SameShare(string one, string other)
    {
        var (a, b) = (one.Split(':', 2), other.Split(':', 2));
        return a.Length == 2 && b.Length == 2 && a[1].TrimEnd('/') == b[1].TrimEnd('/') && Lookup(a[0])?.Address == Lookup(b[0])?.Address;
    }
}

public sealed partial class SimCommands
{
    // Any command that names a path inside an autofs folder makes it appear, as the kernel would.
    private void TriggerAutomounts(List<string> args)
    {
        if (!machine.AutofsPoints().Any()) return;
        foreach (var arg in args.Where(a => !a.StartsWith('-')))
        {
            var path = Full(arg);
            machine.Automount(path == "/" ? path : path + "/.");
        }
    }

    // mount, umount, findmnt, df and showmount where a share is concerned. Null leaves the rest to local disks.
    private Result? ShareCommand(string command, List<string> args, string user)
    {
        var words = args.Where((a, i) => !a.StartsWith('-') && (i == 0 || args[i - 1] is not ("-t" or "-o" or "-O" or "--types" or "--options"))).ToList();
        var type = Value("-t") ?? Value("--types");
        if (command == "showmount")
        {
            var host = words.FirstOrDefault() ?? "localhost";
            if (machine.Lookup(host) is not { } found || machine.PeerAt(found.Address) is not { } server || !server.IsUnitActive("nfs-server.service"))
                return Fail("clnt_create: RPC: Unable to receive");
            // Listing needs more ports than NFS 4 itself, so a server whose firewall only allows nfs does not answer.
            if (!server.FirewallLets(machine.SourceTo(found.Address)!, 20048)) return Fail("clnt_create: RPC: Unable to receive");
            return new Result($"Export list for {host}:\n" + string.Concat((server.Files.GetValueOrDefault("/etc/exports")?.Content ?? "")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => $"{l.Split(' ')[0]} {l.Split(' ')[^1].Split('(')[0]}\n")));
        }
        if (command == "umount")
        {
            if (words is not [var what]) return null;
            var target = machine.NetworkMounts().FirstOrDefault(m => m.Source == what).Target ?? Full(what).TrimEnd('/');
            if (!machine.NetworkMounts().Any(m => m.Target == target)) return null;
            if (user != "root") return Fail($"umount: {target}: must be superuser to unmount.", 32);
            if (Cwd == target || Cwd.StartsWith(target + "/", StringComparison.Ordinal)) return Fail($"umount.nfs4: {target}: device is busy", 32);
            machine.UnmountNfs(target);
            return new Result("");
        }
        if (command == "mount")
        {
            var options = Value("-o") ?? "";
            string source, target;
            if (words is [var from, var to] && (type is "nfs" or "nfs4" || type is null && from.Contains(':'))) (source, target) = (from, Full(to).TrimEnd('/'));
            else if (words is [var only] && machine.NfsFstab().FirstOrDefault(f => f.Target == Full(only).TrimEnd('/') || f.Source == only) is { Target: not null } line)
                (source, target, options) = (line.Source, line.Target, line.Options);
            else if (args is ["-a"] or ["-av"] or ["-va"])
            {
                var errors = new StringBuilder();
                foreach (var f in machine.NfsFstab().ToList())
                    if (!f.Options.Split(',').Contains("noauto") && machine.NetworkMounts().All(m => m.Target != f.Target)
                        && user == "root" && machine.MountNfs(f.Source, f.Target, f.Options) is { } failed) errors.Append(failed + "\n");
                return errors.Length > 0 ? new Result("", 32, errors.ToString()) : null;
            }
            else if (words.Count == 0 && type is "nfs" or "nfs4")
                return new Result(string.Concat(machine.NetworkMounts().Select(m => $"{m.Source} on {m.Target} type {m.Type} ({m.Options})\n")));
            else return null;
            if (user != "root") return Fail($"mount: {target}: must be superuser to use mount.", 32);
            return machine.MountNfs(source, target, options) is { } why ? Fail(why, 32) : new Result("");
        }
        // findmnt and df about one share, or about all shares.
        var about = words.Count == 1 ? Full(words[0]).TrimEnd('/') : null;
        var shown = machine.NetworkMounts().Where(m => about is not null ? m.Target == about : type is "nfs" or "nfs4").ToList();
        if (shown.Count == 0) return null;
        return command == "findmnt"
            ? new Result("TARGET SOURCE FSTYPE OPTIONS\n" + string.Concat(shown.Select(m => $"{m.Target} {m.Source} {m.Type} {m.Options}\n")))
            : new Result("Filesystem                 Size  Used Avail Use% Mounted on\n" + string.Concat(shown.Select(m => $"{m.Source,-27}10G  1.2G  8.8G  12% {m.Target}\n")));

        string? Value(string option) => args.IndexOf(option) is var at and >= 0 && at + 1 < args.Count ? args[at + 1] : null;
    }
}
