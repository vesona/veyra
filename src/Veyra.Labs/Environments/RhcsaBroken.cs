namespace Veyra.Labs.Environments;

// Faults for tasks that start on a broken server: operations named rhcsa_broken_*. The checks are those of the other areas.
public static partial class RhcsaCatalog
{
    // What the backup job of the broken-backup task runs, and the units that start it each day.
    internal static string BackupScript(string source, string folder) =>
        $"#!/bin/bash\ntar -czf {folder}/web.tar.gz {source} || exit 1\nlogger -t backup-web web-backup-complete\n";

    // The service was written with the script's name spelt wrong.
    internal static string BackupService(string user, string script) =>
        $"[Unit]\nDescription=Web backup\n\n[Service]\nType=oneshot\nUser={user}\nExecStart={script.Replace('-', '_')}\n";

    internal const string BackupTimer = "[Unit]\nDescription=Web backup every day\n\n[Timer]\nOnCalendar=daily\n\n[Install]\nWantedBy=timers.target\n";

    private static string? BrokenScript(string op, IReadOnlyDictionary<string, string> args) => op switch
    {
        // The data is still on its volume, but nothing mounts it any more.
        "rhcsa_broken_unlisted" => $"sed -i \"\\| {args["folder"]} |d\" /etc/fstab && systemctl daemon-reload && umount {args["folder"]}",
        "rhcsa_broken_mask" => $"systemctl mask --now {args["unit"]}",
        // A backup job with its script not executable, its folder closed to the account and its timer switched off.
        "rhcsa_broken_backup" => $"id {args["user"]} >/dev/null 2>&1 || useradd -r -s /sbin/nologin {args["user"]}\n"
            + $"install -d -m 755 -o root -g root {args["folder"]}\n"
            + WriteFile(args["script"], BackupScript(args["source"], args["folder"]), "644")
            + WriteFile("/etc/systemd/system/backup-web.service", BackupService(args["user"], args["script"]))
            + WriteFile("/etc/systemd/system/backup-web.timer", BackupTimer)
            + "systemctl daemon-reload\n",
        // Everything works, but only on the running system: the next start knows nothing of it.
        "rhcsa_broken_runtime" => "set -e\nsystemctl disable httpd\n"
            + $"firewall-cmd --add-port={args["port"]}/tcp\n"
            + $"setsebool {args["boolean"]} on\n"
            + $"ip link set enp2s0 up\nip addr add {args["address"]} dev enp2s0\n"
            + $"sed -i \"\\| {args["folder"]} |d\" /etc/fstab\nsystemctl daemon-reload\n",
        // The line of a folder in /etc/fstab rewritten with a mistake in it, for the next start to trip over.
        "rhcsa_broken_fstab_line" =>
            $"sed -i \"s|^[^ ]* {args["folder"]} .*|{FstabLine(args)}|\" /etc/fstab && systemctl daemon-reload",
        "rhcsa_broken_people" => WriteFile("/root/people.txt", PeopleFile),
        _ => null,
    };

    internal const string AccountsMade = "rhcsa_broken_accounts_made";
    internal const string AccountsUsage = "rhcsa_broken_accounts_usage";

    internal const string PeopleFile = "petra:editors\njonas:editors\nstudent:editors\nmilan:printing\n";

    internal static string FstabLine(IReadOnlyDictionary<string, string> args) =>
        $"{args["spec"]} {args["folder"]} {args["fs"]} {args["options"]} 0 0";

    // Tries the script on people and groups it has not seen, one group already there and no line end after the last, twice: the second time everybody exists.
    private static string? BrokenCheck(string type, IReadOnlyDictionary<string, string> args) => type switch
    {
        AccountsMade => """
            s=/usr/local/bin/make-accounts; test -x $s && printf "%s\n" newkim:crew9 student:crew9 newmax:crew9 newlou:deck9 > /var/tmp/crew && truncate -s -1 /var/tmp/crew && one=$($s /var/tmp/crew 2>/dev/null); two=$($s /var/tmp/crew 2>/dev/null); kim=$(id -nG newkim 2>/dev/null); max=$(id -nG newmax 2>/dev/null); lou=$(id -nG newlou 2>/dev/null); old=$(id -nG student); first=$(id -gn newkim 2>/dev/null); userdel -r newkim >/dev/null 2>&1; userdel -r newmax >/dev/null 2>&1; userdel -r newlou >/dev/null 2>&1; rm -f /var/tmp/crew; groupdel crew9 2>/dev/null; groupdel deck9 2>/dev/null; test "$one" = "$(printf "%s\n" "newkim: created" "student: exists" "newmax: created" "newlou: created")" && test "$two" = "$(printf "%s\n" "newkim: exists" "student: exists" "newmax: exists" "newlou: exists")" && echo " $kim " | grep -q " crew9 " && echo " $max " | grep -q " crew9 " && test "$first" != crew9 && echo " $lou " | grep -q " deck9 " && ! echo " $old " | grep -q " crew9 "
            """,
        AccountsUsage => """
            out=$(/usr/local/bin/make-accounts 2>/dev/null </dev/null); test $? = 2 && test -z "$out" && /usr/local/bin/make-accounts 2>&1 >/dev/null </dev/null | grep -qi "usage: make-accounts FILE"
            """,
        _ => null,
    };
}
