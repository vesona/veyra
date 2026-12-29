namespace Veyra.Labs.Environments;

// Faults for tasks that start on a broken server: operations named rhcsa_broken_*. The checks are those of the other areas.
public static partial class RhcsaCatalog
{
    // What the backup job of the broken-backup task runs, and the units that start it each day.
    internal static string BackupScript(string source, string folder) =>
        $"#!/bin/bash\ntar -czf {folder}/web.tar.gz {source}\nlogger -t backup-web web-backup-complete\n";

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
        _ => null,
    };
}
