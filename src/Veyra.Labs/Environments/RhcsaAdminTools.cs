using System.Text;

namespace Veyra.Labs.Environments;

// Operations and checks named rhcsa_tools_*, as scripts for a real Rocky machine. The ssh ones expect a second machine
// named serverb that root on this one can already log in to with a key.
public static partial class RhcsaCatalog
{
    internal const string ToolsRedirect = "rhcsa_tools_redirect";
    internal const string ToolsLog = "rhcsa_tools_log";
    internal const string ToolsFind = "rhcsa_tools_find";
    internal const string ToolsArchive = "rhcsa_tools_archive";
    internal const string ToolsLinks = "rhcsa_tools_links";
    internal const string ToolsTeam = "rhcsa_tools_team";
    internal const string ToolsBrokenReport = "rhcsa_tools_broken_report";
    internal const string ToolsDocs = "rhcsa_tools_docs";
    internal const string ToolsSshCopy = "rhcsa_tools_ssh_copy";
    internal const string ToolsNames = "rhcsa_tools_names";
    internal const string ToolsNothing = "rhcsa_tools_plain";
    internal const string ConfList = "rhcsa_tools_conf_list";
    internal const string ConfErrors = "rhcsa_tools_conf_errors";
    internal const string AuditLine = "rhcsa_tools_audit_line";
    internal const string ErrorLines = "rhcsa_tools_error_lines";
    internal const string SettingLines = "rhcsa_tools_setting_lines";
    internal const string UserCount = "rhcsa_tools_user_count";
    internal const string OwnedCopies = "rhcsa_tools_owned_copies";
    internal const string LargeList = "rhcsa_tools_large_list";
    internal const string OldTmp = "rhcsa_tools_old_tmp";
    internal const string ProjectsKept = "rhcsa_tools_projects_kept";
    internal const string ArchiveHolds = "rhcsa_tools_archive_holds";
    internal const string Restored = "rhcsa_tools_restored";
    internal const string LinkTo = "rhcsa_tools_link_to";
    internal const string HardLink = "rhcsa_tools_hard_link";
    internal const string TeamGroup = "rhcsa_tools_team_group";
    internal const string TeamFolder = "rhcsa_tools_team_folder";
    internal const string TeamWorks = "rhcsa_tools_team_works";
    internal const string TeamSticky = "rhcsa_tools_team_sticky";
    internal const string ReportRuns = "rhcsa_tools_report_runs";
    internal const string ReportSafe = "rhcsa_tools_report_safe";
    internal const string DocConfig = "rhcsa_tools_doc_config";
    internal const string DocAnswer = "rhcsa_tools_doc_answer";
    internal const string KeyLogin = "rhcsa_tools_key_login";
    internal const string SentReports = "rhcsa_tools_sent_reports";
    internal const string Fetched = "rhcsa_tools_fetched";
    internal const string RootSshOff = "rhcsa_tools_root_ssh_off";
    internal const string StudentSsh = "rhcsa_tools_student_ssh";
    internal const string PathTypes = "rhcsa_tools_path_types";
    internal const string PathUsage = "rhcsa_tools_path_usage";
    internal const string UsersChecked = "rhcsa_tools_users_checked";
    internal const string SysReport = "rhcsa_tools_sys_report";
    internal const string LinesEnding = "rhcsa_tools_lines_ending";

    private static string? ToolsScript(string op, IReadOnlyDictionary<string, string> args) => op switch
    {
        ToolsRedirect => """
            install -d /srv/configs/web /srv/configs/db
            install -d -m 700 /srv/configs/vault /srv/configs/db/keys
            echo name=intranet > /srv/configs/site.conf
            echo Listen 8080 > /srv/configs/web/httpd-extra.conf
            echo Old settings are in the vault. > /srv/configs/web/notes.txt
            echo max=40 > /srv/configs/db/pool.conf
            echo secret > /srv/configs/db/keys/replica.conf
            echo secret > /srv/configs/vault/legacy.conf
            printf "Audit notes for servera\nStarted by the night shift.\n" > /home/student/audit.txt
            chown student:student /home/student/audit.txt
            """,
        ToolsLog => """
            install -d /var/log/orders /etc/orders
            cat > /var/log/orders/app.log <<EOF
            2026-12-28 09:00:01 INFO service: started
            2026-12-28 09:00:04 INFO report: 0 ERROR lines yesterday
            2026-12-28 09:12:40 WARN payment: slow answer for user=jdoe
            2026-12-28 09:14:02 ERROR payment: card declined for user=jdoe
            2026-12-28 09:20:11 INFO login: user=asmith signed in
            2026-12-28 09:31:55 CRITICAL queue: main queue is not answering
            2026-12-28 09:32:10 INFO queue: retrying, last CRITICAL event 15 seconds ago
            2026-12-28 10:05:37 ERROR export: no such file for user=JDoe
            2026-12-28 10:40:00 WARN disk: 81% used
            2026-12-28 11:02:19 ERROR login: bad password for user=asmith
            2026-12-28 11:03:00 INFO login: user=jdoe signed in
            2026-12-28 11:30:45 INFO service: stopped
            EOF
            printf "# Orders service\n\nqueue=main\nworkers=4\n# workers=16\n\ncurrency=EUR\ntag=#priority\n# end of file\n" > /etc/orders/orders.conf
            """,
        ToolsFind => """
            id mlopez >/dev/null 2>&1 || useradd mlopez
            id kchen >/dev/null 2>&1 || useradd kchen
            install -d /srv/projects/atlas/build /srv/projects/borealis/data /srv/projects/borealis/tmp
            aged() { printf "%s\n" "$2" > "$1"; chown "$3:$3" "$1"; chmod "$4" "$1"; touch -d "$5 days ago" "$1"; }
            aged /srv/projects/atlas/plan.txt "Atlas plan" mlopez 640 12
            aged /srv/projects/atlas/build/release.sh "echo release" mlopez 750 45
            aged /srv/projects/atlas/build/output.bin "$(head -c 24000 /dev/zero | tr "\0" a)" kchen 644 3
            aged /srv/projects/borealis/data/samples.csv "$(head -c 15000 /dev/zero | tr "\0" 7)" mlopez 600 80
            aged /srv/projects/borealis/data/readme.txt "Ask kchen." kchen 644 80
            aged /srv/projects/borealis/tmp/run-41.tmp "old run" kchen 644 75
            aged /srv/projects/borealis/tmp/run-58.tmp "old run" root 644 41
            aged /srv/projects/borealis/tmp/run-90.tmp "new run" kchen 644 2
            aged /srv/projects/atlas/build/cache.tmp "new cache" root 644 9
            """,
        ToolsArchive => """
            dnf -q -y install tar gzip bzip2 xz
            install -d /srv/webapp/conf /srv/webapp/static /var/tmp/release/conf
            printf "[app]\nport=8000\n" > /srv/webapp/conf/app.ini
            echo "<h1>Web shop</h1>" > /srv/webapp/static/index.html
            echo 4.2 > /srv/webapp/VERSION
            printf "[release]\nversion=4.0\ncache=/var/cache/webshop\n" > /var/tmp/release/conf/settings.ini
            echo relay=mail.lab.example.com > /var/tmp/release/conf/mail.ini
            echo Release 4.0 > /var/tmp/release/notes.txt
            tar -cJf /root/old-release.tar.xz -C /var/tmp release
            rm -rf /var/tmp/release
            """,
        ToolsLinks => """
            install -d /srv/data/releases/2026.12 /srv/data/releases/2027.01 /opt/shop
            echo 2026.12 > /srv/data/releases/2026.12/VERSION
            echo 2027.01 > /srv/data/releases/2027.01/VERSION
            printf "item,price\nkettle,24.90\nlamp,18.00\n" > /srv/data/prices.csv
            ln -sfn /srv/data/releases/2026.11 /opt/shop/current
            """,
        ToolsTeam => """
            id amira >/dev/null 2>&1 || useradd amira
            id bogdan >/dev/null 2>&1 || useradd bogdan
            """,
        ToolsBrokenReport => """
            id reporter >/dev/null 2>&1 || useradd reporter
            install -d -m 700 /opt/reports
            install -d /etc/reports /var/lib/reports
            cat > /opt/reports/collect.sh <<"EOF"
            #!/bin/bash
            set -e
            name=$(grep "^DB_NAME=" /etc/reports/db.conf | cut -d= -f2)
            echo "report for $name" > /var/lib/reports/latest.txt
            echo done
            EOF
            chmod 644 /opt/reports/collect.sh
            printf "DB_NAME=orders\nDB_PASSWORD=Tr4ns-port-91\n" > /etc/reports/db.conf
            chmod 600 /etc/reports/db.conf
            """,
        ToolsDocs => """
            install -d /usr/share/doc/veyra-backup/examples
            printf "veyra-backup\n\nCopy examples/backup.conf.sample to /etc/veyra-backup.conf before the first run.\nThe sample keeps backups for 3 days. Company policy is 14 days: change KEEP_DAYS.\n" > /usr/share/doc/veyra-backup/README
            echo "1.4 - first packaged release" > /usr/share/doc/veyra-backup/CHANGELOG
            printf "# veyra-backup configuration\nSOURCE=/srv\nTARGET=/var/backups\nKEEP_DAYS=3\n" > /usr/share/doc/veyra-backup/examples/backup.conf.sample
            dnf -q -y install man-db man-pages util-linux
            mandb -q || true
            """,
        ToolsSshCopy => """
            dnf -q -y install openssh-clients rsync
            install -d /srv/reports/2026
            aged() { printf "%s\n" "$2" > "$1"; touch -d "$3 days ago" "$1"; }
            aged /srv/reports/summary.txt "All sites reported." 30
            aged /srv/reports/2026/november.csv "site,orders north,412" 40
            aged /srv/reports/2026/october.csv "site,orders north,388" 70
            install -d -o student -g student /home/student/incoming
            ssh -o BatchMode=yes root@serverb "install -d /srv/stock && seq 1 3 > /srv/stock/inventory.txt"
            """,
        ToolsNames => """
            printf "root\nstudent\nghost\nnobody\n" > /root/names.txt
            """,
        ToolsNothing => """
            true
            """,
        _ => null,
    };

    private static string? ToolsCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        var script = type switch
        {
            ConfList => """
                test "$(sort /home/student/conf-list.txt | sed "/^$/d")" = "$(printf "%s\n" /srv/configs/db/pool.conf /srv/configs/site.conf /srv/configs/web/httpd-extra.conf)"
                """,
            ConfErrors => """
                f=/home/student/conf-errors.txt; grep -q /srv/configs/vault "$f" && grep -q /srv/configs/db/keys "$f" && ! grep -v "Permission denied" "$f" | grep -q .
                """,
            AuditLine => """
                test "$(sed "/^$/d" /home/student/audit.txt)" = "$(printf "%s\n" "Audit notes for servera" "Started by the night shift." "search done")"
                """,
            ErrorLines => """
                test "$(sed "/^$/d" /home/student/errors.log)" = "$(grep -E "^[^ ]+ [^ ]+ (ERROR|CRITICAL) " /var/log/orders/app.log)"
                """,
            SettingLines => """
                test "$(cat /home/student/settings.txt)" = "$(printf "%s\n" queue=main workers=4 currency=EUR "tag=#priority")"
                """,
            UserCount => """
                test "$(tr -d " \n" < /home/student/jdoe-count.txt)" = 4
                """,
            OwnedCopies => """
                test "$(find /root/mlopez-files -type f | wc -l)" = 3 && for f in $(find /srv/projects -type f -user mlopez); do c=$(find /root/mlopez-files -type f -name "${f##*/}"); cmp -s "$f" "$c" && test "$(stat -c "%U %a %Y" "$f")" = "$(stat -c "%U %a %Y" "$c")" || exit 1; done
                """,
            LargeList => """
                test "$(sed "/^$/d" /root/large-files.txt | sort)" = "$(printf "%s\n" /srv/projects/atlas/build/output.bin /srv/projects/borealis/data/samples.csv)"
                """,
            OldTmp => """
                cd /srv/projects && test ! -e borealis/tmp/run-41.tmp && test ! -e borealis/tmp/run-58.tmp && test -e borealis/tmp/run-90.tmp && test -e atlas/build/cache.tmp
                """,
            ProjectsKept => """
                cd /srv/projects && test -f atlas/plan.txt && test -f atlas/build/release.sh && test -f atlas/build/output.bin && test -f borealis/data/samples.csv && test -f borealis/data/readme.txt
                """,
            ArchiveHolds => """
                {kind} -t {path} 2>/dev/null && l=$(tar -tf {path}) && test -n "$(find {source} -type f)" && for f in $(find {source} -type f ! -name "*_key"); do r=${f#{source}/}; echo "$l" | grep -q "$r\$" || exit 1; done
                """,
            Restored => """
                test "$(find /root/restore -type f | wc -l)" = 1 && f=$(find /root/restore -name settings.ini) && test -n "$f" && test "$(cat "$f")" = "$(printf "%s\n" "[release]" version=4.0 cache=/var/cache/webshop)"
                """,
            LinesEnding when args.ContainsKey("later") => """
                test -f {path} && test "$(grep -v "^{later}" {path} | sort)" = "$(grep "{ending}$" {source} | grep -v "^{later}" | sort)"
                """,
            LinesEnding => """
                test "$(sort {path})" = "$(grep "{ending}$" {source} | sort)"
                """,
            LinkTo => """
                test -L {path} && test "$(readlink -f {path})" = "$(readlink -f {target})"
                """,
            HardLink => """
                test ! -L {path} && test {path} -ef {of}
                """,
            TeamGroup => """
                id -nG amira | grep -qw editors && id -nG bogdan | grep -qw editors && test "$(id -gn amira) $(id -gn bogdan)" = "amira bogdan"
                """,
            TeamFolder => """
                test "$(stat -c "%U %G" /srv/editors)" = "root editors" && test -g /srv/editors && m=$(stat -c %a /srv/editors) && test "${m: -2}" = 70
                """,
            TeamWorks => """
                rm -f /srv/editors/check-a; runuser -u amira -- touch /srv/editors/check-a && runuser -u bogdan -- cat /srv/editors/check-a && test "$(stat -c %G /srv/editors/check-a)" = editors && ! runuser -u student -- ls /srv/editors >/dev/null 2>&1; r=$?; rm -f /srv/editors/check-a; test $r = 0
                """,
            TeamSticky => """
                runuser -u amira -- touch /srv/editors/check-b && { runuser -u bogdan -- rm -f /srv/editors/check-b 2>/dev/null; test -e /srv/editors/check-b; } && runuser -u amira -- rm /srv/editors/check-b
                """,
            // A report that is there already is emptied and not removed: whether reporter may write to it is part of the task.
            ReportRuns => """
                f=/var/lib/reports/latest.txt; test ! -e $f || : > $f; runuser -u reporter -- /opt/reports/collect.sh >/dev/null && test "$(cat $f)" = "report for orders"
                """,
            // The password file is read as three people: a member of the group reporter, somebody in no group, and a member of root's.
            ReportSafe => """
                f=/etc/reports/db.conf; may() { setpriv --reuid=65534 --regid=$1 --clear-groups cat $f >/dev/null 2>&1; }; test "$(stat -c %U $f)" = root && may reporter && ! may 65534 && ! may root && test $(( 0$(stat -c %a $f) & 022 )) = 0 && ! runuser -u reporter -- test -w /etc/reports && ! find /opt/reports /etc/reports /var/lib/reports -perm -o+w | grep -q .
                """,
            // The order of the settings does not matter to the program.
            DocConfig => """
                test "$(grep -v "^#" /etc/veyra-backup.conf | tr -d " " | sed "/^$/d" | sort)" = "$(printf "%s\n" KEEP_DAYS=14 SOURCE=/srv TARGET=/var/backups)"
                """,
            DocAnswer => """
                grep -qxE " *namei(\(1\))? *" /root/answer.txt && test "$(grep -c . /root/answer.txt)" = 1
                """,
            KeyLogin => """
                test "$(runuser -l student -c "ssh -o BatchMode=yes -o StrictHostKeyChecking=no {user}@{host} uname -n | cut -d. -f1")" = {host}
                """,
            SentReports => """
                for f in $(find /srv/reports -type f); do r=/home/student/reports/${f#/srv/reports/}; test "$(ssh -o BatchMode=yes root@serverb "sha256sum < $r; stat -c %Y $r")" = "$(sha256sum < $f; stat -c %Y $f)" || exit 1; done
                """,
            Fetched => """
                want=$(ssh -o BatchMode=yes root@serverb cat /srv/stock/inventory.txt) && test -n "$want" && test "$(cat /home/student/incoming/inventory.txt 2>/dev/null)" = "$want"
                """,
            RootSshOff => """
                ssh -o BatchMode=yes root@serverb true 2>/dev/null; test $? = 255 && ssh -o BatchMode=yes student@serverb "sudo -n sshd -T -C user=root,host=servera,addr=172.25.250.10" | grep -qixE "permitrootlogin no|denyusers root|denygroups root|allowusers student|allowgroups (student|wheel)"
                """,
            StudentSsh => """
                ssh -o BatchMode=yes student@serverb "sudo -n sshd -T -C user=student,host=servera,addr=172.25.250.10" | grep -qix "passwordauthentication yes"
                """,
            // Run by an ordinary user, and once with a name that holds a space, which a script without quotes gets wrong.
            PathTypes => """
                cd /tmp; p="runuser -u nobody -- /usr/local/bin/pathinfo"; d=$(mktemp -d "/tmp/path info.XXXXXX"); s=$($p "$d"); rmdir "$d"; f=$(mktemp "/tmp/path info.XXXXXX"); t=$($p "$f"); rm "$f"; test "$s" = directory && test "$t" = file && test "$($p /etc)" = directory && test "$($p /etc/passwd)" = file && test "$($p /no/such/thing)" = missing
                """,
            PathUsage => """
                out=$(/usr/local/bin/pathinfo 2>/dev/null); test $? = 2 && test -z "$out" && /usr/local/bin/pathinfo 2>&1 | grep -qix "usage: pathinfo PATH"
                """,
            // "home" and "studen" stand in /etc/passwd too, but not as names of accounts.
            UsersChecked => """
                f=$(mktemp) && printf "%s\n" student absent1 root studen home > $f && test -x /usr/local/bin/check-users && o=$(/usr/local/bin/check-users $f); rm -f $f; test "$o" = "$(printf "%s\n" "student: present" "absent1: missing" "root: present" "studen: missing" "home: missing")"
                """,
            // Two accounts more, of which one only has "bash" in its description, and the name of the host is not written into the script.
            // Run from /tmp, as a learner may run it from any folder: the report must still land in /root.
            SysReport => """
                { userdel -r extra1; userdel -r extra2; } 2>/dev/null; test -x /usr/local/bin/sysreport && ! grep -q "host: $(hostname)" /usr/local/bin/sysreport && useradd -s /bin/bash extra1 && useradd -s /sbin/nologin -c bash extra2 && echo x > /etc/extra1.conf && { echo old report > /root/sysreport.txt; ( cd /tmp && /usr/local/bin/sysreport >/dev/null ); want=$(printf "%s\n" "host: $(hostname)" "shells: $(grep -c "bash$" /etc/passwd)" "confs: $(find /etc -maxdepth 1 -name "*.conf" ! -type d | wc -l)"); got=$(cat /root/sysreport.txt); userdel -r extra1; userdel -r extra2; rm -f /etc/extra1.conf; test "$got" = "$want"; }
                """,
            _ => null,
        };
        if (script is null) return null;
        // The archive, link and key checks take arguments, written {name} in them.
        var filled = new StringBuilder(script);
        foreach (var (key, value) in args) filled.Replace("{" + key + "}", value);
        return filled.ToString();
    }
}
