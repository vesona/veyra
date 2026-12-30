namespace Veyra.Labs.Environments;

/// <summary>
/// SELinux tasks on a real Rocky machine that has httpd, firewalld and policycoreutils-python-utils. A check runs after
/// a restart, only reads, and asks what a relabel would change, so a label that only chcon gave does not pass.
/// </summary>
public static partial class RhcsaCatalog
{
    private static string? SelinuxScript(string op, IReadOnlyDictionary<string, string> a) => op switch
    {
        "rhcsa_selinux_web" => Script(
            "command -v httpd >/dev/null && command -v semanage >/dev/null",
            "echo ServerName localhost > /etc/httpd/conf.d/veyra-servername.conf",
            $"mkdir -p {a["root"]}",
            $"echo veyra-ok > {a["root"]}/index.html",
            // A folder of its own is named in the configuration, as an administrator would have done.
            a["root"] == "/var/www/html" ? ":"
                : $"printf \"DocumentRoot \\\"%s\\\"\\n<Directory \\\"%s\\\">\\n    Require all granted\\n</Directory>\\n\" {a["root"]} {a["root"]} > /etc/httpd/conf.d/veyra-site.conf",
            $"sed -i \"s/^Listen .*/Listen {a["port"]}/\" /etc/httpd/conf/httpd.conf",
            "systemctl enable --quiet httpd",
            "systemctl restart httpd || true"),
        "rhcsa_selinux_moved" => Script(
            $"echo veyra-ok > /root/{a["page"]}",
            $"mv /root/{a["page"]} {a["root"]}/{a["page"]}",
            $"chmod 644 {a["root"]}/{a["page"]}"),
        "rhcsa_selinux_label" => Script($"chcon -R -t {a["type"]} {a["path"]}", "systemctl restart httpd || true"),
        "rhcsa_selinux_mode" => Script(
            $"sed -i \"s/^SELINUX=.*/SELINUX={a["boot"]}/\" /etc/selinux/config",
            $"setenforce {(a["now"] == "enforcing" ? "1" : "0")}"),
        "rhcsa_selinux_sshport" => Script(
            $"printf \"Port 22\\nPort {a["port"]}\\n\" > /etc/ssh/sshd_config.d/10-veyra-port.conf",
            "systemctl restart sshd"),
        "rhcsa_selinux_private" => Script($"chmod 600 {a["path"]}"),
        "rhcsa_selinux_off" => Script($"systemctl disable --now --quiet {a["unit"]}"),
        _ => null,
    };

    private static string? SelinuxCheck(string type, IReadOnlyDictionary<string, string> a)
    {
        if (!type.StartsWith("rhcsa_selinux_", StringComparison.Ordinal)) return null;
        return type switch
        {
            "rhcsa_selinux_mode" => $"[ \"$(getenforce | tr A-Z a-z)\" = {a["mode"]} ] && grep -q \"^SELINUX={a["mode"]}[[:space:]]*$\" /etc/selinux/config"
                // A domain made permissive by itself is not enforced either.
                + (a["mode"] == "enforcing" ? " && ! semanage permissive -l 2>/dev/null | grep -qwE \"httpd_t|sshd_t\"" : ""),
            // Served now, and a relabel (restorecon -n only says what it would do) would change nothing under the root.
            "rhcsa_selinux_page" => $"curl -s -m 10 http://localhost:{a["port"]}/{a.GetValueOrDefault("page", "")} | grep -q veyra-ok && [ -z \"$(restorecon -Rnv {a["root"]})\" ]",
            "rhcsa_selinux_type" => $"[ \"$(stat -c %C {a["path"]} | cut -d: -f3)\" = {a["type"]} ] && [ \"$(matchpathcon -n {a["path"]} | cut -d: -f3)\" = {a["type"]} ]",
            "rhcsa_selinux_port" => $"semanage port -l | grep -E \"^({a["type"].Replace(",", "|")}) +{a["proto"]} \" | grep -Eq \"[ ,]{a["port"]}(,|$)\"",
            "rhcsa_selinux_sshd" => $"ss -tlnp | grep -q \":{a["port"]} .*sshd\"",
            "rhcsa_selinux_unit" => $"systemctl is-enabled --quiet {a["unit"]} && systemctl is-active --quiet {a["unit"]}",
            "rhcsa_selinux_boolean" => $"[ \"$(getsebool {a["name"]} | awk \"{{print \\$3}}\")\" = {a["value"]} ]",
            "rhcsa_selinux_firewall" => $"firewall-cmd --quiet --query-port={a["port"]}/tcp || {{ [ {a["port"]} = 80 ] && firewall-cmd --quiet --query-service=http; }}",
            "rhcsa_selinux_answer" => a.TryGetValue("process", out var process)
                ? $"[ \"$(xargs < {a["file"]})\" = \"$(ps -eo label,comm | awk \"\\$2 == \\\"{process}\\\" {{ split(\\$1, c, \\\":\\\"); print c[3]; exit }}\")\" ]"
                : $"[ \"$(xargs < {a["file"]})\" = \"$(stat -c %C {a["of"]} | cut -d: -f3)\" ]",
            // Opening the folder to everybody is no way to fix a refusal.
            "rhcsa_selinux_closed" => $"[ -z \"$(find {a["root"]} -perm -o+w ! -type l)\" ]",
            _ => null,
        };
    }
}
