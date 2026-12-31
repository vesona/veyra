namespace Veyra.Labs.Simulated;

/// <summary>The system's cron tables, as the Ubuntu server is installed with them (cron 3.0pl1 and e2fsprogs).</summary>
public sealed partial class SimMachine
{
    private const string SystemCrontab = "# /etc/crontab: system-wide crontab\n"
        + "# Unlike any other crontab you don't have to run the `crontab'\n"
        + "# command to install the new version when you edit this file\n"
        + "# and files in /etc/cron.d. These files also have username fields,\n"
        + "# that none of the other crontabs do.\n"
        + "\n"
        + "SHELL=/bin/sh\n"
        + "# You can also override PATH, but by default, newer versions inherit it from the environment\n"
        + "#PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin\n"
        + "\n"
        + "# Example of job definition:\n"
        + "# .---------------- minute (0 - 59)\n"
        + "# |  .------------- hour (0 - 23)\n"
        + "# |  |  .---------- day of month (1 - 31)\n"
        + "# |  |  |  .------- month (1 - 12) OR jan,feb,mar,apr ...\n"
        + "# |  |  |  |  .---- day of week (0 - 6) (Sunday=0 or 7) OR sun,mon,tue,wed,thu,fri,sat\n"
        + "# |  |  |  |  |\n"
        + "# *  *  *  *  * user-name command to be executed\n"
        + "17 *\t* * *\troot\tcd / && run-parts --report /etc/cron.hourly\n"
        + "25 6\t* * *\troot\ttest -x /usr/sbin/anacron || { cd / && run-parts --report /etc/cron.daily; }\n"
        + "47 6\t* * 7\troot\ttest -x /usr/sbin/anacron || { cd / && run-parts --report /etc/cron.weekly; }\n"
        + "52 6\t1 * *\troot\ttest -x /usr/sbin/anacron || { cd / && run-parts --report /etc/cron.monthly; }\n"
        + "#\n";

    private const string E2scrub = "30 3 * * 0 root test -e /run/systemd/system || SERVICE_MODE=1 /usr/libexec/e2fsprogs/e2scrub_all_cron\n"
        + "10 3 * * * root test -e /run/systemd/system || SERVICE_MODE=1 /sbin/e2scrub_all -A -r\n";

    private void SetUpSystemCron()
    {
        foreach (var name in new[] { "d", "hourly", "daily", "weekly", "monthly", "yearly" })
            Files["/etc/cron." + name] = new SimFile { IsDirectory = true, Mode = Octal("755"), Modified = Now };
        Put("/etc/crontab", SystemCrontab);
        Put("/etc/cron.d/e2scrub_all", E2scrub);
    }
}
