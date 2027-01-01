using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// SELinux on the practice server, as far as the exam goes: the mode, the type on every file, local file context rules,
/// port types, Booleans, and the refusals in the audit log. Only the type of a context is modelled; the user
/// part follows from who made the file.
///
/// A file without a label of its own has the one its place gives it, so nothing is stored until something differs.
/// Lasting settings are files under /etc/selinux and /var/lib/selinux; what only holds until a restart is under /run.
/// </summary>
public sealed partial class SimMachine
{
    internal const string SelinuxConfig = "/etc/selinux/config";

    private static string SelinuxConfigText(string mode) => $"""
        # This file controls the state of SELinux on the system.
        # SELINUX= can take one of these three values:
        #     enforcing - SELinux security policy is enforced.
        #     permissive - SELinux prints warnings instead of enforcing.
        #     disabled - No SELinux policy is loaded.
        # See also:
        # https://docs.fedoraproject.org/en-US/quick-docs/getting-started-with-selinux/#getting-started-with-selinux-selinux-states-and-modes
        #
        # NOTE: In earlier Fedora kernel builds, SELINUX=disabled would also
        # fully disable SELinux during boot. If you need a system with SELinux
        # fully disabled instead of SELinux running with no policy loaded, you
        # need to pass selinux=0 to the kernel command line. You can use grubby
        # to persistently set the bootloader to boot with selinux=0:
        #
        #    grubby --update-kernel ALL --args selinux=0
        #
        # To revert back to SELinux enabled:
        #
        #    grubby --update-kernel ALL --remove-args selinux
        #
        SELINUX={mode}
        # SELINUXTYPE= can take one of these three values:
        #     targeted - Targeted processes are protected,
        #     mls - Multi Level Security protection.
        SELINUXTYPE=targeted

        """.ReplaceLineEndings("\n");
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
        ("/etc/selinux(/.*)?", "selinux_config_t"), ("/etc/(hosts|resolv\\.conf.*)", "net_conf_t"), ("/etc/hostname", "hostname_etc_t"), ("/etc/localtime", "locale_t"),
        ("/etc/group-?", "passwd_file_t"), ("/etc/passwd-", "passwd_file_t"), ("/etc/(gshadow-?|shadow-)", "shadow_t"), ("/etc/(crontab|cron\\.d(/.*)?)", "system_cron_spool_t"),
        ("/etc/cron\\.(hourly|daily|weekly|monthly)(/.*)?", "bin_t"), ("/etc/auto\\.[^/]*", "bin_t"), ("/etc/exports(\\.d(/.*)?)?", "exports_t"), ("/etc/aliases", "etc_aliases_t"),
        ("/etc/yum\\.repos\\.d(/.*)?", "system_conf_t"), ("/etc/systemd(/.*)?", "systemd_conf_t"), ("/etc/systemd/system(/.*)?", "systemd_unit_file_t"),
        ("/etc/rsyslog\\.conf", "syslog_conf_t"), ("/etc/tuned(/.*)?", "tuned_etc_t"), ("/etc/firewalld(/.*)?", "firewalld_etc_rw_t"), ("/etc/NetworkManager(/.*)?", "NetworkManager_etc_t"),
        ("/etc/samba(/.*)?", "samba_etc_t"), ("/etc/nginx(/.*)?", "httpd_config_t"),
        ("/home", "home_root_t"), ("/home/[^/]+", "user_home_dir_t"), ("/home/[^/]+/.+", "user_home_t"),
        ("/home/[^/]+/\\.ssh(/.*)?", "ssh_home_t"), ("/home/[^/]+/(public_html|www|web)(/.*)?", "httpd_user_content_t"),
        ("/root(/.*)?", "admin_home_t"), ("/root/\\.ssh(/.*)?", "ssh_home_t"),
        ("/tmp", "tmp_t"), ("/tmp/.+", "user_tmp_t"), ("/var/tmp", "tmp_t"), ("/var/tmp/.+", "user_tmp_t"), ("/mnt(/.*)?", "mnt_t"), ("/media(/.*)?", "mnt_t"),
        ("/opt(/.*)?", "usr_t"), ("/usr(/.*)?", "usr_t"), ("/usr/(local/)?s?bin(/.*)?", "bin_t"), ("/usr/lib(64)?(/.*)?", "lib_t"),
        ("/usr/lib/systemd/system(/.*)?", "systemd_unit_file_t"), ("/srv(/.*)?", "var_t"), ("/var(/.*)?", "var_t"), ("/var/spool(/.*)?", "var_spool_t"), ("/var/spool/cron(/.*)?", "user_cron_spool_t"),
        ("/var/lib(/.*)?", "var_lib_t"), ("/var/log(/.*)?", "var_log_t"), ("/var/log/audit(/.*)?", "auditd_log_t"), ("/var/log/httpd(/.*)?", "httpd_log_t"),
        ("/var/www(/.*)?", "httpd_sys_content_t"), ("/var/www/cgi-bin(/.*)?", "httpd_sys_script_exec_t"),
        ("/run(/.*)?", "var_run_t"), ("/boot(/.*)?", "boot_t"),
    }.Select(p => (new Regex($@"\A{p.Item1}\z"), p.Item2))];

    // Places the policy knows by name that a new folder does not get at once: mkdir gives it the label of the folder
    // above, and only restorecon the one listed here.
    private static readonly (Regex Path, string Type)[] LaterPolicy = [.. new (string, string)[]
    {
        ("/srv/([^/]+/)?www(/.*)?", "httpd_sys_content_t"), ("/opt/(.*/)?s?bin(/.*)?", "bin_t"), ("/var/ftp(/.*)?", "public_content_t"),
        ("/var/lib/mysql(/.*)?", "mysqld_db_t"), ("/var/lib/pgsql(/.*)?", "postgresql_db_t"), ("/var/lib/samba(/.*)?", "samba_var_t"), ("/var/lib/nfs(/.*)?", "var_lib_nfs_t"),
        ("/usr/share/nginx/html(/.*)?", "httpd_sys_content_t"),
    }.Select(p => (new Regex($@"\A{p.Item1}\z"), p.Item2))];

    // Types of files that no path above has, but that "semanage fcontext" and chcon take.
    private static readonly HashSet<string> OtherFileTypes = new(StringComparer.Ordinal)
    {
        "public_content_rw_t", "samba_share_t", "nfs_t", "cifs_t", "autofs_t", "container_file_t", "container_ro_file_t", "container_var_lib_t", "cert_t", "shell_exec_t",
        "httpd_sys_rw_content_t", "httpd_sys_ra_content_t", "httpd_sys_script_exec_t", "httpd_user_content_t", "httpd_user_rw_content_t", "httpd_user_script_exec_t", "httpd_cache_t",
        "httpd_exec_t", "httpd_modules_t", "httpd_var_lib_t", "httpd_var_run_t", "httpd_tmp_t", "httpd_unit_file_t", "httpd_content_t", "user_home_t", "user_tmp_t", "var_lib_t", "var_run_t", "etc_runtime_t",
        "named_zone_t", "named_conf_t", "named_cache_t", "mysqld_etc_t", "mysqld_log_t", "swapfile_t", "removable_t", "sshd_key_t", "sshd_exec_t", "crond_exec_t", "initrc_exec_t",
        "tftpdir_t", "rsync_data_t", "ftpd_etc_t", "squid_cache_t", "mail_spool_t", "print_spool_t", "virt_image_t", "virt_content_t", "svirt_image_t", "iso9660_t", "dosfs_t", "unlabeled_t",
        "gpg_secret_t", "config_home_t", "cache_home_t", "data_home_t", "man_t", "src_t", "ld_so_cache_t", "krb5_conf_t", "krb5_keytab_t", "chronyd_exec_t", "lost_found_t",
    };

    internal static bool IsFileType(string type) => OtherFileTypes.Contains(type) || Policy.Any(p => p.Type == type) || LaterPolicy.Any(p => p.Type == type);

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

    // The type each service of the server runs in. Those in the second list may also reach every category.
    private static readonly Dictionary<string, string> ServiceTypes = new(StringComparer.Ordinal)
    {
        ["systemd-journald"] = "syslogd_t", ["rsyslog"] = "syslogd_t", ["systemd-udevd"] = "udev_t", ["auditd"] = "auditd_t", ["dbus-broker"] = "system_dbusd_t", ["chronyd"] = "chronyd_t",
        ["firewalld"] = "firewalld_t", ["irqbalance"] = "irqbalance_t", ["rngd"] = "rngd_t", ["systemd-logind"] = "systemd_logind_t", ["polkit"] = "policykit_t", ["systemd-userdbd"] = "systemd_userdbd_t",
        ["NetworkManager"] = "NetworkManager_t", ["gssproxy"] = "gssproxy_t", ["tuned"] = "tuned_t", ["sshd"] = "sshd_t", ["crond"] = "crond_t", ["atd"] = "crond_t", ["getty@tty1"] = "getty_t",
        ["httpd"] = "httpd_t", ["autofs"] = "automount_t", ["rpcbind"] = "rpcbind_t", ["postfix"] = "postfix_master_t", ["vsftpd"] = "ftpd_t", ["smb"] = "smbd_t", ["named"] = "named_t", ["mariadb"] = "mysqld_t",
    };

    private static readonly HashSet<string> EveryCategory = new(StringComparer.Ordinal) { "udev_t", "system_dbusd_t", "sshd_t", "crond_t", "getty_t" };

    /// <summary>The SELinux context a process runs in, as ps shows it.</summary>
    internal string ProcessContext(Proc process)
    {
        if (SelinuxDisabled) return "-";
        if (process.Pid == 1) return "system_u:system_r:init_t:s0";
        if (process.Comm == "kthreadd" || process.Args.StartsWith('[')) return "system_u:system_r:kernel_t:s0";
        if (process.Unit.Length == 0 || process.Unit.EndsWith(".scope", StringComparison.Ordinal)) return "unconfined_u:unconfined_r:unconfined_t:s0-s0:c0.c1023";
        var type = ServiceTypes.GetValueOrDefault(process.Unit.Replace(".service", "", StringComparison.Ordinal), "unconfined_service_t");
        return $"system_u:system_r:{type}:s0{(EveryCategory.Contains(type) ? "-s0:c0.c1023" : "")}";
    }

    /// <summary>The whole context of a file with this type. What a person made is unconfined_u; what came with the system or a package, or a service writes, is system_u.</summary>
    internal string Context(string path, string type) =>
        $"{(ShippedFiles.Value.Contains(path) || MadeBySystem.IsMatch(path) || Mounted().Any(m => m.Folder == path) || IsPackaged(path) ? "system_u" : "unconfined_u")}:object_r:{type}:s0";

    private bool IsPackaged(string path) => InstalledPackages().Any(p => Catalog.TryGetValue(p.Name, out var package) && package.Files.Contains(path));

    [GeneratedRegex(@"\A/(proc|sys|dev|run|boot|var/log|etc/NetworkManager|etc/firewalld|var/spool/(at|anacron))(/|\z)|\A/var/www(/html|/cgi-bin)?\z")]
    private static partial Regex MadeBySystem { get; }

    // What a server has before anyone works on it. Homes belong to people.
    private static readonly Lazy<HashSet<string>> ShippedFiles = new(() =>
    {
        SimMachine fresh = new();
        fresh.Apply(new Environments.StepSpec { Op = Environments.RhcsaCatalog.Server });
        return [.. fresh.Files.Keys.Where(k => !k.StartsWith("/home/", StringComparison.Ordinal))];
    });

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

    // The policy says nothing about what people keep here, so restorecon leaves it as it is.
    [GeneratedRegex(@"\A/(tmp|var/tmp|(mnt|media)/[^/]+)/.")]
    private static partial Regex WithoutDefault { get; }

    /// <summary>The type restorecon gives a path, the administrator's rule if one matches, else the policy's. Null where neither names one.</summary>
    internal string? ExpectedType(string path)
    {
        foreach (var (spec, type) in Enumerable.Reverse(ContextRules()))
            if (SpecMatches(spec, path)) return type;
        foreach (var (same, like) in Equivalences())
            if (path == same || path.StartsWith(same + "/", StringComparison.Ordinal)) return ExpectedType(like + path[same.Length..]);
        foreach (var (later, type) in LaterPolicy)
            if (later.IsMatch(path)) return type;
        return WithoutDefault.IsMatch(path) ? null : PolicyType(path);
    }

    private static bool SpecMatches(string spec, string path)
    {
        try { return Regex.IsMatch(path, $@"\A(?:{spec})\z", RegexOptions.None, SimMachine.LongestMatch); }
        catch (ArgumentException) { return false; }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>Puts the expected type on one file or folder, not on what the folder holds.</summary>
    internal void Restore(string path)
    {
        if (Files.ContainsKey(path) && ExpectedType(path) is { } type) SetType(path, type);
    }

    internal void RelabelAll()
    {
        // Folders first, because a file with no label of its own shows its folder's.
        foreach (var (path, file) in Files.Where(f => f.Key.StartsWith('/') && !f.Key.StartsWith("/run/", StringComparison.Ordinal)).OrderBy(f => f.Key.Length))
        {
            if (ExpectedType(path) is not { } wanted) continue;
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
        var record = $"type=AVC msg=audit({new DateTimeOffset(DateTime.SpecifyKind(Now, DateTimeKind.Unspecified), LocalZone.GetUtcOffset(Now)).ToUnixTimeSeconds()}.{Now.Millisecond:000}:{200 + AuditCount()}): avc:  denied  {{ {permission} }} for  "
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
