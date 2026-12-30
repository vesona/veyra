namespace Veyra.Labs.Environments;

/// <summary>
/// SELinux tasks on a real Rocky machine that has httpd, firewalld and policycoreutils-python-utils. A check runs after
/// a restart, leaves everything as it was, and asks what a relabel would change, so a label that only chcon gave does not pass.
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
                + (a["mode"] == "enforcing" ? " && ! semanage permissive -l 2>/dev/null | grep -qwE \"httpd_t|sshd_t\"" : "")
                // "kernel=yes": nor may any kernel, or one installed later, be started with SELinux switched to permissive.
                + (a.GetValueOrDefault("kernel") == "yes" ? " && ! grubby --info=ALL | grep ^args= | grep -qw enforcing=0 && ! grep -qsw enforcing=0 /etc/default/grub /etc/kernel/cmdline" : ""),
            // Served now, and a relabel (restorecon -n only says what it would do) would change nothing under the root.
            "rhcsa_selinux_page" => ServedFrom(a) + $" && [ -z \"$(restorecon -Rnv {a["root"]})\" ] && {PortLabelled(a["port"], WebPorts)}",
            "rhcsa_selinux_type" => $"[ \"$(stat -c %C {a["path"]} | cut -d: -f3)\" = {a["type"]} ] && [ \"$(matchpathcon -n {a["path"]} | cut -d: -f3)\" = {a["type"]} ]",
            "rhcsa_selinux_port" => PortLabelled(a["port"], a["type"], a["proto"]),
            // A Boolean or a module of one's own could let sshd use any port. The port itself has to be labelled.
            "rhcsa_selinux_sshd" => $"ss -tlnp | grep -q \":{a["port"]} .*sshd\" && {PortLabelled(a["port"], "ssh_port_t")}",
            "rhcsa_selinux_unit" => $"systemctl is-enabled --quiet {a["unit"]} && systemctl is-active --quiet {a["unit"]}",
            "rhcsa_selinux_boolean" => $"[ \"$(getsebool {a["name"]} | awk \"{{print \\$3}}\")\" = {a["value"]} ]"
                // "only": of all that was changed for good, nothing else is switched on.
                + (a.GetValueOrDefault("only") == "yes" ? $" && [ \"$(semanage boolean -l -C -n | grep \"(on \" | awk \"{{print \\$1}}\" | xargs)\" = {a["name"]} ]" : ""),
            "rhcsa_selinux_firewall" => $"{Firewall(new Dictionary<string, string> { ["port"] = a["port"] }, "open")} && {FirewallGuards}",
            "rhcsa_selinux_answer" => a.TryGetValue("process", out var process)
                ? $"[ \"$(xargs < {a["file"]})\" = \"$(ps -eo label,comm | awk \"\\$2 == \\\"{process}\\\" {{ split(\\$1, c, \\\":\\\"); print c[3]; exit }}\")\" ]"
                : $"[ \"$(xargs < {a["file"]})\" = \"$(stat -c %C {a["of"]} | cut -d: -f3)\" ]",
            // Opening the folder to everybody is no way to fix a refusal.
            "rhcsa_selinux_closed" => $"[ -z \"$(find {a["root"]} -perm -o+w ! -type l)\" ]",
            _ => null,
        };
    }

    private const string WebPorts = "http_port_t,http_cache_port_t";

    // The web server answers with a line that was only just added to the file, so a copy of the site kept elsewhere does
    // not pass. The rules must give the file a type the web server may read: a module of one's own would open far more.
    private static string ServedFrom(IReadOnlyDictionary<string, string> a)
    {
        var page = a.GetValueOrDefault("page", "");
        return $"f={a["root"]}/{(page.Length > 0 ? page : "index.html")}; m=veyra-mark-$$; [ -f $f ] && s=$(stat -c %s $f) && echo $m >> $f && {{ p=$(curl -s -m 10 http://localhost:{a["port"]}/{page}); truncate -s $s $f; "
            + "echo \"$p\" | grep -q veyra-ok && echo \"$p\" | grep -qx $m; } && t=$(matchpathcon -n $f | cut -d: -f3) "
            + "&& case $t in httpd_*|public_content*|usr_t|etc_t) ;; *) false;; esac";
    }

    // The types may be a list with commas. A rule may name a range of ports.
    private static string PortLabelled(string port, string types, string proto = "tcp") =>
        $"semanage port -l | awk -v p={port} \"\\$1 ~ /^({types.Replace(',', '|')})$/ && \\$2 == \\\"{proto}\\\" {{ for (i=3; i<=NF; i++) {{ gsub(/,/, x, \\$i); n=split(\\$i, r, /-/); if (p>=r[1]+0 && p<=r[n]+0) f=1 }} }} END {{ exit !f }}\"";
}
