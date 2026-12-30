namespace Veyra.Labs.Simulated;

public sealed partial class SimMachine
{
    // The settings of the services that come with the practice server, as Rocky 10.3 ships them, without comments and
    // without the long lists of sandbox settings. "systemctl cat" shows them, and systemctl reads Type= and ExecReload=.
    private static readonly Dictionary<string, string> VendorUnitText = new(StringComparer.Ordinal)
    {
        ["httpd.service"] = """
            # See httpd.service(8) for more information on using the httpd service.

            # Modifying this file in-place is not recommended, because changes
            # will be overwritten during package upgrades.  To customize the
            # behaviour, run "systemctl edit httpd" to create an override unit.

            # For example, to pass additional options (such as -D definitions) to
            # the httpd binary at startup, create an override unit (as is done by
            # systemctl edit) and enter the following:

            #	[Service]
            #	Environment=OPTIONS=-DMY_DEFINE

            [Unit]
            Description=The Apache HTTP Server
            Wants=httpd-init.service
            After=network.target remote-fs.target nss-lookup.target httpd-init.service
            Documentation=man:httpd.service(8)

            [Service]
            Type=notify
            Environment=LANG=C

            ExecStart=/usr/sbin/httpd $OPTIONS -DFOREGROUND
            ExecReload=/usr/sbin/httpd $OPTIONS -k graceful
            # Send SIGWINCH for graceful stop
            KillSignal=SIGWINCH
            KillMode=mixed
            DevicePolicy=closed
            KeyringMode=private
            LockPersonality=yes
            MemoryDenyWriteExecute=yes
            OOMPolicy=continue
            PrivateDevices=yes
            PrivateTmp=true
            ProtectClock=yes
            ProtectControlGroups=yes
            ProtectHome=read-only
            ProtectHostname=yes
            ProtectKernelLogs=yes
            ProtectKernelModules=yes
            ProtectKernelTunables=yes
            ProtectSystem=yes
            RestrictNamespaces=yes
            RestrictRealtime=yes
            RestrictSUIDSGID=yes
            SystemCallArchitectures=native

            [Install]
            WantedBy=multi-user.target
            """,
        ["sshd.service"] = """
            [Unit]
            Description=OpenSSH server daemon
            Documentation=man:sshd(8) man:sshd_config(5)
            After=network.target sshd-keygen.target
            Wants=sshd-keygen.target

            [Service]
            Type=notify
            EnvironmentFile=-/etc/sysconfig/sshd
            ExecStart=/usr/sbin/sshd -D $OPTIONS
            ExecReload=/bin/kill -HUP $MAINPID
            KillMode=process
            Restart=on-failure
            RestartSec=42s

            [Install]
            WantedBy=multi-user.target
            """,
        ["crond.service"] = """
            [Unit]
            Description=Command Scheduler
            After=auditd.service nss-user-lookup.target systemd-user-sessions.service time-sync.target ypbind.service autofs.service

            [Service]
            EnvironmentFile=/etc/sysconfig/crond
            ExecStart=/usr/sbin/crond -n $CRONDARGS
            ExecReload=/bin/kill -URG $MAINPID
            KillMode=process
            Restart=on-failure
            RestartSec=30s

            [Install]
            WantedBy=multi-user.target
            """,
        ["atd.service"] = """
            [Unit]
            Description=Deferred execution scheduler
            Documentation=man:atd(8)
            After=syslog.target systemd-user-sessions.service

            [Service]
            EnvironmentFile=/etc/sysconfig/atd
            ExecStart=/usr/sbin/atd -f $OPTS
            IgnoreSIGPIPE=no
            KillMode=process

            [Install]
            WantedBy=multi-user.target
            """,
        ["chronyd.service"] = """
            [Unit]
            Description=NTP client/server
            Documentation=man:chronyd(8) man:chrony.conf(5)
            After=ntpdate.service sntp.service ntpd.service
            Conflicts=ntpd.service systemd-timesyncd.service
            ConditionCapability=CAP_SYS_TIME

            [Service]
            Type=notify
            PIDFile=/run/chrony/chronyd.pid
            Environment="OPTIONS="
            EnvironmentFile=-/etc/sysconfig/chronyd
            ExecStart=/usr/sbin/chronyd -n $OPTIONS

            [Install]
            WantedBy=multi-user.target
            """,
        ["tuned.service"] = """
            [Unit]
            Description=Dynamic System Tuning Daemon
            After=systemd-sysctl.service network.target dbus.service polkit.service
            Requires=dbus.service
            Conflicts=cpupower.service auto-cpufreq.service tlp.service power-profiles-daemon.service
            Documentation=man:tuned(8) man:tuned.conf(5) man:tuned-adm(8)

            [Service]
            Type=dbus
            PIDFile=/run/tuned/tuned.pid
            BusName=com.redhat.tuned
            ExecStart=/usr/sbin/tuned -l -P

            [Install]
            WantedBy=multi-user.target
            """,
        ["firewalld.service"] = """
            [Unit]
            Description=firewalld - dynamic firewall daemon
            Before=network-pre.target
            Wants=network-pre.target
            PartOf=dbus.service
            Conflicts=iptables.service ip6tables.service ebtables.service ipset.service
            Documentation=man:firewalld(1)

            [Service]
            EnvironmentFile=-/etc/sysconfig/firewalld
            ExecStart=/usr/sbin/firewalld --nofork --nopid $FIREWALLD_ARGS
            ExecReload=/bin/kill -HUP $MAINPID
            StandardOutput=null
            StandardError=null
            Type=dbus
            BusName=org.fedoraproject.FirewallD1
            KillMode=mixed

            [Install]
            WantedBy=multi-user.target
            """,
        ["rsyslog.service"] = """
            [Unit]
            Description=System Logging Service
            Wants=network.target network-online.target
            After=network.target network-online.target
            Documentation=man:rsyslogd(8) https://www.rsyslog.com/doc/

            [Service]
            Type=notify
            EnvironmentFile=-/etc/sysconfig/rsyslog
            ExecStart=/usr/sbin/rsyslogd -n $SYSLOGD_OPTIONS
            ExecReload=/usr/bin/kill -HUP $MAINPID
            UMask=0066
            StandardOutput=null
            Restart=on-failure
            LimitNOFILE=16384

            [Install]
            WantedBy=multi-user.target
            """,
        ["NetworkManager.service"] = """
            [Unit]
            Description=Network Manager
            Documentation=man:NetworkManager(8)
            Wants=network.target
            After=network-pre.target dbus.service
            Before=network.target
            BindsTo=dbus.service

            [Service]
            Type=dbus
            BusName=org.freedesktop.NetworkManager
            ExecReload=/usr/bin/busctl call org.freedesktop.NetworkManager /org/freedesktop/NetworkManager org.freedesktop.NetworkManager Reload u 0
            ExecStart=/usr/sbin/NetworkManager --no-daemon
            Restart=on-failure
            KillMode=process

            [Install]
            WantedBy=multi-user.target
            """,
        ["rescue.service"] = """
            [Unit]
            Description=Rescue Shell
            Documentation=man:sulogin(8)
            DefaultDependencies=no
            Conflicts=shutdown.target
            After=sysinit.target plymouth-start.service
            Before=shutdown.target

            [Service]
            Environment=HOME=/root
            WorkingDirectory=-/root
            ExecStartPre=-plymouth --wait quit
            ExecStart=-/usr/lib/systemd/systemd-sulogin-shell rescue
            Type=idle
            StandardInput=tty-force
            StandardOutput=inherit
            StandardError=inherit
            KillMode=process
            IgnoreSIGPIPE=no
            SendSIGHUP=yes
            """,
        ["systemd-journald.service"] = """
            [Unit]
            Description=Journal Service
            Documentation=man:systemd-journald.service(8) man:journald.conf(5)
            DefaultDependencies=no
            Requires=systemd-journald.socket
            After=systemd-journald.socket syslog.socket
            Before=sysinit.target

            [Service]
            ExecStart=/usr/lib/systemd/systemd-journald
            Restart=always
            RestartSec=0
            Type=notify
            """,
    };

    /// <summary>Has a running service read its settings again, without stopping it. Null, or why it could not.</summary>
    internal string? ReloadUnit(string name)
    {
        Note("systemd[1]", $"Reloading {NamedUnit(name)}...", 6, name);
        var error = StartingStorage(name) ?? StartingNetwork(name) ?? StartingAdmin(name);
        if (error is null) Note("systemd[1]", $"Reloaded {NamedUnit(name)}.", 6, name);
        return error;
    }
}
