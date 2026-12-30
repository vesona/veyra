using System.Text;

namespace Veyra.Labs.Environments;

/// <summary>
/// What mock exam 4 needs beyond the other areas: operations and checks named rhcsa_exam4_*. Each is one bash
/// script. The practice server runs most of the same scripts; the ones about disks, timers and the like read its state
/// instead (SimRhcsaExam4.cs). HOLDS ANSWERS.
/// </summary>
public static partial class RhcsaCatalog
{
    private const string Exam4Prefix = "rhcsa_exam4_";

    // A "+" in an argument stands for a space, which an argument may not hold.
    private static string Exam4Filled(string script, IReadOnlyDictionary<string, string> args)
    {
        var filled = new StringBuilder(script).Replace("{sources}", TimeSources);
        foreach (var (key, value) in args) filled.Replace("{" + key + "}", Spaced(value));
        return filled.ToString();
    }

    /// <summary>What an exam operation does on servera, or null.</summary>
    internal static string? Exam4Setup(string op, IReadOnlyDictionary<string, string> args) =>
        Exam4Setups.TryGetValue(op, out var script) ? Exam4Filled(script, args) : null;

    /// <summary>What an exam operation does on serverb first, or null.</summary>
    internal static string? Exam4PeerSetup(string op, IReadOnlyDictionary<string, string> args) =>
        Exam4PeerSetups.TryGetValue(op, out var script) ? Exam4Filled(script, args) : null;

    private static string? Exam4Script(string op, IReadOnlyDictionary<string, string> args)
    {
        if (!op.StartsWith(Exam4Prefix, StringComparison.Ordinal)) return null;
        var (here, there) = (Exam4Setup(op, args), Exam4PeerSetup(op, args));
        if (here is null && there is null) return null;
        return (there is null ? "" : $"{OnPeer} bash -s <<\"VEYRA_PEER\"\n{there}\nVEYRA_PEER\n") + here;
    }

    internal static string? Exam4Check(string type, IReadOnlyDictionary<string, string> args) =>
        Exam4Checks.TryGetValue(type, out var script) ? Exam4Filled(script, args) : null;

    // ---- operations ------------------------------------------------------------------------------

    private static readonly Dictionary<string, string> Exam4Setups = new(StringComparer.Ordinal)
    {
        // A disk with three file systems, of which the middle one is not in use.
        ["rhcsa_exam4_three_parts"] = """
            set -e
            parted -s /dev/vdc mklabel gpt mkpart first 1MiB 401MiB mkpart second 401MiB 1201MiB mkpart third 1201MiB 1601MiB
            udevadm settle
            mkfs.ext4 -q -L NORTH /dev/vdc1
            mkfs.xfs -q -L {old} /dev/vdc2
            mkfs.ext4 -q -L SOUTH /dev/vdc3
            mkdir -p /srv/maps/north /srv/maps/south
            printf "LABEL=NORTH /srv/maps/north ext4 defaults 0 0\nLABEL=SOUTH /srv/maps/south ext4 defaults 0 0\n" >> /etc/fstab
            systemctl daemon-reload
            mount /srv/maps/north
            mount /srv/maps/south
            echo "Keep this file. It was here before you started." > /srv/maps/north/north.txt
            echo "Keep this file. It was here before you started." > /srv/maps/south/south.txt
            """,
        // A share of serverb in /etc/fstab, mounted.
        ["rhcsa_exam4_share_in_fstab"] = """
            set -e
            mkdir -p {folder}
            echo "serverb:{path} {folder} nfs defaults 0 0" >> /etc/fstab
            systemctl daemon-reload
            mount {folder}
            """,
        // An account past its end date, with a password past its age.
        ["rhcsa_exam4_lapsed_account"] = """
            chage -d 2026-01-10 -M 60 -I 5 -E 2026-06-30 {user}
            """,
        ["rhcsa_exam4_visits"] = """
            set -e
            install -d /srv/registry
            cat > /srv/registry/visits.txt <<"END"
            08:02 gate north AB-1234 morning shift
            08:15 gate north ab-1234 written by hand
            08:40 gate south parcel XAB-1234
            09:05 gate south QK-0071
            09:30 gate north invoice AB-12345
            10:10 gate west (ZT-9900) visitor
            10:45 gate west A-1234 not readable
            11:00 gate south AB-123 not readable
            11:20 gate north RW-4410, two people
            12:05 gate west order 7AB-1234
            13:30 gate north AB 1234 no hyphen
            14:00 LM-3052
            END
            """,
        // A program for one user that prints results and complaints, and that user's older complaints.
        ["rhcsa_exam4_shelf_scan"] = """
            set -e
            cat > /usr/local/bin/shelf-scan <<"END"
            #!/bin/bash
            # Lists the shelves. Only {user} may run it.
            if [ "$(id -un)" != {user} ]; then
              echo "shelf-scan: only {user} may run this" >&2
              exit 1
            fi
            echo "shelf A: 41 maps"
            echo "shelf B: label is missing" >&2
            echo "shelf B: 17 maps"
            echo "shelf C: cannot be read" >&2
            echo "shelf D: 88 maps"
            END
            chmod 755 /usr/local/bin/shelf-scan
            printf "shelf B: label is torn\nshelf E: moved to the cellar\n" > /home/{user}/scan-errors.log
            echo "an old list" > /home/{user}/shelves.txt
            chown {user}:{user} /home/{user}/scan-errors.log /home/{user}/shelves.txt
            """,
        // A folder that has to move, with files of several owners in it, and two files whose access is asked for.
        ["rhcsa_exam4_plans"] = """
            set -e
            install -d /opt/plans/2026 /opt/plans/drafts
            echo "north: 14, south: 9" > /opt/plans/index.txt
            echo "Spring survey" > /opt/plans/2026/spring.txt
            echo "Not finished" > /opt/plans/drafts/harbour.txt
            printf "#!/bin/bash\necho published\n" > /opt/plans/publish.sh
            echo "salary budget" > /opt/plans/budget.txt
            chown student:student /opt/plans/drafts/harbour.txt
            chmod 600 /opt/plans/drafts/harbour.txt
            chmod 666 /opt/plans/publish.sh /opt/plans/budget.txt
            """,
        // Two services that run once at every start and each log a number of the same kind.
        ["rhcsa_exam4_two_reporters"] = """
            set -e
            one() {
              printf "#!/bin/bash\necho \"checking the catalogue\"\necho \"finished, reference %s\"\n" "$2" > /usr/local/bin/$1
              chmod 755 /usr/local/bin/$1
              printf "[Unit]\nDescription=%s\n\n[Service]\nType=oneshot\nExecStart=/usr/local/bin/%s\n\n[Install]\nWantedBy=multi-user.target\n" "$1" "$1" > /etc/systemd/system/$1.service
              systemctl daemon-reload
              systemctl enable $1.service
              systemctl start $1.service
            }
            one {name} {code}
            one {other} {othercode}
            """,
        // A key pair that ssh will not use, because others can read the private half. Its public half is noted.
        ["rhcsa_exam4_open_key"] = """
            set -e
            install -d -m 700 -o {user} -g {user} /home/{user}/.ssh
            su - {user} -c "ssh-keygen -q -t ed25519 -N \"\" -f /home/{user}/.ssh/id_ed25519"
            chmod 644 /home/{user}/.ssh/id_ed25519
            mkdir -p /var/lib/veyralab
            cp /home/{user}/.ssh/id_ed25519.pub /var/lib/veyralab/{user}.pub
            """,
        // Two members of a group are kept from a file by its folder, its folder's group and its own group.
        ["rhcsa_exam4_results"] = """
            set -e
            getent group judges >/dev/null || groupadd judges
            usermod -aG judges {one}
            usermod -aG judges {two}
            install -d -m 700 /srv/results
            install -d -m 740 -g judges /srv/results/2026
            echo "north 71, south 64" > /srv/results/2026/totals.txt
            chmod 640 /srv/results/2026/totals.txt
            """,
        // A group that is to be renamed and one that is to go, both with a member.
        ["rhcsa_exam4_old_groups"] = """
            set -e
            groupadd -g {gid} drafters
            groupadd tempstaff
            usermod -aG drafters,tempstaff {member}
            """,
        // The documentation of a package, with the port it uses now and the one it used before.
        ["rhcsa_exam4_maproom_doc"] = """
            set -e
            install -d /usr/share/doc/maproom
            printf "maproom 2.3\n===========\n\nmaproom shows maps in a browser. It has no web server of its own: the pages come from\nthe web server that is already on the machine.\n\nSee INSTALL for what the web server needs, and CHANGES for what is new.\n" > /usr/share/doc/maproom/README
            printf "Setting up the web server\n\n1. Keep the port the web server has now. People use it for the ordinary pages.\n2. Let the web server listen on TCP port {port} as well. The map viewer asks there.\n" > /usr/share/doc/maproom/INSTALL
            printf "2.3  The viewer now asks on the port named in INSTALL. It used TCP port 8500 before.\n2.2  Larger maps.\n" > /usr/share/doc/maproom/CHANGES
            """,
        ["rhcsa_exam4_exchange"] = """
            set -e
            install -d /srv/exchange/incoming /srv/exchange/outgoing
            echo "Put new files into incoming." > /srv/exchange/README
            echo "42 sheets" > /srv/exchange/outgoing/list.txt
            """,
    };

    private static readonly Dictionary<string, string> Exam4PeerSetups = new(StringComparer.Ordinal)
    {
        ["rhcsa_exam4_handover"] = """
            set -e
            command -v bzip2 >/dev/null || dnf -q -y install tar bzip2
            install -d /srv/outbox /var/tmp/pack/handover/sheets/coast /var/tmp/pack/handover/notes
            echo "sheet 1: river" > /var/tmp/pack/handover/sheets/river.txt
            echo "sheet 2: coast, north part" > /var/tmp/pack/handover/sheets/coast/north.txt
            echo "sheet 3: coast, south part" > /var/tmp/pack/handover/sheets/coast/south.txt
            echo "Ask for the key at the desk." > /var/tmp/pack/handover/notes/keys.txt
            tar -cjf /srv/outbox/handover.tar.bz2 -C /var/tmp/pack handover
            chmod 644 /srv/outbox/handover.tar.bz2
            rm -rf /var/tmp/pack
            """,
    };

    // ---- checks ----------------------------------------------------------------------------------

    // No single quotes in here: the whole check stands between two of them.
    private static readonly Dictionary<string, string> Exam4Checks = new(StringComparer.Ordinal)
    {
        // A repository with this id and address, signatures checked, switched on or off as asked.
        ["rhcsa_exam4_repo"] = """
            python3 - {id} {url} {enabled} <<"PY"
            import sys, dnf
            name, url, on = sys.argv[1:4]
            base = dnf.Base()
            base.conf.read()
            base.conf.substitutions.update_from_etc("/")
            base.read_all_repos()
            repo = base.repos.get(name)
            good = repo is not None and [u.rstrip("/") for u in repo.baseurl] == [url.rstrip("/")] and bool(repo.gpgcheck) and bool(repo.enabled) == (on == "yes")
            sys.exit(0 if good else 1)
            PY
            test $? = 0
            """,
        // The card has one saved connection, and that gives it no gateway.
        ["rhcsa_exam4_one_connection"] = """
            n=0; for u in $(nmcli -g UUID con show); do test "$(nmcli -g connection.interface-name con show $u)" = {device} && n=$((n + 1)) && test -n "$(nmcli -g ipv4.gateway con show $u)" && exit 1; done; test $n = 1
            """,
        // The file system is gone, and so is the partition it was on, known by its size.
        ["rhcsa_exam4_no_label"] = """
            ! lsblk -nro LABEL /dev/{disk} | grep -qx {label} && l=$(lsblk -bnro SIZE,TYPE /dev/{disk}) && test -n "$l" && ! echo "$l" | grep -qx "$(({mib} * 1048576)) part"
            """,
        // A volume group with this many MiB on each of the two disks.
        ["rhcsa_exam4_group_on"] = """
            ( for d in {one} {two}; do s=$(pvs --noheadings --nosuffix --units m -o pv_name,pv_size -S vg_name={group} | awk -v p=/dev/$d "index(\$1, p) == 1 {s += \$2} END {printf \"%d\", s}"); test $s -ge {min} && test $s -le {max} || exit 1; done )
            """,
        // A volume that started with one size and was to get so much more, to within one extent.
        ["rhcsa_exam4_grown"] = """
            b=$(lvs --noheadings --nosuffix --units m -o lv_size {group}/{volume} | tr -d " " | cut -d. -f1); test -n "$b" && test $b -ge $(({from} + {by})) && test $b -le $(({from} + {by} + 4))
            """,
        ["rhcsa_exam4_mount_option"] = """
            ls {folder}/. >/dev/null 2>&1; findmnt -no OPTIONS {folder} | tail -n1 | tr "," "\n" | grep -qx {option}
            """,
        // Not mounted, and nothing that would mount it again.
        ["rhcsa_exam4_not_mounted"] = """
            ! findmnt -n {folder} >/dev/null && ! findmnt --fstab -n {folder} >/dev/null
            """,
        // Swap on this volume, in use.
        ["rhcsa_exam4_swap_on"] = """
            ( for d in $(swapon --show=NAME --noheadings); do test "$(readlink -f $d)" = "$(readlink -f /dev/{group}/{volume})" && exit 0; done; exit 1 )
            """,
        ["rhcsa_exam4_no_group"] = """
            ! getent group {name} >/dev/null
            """,
        ["rhcsa_exam4_primary_group"] = """
            test "$(id -gn {user})" = {group}
            """,
        // The password was changed today, lasts this long, and the account has no end date.
        ["rhcsa_exam4_fresh_password"] = """
            l=$(getent shadow {user} | cut -d: -f3); t=$(( $(date +%s) / 86400 )); test -n "$l" && test $((t - l)) -le 1 && test $((l - t)) -le 1 && test "$(getent shadow {user} | cut -d: -f5)" = {days} && test -z "$(getent shadow {user} | cut -d: -f8)"
            """,
        ["rhcsa_exam4_key_kept"] = """
            cmp -s /home/{user}/.ssh/id_ed25519.pub /var/lib/veyralab/{user}.pub && test -s /home/{user}/.ssh/id_ed25519
            """,
        ["rhcsa_exam4_flatpak_origin"] = """
            flatpak list --system --app --columns=application,origin | grep -qE "^{app}[[:space:]]+{remote}$"
            """,
        ["rhcsa_exam4_badges"] = """
            test "$(cat /root/badges.txt)" = "$(sed -n "1p;4p;6p;9p;12p" /srv/registry/visits.txt)"
            """,
        ["rhcsa_exam4_scan_list"] = """
            f=/home/{user}/shelves.txt; test "$(cat $f)" = "$(printf "%s\n" "shelf A: 41 maps" "shelf B: 17 maps" "shelf D: 88 maps")" && test "$(stat -c %U $f)" = {user}
            """,
        // The two old lines first, then the two new ones, once for every time the program was run.
        ["rhcsa_exam4_scan_errors"] = """
            f=/home/{user}/scan-errors.log; test "$(head -n2 $f)" = "$(printf "%s\n" "shelf B: label is torn" "shelf E: moved to the cellar")" && n=$(grep -c "" $f) && test $n -gt 2 && test "$(tail -n +3 $f | sort -u)" = "$(printf "%s\n" "shelf B: label is missing" "shelf C: cannot be read")" && test $((n % 2)) = 0
            """,
        ["rhcsa_exam4_handed_over"] = """
            d=/srv/handover; test "$(cat $d/sheets/river.txt $d/sheets/coast/north.txt $d/sheets/coast/south.txt $d/notes/keys.txt)" = "$(printf "%s\n" "sheet 1: river" "sheet 2: coast, north part" "sheet 3: coast, south part" "Ask for the key at the desk.")"
            """,
        // A gzip archive whose every name starts with one folder, and which holds every file of the source.
        ["rhcsa_exam4_packed"] = """
            gzip -t {path} 2>/dev/null && l=$(tar -tf {path}) && ! echo "$l" | grep -qv "^{top}/" && for f in $(find {source} -type f); do r=${f#{source}/}; echo "$l" | grep -qx "{top}/$r" || exit 1; done
            """,
        ["rhcsa_exam4_plans_moved"] = """
            d=/srv/plans; test ! -L $d && test "$(cat $d/index.txt $d/2026/spring.txt $d/drafts/harbour.txt)" = "$(printf "%s\n" "north: 14, south: 9" "Spring survey" "Not finished")" && test "$(stat -c "%U %a" $d/index.txt $d/2026/spring.txt | sort -u)" = "root 644" && test "$(stat -c "%U %a" $d/drafts/harbour.txt)" = "student 600"
            """,
        ["rhcsa_exam4_access"] = """
            test "$(stat -c "%a %U %G" {path})" = "{mode} {owner} {group}"
            """,
        // The file says this one thing and nothing else.
        ["rhcsa_exam4_only_says"] = """
            test "$(tr -d "[:space:]" < {path})" = {text}
            """,
        // One source of time: this pool, with no more than so many of its servers.
        ["rhcsa_exam4_time_pool"] = """
            systemctl is-active --quiet chronyd && systemctl is-enabled --quiet chronyd && l=$({sources}) && ! chronyd -p | grep -q "^sourcedir.*/run/chrony-dhcp" && test "$(echo "$l" | awk "{print \$1, \$2}")" = "pool {pool}" && echo "$l" | grep -qwE "maxsources +{most}"
            """,
        // Members read the file, also one who joins later, nobody else does, and members cannot change it.
        ["rhcsa_exam4_results_read"] = """
            f=/srv/results/2026/totals.txt; id zjudge >/dev/null 2>&1 || useradd -M -G judges zjudge; good=0; for u in {one} {two} zjudge; do test "$(sudo -u $u cat $f)" = "north 71, south 64" || good=1; done; userdel zjudge; test $good = 0
            """,
        ["rhcsa_exam4_results_closed"] = """
            f=/srv/results/2026/totals.txt; test -f $f || exit 1; sudo -u student cat $f >/dev/null 2>&1 && exit 1; test "$(stat -c %U $f)" = root || exit 1; for u in {one} {two} student; do sudo -u $u test -w $f && exit 1; sudo -u $u test -w /srv/results/2026 && exit 1; sudo -u $u test -w /srv/results && exit 1; done; true
            """,
        // The account runs the program at this time on exactly these days of the month, with one line or several.
        ["rhcsa_exam4_monthly"] = """
            systemctl is-active --quiet crond && systemctl is-enabled --quiet crond && test "$({ sed "s/^/{user} /" /var/spool/cron/{user}; awk "\$1 !~ /^#/ && NF>6 && \$6 == \"{user}\" {u=\$6; \$6=\"\"; print u, \$0}" /etc/crontab /etc/cron.d/*; } 2>/dev/null | grep -F {path} | grep -v "^{user} *#" | awk "{ if (\$2 ~ /^[0-9]+\$/ && \$2+0 == {minute} && \$3 ~ /^[0-9]+\$/ && \$3+0 == {hour} && \$4 ~ /^[0-9,]+\$/ && \$5 == \"*\" && \$6 == \"*\") { n=split(\$4, d, \",\"); for (i=1; i<=n; i++) print d[i]+0 } else print \"no\" }" | sort -n | tr "\n" ,)" = {days},
            """,
        // The service that runs the program is given this niceness, by systemd or by nice.
        ["rhcsa_exam4_service_nice"] = """
            ( for u in $(grep -lE "^ExecStart=.*{path}" /etc/systemd/system/*.service); do s=$(basename $u); test "$(systemctl show $s -p Nice --value)" = {nice} && exit 0; systemctl show $s -p ExecStart --value | grep -qE "nice (-n *|--adjustment=|-){nice} " && exit 0; done; exit 1 )
            """,
        // A timer that is on, for this program, on one day of the week, and that catches up after the server was off.
        ["rhcsa_exam4_weekly"] = """
            ( for t in $(systemctl list-units --type=timer --state=active --plain --no-legend | awk "{print \$1}"); do systemctl is-enabled --quiet $t || continue; s=$(systemctl show $t -p Unit --value); systemctl show $s -p ExecStart --value | grep -qF {path} || continue; case "$(systemctl show $s -p User --value)" in ""|root) ;; *) continue;; esac; test "$(systemctl show $t -p Persistent --value)" = yes && test -z "$(systemctl show $t -p TimersMonotonic --value)" || continue; c=$(systemctl show $t -p TimersCalendar --value | sed -n "s/.*OnCalendar=\(.*\) ; next.*/\1/p"); test "$(systemd-analyze calendar "$c" | sed -n "s/^ *Normalized form: //p")" = "{day} *-*-* {time}:00" && exit 0; done; exit 1 )
            """,
        // The script linecount, tried with names the task does not give.
        ["rhcsa_exam4_linecount_counts"] = """
            d=/var/tmp/lines; p=/usr/local/bin/linecount; rm -rf $d; mkdir -p $d; printf "1\n2\n3\n" > $d/three; : > $d/none; printf "a\nb\n" > "$d/two words"; runuser -u student -- test -r $p && runuser -u student -- test -x $p && head -n1 $p | grep -q "^#!" && o=$($p $d/three "$d/two words" $d/none) && test "$o" = "$(printf "%s\n" "$d/three: 3" "$d/two words: 2" "$d/none: 0")"
            """,
        ["rhcsa_exam4_linecount_missing"] = """
            d=/var/tmp/lines; p=/usr/local/bin/linecount; rm -rf $d; mkdir -p $d/folder; printf "1\n2\n3\n" > $d/three; test -x $p || exit 1; o=$($p $d/nothing $d/folder $d/three 2>$d/err); r=$?; test $r = 1 && test "$o" = "$d/three: 3" && test "$(cat $d/err)" = "$(printf "%s\n" "$d/nothing: not a file" "$d/folder: not a file")"
            """,
        // The script shellusers, tried with shells and accounts the task does not name. One shell only ends like another.
        ["rhcsa_exam4_shellusers_lists"] = """
            p=/usr/local/bin/shellusers; runuser -u student -- test -r $p && runuser -u student -- test -x $p && head -n1 $p | grep -q "^#!" || exit 1; for u in zprobe aprobe; do id $u >/dev/null 2>&1 || useradd -M -s /bin/sh $u; done; id uprobe >/dev/null 2>&1 || useradd -M -s /usr/bin/sh uprobe; good=0; for s in /bin/sh /bin/bash; do w=$(awk -F: -v s=$s "\$7 == s {print \$1}" /etc/passwd | sort; echo "total: $(awk -F: -v s=$s "\$7 == s" /etc/passwd | wc -l)"); o=$($p $s) || good=1; test "$o" = "$w" || good=1; done; userdel zprobe; userdel aprobe; userdel uprobe; test $good = 0
            """,
        ["rhcsa_exam4_shellusers_none"] = """
            p=/usr/local/bin/shellusers; test -x $p || exit 1; o=$($p /bin/ba 2>/dev/null); test $? = 1 && test "$o" = "total: 0"
            """,
        ["rhcsa_exam4_shellusers_usage"] = """
            p=/usr/local/bin/shellusers; test -x $p || exit 1; o=$($p 2>/dev/null); test $? = 2 && test -z "$o" && o=$($p /bin/sh /bin/bash 2>/dev/null); test $? = 2 && test -z "$o"
            """,
        ["rhcsa_exam4_linecount_usage"] = """
            p=/usr/local/bin/linecount; test -x $p || exit 1; o=$($p 2>/dev/null); test $? = 2 && test -z "$o"
            """,
    };
}
