namespace Veyra.Labs.Simulated;

/// <summary>
/// The timers a fresh Rocky server has of its own. Their services change nothing that a task looks at, so they are not
/// run: the timers are there to be listed, read, stopped and disabled, and their times are worked out from the clock.
/// </summary>
public sealed partial class SimMachine
{
    private sealed record OwnTimer(string Name, string Text, string Service, TimeSpan AfterBoot, TimeSpan Every, TimeSpan Delay);

    // Delay stands for the random delay each server picks for itself.
    private static readonly OwnTimer[] OwnTimers =
    [
        new("systemd-tmpfiles-clean", """
            [Unit]
            Description=Daily Cleanup of Temporary Directories
            Documentation=man:tmpfiles.d(5) man:systemd-tmpfiles(8)
            ConditionPathExists=!/etc/initrd-release

            [Timer]
            OnBootSec=15min
            OnUnitActiveSec=1d
            """, """
            [Unit]
            Description=Cleanup of Temporary Directories
            Documentation=man:tmpfiles.d(5) man:systemd-tmpfiles(8)

            DefaultDependencies=no
            After=local-fs.target time-set.target
            Conflicts=shutdown.target initrd-switch-root.target
            Before=shutdown.target initrd-switch-root.target

            [Service]
            Type=oneshot
            ExecStart=systemd-tmpfiles --clean
            SuccessExitStatus=DATAERR
            IOSchedulingClass=idle
            ImportCredential=tmpfiles.*
            """, TimeSpan.FromMinutes(15), TimeSpan.FromDays(1), TimeSpan.Zero),
        new("dnf-makecache", """
            [Unit]
            Description=dnf makecache --timer
            ConditionKernelCommandLine=!rd.live.image
            # See comment in dnf-makecache.service
            ConditionPathExists=!/run/ostree-booted
            Wants=network-online.target

            [Timer]
            OnBootSec=10min
            OnUnitInactiveSec=1h
            RandomizedDelaySec=60m
            Unit=dnf-makecache.service

            [Install]
            WantedBy=timers.target
            """, """
            [Unit]
            Description=dnf makecache
            # On systems managed by either rpm-ostree/ostree, dnf is read-only;
            # while someone might theoretically want the cache updated, in practice
            # anyone who wants that could override this via a file in /etc.
            ConditionPathExists=!/run/ostree-booted

            After=network-online.target

            [Service]
            Type=oneshot
            Nice=19
            IOSchedulingClass=2
            IOSchedulingPriority=7
            Environment="ABRT_IGNORE_PYTHON=1"
            ExecStart=/usr/bin/dnf makecache --timer
            """, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(83), new(0, 17, 41)),
        new("logrotate", """
            [Unit]
            Description=Daily rotation of log files
            Documentation=man:logrotate(8) man:logrotate.conf(5)

            [Timer]
            OnCalendar=daily
            RandomizedDelaySec=1h
            Persistent=true

            [Install]
            WantedBy=timers.target
            """, """
            [Unit]
            Description=Rotate log files
            Documentation=man:logrotate(8) man:logrotate.conf(5)
            RequiresMountsFor=/var/log
            ConditionACPower=true

            [Service]
            Type=oneshot
            ExecStart=/usr/sbin/logrotate /etc/logrotate.conf

            # performance options
            Nice=19
            IOSchedulingClass=best-effort
            IOSchedulingPriority=7
            """, TimeSpan.Zero, TimeSpan.FromDays(1), new(0, 51, 35)),
        new("fstrim", """
            [Unit]
            Description=Discard unused filesystem blocks once a week
            Documentation=man:fstrim
            ConditionVirtualization=!container
            ConditionPathExists=!/etc/initrd-release

            [Timer]
            OnCalendar=weekly
            AccuracySec=1h
            Persistent=true
            RandomizedDelaySec=100min

            [Install]
            WantedBy=timers.target
            """, """
            [Unit]
            Description=Discard unused blocks on filesystems from /etc/fstab
            Documentation=man:fstrim(8)
            ConditionVirtualization=!container

            [Service]
            Type=oneshot
            ExecStart=/usr/sbin/fstrim --listed-in /etc/fstab:/proc/self/mountinfo --verbose --quiet-unsupported
            PrivateDevices=no
            PrivateNetwork=yes
            PrivateUsers=no
            """, TimeSpan.Zero, TimeSpan.FromDays(7), new(1, 5, 23)),
    ];

    private void SetUpOwnTimers()
    {
        foreach (var timer in OwnTimers)
        {
            var name = timer.Name + ".timer";
            Put(VendorUnits + name, timer.Text.ReplaceLineEndings("\n") + "\n");
            if (HasInstallSection(VendorUnits + name)) EnableUnit(name, true); else StartWithSystem(name);
            Put(VendorUnits + timer.Name + ".service", timer.Service.ReplaceLineEndings("\n") + "\n");
        }
    }

    // One the administrator has changed is an ordinary timer from then on.
    private OwnTimer? OwnTimerOf(string unit) =>
        OwnTimers.FirstOrDefault(t => t.Name + ".timer" == unit) is { } own && !Files.ContainsKey(UnitFolder + unit) && DropInsOf(unit).Count == 0 ? own : null;

    /// <summary>When one of the server's own timers last ran and runs next. Null for every other timer.</summary>
    internal (DateTime? Last, DateTime Next)? OwnTimerTimes(string unit)
    {
        if (OwnTimerOf(unit) is not { } own) return null;
        var (now, boot) = (Now, ReadTime(BootTimeFile, Now));
        // A calendar timer counts from midnight, or from midnight on Monday. The others count from the start of the server.
        var calendar = own.AfterBoot == TimeSpan.Zero;
        var weekday = ((int)now.DayOfWeek + 6) % 7;
        var first = calendar ? now.Date.AddDays(own.Every.TotalDays == 7 ? -weekday : 0) + own.Delay : boot + own.AfterBoot + own.Delay;
        if (first > now) return (calendar ? first - own.Every : null, first);
        var last = first + own.Every * Math.Floor((now - first) / own.Every);
        return (last, last + own.Every);
    }

    /// <summary>When a timer last started its service. A Persistent= timer remembers that over a restart, the others do not.</summary>
    internal DateTime? LastRunOf(string timer) => OwnTimerTimes(timer) is { } own ? own.Last : TimerTimes(timer).Last
        ?? (Files.ContainsKey(Stamps + timer) && ReadTime(Stamps + timer, DateTime.MaxValue) is var stamp && stamp != DateTime.MaxValue ? stamp : null);

    /// <summary>Whether this happened before the server last started. systemctl then does not say how long ago it was.</summary>
    internal bool BeforeThisStart(DateTime at) => at < ReadTime(BootTimeFile, at);
}
