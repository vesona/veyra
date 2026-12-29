using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// SELinux on the practice server, as far as the exam goes: the mode, the type on every file, local file context rules,
/// port types, Booleans, and the refusals in the audit log. Only the type of a context is modelled; user and role
/// follow from where the file is.
///
/// A file without a label of its own has the one its place gives it, so nothing is stored until something differs.
/// Lasting settings are files under /etc/selinux and /var/lib/selinux; what only holds until a restart is under /run.
/// </summary>
public sealed partial class SimMachine
{
    internal const string SelinuxConfig = "/etc/selinux/config";
    internal const string LocalContexts = "/etc/selinux/targeted/contexts/files/file_contexts.local";
    internal const string LocalEquivalences = "/etc/selinux/targeted/contexts/files/file_contexts.subs";
    internal const string LocalPorts = "/var/lib/selinux/targeted/active/ports.local";
    internal const string LocalBooleans = "/var/lib/selinux/targeted/active/booleans.local";
    internal const string RunningBooleans = "/run/selinux/booleans/";
    internal const string AuditLog = "/var/log/audit/audit.log";
    internal const string AutoRelabel = "/.autorelabel";

    /// <summary>Present while the machine runs without SELinux, which SELINUX=disabled brings at the next start.</summary>
    internal const string SelinuxOff = "/run/selinux/disabled";

    internal bool SelinuxDisabled => Files.ContainsKey(SelinuxOff);

    internal bool SelinuxEnforcing => !SelinuxDisabled && !Files.ContainsKey(Permissive);

    internal string SelinuxConfigMode => Regex.Match(Files.GetValueOrDefault(SelinuxConfig)?.Content ?? "", @"(?m)^SELINUX=(\w+)\s*$") is { Success: true } m
        ? m.Groups[1].Value : "enforcing";

    // ---- file types ------------------------------------------------------------------------------

    // What the policy says, most general first: the last match wins.
    private static readonly (Regex Path, string Type)[] Policy = [.. new (string, string)[]
    {
        ("/.*", "default_t"), ("/", "root_t"),
        ("/etc(/.*)?", "etc_t"), ("/etc/shadow", "shadow_t"), ("/etc/passwd", "passwd_file_t"), ("/etc/httpd(/.*)?", "httpd_config_t"),
        ("/etc/ssh/sshd_config(\\.d(/.*)?)?", "sshd_config_t"), ("/etc/selinux(/.*)?", "selinux_config_t"),
        ("/home", "home_root_t"), ("/home/[^/]+", "user_home_dir_t"), ("/home/[^/]+/.+", "user_home_t"),
        ("/home/[^/]+/\\.ssh(/.*)?", "ssh_home_t"), ("/home/[^/]+/(public_html|www|web)(/.*)?", "httpd_user_content_t"),
        ("/root(/.*)?", "admin_home_t"), ("/root/\\.ssh(/.*)?", "ssh_home_t"),
        ("/tmp", "tmp_t"), ("/tmp/.+", "user_tmp_t"), ("/var/tmp", "tmp_t"), ("/var/tmp/.+", "user_tmp_t"), ("/mnt(/.*)?", "mnt_t"), ("/media(/.*)?", "mnt_t"),
        ("/opt(/.*)?", "usr_t"), ("/usr(/.*)?", "usr_t"), ("/srv(/.*)?", "var_t"), ("/var(/.*)?", "var_t"),
        ("/var/lib(/.*)?", "var_lib_t"), ("/var/log(/.*)?", "var_log_t"), ("/var/log/audit(/.*)?", "auditd_log_t"), ("/var/log/httpd(/.*)?", "httpd_log_t"),
        ("/var/www(/.*)?", "httpd_sys_content_t"), ("/var/www/cgi-bin(/.*)?", "httpd_sys_script_exec_t"),
        ("/run(/.*)?", "var_run_t"), ("/boot(/.*)?", "boot_t"),
    }.Select(p => (new Regex($@"\A{p.Item1}\z"), p.Item2))];

    /// <summary>The type the shipped policy gives a path, without any rule of the administrator's.</summary>
    internal static string PolicyType(string path)
    {
        for (var i = Policy.Length - 1; i >= 0; i--)
            if (Policy[i].Path.IsMatch(path)) return Policy[i].Type;
        return "default_t";
    }

    /// <summary>True when the shipped policy gives some file this type.</summary>
    internal static bool PolicyUses(string type) => Policy.Any(p => p.Type == type);

    /// <summary>The type a file has now.</summary>
    internal string TypeOf(string path)
    {
        if (Files.TryGetValue(path, out var file) && file.Label is { } own) return own;
        // Something made inside a folder with a label of its own gets the folder's.
        for (var at = path; at.LastIndexOf('/') > 0;)
        {
            at = at[..at.LastIndexOf('/')];
            if (Files.TryGetValue(at, out var folder) && folder.Label is { } passed) return passed;
        }
        return PolicyType(path);
    }

    internal string ContextOf(string path) => Context(path, TypeOf(path));

    /// <summary>The whole context of a file with this type.</summary>
    internal static string Context(string path, string type) =>
        $"{(path.StartsWith("/home/", StringComparison.Ordinal) || path.StartsWith("/tmp/", StringComparison.Ordinal) ? "unconfined_u" : "system_u")}:object_r:{type}:s0";

    /// <summary>
    /// Gives one file or folder a type. What a folder holds already keeps the type it had: only files made in it later
    /// take the folder's. That is why restorecon and chcon need -R for a whole folder.
    /// </summary>
    internal void SetType(string path, string type)
    {
        var folder = Files[path];
        var inside = folder.IsDirectory
            ? Under(path).Where(f => f.Key != path && f.Value.Label is null).Select(f => (Path: f.Key, File: f.Value, Had: TypeOf(f.Key))).ToList()
            : [];
        folder.Label = type;
        foreach (var (at, file, had) in inside)
            if (TypeOf(at) != had) file.Label = had;
    }

    /// <summary>Fixes the label a file and what is in it have now, before it is moved somewhere else.</summary>
    internal void KeepLabels(string root)
    {
        foreach (var (path, file) in Under(root)) file.Label = TypeOf(path);
    }

    /// <summary>Gives copies the labels of what they were copied from, as cp -a does.</summary>
    internal void CopyLabels(string from, string to)
    {
        foreach (var (path, _) in Under(from).ToList())
            if (Files.TryGetValue(to + path[from.Length..], out var copy)) copy.Label = TypeOf(path);
    }

    private IEnumerable<KeyValuePair<string, SimFile>> Under(string root) =>
        Files.Where(f => f.Key == root || f.Key.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal)).OrderBy(f => f.Key.Length);

    // ---- the administrator's rules ----------------------------------------------------------------

    internal List<(string Spec, string Type)> ContextRules() => [.. Entries(LocalContexts).Select(w => (w[0], w[^1].Split(':')[2]))];

    internal List<(string Path, string Like)> Equivalences() => [.. Entries(LocalEquivalences).Where(w => w.Length == 2).Select(w => (w[0], w[1]))];

    private IEnumerable<string[]> Entries(string file) => (Files.GetValueOrDefault(file)?.Content ?? "")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith('#'))
        .Select(l => l.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries));

    internal void SaveContextRules(IEnumerable<(string Spec, string Type)> rules) =>
        Put(LocalContexts, string.Concat(rules.Select(r => $"{r.Spec}    system_u:object_r:{r.Type}:s0\n")));

    /// <summary>The type restorecon gives a path: the administrator's rule if one matches, else the policy's.</summary>
    internal string ExpectedType(string path)
    {
        foreach (var (spec, type) in Enumerable.Reverse(ContextRules()))
            if (SpecMatches(spec, path)) return type;
        foreach (var (same, like) in Equivalences())
            if (path == same || path.StartsWith(same + "/", StringComparison.Ordinal)) return ExpectedType(like + path[same.Length..]);
        return PolicyType(path);
    }

    private static bool SpecMatches(string spec, string path)
    {
        try { return Regex.IsMatch(path, $@"\A(?:{spec})\z", RegexOptions.None, TimeSpan.FromMilliseconds(50)); }
        catch (ArgumentException) { return false; }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>Puts the expected type on one file or folder, not on what the folder holds.</summary>
    internal void Restore(string path)
    {
        if (Files.ContainsKey(path)) SetType(path, ExpectedType(path));
    }

    internal void RelabelAll()
    {
        // Folders first, because a file with no label of its own shows its folder's.
        foreach (var (path, file) in Files.Where(f => f.Key.StartsWith('/') && !f.Key.StartsWith("/run/", StringComparison.Ordinal)).OrderBy(f => f.Key.Length))
        {
            var wanted = ExpectedType(path);
            file.Label = null;
            if (TypeOf(path) != wanted) file.Label = wanted;
        }
    }

    // ---- ports -----------------------------------------------------------------------------------

    // What the policy lists, from a real Rocky 10.3 (SimRhcsaSelinuxData.cs).
    private static readonly (string Type, string Protocol, string Ports)[] PolicyPorts =
        [.. SelinuxPortRows.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Select(r => r.Split(':')).Select(p => (p[0], p[1], p[2].Replace(",", ", ", StringComparison.Ordinal)))];

    // The ranges that stand for every port nothing else names.
    private static bool IsCatchAll(string type) => type is "reserved_port_t" or "unreserved_port_t" or "hi_reserved_port_t" or "ephemeral_port_t";

    /// <summary>The administrator's port rules, as lines "type protocol port".</summary>
    internal List<(string Type, string Protocol, string Ports)> PortRules() =>
        [.. Entries(LocalPorts).Where(w => w.Length == 4).Select(w => (w[3].Split(':')[2], w[1], w[2]))];

    internal void SavePortRules(IEnumerable<(string Type, string Protocol, string Ports)> rules) =>
        Put(LocalPorts, string.Concat(rules.Select(r => $"portcon {r.Protocol} {r.Ports} system_u:object_r:{r.Type}:s0\n")));

    internal static IEnumerable<(string Type, string Protocol, string Ports)> ShippedPorts() => PolicyPorts;

    private static bool InList(string ports, int port) => ports.Split(',', StringSplitOptions.TrimEntries)
        .Any(p => p.Split('-') is var range && int.TryParse(range[0], out var from) && int.TryParse(range[^1], out var to) && port >= from && port <= to);

    /// <summary>The type of a TCP port: the administrator's rule, the policy's, or the one for everything else.</summary>
    internal string PortType(int port, string protocol = "tcp") =>
        PortRules().LastOrDefault(r => r.Protocol == protocol && InList(r.Ports, port)).Type
        ?? PolicyPorts.FirstOrDefault(p => p.Protocol == protocol && !IsCatchAll(p.Type) && InList(p.Ports, port)).Type
        ?? PolicyPorts.FirstOrDefault(p => p.Protocol == protocol && IsCatchAll(p.Type) && InList(p.Ports, port)).Type
        ?? "unreserved_port_t";

    // ---- Booleans --------------------------------------------------------------------------------

    /// <summary>Every Boolean of the policy with its shipped value. The real descriptions all read this way.</summary>
    internal static readonly SortedDictionary<string, (bool Default, string About)> Booleans = new(
        SelinuxBooleanNames.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToDictionary(n => n.TrimEnd('+'), n =>
        {
            var words = n.TrimEnd('+').Split('_');
            return (n.EndsWith('+'), $"Allow {words[0]} to {string.Join(' ', words[1..])}");
        }), StringComparer.Ordinal);

    internal bool SavedBoolean(string name) => Entries(LocalBooleans).LastOrDefault(w => w[0].StartsWith(name + "=", StringComparison.Ordinal)) is { } saved
        ? saved[0].EndsWith('1') : Booleans[name].Default;

    internal bool BooleanOn(string name) => Files.TryGetValue(RunningBooleans + name, out var running) ? running.Content.Trim() == "1" : SavedBoolean(name);

    internal void SetBoolean(string name, bool on, bool keep)
    {
        Put(RunningBooleans + name, on ? "1\n" : "0\n");
        if (!keep) return;
        var others = Entries(LocalBooleans).Select(w => w[0]).Where(l => !l.StartsWith(name + "=", StringComparison.Ordinal));
        Put(LocalBooleans, string.Concat(others.Append($"{name}={(on ? 1 : 0)}").Select(l => l + "\n")));
    }

    // ---- refusals --------------------------------------------------------------------------------

    /// <summary>Writes a refusal to the audit log. True when it really is refused, which permissive mode does not.</summary>
    internal bool Refused(string process, string permission, string what, string source, string target, string kind)
    {
        if (SelinuxDisabled) return false;
        var record = $"type=AVC msg=audit({new DateTimeOffset(Now).ToUnixTimeSeconds()}.{Now.Millisecond:000}:{200 + AuditCount()}): avc:  denied  {{ {permission} }} for  "
            + $"pid={(process == "httpd" ? 1530 : 1210)} comm=\"{process}\" {what} scontext=system_u:system_r:{source}:s0 tcontext={target} tclass={kind} permissive={(SelinuxEnforcing ? 0 : 1)}\n";
        if (!Files.TryGetValue(AuditLog, out var log)) Put(AuditLog, record, "root", "root", "600");
        else log.Content += record;
        return SelinuxEnforcing;
    }

    private int AuditCount() => Files.GetValueOrDefault(AuditLog)?.Content.Count(c => c == '\n') ?? 0;

    // ---- what the web server and sshd may do ------------------------------------------------------

    // The network area's httpd and sshd ask these.
    partial void SelinuxBind(string process, int port, ref bool denied)
    {
        var type = PortType(port);
        var allowed = process switch
        {
            "httpd" => type is "http_port_t" or "http_cache_port_t",
            "sshd" => type is "ssh_port_t",
            _ => true,
        };
        if (allowed) return;
        denied |= Refused(process, "name_bind", $"src={port}", process + "_t", $"system_u:object_r:{type}:s0", "tcp_socket");
    }

    // Only the file's own type decides; the folders on the way were passed whatever their type (seen on Rocky 10.3).
    partial void SelinuxHttpRead(string path, ref bool denied)
    {
        if (!Files.TryGetValue(path, out var file) || file.IsDirectory || HttpdReads(TypeOf(path))) return;
        denied |= Refused("httpd", "getattr", $"path=\"{path}\" dev=\"vda4\" ino={100000 + path.Length}", "httpd_t", ContextOf(path), "file");
    }

    private bool HttpdReads(string type) => type switch
    {
        "httpd_sys_content_t" or "httpd_sys_rw_content_t" or "httpd_sys_script_exec_t" or "public_content_t" or "public_content_rw_t"
            or "usr_t" or "etc_t" or "httpd_log_t" or "httpd_config_t" => true,
        "httpd_user_content_t" => BooleanOn("httpd_enable_homedirs"),
        "nfs_t" => BooleanOn("httpd_use_nfs"),
        _ => false,
    };

    // Nothing to set up, and no unit of this area's own: the policy is checked where services use it.
    private void SetUpSelinux() { }
    private string? StartingSelinux(string unit) => null;
    private void StoppedSelinux(string unit) { }

    /// <summary>At every start: a relabel that was asked for, and the mode in the configuration.</summary>
    internal void BootSelinux()
    {
        if (SelinuxConfigMode == "disabled")
        {
            Put(SelinuxOff, "");
            Put(AutoRelabel, "");
            return;
        }
        // The kernel line wins over the configuration file.
        if (KernelArgs().Split(' ').Contains("enforcing=0")) Put(Permissive, "");
        if (!Files.ContainsKey(AutoRelabel)) return;
        RelabelAll();
        Files.Remove(AutoRelabel);
        Log("selinux-autorelabel", "Relabeling all file systems.");
    }
}
