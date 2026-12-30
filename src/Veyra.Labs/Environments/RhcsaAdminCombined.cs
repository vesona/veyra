using System.Globalization;

namespace Veyra.Labs.Environments;

// The combined tasks, which join several areas: operations and checks named rhcsa_combined_*, as scripts for a real
// Rocky machine. A "+" in an argument stands for a space, which an argument may not hold.
public static partial class RhcsaCatalog
{
    // A small report that adds one dated line to a file each time it runs.
    internal static string ReportScript(string log, string text) => $"#!/bin/bash\necho \"$(date +%F) {text.Replace('+', ' ')}\" >> {log}\n";

    // A crontab line for every day ("0-6") or for a range of week days.
    internal static string CronLine(string minute, string hour, string days, string path) =>
        $"{minute} {hour} * * {(days == "0-6" ? "*" : days)} {path}";

    private static string? CombinedScript(string op, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        static string Cron() => "rpm -q cronie >/dev/null 2>&1 || dnf -y -q install cronie\n";
        return op switch
        {
            "rhcsa_combined_folder" => $"install -d -m 755 {A("path")}",
            "rhcsa_combined_script" => WriteFile(A("path"), ReportScript(A("log"), A("text")), A("mode")),
            "rhcsa_combined_logfile" => $"mkdir -p \"$(dirname {A("path")})\" && echo \"{A("text").Replace('+', ' ')}\" > {A("path")} && chown {A("owner")}:{A("owner")} {A("path")} && chmod 644 {A("path")}",
            "rhcsa_combined_crontab" => Cron() + $"{{ crontab -u {A("user")} -l 2>/dev/null; echo \"{CronLine(A("minute"), A("hour"), A("days"), A("path"))}\"; }} | crontab -u {A("user")} -",
            "rhcsa_combined_crond_off" => Cron() + "systemctl disable --now crond",
            "rhcsa_combined_sudo" => $"echo \"{A("user")} ALL=(ALL) NOPASSWD: {A("command")}\" > /etc/sudoers.d/{A("user")} && chmod 440 /etc/sudoers.d/{A("user")} && visudo -c >/dev/null",
            "rhcsa_combined_at" => $"rpm -q at >/dev/null 2>&1 || dnf -y -q install at\nsystemctl enable --now atd\necho {A("path")} | runuser -u {A("user")} -- at {A("time")}",
            _ => null,
        };
    }

    private static string? CombinedCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        // Every job line of one account, whichever table it stands in, each with the account first.
        string Jobs(string user) =>
            $"{{ grep -Ev \"^[[:space:]]*(#|$|[A-Za-z_]+[[:space:]]*=)\" /var/spool/cron/{user} 2>/dev/null | sed \"s/^/{user} /\"; "
            + $"awk \"\\$1 !~ /^#/ && NF>6 && \\$6 == \\\"{user}\\\" {{u=\\$6; \\$6=\\\"\\\"; print u, \\$0}}\" /etc/crontab /etc/cron.d/* 2>/dev/null; }}";
        // Starts a service and waits for its work to end.
        static string Restart(string unit) =>
            $"systemctl daemon-reload; systemctl restart {unit} >/dev/null 2>&1; "
            + $"for i in $(seq 30); do s=$(systemctl show {unit} -p SubState --value); test \"$s\" != running && test \"$s\" != start && break; sleep 1; done";
        switch (type)
        {
            case "rhcsa_combined_group_folder":
                var (path, group) = (A("path"), A("group"));
                // "mode" is for a ticket that leaves no choice, such as one that rules out the sticky bit.
                var exact = args.GetValueOrDefault("mode") is { } mode ? $"&& test $m = {mode} " : "";
                return $"test -d {path} && test \"$(stat -c \"%U %G\" {path})\" = \"root {group}\" && test -g {path} && m=$(stat -c %a {path}) {exact}"
                    + $"&& test $((0$m & 7)) = 0 && test $((0$m & 070)) = 56 && rm -f {path}/.veyra-check && runuser -u {A("member")} -- touch {path}/.veyra-check "
                    + $"&& test \"$(stat -c %G {path}/.veyra-check)\" = {group}; r=$?; rm -f {path}/.veyra-check; test $r = 0"
                    // The mode does not show who else was let in by an access control list.
                    + $" && ! getfacl -cp {path} 2>/dev/null | grep -E \"^(user|group):[^:]+:\" | grep -qv \"^group:{group}:\"";
            case "rhcsa_combined_private":
                return $"test -d {A("path")} && test \"$(stat -c %U {A("path")})\" = {A("owner")} && m=$(stat -c %a {A("path")}) && test $((0$m & 077)) = 0 && test $((0$m & 0700)) = 448";
            case "rhcsa_combined_not_world_writable":
                return $"test -e {A("path")} && ! find {A("path")} ! -type l -perm -o+w | grep -q .";
            case "rhcsa_combined_no_cron":
                return $"! {Jobs(A("user"))} | grep -qF {A("path")}";
            case "rhcsa_combined_no_jobs":
                return $"! {Jobs(A("user"))} | grep -q . && ! atq | awk \"\\$NF == \\\"{A("user")}\\\"\" | grep -q .";
            case "rhcsa_combined_cron_runs":
                // The command cron would run is run as the account, from its home as cron does, and the file has to grow.
                // With "from", a line added to that file on serverb has to arrive in it, and a line put into the file here has to stay.
                var (user, file) = (A("user"), A("file"));
                var (before, arrived) = args.TryGetValue("from", out var report)
                    ? ($"m=veyra-mark-$$; k=; test -f {file} && k=veyra-kept-$$ && echo $k >> {file}; {OnPeer} \"echo $m >> {report}\"; ", $"; grep -q $m {file} 2>/dev/null && grep -q \"^$k\" {file}; r=$?; {OnPeer} \"sed -i /$m/d {report}\"; sed -i -e /$m/d -e /veyra-kept-$$/d {file}; test $r = 0") : ("", "");
                return before + $"c=$({Jobs(user)} | grep -F {A("path")} | head -n1 | awk \"{{if (\\$2 ~ /^@/) \\$1=\\$2=\\\"\\\"; else \\$1=\\$2=\\$3=\\$4=\\$5=\\$6=\\\"\\\"; print}}\"); "
                    + $"test -n \"$c\" && n=$(cat {file} 2>/dev/null | wc -l) && runuser -u {user} -- /bin/sh -c \"cd; $c\" >/dev/null 2>&1 </dev/null; test -n \"$c\" && test \"$(cat {file} 2>/dev/null | wc -l)\" -gt \"$n\"" + arrived;
            case "rhcsa_combined_no_login":
                return $"e=$(getent shadow {A("user")} | cut -d: -f8); getent passwd {A("user")} >/dev/null && {{ "
                    + (args.GetValueOrDefault("key") == "yes" ? "" : $"getent shadow {A("user")} | cut -d: -f2 | grep -q \"^!\" || ")
                    + $"getent passwd {A("user")} | grep -Eq \":(/usr)?(/sbin/nologin|/bin/false)$\" || {{ test -n \"$e\" && test \"$e\" -le $(($(date +%s) / 86400)); }}; }}";
            case "rhcsa_combined_shell":
                return $"getent passwd {A("user")} | cut -d: -f7 | grep -Eq \"^(/usr)?/bin/{A("name")}$\"";
            case "rhcsa_combined_backup":
                var (archive, source) = (A("archive"), A("source"));
                // "as=service": the unit itself names the account.
                return (args.GetValueOrDefault("as") == "service" ? $"test \"$(systemctl show {A("unit")} -p User --value)\" = {A("user")} && " : "") + $"{{ rm -f {archive}; " + Restart(A("unit")) + $"; test \"$(stat -c %U {archive} 2>/dev/null)\" = {A("user")} && l=$(tar -tzf {archive}) "
                    + $"&& for f in $(find {source} -type f); do r=${{f#{source}/}}; echo \"$l\" | grep -q \"$r$\" || exit 1; done; }}";
            case "rhcsa_combined_logs":
                return "since=$(date \"+%Y-%m-%d %H:%M:%S\"); " + Restart(A("unit"))
                    + $"; journalctl --sync; journalctl --since \"$since\" | grep -qF -- \"{A("text")}\"";
            case "rhcsa_combined_daily":
                // A day counted from the last run is written "1d" by systemctl, not in minutes.
                var every = TimerCheck(A("path"), 1440.ToString(CultureInfo.InvariantCulture));
                return $"{every} || {every.Replace("USec=1440min ;", "USec=1d ;", StringComparison.Ordinal)}";
            default:
                return null;
        }
    }
}
