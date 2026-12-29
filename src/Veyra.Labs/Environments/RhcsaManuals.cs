namespace Veyra.Labs.Environments;

/// <summary>
/// The checks of the lookup drills: small tasks whose syntax is found in the documentation on the machine. They need no
/// setup of their own, and are graded by what the machine holds after a restart.
/// </summary>
public static partial class RhcsaCatalog
{
    private static string? ManualsCheck(string type, IReadOnlyDictionary<string, string> a) => type switch
    {
        "rhcsa_docs_account" =>
            $"[ \"$(getent passwd {a["user"]} | cut -d: -f5,7)\" = \"{a["comment"]}:{a["shell"]}\" ] && "
            + $"[ \"$(getent shadow {a["user"]} | cut -d: -f8)\" = \"$(( $(date -u -d {a["expires"]} +%s) / 86400 ))\" ]",
        "rhcsa_docs_login_default" =>
            $"[ \"$(awk \"\\$1 == \\\"{a["key"]}\\\" {{ v = \\$2 }} END {{ print v }}\" /etc/login.defs)\" = \"{a["value"]}\" ]",
        "rhcsa_docs_journal_size" =>
            $"[ \"$(systemd-analyze cat-config systemd/journald.conf | sed -n \"s/^SystemMaxUse=//p\" | tail -n1)\" = {a["mib"]}M ]",
        "rhcsa_docs_time_source" =>
            $"grep -Eq \"^server[[:space:]]+{a["server"]}[[:space:]]+(.*[[:space:]])?iburst\" /etc/chrony.conf && "
            + "! grep -Eq \"^(pool|server[[:space:]]+[0-9]+\\.rocky)[[:space:]]\" /etc/chrony.conf && "
            + "systemctl is-enabled --quiet chronyd && systemctl is-active --quiet chronyd",
        _ => null,
    };
}
