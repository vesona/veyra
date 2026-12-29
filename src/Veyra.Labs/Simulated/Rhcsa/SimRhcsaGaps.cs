using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Checking /etc/fstab, dd and fallocate, lsattr and chattr, and sealert. The words are Rocky Linux 10.3's own, from a
/// real run.
/// </summary>
public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaGapNames = ["chattr", "dd", "fallocate", "lsattr", "sealert"];

    private Result? RhcsaGaps(string command, List<string> args, string user) => command switch
    {
        "dd" => CopyBlocks(args, user),
        "fallocate" => Allocate(args, user),
        "lsattr" => ListAttributes(args),
        "chattr" => ChangeAttributes(args, user),
        "sealert" => SeAlert(args, user),
        _ => null,
    };

    // ---- /etc/fstab --------------------------------------------------------------------------

    private static readonly string[] KnownFilesystems =
        ["auto", "autofs", "cifs", "ext2", "ext3", "ext4", "iso9660", "nfs", "nfs4", "none", "proc", "swap", "sysfs", "tmpfs", "vfat", "xfs"];

    /// <summary>The lines mount cannot read at all: fewer than three fields.</summary>
    private static IEnumerable<int> UnreadableLines(string table) => table.Split('\n')
        .Select((line, i) => (Fields: line.Split('#')[0].Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Length, Number: i + 1))
        .Where(l => l.Fields is 1 or 2).Select(l => l.Number);

    private Result VerifyTable(DiskSet disks, string path)
    {
        if (!machine.Files.TryGetValue(path, out var table)) return Fail($"findmnt: {path}: No such file or directory");
        var unreadable = UnreadableLines(table.Content).ToList();
        var said = new StringBuilder();
        int errors = 0, warnings = 0;
        foreach (var e in SimMachine.ReadFstab(table.Content).Where(e => !SimMachine.SystemEntry(e)))
        {
            var faults = new List<string>();
            var swap = e.Type == "swap";
            var file = !e.Spec.StartsWith("/dev/", StringComparison.Ordinal) && !e.Spec.Contains('=') && machine.Files.ContainsKey(e.Spec);
            var far = e.Type is "nfs" or "nfs4" or "cifs" or "tmpfs" or "autofs" or "proc" or "sysfs";
            var device = disks.Resolve(e.Spec);
            if (!swap && machine.Files.GetValueOrDefault(e.Folder) is not { IsDirectory: true }) faults.Add("[E] unreachable on boot required target: No such file or directory");
            if (file) faults.Add($"[W] non-bind mount source {e.Spec} is a directory or regular file");
            else if (!far && device.Length == 0) faults.Add($"[E] unreachable on boot required source: {e.Spec}");
            if (!KnownFilesystems.Contains(e.Type)) faults.Add($"[W] {e.Type} seems unsupported by the current kernel");
            if (!far && !file && device.Length > 0)
            {
                var found = disks.Signatures.GetValueOrDefault(device)?.Type;
                if (found is null || !KnownFilesystems.Contains(e.Type)) faults.Add("[W] cannot detect on-disk filesystem type (reason unknown)");
                else if (e.Type != "auto" && e.Type != found) faults.Add($"[W] {e.Type} does not match with on-disk {found}");
            }
            if (faults.Count == 0) continue;
            errors += faults.Count(f => f[1] == 'E');
            warnings += faults.Count(f => f[1] == 'W');
            said.Append(swap ? "none" : e.Folder).Append('\n');
            foreach (var fault in faults) said.Append("   ").Append(fault).Append('\n');
        }
        if (machine.FstabChangedSinceRead())
        {
            warnings++;
            said.Append("   [W] your fstab has been modified, but systemd still uses the old version;\n       use 'systemctl daemon-reload' to reload\n");
        }
        if (errors + warnings + unreadable.Count == 0) return new Result("Success, no errors or warnings detected\n");
        static string Counted(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
        said.Append($"\n{Counted(unreadable.Count, "parse error")}, {Counted(errors, "error")}, {Counted(warnings, "warning")}\n");
        var refused = string.Concat(unreadable.Select(n => $"findmnt: {path}: parse error at line {n} -- ignored\n"));
        // The lines it could not read are named before the report.
        return new Result(refused + said, errors + unreadable.Count > 0 ? 1 : 0);
    }

    // The file that -T, -F or --tab-file names, or /etc/fstab. It is taken out of the arguments.
    private string TableNamed(List<string> args, string[] options)
    {
        var path = "/etc/fstab";
        for (var i = 0; i < args.Count; i++)
        {
            if (options.Contains(args[i]) && i + 1 < args.Count) { path = Full(args[i + 1]); args.RemoveRange(i--, 2); }
            else if (args[i].StartsWith("--", StringComparison.Ordinal) && args[i].IndexOf('=') is var at and > 0 && options.Contains(args[i][..at]))
            {
                path = Full(args[i][(at + 1)..]);
                args.RemoveAt(i--);
            }
        }
        return path;
    }

    // ---- dd and fallocate --------------------------------------------------------------------

    // The largest file the root filesystem has room for.
    private const long RoomForFiles = 16L * 1024 * DiskSet.MiB;

    private static long? ByteCount(string text)
    {
        var digits = text.TakeWhile(char.IsAsciiDigit).Count();
        if (digits == 0 || !long.TryParse(text[..digits], out var number)) return null;
        long unit = text[digits..] switch
        {
            "" or "c" => 1, "kB" or "KB" => 1000, "K" or "k" or "KiB" => 1024, "MB" => 1_000_000, "M" or "MiB" => DiskSet.MiB,
            "GB" => 1_000_000_000, "G" or "GiB" => 1024 * DiskSet.MiB, _ => 0,
        };
        return unit == 0 || number > long.MaxValue / unit ? null : number * unit;
    }

    // 268 MB, 2.1 MB, 10 KiB: one decimal below ten, none above.
    private static string Rounded(double bytes, int step, string[] units)
    {
        var at = -1;
        while (bytes >= step && at < units.Length - 1) { bytes /= step; at++; }
        return bytes.ToString(bytes < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " " + units[Math.Max(at, 0)];
    }

    private Result CopyBlocks(List<string> args, string user)
    {
        string? from = null, to = null, count = null;
        var block = "512";
        var status = "";
        foreach (var arg in args)
        {
            var (name, value) = arg.IndexOf('=') is var at and > 0 ? (arg[..at], arg[(at + 1)..]) : (arg, "");
            switch (name)
            {
                case "if": from = value; break;
                case "of": to = value; break;
                case "bs": block = value; break;
                case "count": count = value; break;
                case "status": status = value; break;
                case "oflag" or "iflag" or "conv": break;
                default: return Fail($"dd: unrecognized operand '{arg}'\nTry 'dd --help' for more information.");
            }
        }
        if (ByteCount(block) is not > 0 and var _ || ByteCount(block) is not { } size) return Fail($"dd: invalid number: '{block}'");
        long? blocks = null;
        if (count is not null)
        {
            if (!long.TryParse(count, out var n) || n < 0) return Fail($"dd: invalid number: '{count}'");
            blocks = n;
        }

        var content = "";
        long? available = null;
        if (from is not (null or "/dev/zero" or "/dev/urandom" or "/dev/random"))
        {
            var source = Full(from);
            if (!machine.Files.TryGetValue(source, out var read)) return Fail($"dd: failed to open '{from}': No such file or directory");
            if (read.IsDirectory) return Fail($"dd: error reading '{from}': Is a directory\n0+0 records in\n0+0 records out");
            if (user != "root" && !machine.Allows(read, user, 4)) return Fail($"dd: failed to open '{from}': Permission denied");
            content = read.Content;
            available = read.Size > 0 ? read.Size : Encoding.UTF8.GetByteCount(content);
        }
        var wanted = blocks is { } b ? (b > long.MaxValue / size ? long.MaxValue : b * size) : available ?? long.MaxValue;
        if (available is { } has) wanted = Math.Min(wanted, has);

        var disks = machine.ReadDisks();
        var device = to is null ? "" : disks.Short(Full(to));
        var full = false;
        if (device.Length > 0)
        {
            if (user != "root") return Fail($"dd: failed to open '{to}': Permission denied");
            var room = disks.Size(device);
            full = wanted > room;
            wanted = Math.Min(wanted, room);
            // Writing over the start of a device takes its filesystem and partition table with it.
            if (wanted >= 4096)
            {
                if (disks.Signatures.Remove(device, out var old)) machine.Erase(old.Uuid);
                if (disks.FindDisk(device) is { } disk)
                {
                    foreach (var part in disk.Parts) disks.Signatures.Remove(device + part.Number);
                    disk.Parts.Clear();
                    disk.Table = "none";
                }
                machine.WriteDisks(disks);
            }
        }
        else
        {
            full = wanted > RoomForFiles;
            wanted = Math.Min(wanted, RoomForFiles);
            if (to is not (null or "/dev/null"))
            {
                var target = Full(to);
                // Only what was copied from a file is kept as text; zeros and noise are only a length.
                if (Write(target, available is null ? "" : content, user) is { } why) return Fail($"dd: failed to open '{to}': {why}");
                if (machine.Files.TryGetValue(target, out var made)) made.Size = available is not null && wanted == Encoding.UTF8.GetByteCount(content) ? 0 : wanted;
            }
        }

        var said = new StringBuilder();
        if (full) said.Append($"dd: error writing '{to}': No space left on device\n");
        if (status != "none")
        {
            var records = $"{wanted / size}+{(wanted % size > 0 ? 1 : 0)}";
            said.Append($"{records} records in\n{records} records out\n");
            if (status != "noxfer")
            {
                var seconds = 0.0021 + wanted / 208e6;
                var sizes = wanted < 1000 ? "" : wanted < 1024 ? $" ({Rounded(wanted, 1000, ["kB"])})"
                    : $" ({Rounded(wanted, 1000, ["kB", "MB", "GB", "TB"])}, {Rounded(wanted, 1024, ["KiB", "MiB", "GiB", "TiB"])})";
                said.Append(string.Create(CultureInfo.InvariantCulture,
                    $"{wanted} bytes{sizes} copied, {seconds:0.#####} s, {Rounded(wanted / seconds, 1000, ["kB", "MB", "GB"])}/s\n"));
            }
        }
        // dd reports on the error stream.
        return new Result("", full ? 1 : 0, said.ToString());
    }

    private Result Allocate(List<string> args, string user)
    {
        if (args is not ["-l" or "--length", var length, var name] || ByteCount(length) is not > 0 and var _ || ByteCount(length) is not { } size)
            return Fail("fallocate: no length argument specified");
        if (size > RoomForFiles) return Fail("fallocate: fallocate failed: No space left on device");
        var path = Full(name);
        if (Write(path, "", user, append: true) is { } why) return Fail($"fallocate: cannot open {name}: {why}");
        machine.Files[path].Size = Math.Max(machine.Files[path].Size, size);
        return new Result("");
    }

    // ---- file attributes ---------------------------------------------------------------------

    private const string AttributeOrder = "suSDiadAcEjItTeCxFNPVm";
    private const string ChattrUsage = "Usage: chattr [-RVf] [-+=aAcCdDeijPsStTuFx] [-p project] [-v version] files...";

    private Result ListAttributes(List<string> args)
    {
        var itself = args.Any(a => a.StartsWith('-') && a.Contains('d'));
        var hidden = args.Any(a => a.StartsWith('-') && a.Contains('a'));
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (names.Count == 0) names = ["."];
        var said = new StringBuilder();
        var errors = new StringBuilder();
        void Line(SimFile file, string shown) =>
            said.Append(string.Concat(AttributeOrder.Select(c => file.Attributes.Contains(c) ? c : '-'))).Append(' ').Append(shown).Append('\n');
        foreach (var name in names)
        {
            var path = Full(name);
            if (!machine.Files.TryGetValue(path, out var file)) { errors.Append($"lsattr: No such file or directory while trying to stat {name}\n"); continue; }
            if (!file.IsDirectory || itself) { Line(file, name); continue; }
            var under = path.TrimEnd('/') + "/";
            foreach (var (child, inner) in machine.Files.Where(f => f.Key.StartsWith(under, StringComparison.Ordinal) && f.Key.IndexOf('/', under.Length) < 0)
                .OrderBy(f => f.Key, StringComparer.Ordinal))
                if (hidden || child[under.Length] != '.') Line(inner, name.TrimEnd('/') + "/" + child[under.Length..]);
        }
        return new Result(said.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result ChangeAttributes(List<string> args, string user)
    {
        var changes = args.TakeWhile(a => a.Length > 1 && a[0] is '+' or '-' or '=').Where(a => a is not ("-R" or "-V" or "-f")).ToList();
        var names = args.Where(a => a.Length > 0 && a[0] is not ('+' or '-' or '=')).ToList();
        if (changes.Count == 0 || names.Count == 0 || changes.Any(c => c[1..].Any(letter => !AttributeOrder.Contains(letter)))) return Fail(ChattrUsage);
        var errors = new StringBuilder();
        foreach (var name in names)
        {
            var path = Full(name);
            if (!machine.Files.TryGetValue(path, out var file)) { errors.Append($"chattr: No such file or directory while trying to stat {name}\n"); continue; }
            if (user != "root") { errors.Append($"chattr: Operation not permitted while setting flags on {name}\n"); continue; }
            foreach (var change in changes)
            {
                var had = change[0] == '=' ? "" : file.Attributes;
                file.Attributes = string.Concat(AttributeOrder.Where(c => change[0] == '-'
                    ? had.Contains(c) && !change[1..].Contains(c) : had.Contains(c) || change[1..].Contains(c)));
            }
        }
        return new Result("", errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    // ---- sealert -----------------------------------------------------------------------------

    private sealed record Denial(string Stamp, string Permission, string Process, string What, string Source, string Target, string Class, string Line);

    [GeneratedRegex("""audit\((\d+)\.\d+:\d+\).*denied  \{ (\S+) \} for  .*comm="([^"]+)" (.*) scontext=(\S+) tcontext=(\S+) tclass=(\S+)""")]
    private static partial Regex DeniedLine();

    private Result SeAlert(List<string> args, string user)
    {
        if (!machine.IsInstalled("setroubleshoot-server")) return Fail("bash: sealert: command not found", 127);
        if (args is not (["-a" or "--analyze", _] or ["-l" or "--lookupid", _]))
            return Fail("usage: sealert [-h] [-a LOGFILE] [-l ID]\nThe practice server has sealert -a LOGFILE and sealert -l ID.", 2);
        var byId = args[0] is "-l" or "--lookupid";
        var path = byId ? SimMachine.AuditLog : Full(args[1]);
        if (!machine.Files.TryGetValue(path, out var log))
        {
            if (!byId) return Fail($"[Errno 2] No such file or directory: '{args[1]}'", 3);
        }
        else if (user != "root" && !machine.Allows(log, user, 4)) return Fail($"[Errno 13] Permission denied: '{path}'", 3);

        var alerts = (log?.Content ?? "").Split('\n').Select(line => (line, found: DeniedLine().Match(line))).Where(l => l.found.Success)
            .Select(l => new Denial(l.found.Groups[1].Value, l.found.Groups[2].Value, l.found.Groups[3].Value, l.found.Groups[4].Value,
                l.found.Groups[5].Value, l.found.Groups[6].Value, l.found.Groups[7].Value, l.line))
            .GroupBy(d => $"{d.Process},{d.Source.Split(':')[2]},{d.Target.Split(':')[2]},{d.Class},{d.Permission}")
            .Select(g => (Hash: g.Key, All: g.ToList())).ToList();
        static string Id(string hash)
        {
            var hex = SimMachine.Sha256(hash);
            return $"{hex[..8]}-{hex[8..12]}-4{hex[13..16]}-a{hex[17..20]}-{hex[20..32]}";
        }
        if (byId)
        {
            var wanted = alerts.Where(a => args[1] == "*" || Id(a.Hash) == args[1]).ToList();
            if (wanted.Count == 0) return Fail($"query_alerts error (1003): id ({args[1]}) not found\nError", 3);
            alerts = wanted;
        }
        var said = new StringBuilder(byId ? "" : $"\nfound {alerts.Count} alerts in {args[1]}\n");
        foreach (var (hash, all) in alerts) said.Append(Report(Id(hash), hash, all));
        return new Result(said.ToString());
    }

    private string Report(string id, string hash, List<Denial> all)
    {
        var d = all[^1];
        var program = "/usr/sbin/" + d.Process;
        var named = Regex.Match(d.What, "path=\"([^\"]+)\"").Groups[1].Value;
        var port = Regex.Match(d.What, @"src=(\d+)").Groups[1].Value;
        var what = named.Length > 0 ? $"the {d.Class} {named}" : port.Length > 0 ? $"the {d.Class} port {port}" : $"the {d.Class}";
        static string Plugin(string name, string confidence) => $"\n*****  Plugin {name} ({confidence} confidence) suggests   ".PadRight(81, '*') + "\n\n";
        var said = new StringBuilder("--------------------------------------------------------------------------------\n\n");
        said.Append($"SELinux is preventing {program} from {d.Permission} access on {what}.\n");
        if (named.Length > 0 && machine.Files.ContainsKey(named) && machine.TypeOf(named) != machine.ExpectedType(named))
            said.Append(Plugin("restorecon", "99.5")).Append($"If you want to fix the label. \n{named} default label should be {machine.ExpectedType(named)}.\nThen you can run restorecon. "
                + "The access attempt may have been stopped due to insufficient permissions to access a parent directory in which case try to change the following command accordingly.\n"
                + $"Do\n# /sbin/restorecon -v {named}\n");
        else if (port.Length > 0 && d.Permission == "name_bind")
            said.Append(Plugin("bind_ports", "99.5")).Append($"If you want to allow {program} to bind to network port {port}\nThen you need to modify the port type.\n"
                + $"Do\n# semanage port -a -t PORT_TYPE -p tcp {port}\n    where PORT_TYPE is one of the following: {(d.Process == "httpd" ? "http_cache_port_t, http_port_t" : "ssh_port_t")}.\n");
        said.Append(Plugin("catchall", "1.49")).Append($"If you believe that {d.Process} should be allowed {d.Permission} access on {what} by default.\nThen \n"
            + "    You should report this as a bug.\n\n    If you are certain this access is legitimate and not an intrusion attempt, you\n"
            + "    can generate a local policy module to allow it.\n    Custom policy modules are not supported as they may weaken the system policy and expose the system to security vulnerabilities.\n    \n"
            + $"Do\n# ausearch -c '{d.Process}' --raw | audit2allow -M my-{d.Process}\n# semodule -X 300 -i my-{d.Process}.pp\n");
        static string At(string stamp) => DateTimeOffset.FromUnixTimeSeconds(long.Parse(stamp, CultureInfo.InvariantCulture)).UtcDateTime
            .ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        static string Row(string name, string value) => name.PadRight(30) + value + "\n";
        said.Append("\n\nAdditional Information:\n").Append(Row("Source Context", d.Source)).Append(Row("Target Context", d.Target))
            .Append(Row("Target Objects", $"{(named.Length > 0 ? named : port.Length > 0 ? "port " + port : "Unknown")} [ {d.Class} ]"))
            .Append(Row("Source", d.Process)).Append(Row("Source Path", program)).Append(Row("Selinux Enabled", "True")).Append(Row("Policy Type", "targeted"))
            .Append(Row("Enforcing Mode", machine.SelinuxEnforcing ? "Enforcing" : "Permissive")).Append(Row("Host Name", machine.Name))
            .Append(Row("Alert Count", all.Count.ToString(CultureInfo.InvariantCulture))).Append(Row("First Seen", At(all[0].Stamp)))
            .Append(Row("Last Seen", At(d.Stamp))).Append(Row("Local ID", id))
            .Append($"\nRaw Audit Messages\n{d.Line}\n\n\nHash: {hash}\n\n");
        return said.ToString();
    }
}
