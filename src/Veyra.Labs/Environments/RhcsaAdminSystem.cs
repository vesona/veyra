namespace Veyra.Labs.Environments;

public static partial class RhcsaCatalog
{
    // The programs the tasks put on a server, the same on a simulated and a real one.
    // With "notes", a program writes down each of its starts, so that a check can tell a restart from a start with the server.
    internal static string ProgramScript(string name, string kind, bool notes = false) => kind == "memory" ? HoardScript(name)
        : "#!/bin/bash\n" + (notes ? $"echo \"$(cat /proc/sys/kernel/random/boot_id) $$\" >> /var/lib/{name}.starts\n" : "") + kind switch
    {
        "cpu" => $"# {name}: batch calculations\nwhile true; do :; done\n",
        "stubborn" => $"# {name}: old collector\ntrap \"\" TERM INT HUP\nwhile true; do sleep 5; done\n",
        "signal" => $"# {name}: bookkeeping daemon.\n# Send it SIGUSR1 and it writes a status report to /var/lib/{name}/report.txt\n"
            + $"trap 'echo \"status-report from {name} $(date +%F)\" > /var/lib/{name}/report.txt' USR1\nwhile true; do sleep 2; done\n",
        _ => $"# {name}: background worker\nwhile true; do sleep 30; done\n",
    };

    // One process that holds the memory itself, so that ps and top show it under the program's own name.
    private static string HoardScript(string name) => $"#!/usr/bin/python3\n# {name}: report cache\nimport signal\ncache = b\"x\" * (600 * 1024 * 1024)\nsignal.pause()\n";

    internal static string ProgramUnit(string name, string user) =>
        $"[Unit]\nDescription={name} service\n\n[Service]\nExecStart=/usr/local/bin/{name}\n" + (user == "root" ? "" : $"User={user}\n") + "\n[Install]\nWantedBy=multi-user.target\n";

    internal static string ErrorScript(string name, string code) => "#!/bin/bash\n"
        // Written to the service's own output, with a priority in front. A job this short can be gone before journald
        // has looked up which unit a logger line came from.
        + "echo \"<6>starting nightly synchronisation\"\n"
        + "echo \"<6>connected to the order database\"\n"
        + $"echo \"<3>synchronisation failed with error {code}: price list is locked\"\n"
        + "echo \"<6>finished\"\n";

    internal static string OneShotUnit(string name) =>
        $"[Unit]\nDescription={name} job\n\n[Service]\nType=oneshot\nExecStart=/usr/local/bin/{name}\n\n[Install]\nWantedBy=multi-user.target\n";

    internal static string OtherError(string code) => $"check stopped with error {code}: no answer";

    // Written to the system journal, which any account may do.
    internal static string JobScript(string name) => $"#!/bin/bash\n# {name}\nlogger -t {name} {name}-ran\n";

    private static string WriteFile(string path, string content, string mode = "644") =>
        $"mkdir -p \"$(dirname {path})\"\ncat > {path} <<\"VEYRA_END\"\n{content}VEYRA_END\nchmod {mode} {path}\n";

    // Operations and checks named rhcsa_system_*, as scripts for a real Rocky machine.
    private static string? SystemScript(string op, IReadOnlyDictionary<string, string> args)
    {
        string Arg(string name, string other = "") => args.GetValueOrDefault(name) ?? other;
        var name = Arg("name");
        var user = Arg("user", "root");
        static string Need(string package) => $"rpm -q {package} >/dev/null 2>&1 || dnf -y install {package}\n";
        return op switch
        {
            "rhcsa_system_user" => $"id {name} >/dev/null 2>&1 || useradd {name}\n",
            "rhcsa_system_program" => (Arg("notes") == "yes" ? $"rm -f /var/lib/{name}.starts\n" : "") + WriteFile("/usr/local/bin/" + name, ProgramScript(name, Arg("kind"), Arg("notes") == "yes"), "755")
                + (Arg("kind") == "signal" ? $"install -d -o {user} /var/lib/{name}\n" : "")
                + (Arg("start", "service") == "service"
                    ? WriteFile($"/etc/systemd/system/{name}.service", ProgramUnit(name, user)) + $"systemctl daemon-reload\nsystemctl enable --now {name}.service\n"
                    : Need("cronie") + $"systemctl enable --now crond\n{{ crontab -u {user} -l 2>/dev/null; echo \"@reboot /usr/local/bin/{name}\"; }} | crontab -u {user} -\n"
                        + $"runuser -u {user} -- nohup /usr/local/bin/{name} >/dev/null 2>&1 &\n"),
            "rhcsa_system_errors" => WriteFile("/usr/local/bin/" + name, ErrorScript(name, Arg("code")), "755")
                + WriteFile($"/etc/systemd/system/{name}.service", OneShotUnit(name)) + $"systemctl daemon-reload\nsystemctl enable --now {name}.service\n"
                // Another program has an error of its own in the journal.
                + (Arg("other").Length > 0 ? $"logger -t disk-watch -p daemon.err \"{OtherError(Arg("other"))}\"\n" : ""),
            // Somebody has set the journal to stay in memory, and nothing older is left on disk.
            // The old files go last: a journald that still keeps its journal on disk would make them again.
            "rhcsa_system_volatile_journal" => "rm -rf /etc/systemd/journald.conf.d\nprintf '[Journal]\\nStorage=volatile\\n' > /etc/systemd/journald.conf\nsystemctl restart systemd-journald\nrm -rf /var/log/journal/*\n",
            "rhcsa_system_script" => WriteFile("/usr/local/bin/" + name, JobScript(name), "755"),
            "rhcsa_system_crontab" => Need("cronie") + $"echo \"15 4 * * 0 /usr/bin/find /tmp -name \\\"*.tmp\\\" -delete\" | crontab -u {user} -\n",
            "rhcsa_system_stopped" => Need(Arg("unit") switch { "atd.service" => "at", "chronyd.service" => "chrony", _ => "tuned" }) + $"systemctl disable --now {Arg("unit")}\n",
            "rhcsa_system_tuned" => Need("tuned") + $"systemctl enable --now tuned\ntuned-adm profile {Arg("profile")}\n",
            _ => null,
        };
    }

    private static string? SystemCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        string Arg(string name) => args.GetValueOrDefault(name) ?? "";
        var (name, unit, path, user) = (Arg("name"), Arg("unit"), Arg("path"), Arg("user"));
        // The process of a program, whether a shell runs its script or it is named itself. The bracket keeps grep from finding itself.
        var running = name.Length > 1 ? $"ps -eo ni=,args= | grep -E \"/usr/local/bin/[{name[0]}]{name[1..]}( |$)\"" : "";
        var tables = $"{{ grep -v \"^[[:space:]]*#\" /var/spool/cron/{user} 2>/dev/null | sed \"s/^/{user} /\"; awk \"\\$1 !~ /^#/ && NF>6 && \\$6 == \\\"{user}\\\" {{u=\\$6; \\$6=\\\"\\\"; print u, \\$0}}\" /etc/crontab /etc/cron.d/* 2>/dev/null; }}";
        return type switch
        {
            "rhcsa_system_unit_off" => $"! systemctl is-active --quiet {unit} && ! systemctl is-enabled {unit} 2>/dev/null | grep -q ^enabled",
            "rhcsa_system_unit_on" => $"systemctl is-active --quiet {unit} && systemctl is-enabled --quiet {unit}",
            // With a user, that user's crontab must not start it again either, unless the program itself is gone.
            "rhcsa_system_no_process" => $"! {running} >/dev/null" + (user.Length > 0
                ? $" && ! {{ test -x \"/usr/local/bin/{name}\" && grep -v \"^[[:space:]]*#\" /var/spool/cron/{user} 2>/dev/null | grep -qF {name}; }}" : ""),
            // One start for each start of the server.
            "rhcsa_system_not_restarted" => $"test -s /var/lib/{name}.starts && ! cut -d\" \" -f1 /var/lib/{name}.starts | sort | uniq -d | grep -q .",
            // A plus sign stands for a blank here and in the next check.
            "rhcsa_system_file_has" => $"grep -qF -- \"{Spaced(Arg("text"))}\" {path}" + (Arg("owner").Length > 0 ? $" && test \"$(stat -c %U {path})\" = {Arg("owner")}" : ""),
            // Several texts are parted by commas.
            "rhcsa_system_file_lacks" => $"test -s {path} && ! grep -qF {string.Join(' ', Spaced(Arg("text")).Split(',').Select(t => $"-e \"{t}\""))} {path}",
            // One line with nothing but the program: a whole process list does not say which one it was.
            "rhcsa_system_file_names" => $"test \"$(grep -c . {path})\" = 1 && grep -qxE \"{NamesProgram(Arg("text"))}\" {path}",
            "rhcsa_system_nice" => $"{running} | awk \"\\$1 != {Arg("nice")} {{bad=1}} END {{exit bad || NR==0}}\"",
            "rhcsa_system_nice_report" => // A line with the number of a process the program has had, and its niceness.
                $"cut -d\" \" -f2 /var/lib/{name}.starts | while read p; do grep -w $p {path}; done | grep -qE \"(^|[[:space:]]){Arg("nice")}([[:space:]]|$)\"",
            "rhcsa_system_tuned" => $"systemctl is-enabled --quiet tuned && systemctl is-active --quiet tuned && tuned-adm active | grep -qx \"Current active profile: {(Arg("profile") == "recommended" ? "$(tuned-adm recommend 2>/dev/null)" : Arg("profile"))}\"",
            // Written to since the last start, so an old file that is only left there does not count.
            "rhcsa_system_journal_persistent" => "test -n \"$(find /var/log/journal -name system.journal -newermt \"$(uptime -s)\" 2>/dev/null)\"",
            // cron itself is not asked: the five fields are compared, with names of days read as numbers.
            "rhcsa_system_cron" => $"systemctl is-active --quiet crond && systemctl is-enabled --quiet crond && {tables} | grep -E \"{path}([^[:alnum:]_.-]|$)\" | grep -vE \"echo[[:space:]]+[^;&|]*{path}\" | "
                + CronTimes(Arg("minute"), Arg("hour"), Arg("days")),
            "rhcsa_system_cron_line" => $"{(Arg("runs") == "yes" ? "systemctl is-active --quiet crond && systemctl is-enabled --quiet crond && " : "")}{tables} | " + (Arg("minute").Length > 0 ? $"grep -F {path} | {CronTimes(Arg("minute"), Arg("hour"), Arg("days"))}" : $"grep -qF {path}"),
            "rhcsa_system_at" => "systemctl is-active --quiet atd && systemctl is-enabled --quiet atd && ( for job in $(atq | awk \"\\$NF == \\\"" + user + "\\\" && \\$5 ~ /^" + Arg("time")
                + ":/ {print \\$1}\"); do "
                // "within=day": the next time the clock shows this, not some later day.
                + (Arg("within") == "day" ? "t=\"$(atq | awk \"\\$1 == $job {print \\$2, \\$3, \\$4, \\$5, \\$6}\")\"; test $(date -d \"$t\" +%s) -le $(( $(date +%s) + 86400 )) || continue; " : "")
                // A job starts in the folder it was queued from. One its owner may not enter ends there.
                + "d=\"$(at -c $job | sed -n \"s/^cd \\(.*\\) || {$/\\1/p\")\"; runuser -u " + user + " -- sh -c \"cd $d\" 2>/dev/null || continue; at -c $job | grep -qF " + path + " && exit 0; body=\"$(grep -v \"^#!\" " + path + ")\"; test -n \"$body\" && case \"$(at -c $job)\" in *\"$body\"*) exit 0;; esac; done; exit 1 )",
            "rhcsa_system_timer" => TimerCheck(path, Arg("minutes"), Arg("user")),
            "rhcsa_system_chrony" => $"systemctl is-active --quiet chronyd && systemctl is-enabled --quiet chronyd && test \"$({TimeSources} | awk \"{{print \\$2}}\")\" = {Arg("server")}"
                + (Arg("dhcp") == "no" ? $" && {NoTimeFromDhcp}" : ""),
            "rhcsa_system_timezone" => $"test \"$(timedatectl show -p Timezone --value)\" = {Arg("zone")}",
            // The rule of allow and deny files, as crontab(1) and at(1) give it.
            // Nobody but this user and root: only an allow file does that, whoever else there is.
            "rhcsa_system_only_may" => $"test -e /etc/{Arg("tool")}.allow && ! grep -qvxE \"root|{user}|\" /etc/{Arg("tool")}.allow",
            "rhcsa_system_may" => MayCheck(user, Arg("tool") == "at" ? "at" : "cron", Arg("allowed") == "yes"),
            _ => null,
        };
    }

    // The program's name as people write it: alone, with its path or as its service, or as ps shows a script.
    internal static string NamesProgram(string name) => $"[[:space:]]*((/usr)?/bin/(bash|python3) )?(/usr/local/bin/)?{name}([.]service)?[[:space:]]*";

    // The one line must run at this minute and hour, any date, and on exactly these week days (0 is Sunday), however they are written.
    private static string CronTimes(string minute, string hour, string days)
    {
        var ends = days.Split('-');
        var mask = string.Concat(Enumerable.Range(0, 7).Select(d => d >= int.Parse(ends[0], System.Globalization.CultureInfo.InvariantCulture)
            && d <= int.Parse(ends[^1], System.Globalization.CultureInfo.InvariantCulture) ? '1' : '0'));
        var names = string.Concat(new[] { "sun", "mon", "tue", "wed", "thu", "fri", "sat" }.Select((n, i) => $"gsub(/{n}/,{i},d); "));
        return "awk \"{d=tolower(\\$6); " + names + "split(\\\"\\\", on); n=split(d, part, \\\",\\\"); "
            + "for (i=1; i<=n; i++) {p=part[i]; step=1; if (split(p, s, \\\"/\\\") == 2) {p=s[1]; step=s[2]+0} "
            + "if (p == \\\"*\\\") {a=0; b=6} else if (split(p, r, \\\"-\\\") == 2) {a=r[1]+0; b=r[2]+0} else {a=p+0; b=a} "
            + "for (k=a; k<=b; k+=step) on[k%7]=1} got=\\\"\\\"; for (k=0; k<7; k++) got = got (on[k] ? 1 : 0); "
            + $"if (\\$2 ~ /^[0-9]+$/ && \\$2+0 == {minute} && \\$3 ~ /^[0-9]+$/ && \\$3+0 == {hour} && \\$4 == \\\"*\\\" && \\$5 == \\\"*\\\" && got == \\\"{mask}\\\") ok++}} "
            + "END {exit ok != 1 || NR != 1}\"";
    }

    private static string MayCheck(string user, string tool, bool allowed)
    {
        var may = $"if test -e /etc/{tool}.allow; then grep -qx {user} /etc/{tool}.allow; elif test -e /etc/{tool}.deny; then ! grep -qx {user} /etc/{tool}.deny; else false; fi";
        return allowed ? may : $"! {{ {may}; }}";
    }

    // As systemctl show writes a time span: 60 minutes is "1h" and 1440 is "1d".
    private static string Span(int minutes) => string.Join(' ', new[] { (minutes / 1440, "d"), (minutes / 60 % 24, "h"), (minutes % 60, "min") }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1}{p.Item2}"));

    // Goes on only with a timer that starts with every start of the server ("static" and "enabled-runtime" do not), and names its service.
    // A service that stays active after its work is started once and never again.
    internal const string EnabledTimer = "test \"$(systemctl is-enabled $t)\" = enabled || continue; s=$(systemctl show $t -p Unit --value); "
        + "test \"$(systemctl show $s -p RemainAfterExit --value)\" = yes && continue; ";

    // The time sources chronyd reads, one line each: "chronyd -p" prints its file with everything that file includes, but not
    // the .sources files of a sourcedir. What DHCP offers is left out: a task that forbids it says dhcp=no.
    private const string TimeSources = "( c=\"$(chronyd -p 2>/dev/null)\"; echo \"$c\"; "
        + "for d in $(echo \"$c\" | awk \"\\$1 == \\\"sourcedir\\\" && \\$2 != \\\"/run/chrony-dhcp\\\" {print \\$2}\"); do cat $d/*.sources 2>/dev/null; done ) "
        + "| grep -iE \"^[[:space:]]*(server|pool|peer|refclock)[[:space:]]\"";

    // chronyd does not read the servers DHCP offers, or PEERNTP=no stops NetworkManager from writing them down.
    private const string NoTimeFromDhcp = "( ! chronyd -p | grep -q \"^sourcedir.*/run/chrony-dhcp\" || grep -qsE \"^[[:space:]]*PEERNTP=.?no.?$\" /etc/sysconfig/network )";

    // The runs of a week and more are compared, so that a timer that leaves out hours or days is not taken for one that never does.
    private static string TimerCheck(string path, string minutes, string user = "") =>
        "( for t in $(systemctl list-units --type=timer --state=active --plain --no-legend | awk \"{print \\$1}\"); do "
        + EnabledTimer
        + $"systemctl show $s -p ExecStart --value | grep -qF {path} || continue; "
        + (user == "root" ? "case \"$(systemctl show $s -p User --value)\" in \"\"|root) ;; *) continue;; esac; " : "")
        + $"m=$(systemctl show $t -p TimersMonotonic --value); echo \"$m\" | grep -qE \"OnUnit(Active|Inactive)USec={Span(int.Parse(minutes, System.Globalization.CultureInfo.InvariantCulture))} ;\" && echo \"$m\" | grep -qE \"On(Boot|Active|Startup)USec\" && exit 0; "
        + "for c in $(systemctl show $t -p TimersCalendar --value | sed -n \"s/.*OnCalendar=\\(.*\\) ; next.*/\\1/p\" | tr \" \" \"~\"); do "
        + "test \"$(TZ=UTC systemd-analyze calendar --iterations=" + Math.Max(40, 11520 / int.Parse(minutes, System.Globalization.CultureInfo.InvariantCulture)) + " \"$(echo $c | tr \"~\" \" \")\" | sed -n \"s/.*\\(Next elapse\\|Iter[a-z.]* #[0-9]*\\): \\(.*\\)/\\2/p\" | "
        + "date -f - +%s | awk \"NR>1 {print \\$1-p} {p=\\$1}\" | sort -u)\" = $((" + minutes + "*60)) && exit 0; done; done; exit 1 )";
}
