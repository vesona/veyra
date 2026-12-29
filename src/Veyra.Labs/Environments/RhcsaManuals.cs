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
            $"[ \"$(awk \"\\$1 == \\\"{a["key"]}\\\" {{ v = \\$2 }} END {{ print v }}\" /etc/login.defs)\" = \"{a["value"]}\" ]",
        // A smaller limit also keeps the journal under the asked one.
        "rhcsa_docs_journal_size" =>
            "b=$(systemd-analyze cat-config systemd/journald.conf | sed -n \"s/^SystemMaxUse=//p\" | tail -n1 | numfmt --from=iec) && "
            + $"[ \"$b\" -gt 0 ] && [ \"$b\" -le $(({a["mib"]} * 1048576)) ]",
        "rhcsa_docs_time_source" =>
            $"grep -Eq \"^server[[:space:]]+{a["server"]}[[:space:]]+(.*[[:space:]])?iburst\" /etc/chrony.conf && "
            + "! grep -Eq \"^(pool|server[[:space:]]+[0-9]+\\.rocky)[[:space:]]\" /etc/chrony.conf && "
            + "systemctl is-enabled --quiet chronyd && systemctl is-active --quiet chronyd",
        _ => null,
    };
}
