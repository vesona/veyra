namespace Veyra.Labs.Environments;

/// <summary>
/// The checks of the lookup drills: small tasks whose syntax is found in the documentation on the machine. They need no
/// setup of their own, and are graded by what the machine holds after a restart.
/// </summary>
public static partial class RhcsaCatalog
{
    private static string? ManualsCheck(string type, IReadOnlyDictionary<string, string> a) => type switch
    {
        // /sbin is a link to /usr/sbin, so both names of nologin are the same shell.
        "rhcsa_docs_account" =>
            $"[ \"$(getent passwd {a["user"]} | cut -d: -f5)\" = \"{a["comment"]}\" ] && "
            + $"getent passwd {a["user"]} | grep -Eq \":(/usr)?{a["shell"]}$\" && "
            + $"[ \"$(getent shadow {a["user"]} | cut -d: -f8)\" = \"$(( $(date -u -d {a["expires"]} +%s) / 86400 ))\" ]",
        "rhcsa_docs_login_default" =>
            $"[ \"$(awk \"\\$1 == \\\"{a["key"]}\\\" {{ print \\$2; exit }}\" /etc/login.defs)\" = \"{a["value"]}\" ]",
        // The ticket asks for exactly this size, or for this size at most ("less": "yes").
        "rhcsa_docs_journal_size" =>
            "b=$(systemd-analyze cat-config systemd/journald.conf | sed -n \"s/^SystemMaxUse=//p\" | tail -n1 | numfmt --from=iec) && "
            + $"[ \"$b\" {(a.GetValueOrDefault("less") == "yes" ? "-le" : "-eq")} $(({a["mib"]} * 1048576)) ]",
        "rhcsa_docs_time_source" =>
            // A pool line that names this one server does the same work as a server line.
            $"[ \"$(awk \"\\$1 == \\\"server\\\" || \\$1 == \\\"pool\\\" {{ print \\$2 }}\" /etc/chrony.conf)\" = {a["server"]} ] && "
            + "grep -Eq \"^(server|pool)[[:space:]].*[[:space:]]iburst\" /etc/chrony.conf && "
            + "systemctl is-enabled --quiet chronyd && systemctl is-active --quiet chronyd",
        _ => null,
    };
}
