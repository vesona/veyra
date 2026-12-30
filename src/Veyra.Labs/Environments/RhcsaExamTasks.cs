using System.Text;

namespace Veyra.Labs.Environments;

/// <summary>
/// The hardest mock exam: a server that somebody left half finished. Each operation and check is one script, named
/// rhcsa_exam_*, with its arguments written {name}. A real Rocky machine runs it as root. The simulated machine runs the
/// same script in its own shell, except for the few checks that Simulated/Rhcsa/SimRhcsaExamTasks.cs answers itself.
/// </summary>
public static partial class RhcsaCatalog
{
    private const string ExamPrefix = "rhcsa_exam_";

    // The simulator answers these two itself, from what it knows about crontabs and timers.
    internal const string ExamCron = "rhcsa_exam_cron";
    internal const string ExamTimer = "rhcsa_exam_timer";

    /// <summary>The script of an exam operation or check with its arguments filled in, or null for any other name.</summary>
    internal static string? ExamScript(string name, IReadOnlyDictionary<string, string> args)
    {
        if (!name.StartsWith(ExamPrefix, StringComparison.Ordinal)) return null;
        if ((ExamSetUps.GetValueOrDefault(name) ?? ExamChecks.GetValueOrDefault(name)) is not { } script) return null;
        var filled = new StringBuilder(script);
        foreach (var (key, value) in args) filled.Replace("{" + key + "}", value);
        return filled.ToString();
    }

    private static string? ExamOperation(string op, IReadOnlyDictionary<string, string> args) => ExamSetUps.ContainsKey(op) ? "set -e\n" + ExamScript(op, args) : null;

    private static string? ExamCheck(string type, IReadOnlyDictionary<string, string> args) => ExamChecks.ContainsKey(type) ? ExamScript(type, args) : null;

    private static readonly Dictionary<string, string> ExamSetUps = new(StringComparer.Ordinal)
    {
        // One volume group over the whole first disk, with no room left: one volume to keep and one that is not needed.
        ["rhcsa_exam_full_group"] = """
            wipefs -a /dev/vdb
            parted -s /dev/vdb mklabel gpt mkpart data 1MiB 100% set 1 lvm on
            udevadm settle
            vgcreate -y {group} /dev/vdb1
            lvcreate -y -W y -n {keep} -L 1G {group}
            lvcreate -y -W y -n {spare} -l 100%FREE {group}
            mkfs.xfs /dev/{group}/{keep}
            mkfs.xfs /dev/{group}/{spare}
            mkdir -p /srv/{keep} /srv/{spare}
            echo '/dev/mapper/{group}-{keep} /srv/{keep} xfs defaults 0 0' >> /etc/fstab
            echo '/dev/mapper/{group}-{spare} /srv/{spare} xfs defaults 0 0' >> /etc/fstab
            systemctl daemon-reload
            mount /srv/{keep}
            mount /srv/{spare}
            echo 'Keep this file. It was here before you started.' > /srv/{keep}/index.db
            echo 'These pages can be made again at any time.' > /srv/{spare}/README
            """,
        // One partition in the middle of the second disk, with a small gap before it and a large one after it.
        ["rhcsa_exam_middle_partition"] = """
            wipefs -a /dev/vdc
            parted -s /dev/vdc mklabel gpt mkpart data 801MiB 1301MiB
            udevadm settle
            mkfs.xfs -L {label} /dev/vdc1
            """,
        // A web server whose site lies on a share that is not mounted. It is neither running nor enabled.
        ["rhcsa_exam_site"] = """
            mkdir -p {root}
            sed -i 's/^Listen .*/Listen {port}/' /etc/httpd/conf/httpd.conf
            echo 'ServerName localhost' > /etc/httpd/conf.d/00-name.conf
            printf 'DocumentRoot "%s"\n<Directory "%s">\n    Require all granted\n</Directory>\n' {root} {root} > /etc/httpd/conf.d/site.conf
            """,
        ["rhcsa_exam_default_zone"] = """
            firewall-cmd --set-default-zone={zone}
            """,
        // A connection that comes first at every start, before any new one.
        ["rhcsa_exam_first_choice"] = """
            nmcli con mod {name} connection.autoconnect-priority {priority}
            """,
        ["rhcsa_exam_hosts_line"] = """
            echo '{address} {first} {second}' >> /etc/hosts
            """,
        // An automatic mount that was begun: the wrong file name, a wrong path in the map, and the service off.
        ["rhcsa_exam_begun_autofs"] = """
            echo '{parent} /etc/auto.{map}' > /etc/auto.master.d/{map}
            echo '{key} -fstype=nfs4,rw serverb:{wrong}' > /etc/auto.{map}
            systemctl disable --now autofs
            """,
        // An account whose numbers somebody else needs, with files at home and in one more place.
        ["rhcsa_exam_numbered_user"] = """
            groupadd -g {id} {name}
            useradd -u {id} -g {name} {name}
            mkdir -p /var/lib/{name}/2026
            echo 'scan 1' > /var/lib/{name}/index
            echo 'scan 2' > /var/lib/{name}/2026/december
            echo 'notes' > /home/{name}/notes.txt
            chown -R {name}:{name} /var/lib/{name} /home/{name}
            """,
        // A sudo rule in a file that sudo skips because of the dot in its name.
        ["rhcsa_exam_skipped_rule"] = """
            echo '%{group} ALL=(root) NOPASSWD: /usr/bin/systemctl restart {unit}' > /etc/sudoers.d/{file}
            chmod 440 /etc/sudoers.d/{file}
            """,
        // A job that needs two files in /etc/{name}. One is gone, and the backup that has it also has an old copy of the other.
        ["rhcsa_exam_feed"] = """
            useradd -r -s /sbin/nologin {name}
            mkdir -p /etc/{name} /var/lib/{name}
            printf 'North pier\nLighthouse\nEast lock\nMill basin\n' > /etc/{name}/stations.list
            echo 'SOURCE=quay-2' > /etc/{name}/feed.conf
            chown -R {name}:{name} /etc/{name} /var/lib/{name}
            chmod 640 /etc/{name}/stations.list /etc/{name}/feed.conf
            tar -cjf /root/{name}-etc.tar.bz2 -C / etc/{name}
            rm /etc/{name}/stations.list
            echo 'SOURCE=quay-7' > /etc/{name}/feed.conf
            cat > /usr/local/bin/{name}-feed <<'EOF'
            #!/bin/bash
            # Writes the number of stations and where their data comes from.
            for file in /etc/{name}/feed.conf /etc/{name}/stations.list; do
                if [ ! -r $file ]; then
                    echo "<3>{name}-feed: cannot read $file"
                    exit 1
                fi
            done
            . /etc/{name}/feed.conf
            echo "$(wc -l < /etc/{name}/stations.list) stations from $SOURCE" > /var/lib/{name}/status
            EOF
            chmod 755 /usr/local/bin/{name}-feed
            printf '[Unit]\nDescription={name} feed\n\n[Service]\nType=oneshot\nUser={name}\nExecStart=/usr/local/bin/{name}-feed\n' > /etc/systemd/system/{name}-feed.service
            systemctl daemon-reload
            systemctl start {name}-feed.service || true
            """,
        // A group whose members come in three ways: named in the group, by their own main group, and both.
        ["rhcsa_exam_crew"] = """
            groupadd {group}
            useradd -g {group} arno
            useradd -G {group} betje
            useradd -G {group} coen
            useradd -g {group} dirk
            usermod -aG {group} dirk
            """,
        // Only root may use at.
        ["rhcsa_exam_at_allow"] = """
            echo root > /etc/at.allow
            """,
        // Files of an account that is gone, between files of others.
        ["rhcsa_exam_orphans"] = """
            useradd -u {id} leaver
            mkdir -p {root}/2024 {root}/2025/spring
            echo a > {root}/2024/quay.csv
            echo b > {root}/2024/pilots.csv
            echo c > {root}/2025/spring/tides.csv
            echo d > {root}/2025/spring/wind.csv
            echo e > {root}/2025/plan.txt
            chown leaver:users {root}/2024/quay.csv {root}/2025/spring/tides.csv {root}/2025/plan.txt
            chown {heir}:{heir} {root}/2024/pilots.csv
            userdel -r leaver
            """,
        // A key pair under a name of its own. serverb does not know it yet.
        ["rhcsa_exam_named_key"] = """
            runuser -l {user} -c 'mkdir -p -m 700 .ssh; ssh-keygen -q -t ed25519 -N "" -f .ssh/{name}'
            """,
        // A good repository on the disc, and a line in dnf's own settings that hides one package.
        ["rhcsa_exam_hidden_package"] = """
            for part in BaseOS AppStream; do
                printf '[disc-%s]\nname=Rocky disc %s\nbaseurl=file://{at}/%s\nenabled=1\ngpgcheck=1\ngpgkey=file:///etc/pki/rpm-gpg/RPM-GPG-KEY-Rocky-10\n' $part $part $part > /etc/yum.repos.d/disc-$part.repo
            done
            echo 'excludepkgs={name}*,{unwanted}*' >> /etc/dnf/dnf.conf
            """,
    };

    private static readonly Dictionary<string, string> ExamChecks = new(StringComparer.Ordinal)
    {
        // The partition that was there: the same place, the same size and the same file system.
        ["rhcsa_exam_partition_kept"] = """
            test "$(lsblk -bnro START,SIZE,LABEL /dev/{disk} | grep " {label}$")" = "1640448 524288000 {label}"
            """,
        // The restarted server got there by itself, whatever told it to.
        ["rhcsa_exam_reached"] = """
            systemctl is-active --quiet {target} && ! systemctl is-active --quiet rescue.target
            """,
        // The package is in the repositories, and dnf still leaves it out.
        ["rhcsa_exam_still_refused"] = """
            test -z "$(dnf -q repoquery {name} 2>/dev/null)" && test -n "$(dnf -q --disableexcludes=all repoquery {name} 2>/dev/null)"
            """,
        // The kernel fills the swap with the highest priority first.
        ["rhcsa_exam_swap_first"] = """
            swapon --show=PRIO,NAME --noheadings | sort -nr | head -n1 | grep -q "/dev/{disk}"
            """,
        ["rhcsa_exam_mount_option"] = """
            ls {folder}/. >/dev/null 2>&1; findmnt -no OPTIONS {folder} | tail -n1 | tr "," "\n" | grep -qx {option}
            """,
        ["rhcsa_exam_one_disk"] = """
            test "$(pvs --noheadings -o pv_name,vg_name | grep -cw {group})" = 1
            """,
        ["rhcsa_exam_on_offer"] = """
            test -n "$(dnf -q repoquery {name} 2>/dev/null)"
            """,
        // The first line that names the host is the one that counts.
        ["rhcsa_exam_host_is"] = """
            getent hosts {name} | head -n1 | grep -q "^{address} "
            """,
        ["rhcsa_exam_owner"] = """
            test -d {path} && test -z "$(find {path} ! -user {user} -o ! -group {group})"
            """,
        ["rhcsa_exam_primary_group"] = """
            test "$(id -gn {user})" = {group}
            """,
        // The job works, with the file back as it was and the newer setting untouched.
        ["rhcsa_exam_feed_runs"] = """
            rm -f /var/lib/{name}/status; systemctl restart {name}-feed.service; test "$(cat /var/lib/{name}/status)" = "4 stations from quay-7"
            """,
        ["rhcsa_exam_feed_file"] = """
            test "$(stat -c "%U %G %a" /etc/{name}/stations.list)" = "{name} {name} 640"
            """,
        ["rhcsa_exam_crew_counted"] = """
            p={path}; test -x $p && test "$(runuser -u student -- $p {group} student)" = "$(printf "%s\n" "{group}: 4" "student: 1")" && runuser -u student -- $p {group} >/dev/null
            """,
        ["rhcsa_exam_crew_unknown"] = """
            p={path}; test -x $p && out=$($p no-such-group {group} 2>/dev/null); test $? = 1 && test "$out" = "$(printf "%s\n" "no-such-group: unknown" "{group}: 4")"
            """,
        ["rhcsa_exam_crew_usage"] = """
            p={path}; test -x $p && out=$($p 2>/dev/null); test $? = 2 && test -z "$out" && $p 2>&1 | grep -qi "usage"
            """,
        ["rhcsa_exam_orphans_listed"] = """
            test "$(sed "/^ *$/d" {file} | sort)" = "$(printf "%s\n" {root}/2024/quay.csv {root}/2025/plan.txt {root}/2025/spring/tides.csv)"
            """,
        ["rhcsa_exam_orphans_given"] = """
            cd {root} && test -z "$(find . -nouser)" && test "$(stat -c "%U %G" 2024/quay.csv 2025/plan.txt 2025/spring/tides.csv | sort -u)" = "{heir} users" && test "$(stat -c %U 2024 2025 2025/spring/wind.csv | sort -u)" = root
            """,
        // Every start in one week, worked out from the fields: exactly these minutes, hours and days, and no others.
        [ExamCron] = """
            systemctl is-active -q crond && systemctl is-enabled -q crond && {
            { crontab -u {user} -l 2>/dev/null; awk "\$6 == \"{user}\" {\$6 = \"\"; print}" /etc/crontab /etc/cron.d/* 2>/dev/null; } | python3 -c "
            import re, sys
            names = dict(zip(\"sun mon tue wed thu fri sat\".split(), range(7)))
            def field(text, low, high):
                found = set()
                for part in text.lower().split(\",\"):
                    part = re.sub(\"[a-z]{3}\", lambda m: str(names.get(m.group(), m.group())), part)
                    span, _, step = part.partition(\"/\")
                    ends = [low, high] if span == \"*\" else [int(n) for n in span.split(\"-\")]
                    last = ends[-1] if len(ends) > 1 or not step else high
                    found |= set(range(ends[0], last + 1, int(step or 1)))
                return found
            def starts(minutes, hours, days):
                return {(d % 7, h, m) for d in days for h in hours for m in minutes}
            runs = set()
            for line in sys.stdin:
                words = line.split()
                if len(words) > 5 and not words[0].startswith(\"#\") and \"{path}\" in line:
                    if words[2:4] != [\"*\", \"*\"]: sys.exit(1)
                    runs |= starts(field(words[0], 0, 59), field(words[1], 0, 23), field(words[4], 0, 6 if words[4] == \"*\" else 7))
            wanted = starts(field(\"{minutes}\", 0, 59), field(\"{hours}\", 0, 23), field(\"{days}\", 0, 6))
            sys.exit(runs != wanted)
            "
            }
            """,
        // An enabled, running timer for the unit that comes due once a day at this time and catches up on a missed run.
        [ExamTimer] = """
            ( for t in $(systemctl list-units --type=timer --state=active --plain --no-legend | cut -d " " -f 1); do
            test "$(systemctl show $t -p Unit --value)" = {unit} && systemctl is-enabled -q $t || continue
            test "$(systemctl show $t -p Persistent --value)" = yes || continue
            systemctl show $t -p TimersCalendar --value | grep -q "OnCalendar=\*-\*-\* {at}:00 ;" && exit 0
            done; exit 1 )
            """,
    };
}
