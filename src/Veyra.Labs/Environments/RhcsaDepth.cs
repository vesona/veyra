namespace Veyra.Labs.Environments;

// The depth tasks, which practise the other ways an objective can be asked, such as undoing something or starting
// from a different state: operations and checks named rhcsa_depth_*, as scripts for a real Rocky machine.
// A "+" in an argument stands for a space, and "x" in a schedule field for every value.
public static partial class RhcsaCatalog
{
    // The log the text tasks search, the same on a simulated and a real machine.
    internal static readonly string[] AuthLog =
    [
        "2026-12-01 08:11:02 sshd accepted user=amy from=10.0.4.17",
        "2026-12-01 08:14:40 sshd failed user=root from=203.0.113.9",
        "2026-12-01 09:02:13 sudo session user=amy from=10.0.4.17",
        "2026-12-02 01:30:55 sshd FAILED user=admin from=203.0.113.9",
        "2026-12-02 07:45:19 sshd accepted user=ben from=10.0.4.23",
        "2026-12-02 11:00:00 cron note: failed backups are reported by mail",
        "2026-12-02 23:58:41 sshd failed user=oracle from=198.51.100.200",
        "2026-12-03 06:10:07 sshd accepted user=amy from=10.0.4.17",
        "2026-12-03 06:10:09 sshd Failed user=ben from=10.0.4.23",
        "2026-12-03 12:20:31 sshd accepted user=failedover from=10.0.4.40",
    ];

    // Lines of sshd that report a failed sign-in, in any case of letters.
    internal const string FailedPattern = " sshd (failed|FAILED|Failed) ";

    private static string? DepthScript(string op, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        return op switch
        {
            "rhcsa_depth_folder" => $"install -d -m {args.GetValueOrDefault("mode", "755")} {A("path")}",
            "rhcsa_depth_file" => $"mkdir -p \"$(dirname {A("path")})\" && echo \"{A("text").Replace('+', ' ')}\" > {A("path")} && chown {A("owner")}: {A("path")} && chmod {A("mode")} {A("path")}",
            "rhcsa_depth_lines" => WriteFile(A("path"), string.Join('\n', A("lines").Split(',')).Replace('+', ' ') + "\n"),
            "rhcsa_depth_authlog" => WriteFile(A("path"), string.Join('\n', AuthLog) + "\n"),
            "rhcsa_depth_boolean_on" => $"setsebool -P {A("name")} on",
            "rhcsa_depth_port_label" => $"rpm -q policycoreutils-python-utils >/dev/null 2>&1 || dnf -y -q install policycoreutils-python-utils\nsemanage port -a -t {A("type")} -p tcp {A("port")}",
            // A service whose unit file is where packages put theirs, so that it can be masked.
            "rhcsa_depth_vendor_unit" => WriteFile("/usr/local/bin/" + A("name"), ProgramScript(A("name"), "worker"), "755")
                + WriteFile($"/usr/lib/systemd/system/{A("name")}.service", ProgramUnit(A("name"), "root")) + "systemctl daemon-reload\n",
            "rhcsa_depth_unit_off" => $"systemctl disable --now {A("unit")}",
            "rhcsa_depth_pack" => $"rpm -q {A("tool")} >/dev/null 2>&1 || dnf -y -q install {A("tool")}\n{A("tool")} -f {A("path")}",
            "rhcsa_depth_group" => $"dnf -y -q group install \"{A("name").Replace('-', ' ')}\"",
            // A repository on a server that does not exist, which dnf refuses to skip.
            "rhcsa_depth_dead_repo" => WriteFile(A("path"), $"[{A("id")}]\nname=Old tools\nbaseurl=http://old-mirror.invalid/tools\nenabled=1\ngpgcheck=0\nskip_if_unavailable=0\n"),
            "rhcsa_depth_old_mount" => $"mkdir -p {A("target")} && echo \"{A("source")} {A("target")} nfs defaults 0 0\" >> /etc/fstab && systemctl daemon-reload && mount {A("target")}",
            "rhcsa_depth_two_streams" => WriteFile(A("path"), TwoStreams, "755"),
            "rhcsa_depth_volume" => Script(VolumeSteps(args)),
            "rhcsa_depth_archive" => Script(ArchiveSteps(args)),
            "rhcsa_depth_context_rule" => "rpm -q policycoreutils-python-utils >/dev/null 2>&1 || dnf -y -q install policycoreutils-python-utils\n"
                + $"semanage fcontext -a -t {A("type")} \"{A("path")}(/.*)?\" && restorecon -R {A("path")}",
            "rhcsa_depth_sign_ins" => "rpm -q rsyslog >/dev/null 2>&1 || dnf -y -q install rsyslog\nsystemctl enable --now rsyslog\n" + Script(SignIns(A("name"), A("text"))),
            "rhcsa_depth_earlier_starts" => EarlierStarts(A("name"), A("older"), A("last")),
            // The same app published once more, so that what is installed is behind.
            "rhcsa_depth_flatpak_release" => $$"""
                set -e
                work=$(mktemp -d); app={{A("app")}}
                mkdir -p $work/files/bin $work/export
                printf "#!/bin/sh\necho new release\n" > $work/files/bin/${app##*.}
                chmod +x $work/files/bin/${app##*.}
                printf "[Application]\nname=$app\nruntime=org.example.Platform/x86_64/1\nsdk=org.example.Platform/x86_64/1\ncommand=${app##*.}\n" > $work/metadata
                flatpak build-export --disable-sandbox {{FlatpakWeb}} $work stable > /dev/null
                rm -rf $work
                """,
            _ => null,
        };
    }

    // Two starts of the machine, yesterday and the day before, in a journal file of their own. In each, the job reports an
    // error with its own code. Older starts are cleared away, so that these two come right before the one running now.
    private static string EarlierStarts(string job, string older, string last) => $$"""
        rpm -q systemd-journal-remote >/dev/null 2>&1 || dnf -y -q install systemd-journal-remote
        id=$(cat /etc/machine-id); folder=/var/log/journal/$id
        mkdir -p $folder; journalctl --flush; journalctl --rotate; journalctl --vacuum-time=1s >/dev/null 2>&1
        entry() {
          at=$((at + $5)); up=$((up + $5))
          printf "__REALTIME_TIMESTAMP=%s000000\n__MONOTONIC_TIMESTAMP=%s000000\n_BOOT_ID=%s\n_MACHINE_ID=%s\n_HOSTNAME=%s\n" $at $up $boot $id $(uname -n)
          printf "PRIORITY=%s\nSYSLOG_IDENTIFIER=%s\n_SYSTEMD_UNIT=%s\n_PID=812\n_TRANSPORT=stdout\nMESSAGE=%s\n\n" $1 $2 "$3" "$4"
        }
        start() {
          boot=$(tr -d - < /proc/sys/kernel/random/uuid); at=$(date -d "$1 days ago 02:00" +%s); up=1
          entry 5 kernel "" "Linux version $(uname -r)" 0
          entry 6 {{job}} {{job}}.service "starting nightly synchronisation" 41
          entry 3 {{job}} {{job}}.service "synchronisation failed with error $2: price list is locked" 9
          entry 6 {{job}} {{job}}.service finished 1
          entry 6 systemd init.scope "Reached target reboot.target - System Reboot." 30600
        }
        { start 2 {{older}}; start 1 {{last}}; } | /usr/lib/systemd/systemd-journal-remote -o $folder/earlier.journal - 2>/dev/null
        chown root:systemd-journal $folder/earlier.journal; chmod 640 $folder/earlier.journal; restorecon -R $folder
        systemctl start {{job}}.service
        journalctl -b -1 -q | grep -q {{last}}
        """;

    // A program that writes its results and its warnings to different streams.
    internal const string TwoStreams = "#!/bin/bash\nfor shelf in 1 2 3; do\n  echo \"shelf $shelf counted\"\n  echo \"warning: shelf $shelf has no label\" >&2\ndone\n";

    // One more volume in a group that is there already, mounted by /etc/fstab.
    internal static string[] VolumeSteps(IReadOnlyDictionary<string, string> args) =>
    [
        $"lvcreate -y -L {args["mib"]}M -n {args["volume"]} {args["group"]}",
        $"mkfs.{args["fs"]} /dev/{args["group"]}/{args["volume"]}",
        $"mkdir -p {args["folder"]}",
        $"echo \"/dev/mapper/{args["group"]}-{args["volume"]} {args["folder"]} {args["fs"]} defaults 0 0\" >> /etc/fstab",
        "systemctl daemon-reload",
        $"mount {args["folder"]}",
    ];

    // Packs a folder and deletes it, so that only the archive is left.
    internal static string[] ArchiveSteps(IReadOnlyDictionary<string, string> args) =>
    [
        $"tar -czf {args["archive"]} -C {args["parent"]} {args["folder"]}",
        $"rm -rf {args["parent"]}/{args["folder"]}",
    ];

    // Messages of a program, some of them private, which land in different log files.
    internal static string[] SignIns(string name, string text) =>
    [
        $"logger -p daemon.info -t {name} \"service ready\"",
        $"logger -p authpriv.notice -t {name} \"accepted user=amy\"",
        $"logger -p authpriv.notice -t {name} \"refused user=root ticket={text}\"",
        $"logger -p authpriv.notice -t other-app \"refused user=ben\"",
    ];

    private static string? DepthCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        switch (type)
        {
            case "rhcsa_depth_unit_masked":
                return $"test \"$(systemctl is-enabled {A("unit")} 2>/dev/null)\" = masked && ! systemctl is-active --quiet {A("unit")}";
            case "rhcsa_depth_line":
                return $"grep -qxF -- \"{A("text").Replace('+', ' ')}\" {A("path")}";
            // The lines in use that set a key, written "key = value", "key=value" or "key value". The last one wins.
            case "rhcsa_depth_setting":
                return $"test \"$({Settings(A("path"), A("key"))} | tail -n1)\" = \"{A("value").Replace('+', ' ')}\"";
            case "rhcsa_depth_no_setting":
                return $"test -s {A("path")} && ! {Settings(A("path"), A("key"))} | grep -q .";
            case "rhcsa_depth_dir":
                return $"test -d {A("path")}" + (args.TryGetValue("owner", out var owner) ? $" && test \"$(stat -c %U {A("path")})\" = {owner}" : "");
            case "rhcsa_depth_gone":
                return $"test ! -e {A("path")} && test ! -L {A("path")}";
            case "rhcsa_depth_content":
                return $"test -f {A("path")} && test \"$(cat {A("path")})\" = \"{A("text").Replace('+', ' ')}\""
                    + (args.TryGetValue("owner", out var by) ? $" && test \"$(stat -c %U {A("path")})\" = {by}" : "")
                    + (args.TryGetValue("mode", out var mode) ? $" && test \"$(stat -c %a {A("path")})\" = {mode}" : "");
            // Every file and folder under a folder has the mode asked for its kind.
            case "rhcsa_depth_tree_modes":
                return $"test -d {A("path")} && ! find {A("path")} -type d ! -perm {A("dirs")} | grep -q . && ! find {A("path")} -type f ! -perm {A("files")} | grep -q .";
            case "rhcsa_depth_failed_lines":
                return $"test \"$(cat {A("path")})\" = \"$(grep -E \"{FailedPattern}\" {A("source")})\"";
            case "rhcsa_depth_failed_addresses":
                return $"test \"$(cat {A("path")})\" = \"$(grep -E \"{FailedPattern}\" {A("source")} | sed \"s/.* from=//\" | sort -u)\"";
            case "rhcsa_depth_swap_volume":
                return $"d=$(readlink -f /dev/{A("group")}/{A("volume")}) && swapon --show=NAME --noheadings | while read -r n; do readlink -f $n; done | grep -qx $d";
            case "rhcsa_depth_vg_full":
                // "volumes": and no more than this many volumes share it.
                return $"test \"$(vgs --noheadings -o vg_free_count {A("group")} | tr -d \" \")\" = 0"
                    + (args.ContainsKey("volumes") ? $" && test \"$(vgs --noheadings -o lv_count {A("group")} | tr -d \" \")\" = {A("volumes")}" : "");
            case "rhcsa_depth_schedule":
                return Schedule(args);
            case "rhcsa_depth_at_gone":
                return $"! ( for job in $(atq | awk \"\\$NF == \\\"{A("user")}\\\" {{print \\$1}}\"); do at -c $job; done ) | grep -qF {A("path")}";
            case "rhcsa_depth_no_port_label":
                return $"l=$(semanage port -l) && ! echo \"$l\" | awk \"\\$1 == \\\"{A("type")}\\\" && \\$2 == \\\"tcp\\\"\" | grep -qw {A("port")}";
            case "rhcsa_depth_port_label":
                return $"semanage port -l | awk \"\\$1 == \\\"{A("type")}\\\" && \\$2 == \\\"tcp\\\"\" | grep -qw {A("port")}";
            case "rhcsa_depth_no_group":
                return $"! getent group {A("name")} >/dev/null";
            case "rhcsa_depth_mount_option":
                return $"findmnt -no OPTIONS {A("target")} | tr \",\" \"\\n\" | grep -qx {A("option")}";
            case "rhcsa_depth_repo_off":
                return $"grep -qx \"\\[{A("id")}\\]\" {A("path")} && r=$(dnf -q repolist --enabled) && ! echo \"$r\" | awk \"{{print \\$1}}\" | grep -qx {A("id")}";
            case "rhcsa_depth_packed":
                if (!args.ContainsKey("text")) return $"tar -tf {A("path")} >/dev/null";
                return $"test -f {A("path")} && test \"$({A("tool")} -dc {A("path")})\" = \"{A("text")}\"";
            case "rhcsa_depth_no_group_installed":
                return $"g=$(dnf -q group list --installed) && ! echo \"$g\" | grep -qx \" *{A("name").Replace('-', ' ')}\"";
            case "rhcsa_depth_lines_are":
                return $"test \"$(cat {A("path")})\" = \"$(printf \"%s\\n\" {string.Join(' ', A("lines").Split(',').Select(l => $"\"{l.Replace('+', ' ')}\""))})\"";
            case "rhcsa_depth_tree_owner":
                return $"test -d {A("path")} && ! find {A("path")} ! \\( -user {A("owner")} -group {A("group")} \\) | grep -q .";
            case "rhcsa_depth_no_volume":
                return $"vgs {A("group")} >/dev/null 2>&1 && ! lvs {A("group")}/{A("volume")} >/dev/null 2>&1";
            // The disk as a whole and its partitions, so either way of adding it counts.
            case "rhcsa_depth_group_on":
                return $"p=$(vgs --noheadings -o pv_name {A("group")} | tr -d \" \") && test -n \"$p\" && ! echo \"$p\" | grep -qv ^/dev/{A("disk")}";
            case "rhcsa_depth_timer_days":
                return TimerDays(args);
            case "rhcsa_depth_only_address":
                return $"test \"$(getent ahostsv4 {A("name")} | awk \"{{print \\$1}}\" | sort -u)\" = {A("address")}";
            case "rhcsa_depth_dhcp":
                return $"c=$(nmcli -g GENERAL.CONNECTION dev show {A("device")}) && test -n \"$c\" && test \"$(nmcli -g ipv4.method con show \"$c\")\" = auto "
                    + $"&& test -z \"$(nmcli -g ipv4.addresses con show \"$c\")\" && ip -4 -o addr show dev {A("device")} | grep -q dynamic";
            case "rhcsa_depth_flatpak_current" or "rhcsa_depth_flatpak_held":
                return $"i=$(flatpak info --system --show-commit {A("app")}) && o=$(flatpak info --system --show-origin {A("app")}) && n=$(flatpak remote-info --system --show-commit $o {A("app")}) "
                    + $"&& test $i {(type == "rhcsa_depth_flatpak_current" ? "=" : "!=")} $n";
            // The short name leads to the other machine, and the key of that name is one it accepts.
            case "rhcsa_depth_ssh_name":
                return $"test \"$(runuser -l student -c \"ssh -o BatchMode=yes -o StrictHostKeyChecking=no {A("alias")} uname -n\" | cut -d. -f1)\" = {A("host")} "
                    + $"&& runuser -l student -c \"ssh -F /dev/null -i .ssh/{A("key")} -o IdentitiesOnly=yes -o BatchMode=yes -o StrictHostKeyChecking=no student@{A("host")} true\" "
                    + $"&& runuser -l student -c \"ssh -v -o BatchMode=yes {A("alias")} true\" 2>&1 | grep -q \"Server accepts key: [^ ]*{A("key")} \"";
            case "rhcsa_depth_script_services":
                return ScriptServices(A("path"));
            case "rhcsa_depth_script_args":
                return ScriptArgs(A("path"));
            case "rhcsa_depth_script_accounts":
                return ScriptAccounts(A("path"));
            case "rhcsa_depth_script_copy":
                return ScriptCopy(A("path"));
            default:
                return null;
        }
    }

    private static string Settings(string path, string key) =>
        $"sed -nE \"s/^[[:space:]]*{key}([[:space:]]*=[[:space:]]*|[[:space:]]+)(.*[^[:space:]])[[:space:]]*$/\\2/p\" {path}";

    // Exactly one line for this program, whose five fields name the same minutes, hours and days as those asked for.
    private static string Schedule(IReadOnlyDictionary<string, string> args)
    {
        var (user, path) = (args["user"], args["path"]);
        var tables = $"{{ grep -v \"^[[:space:]]*#\" /var/spool/cron/{user} 2>/dev/null | sed \"s/^/{user} /\"; awk \"\\$1 !~ /^#/ && NF>6 && \\$6 == \\\"{user}\\\" {{u=\\$6; \\$6=\\\"\\\"; print u, \\$0}}\" /etc/crontab /etc/cron.d/* 2>/dev/null; }}";
        var names = string.Concat(new[] { "sun", "mon", "tue", "wed", "thu", "fri", "sat" }.Select((n, i) => $"gsub(/{n}/,{i},t); "))
            + string.Concat(new[] { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" }.Select((n, i) => $"gsub(/{n}/,{i + 1},t); "));
        // Once one of the two day fields is limited, the other must be a star: cron runs a job when either of them fits.
        var star = (args["dow"] != "x" && args["dom"] == "x" ? " && $4 ~ /^[*]/" : "") + (args["dom"] != "x" && args["dow"] == "x" ? " && $6 ~ /^[*]/" : "");
        // set(t,lo,hi) writes the values a field names as a string of 0 and 1.
        var expand = "awk \"function set(t,lo,hi,   n,part,i,s,r,a,b,step,k,on,out) {t=tolower(t); " + names
            + "n=split(t,part,\\\",\\\"); for (i=1; i<=n; i++) {step=1; p=part[i]; if (split(p,s,\\\"/\\\")==2) {p=s[1]; step=s[2]+0} "
            + "if (p==\\\"*\\\" || p==\\\"x\\\") {a=lo; b=hi} else if (split(p,r,\\\"-\\\")==2) {a=r[1]+0; b=r[2]+0} else {a=p+0; b=a; if (step>1) b=hi} "
            + "for (k=a; k<=b; k+=step) on[hi==7 ? k%7 : k]=1} for (k=lo; k<=(hi==7 ? 6 : hi); k++) out=out (on[k] ? 1 : 0); return out} "
            + "{ok += set($2,0,59) == set(m,0,59) && set($3,0,23) == set(h,0,23) && set($4,1,31) == set(dm,1,31) "
            + "&& set($5,1,12) == set(mo,1,12) && set($6,0,7) == set(dw,0,7)" + star + "} END {exit ok != 1 || NR != 1}\"";
        expand = expand.Replace("$2", "\\$2", StringComparison.Ordinal).Replace("$3", "\\$3", StringComparison.Ordinal).Replace("$4", "\\$4", StringComparison.Ordinal)
            .Replace("$5", "\\$5", StringComparison.Ordinal).Replace("$6", "\\$6", StringComparison.Ordinal);
        var values = $" -v m={args["minute"]} -v h={args["hour"]} -v dm={args["dom"]} -v mo={args["month"]} -v dw={args["dow"]}";
        return $"systemctl is-active --quiet crond && systemctl is-enabled --quiet crond && {tables} | grep -F {path} | " + expand.Insert(3, values);
    }

    // An enabled timer that starts this program at one time of day on these days of the week, and catches up after a stop.
    private static string TimerDays(IReadOnlyDictionary<string, string> args)
    {
        var due = string.Join(' ', DaysOf(args["days"]).Select(d => $"{d}-{args["time"]}:00"));
        return "( for t in $(systemctl list-units --type=timer --state=active --plain --no-legend | awk \"{print \\$1}\"); do "
            + EnabledTimer + "test -z \"$(systemctl show $t -p TimersMonotonic --value)\" || continue; "
            + $"systemctl show $s -p ExecStart --value | grep -qF {args["path"]} || continue; test \"$(systemctl show $t -p Persistent --value)\" = yes || continue; "
            + "test \"$(systemctl show $t -p TimersCalendar --value | sed -n \"s/.*OnCalendar=\\(.*\\) ; next.*/\\1/p\" | while read -r c; do "
            + "systemd-analyze calendar --iterations=14 \"$c\" | sed -n \"s/.*\\(Next elapse\\|Iteration #[0-9]*\\): \\(.*\\)/\\2/p\"; done | "
            + $"while read -r w; do date -d \"$w\" +%u-%H:%M:%S; done | sort -u | tr \"\\n\" \" \")\" = \"{due} \" && exit 0; done; exit 1 )";
    }

    // "1-5" as the days it names, Monday being 1.
    internal static IEnumerable<int> DaysOf(string days)
    {
        var ends = days.Split('-').Select(d => int.Parse(d, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        return Enumerable.Range(ends[0], ends[^1] - ends[0] + 1);
    }

    // A list with a comment, an empty line, two running services and one that exists and is stopped. Its state "static" and the other
    // name of journald's process refuse scripts that ask whether a service is enabled or look for its process.
    private static string ScriptServices(string path) =>
        $"test -x {path} && f=$(mktemp) && printf \"%s\\n\" \"# core\" systemd-journald \"\" rescue sshd > $f && o=$({path} $f 2>/dev/null); r=$?; "
        + $"printf \"%s\\n\" systemd-journald sshd > $f; p=$({path} $f 2>/dev/null); s=$?; rm -f $f; "
        + "test \"$o\" = \"$(printf \"%s\\n\" \"systemd-journald: up\" \"rescue: down\" \"sshd: up\")\" && test $r != 0 "
        + "&& test \"$p\" = \"$(printf \"%s\\n\" \"systemd-journald: up\" \"sshd: up\")\" && test $s = 0";

    // The script is given sizes to judge; what it prints and how it ends without a path are read.
    private static string ScriptArgs(string path) =>
        $"test -x {path} && d=$(mktemp -d) && head -c 2048 /dev/zero > $d/big && head -c 10 /dev/zero > $d/small && head -c 1024 /dev/zero > $d/edge && cp $d/small \"$d/a b\" && ln -s big $d/link "
        + $"&& o=$({path} $d/small $d/edge $d/big \"$d/a b\" $d/link $d/none 2>/dev/null); u=$({path} 2>/dev/null); e=$?; rm -rf $d; "
        + "test \"$o\" = \"$(printf \"%s\\n\" \"small: small\" \"edge: small\" \"big: large\" \"a b: small\" \"link: large\" \"none: missing\")\" && test $e = 1 && test -z \"$u\"";

    // A list the script has not seen: one account that is there, in another group, and one that is not. Both go again, their groups too.
    private static string ScriptAccounts(string path)
    {
        const string Clean = "for u in vqa vqb; do userdel -r $u; groupdel $u; done >/dev/null 2>&1";
        const string Groups = "tr \" \" \"\\n\" | grep -qx";
        return $"{Clean}; test -x {path} && getent group trainees >/dev/null && printf \"%s\\n\" vqa vqb > /tmp/.vq && useradd -G users vqa >/dev/null 2>&1; "
            + $"{path} /tmp/.vq >/dev/null 2>&1; r=$?; {path} /tmp/.vq >/dev/null 2>&1; s=$?; test $r = 0 && test $s = 0 "
            + $"&& id -nG vqa | {Groups} trainees && id -nG vqa | {Groups} users && id -nG vqa | {Groups} vqa && id -nG vqb | {Groups} trainees; x=$?; "
            + $"{Clean}; {path} </dev/null >/dev/null 2>&1; y=$?; rm -f /tmp/.vq; test $x = 0 && test $y != 0";
    }

    private static string ScriptCopy(string path) =>
        $"test -x {path} && d=$(mktemp -d) && mkdir $d/in $d/none && echo one > $d/in/a.conf && echo two > $d/in/b.txt && echo three > $d/in/c.conf "
        + $"&& o=$({path} $d/in $d/out 2>/dev/null); r=$?; test $r = 0 && test \"$o\" = 2 && test \"$(ls $d/out | tr \"\\n\" \" \")\" = \"a.conf c.conf \" "
        + $"&& test \"$(cat $d/out/c.conf)\" = three && test \"$({path} $d/none $d/out 2>/dev/null)\" = 0 "
        + $"&& ! {path} $d/in/b.txt $d/out2 >/dev/null 2>&1 && ! {path} $d/nowhere $d/out2 >/dev/null 2>&1; x=$?; rm -rf $d; test $x = 0";
}
