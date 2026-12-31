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
        Give("autofs");
        DefineUnit("autofs.service", "Automounts filesystems on demand");
    }

    internal IEnumerable<(string Target, string Source, string Type, string Options)> NetworkMounts() => Files.Keys
        .Where(p => p.StartsWith(NfsMounts, StringComparison.Ordinal)).Order(StringComparer.Ordinal)
        .Select(p => Files[p].Content.TrimEnd('\n').Split('\t')).Select(w => (w[0], w[1], w[2], w[3]));

    // The options that count on the share a path lies on, with "ro" too where only the server forbids writing. Null for a path on this machine's own disks.
    /// <summary>Whether a path is on a share. What root makes there belongs to nobody: servers squash root unless told not to.</summary>
    internal bool OnShare(string path) => ShareAt(path) is not null;

    private string? ShareAt(string path)
    {
        if (Peers.Count == 0) return null;
        for (var end = path.Length; end > 0; end = path.LastIndexOf('/', end - 1))
            if (Files.TryGetValue(MountRecord(path[..end]), out var record))
                return record.Content.TrimEnd('\n').Split('\t') is var words && words.ElementAtOrDefault(4) == "ro" ? "ro," + words[3] : words[3];
        return null;
    }

    private static string MountRecord(string target) => NfsMounts + target.Replace('/', '%');

    private IEnumerable<string> ExportRoots() => (Files.GetValueOrDefault(Exports)?.Content ?? "").Split('\n')
        .Select(line => line.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(words => words.Length > 0).Select(words => words[0].TrimEnd('/'));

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
        // A folder above the shares can be mounted too, as NFS 4 allows. It shows the way to the shares and nothing else.
        var above = server.ExportRoots().Where(root => root.StartsWith(path + "/", StringComparison.Ordinal)).ToList();
        var shared = server.ExportOf(path);
        var remote = server.Files.GetValueOrDefault(path) ?? (above.Count > 0 ? new SimFile { IsDirectory = true, Mode = Octal("755") } : null);
        if (shared is null && above.Count == 0 || remote is not { IsDirectory: true })
            return $"mount.nfs: mounting {source} failed, reason given by server: No such file or directory";
        // The server's files are shown under the mount point. What was in the folder is hidden until the share goes.
        var hidden = Files.Keys.Where(p => p.StartsWith(target + "/", StringComparison.Ordinal)).ToList();
        foreach (var file in hidden)
        {
            Files[$"/var/lib/veyralab/hidden{file}"] = Files[file];
            Files.Remove(file);
        }
        foreach (var file in server.Files.Keys.Where(p => p.StartsWith(path + "/", StringComparison.Ordinal)
                && (shared is not null || above.Any(root => $"{p}/".StartsWith(root + "/", StringComparison.Ordinal) || root.StartsWith(p + "/", StringComparison.Ordinal)))).ToList())
            Files[target + file[path.Length..]] = Clone(server.Files[file]);
        Put($"/var/lib/veyralab/was{target.Replace('/', '%')}", $"{Convert.ToString(folder.Mode, 8)} {folder.Owner} {folder.Group} {folder.Label}\n");
        (folder.Mode, folder.Owner, folder.Group) = (remote.Mode, remote.Owner, remote.Group);
        var asked = options.Split(',');
        // A share brings no labels along. Everything in it has one type: nfs_t, or the one the context option names.
        folder.Label = asked.FirstOrDefault(o => o.StartsWith("context=", StringComparison.Ordinal))?.Trim('"').Split(':').ElementAtOrDefault(2) ?? "nfs_t";
        // The client says "rw" even where the server lets nobody write.
        var limits = string.Concat(new[] { "nosuid", "nodev", "noexec" }.Where(asked.Contains).Select(o => "," + o));
        Put(MountRecord(target), $"{target}\t{source}\tnfs4\t{(asked.Contains("ro") ? "ro" : "rw")}{limits},relatime,vers=4.2,rsize=524288,wsize=524288,namlen=255,"
            + $"{(asked.Contains("soft") ? "soft" : "hard")},fatal_neterrors=none,proto=tcp,timeo=600,retrans=2,sec=sys,clientaddr={SourceTo(found.Address)},local_lock=none,addr={found.Address}"
            + $"\t{(shared is { ReadOnly: false } ? "rw" : "ro")}\n");
        NoteMountUnit(target, true);
        return null;
    }

    private static SimFile Clone(SimFile file) => new()
    {
        Content = file.Content, Owner = file.Owner, Group = file.Group, Mode = file.Mode, IsDirectory = file.IsDirectory, Link = file.Link,
        Modified = file.Modified, Label = file.Label, Size = file.Size, Attributes = file.Attributes
    };

    internal bool UnmountNfs(string target)
    {
        if (NetworkMounts().FirstOrDefault(m => m.Target == target) is not { Target: not null } mount) return false;
        var path = mount.Source[(mount.Source.IndexOf(':') + 1)..].TrimEnd('/');
        var mine = Files.Keys.Where(p => p.StartsWith(target + "/", StringComparison.Ordinal)).ToList();
        var host = mount.Source.Split(':')[0];
        var server = Lookup(host) is { } found ? Peers.Values.FirstOrDefault(p => p.OwnAddresses().Contains(found.Address)) : null;
        if (server is not null && ShareAt(target)?.Split(',').Contains("ro") == false)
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
        NoteMountUnit(target, false);
        return true;
    }

    /// <summary>Takes every share off, before a restart.</summary>
    internal void UnmountAllNetwork()
    {
        foreach (var mount in NetworkMounts().Reverse().ToList()) UnmountNfs(mount.Target);
    }

    /// <summary>The NFS lines of /etc/fstab, as (source, folder, options).</summary>
    internal IEnumerable<(string Source, string Target, string Options)> NfsFstab() =>
        FstabEntries().Where(e => e.IsShare).Select(e => (e.Spec, e.Folder.TrimEnd('/'), e.Options));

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
            var share = lines.GetValueOrDefault("Type") is "nfs" or "nfs4" || lines.GetValueOrDefault("Type") is null && lines.GetValueOrDefault("What", "").Contains(":/", StringComparison.Ordinal);
            if (share && unit == MountUnitName(target))
                yield return (unit, lines.GetValueOrDefault("What", ""), target, lines.GetValueOrDefault("Options", "defaults"));
        }
    }

    // Mounts the share of a mount unit. Null, also for any other unit, or what systemctl says when it fails.
    private string? StartShare(string unit)
    {
        if (NfsUnits().FirstOrDefault(u => u.Unit == unit) is not { Unit: not null } share || NetworkMounts().Any(m => m.Target == share.Target)) return null;
        Folder(share.Target);
        if (MountNfs(share.Source, share.Target, share.Options) is not { } why) return null;
        Log("mount", why);
        return "Job failed. See \"journalctl -xe\" for details.";
    }

    private const string FstabAutomounts = "/run/veyra/automounts";

    private static bool WaitsToBeUsed(string options) => options.Split(',').Contains("x-systemd.automount");

    /// <summary>The unit systemd makes for a folder in /etc/fstab, or the target that starts all of them.</summary>
    internal bool IsFstabUnit(string unit) => unit == "remote-fs.target" || NfsFstab().Any(f => unit == $"{f.Target.Trim('/').Replace('/', '-')}.automount" && WaitsToBeUsed(f.Options));

    /// <summary>Starts watching the folders whose line in /etc/fstab says x-systemd.automount: all of them, or the one of a unit.</summary>
    internal void WatchFstabFolders(string? unit = null)
    {
        foreach (var (_, target, options) in NfsFstab().ToList())
        {
            if (!WaitsToBeUsed(options) || unit?.EndsWith(".automount", StringComparison.Ordinal) == true && unit != $"{target.Trim('/').Replace('/', '-')}.automount") continue;
            if (!Files.ContainsKey(target)) Files[target] = new SimFile { IsDirectory = true, Owner = "root", Group = "root", Mode = Octal("755"), Modified = Now };
            Put(FstabAutomounts, string.Concat(TextLines(FstabAutomounts).Append(target).Distinct().Select(t => t + "\n")));
        }
    }

    // What a start does with shares, once the network is up: the ones in /etc/fstab and in mount units.
    private void BootRemoteMounts()
    {
        WatchFstabFolders();
        foreach (var (source, target, options) in NfsFstab().Where(f => !f.Options.Split(',').Contains("noauto") && !WaitsToBeUsed(f.Options)).ToList())
        {
            // systemd makes the folder a line or a mount unit names, as it does for a disk.
            Folder(target);
            if (NetworkMounts().All(m => m.Target != target) && MountNfs(source, target, options) is { } why) Log("mount", why);
        }
        foreach (var unit in NfsUnits().Select(u => u.Unit).Where(IsUnitEnabled).ToList()) StartUnit(unit);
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
        foreach (var (source, target, options) in NfsFstab().Where(f => WaitsToBeUsed(f.Options)).ToList())
            if ((path == target || path.StartsWith(target + "/", StringComparison.Ordinal)) && TextLines(FstabAutomounts).Contains(target) && NetworkMounts().All(m => m.Target != target)
                && MountNfs(source, target, options) is { } no) Log("mount", no);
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
                Give("nfs-utils");
                peer!.Give("nfs-utils");
                peer.DefineUnit("nfs-server.service", "NFS server and services", enabled: true);
                peer.Put($"{path}/{args.GetValueOrDefault("file", "readme")}", args.GetValueOrDefault("text", "shared-files") + "\n");
                peer.Files[path].Mode = Octal(args.GetValueOrDefault("mode", "777"));
                if (!peer.Files.ContainsKey(Exports)) peer.Put(Exports, "");
                if (peer.ExportOf(path) is null) peer.Files[Exports].Content += $"{path} 172.25.250.0/24({args.GetValueOrDefault("access", "rw")},sync)\n";
                peer.StartUnit("nfs-server.service");
                // Listing the shares from another machine needs two more services let in.
                if (args.ContainsKey("listed"))
                    foreach (var service in new[] { "mountd", "rpc-bind" })
                        peer.ApplyFirewallTask(new StepSpec { Op = "rhcsa_network_zone", Args = new Dictionary<string, string> { ["zone"] = "public", ["service"] = service } });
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
                Give("nfs-utils");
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
        if (type == "rhcsa_network_mounted") Automount(target + "/.");
        if (type == "rhcsa_network_mounted")
            return NetworkMounts().Any(m => m.Target == target && From(m.Source))
                && (NfsFstab().Any(f => f.Target == target && From(f.Source)) || args.GetValueOrDefault("by") == "any" && IsUnitEnabled("autofs.service")
                    || args.GetValueOrDefault("by") != "fstab" && NfsUnits().Any(u => u.Target == target && From(u.Source) && IsUnitEnabled(u.Unit)));
        // After a restart nothing is mounted until it is used.
        if (!IsUnitEnabled("autofs.service") || NfsFstab().Any(f => f.Target == target) || NetworkMounts().Any(m => m.Target == target)) return false;
        Automount(target + "/.");
        return NetworkMounts().Any(m => m.Target == target && From(m.Source) && (args.GetValueOrDefault("writable") != "yes" || ShareAt(target)?.Split(',').Contains("ro") == false));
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
        foreach (var arg in args.Where(a => !a.StartsWith('-')))
        {
            var path = Full(arg);
            machine.Automount(path == "/" ? path : path + "/.");
        }
    }

    // The folders another server shares.
    private Result ShowExports(List<string> args)
    {
        var host = args.FirstOrDefault(a => !a.StartsWith('-')) ?? "localhost";
        if (machine.Lookup(host) is not { } found || machine.PeerAt(found.Address) is not { } server || !server.IsUnitActive("nfs-server.service"))
            return Fail("clnt_create: RPC: Unable to receive");
        // Listing needs more ports than NFS 4 itself, so a server whose firewall only allows nfs does not answer.
        if (!server.FirewallLets(machine.SourceTo(found.Address)!, 20048)) return Fail("clnt_create: RPC: Unable to receive");
        return new Result($"Export list for {host}:\n" + string.Concat((server.Files.GetValueOrDefault("/etc/exports")?.Content ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => $"{l.Split(' ')[0]} {l.Split(' ')[^1].Split('(')[0]}\n")));
    }
}
