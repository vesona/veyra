namespace Veyra.Labs.Simulated;

/// <summary>"semodule": the parts of the SELinux policy. Building new ones is not simulated.</summary>
public sealed partial class SimCommands
{
    // What semodule -l lists on Rocky Linux 10.3 with the targeted policy.
    private const string PolicyModules = """
        abrt accountsd acct afs afterburn aide alsa amanda anaconda apache apm application auditadm authlogin automount avahi bacula base bind blkmapd blueman bluetooth boltd boothd
        bootloader bootupd brltty bugzilla cachefilesd calamaris callweaver canna ccs cdrecord certmaster certmonger certwatch cfengine cgroup chrome chronyd cifsutils cinder cipe clock
        clogd cloudform cmirrord cockpit colord comsat condor conntrackd consolekit coreos_installer couchdb courier cpucontrol cpuplug cron ctdb cups cyphesis cyrus daemontools dbadm
        dbskk dbus dcc denyhosts devicekit dhcp dictd dirsrv distcc dmesg dmidecode dnsmasq dovecot dspam fcoe fdo fedoratp fetchmail finger firewalld firewallgui firstboot fprintd
        freeipmi freqset fstools ftp fwupd games geoclue getty git gitosis glance glusterd gnome gnome_remote_desktop go_fdo_server gpg gpm gpsd gssproxy guest hostapd hostname hsqldb
        hwloc hypervkvp ibacm ica icecast iiosensorproxy inetd init inn insights_client iodine iotop ipmievd ipsec iptables irc irqbalance iscsi isns jabber jetty jockey journalctl kafs
        kdump kdumpgui keepalived kerberos keyboardd keystone keyutils kismet kpatch ksmtuned ktalk ktls ldap libraries likewise lldpad loadkeys locallogin lockdev logadm logging logrotate
        logwatch lpd lsm lvm mailscanner mandb mcelog mediawiki memcached minissdpd miscfiles modemmanager modutils mojomojo mon_statd motion mount mozilla mpd mptcpd mrtg mta mysql mythtv
        namespace ncftool netlabel netutils networkmanager ninfod nis nova nscd ntop numad nvme_stas nx obex oddjob opafm opendnssec openhpid openshift openshift-origin opensm openvswitch
        openwsman oracleasm osad pads passenger pcm pcmcia pcscd pegasus permissivedomains pesign pkcs pki plymouthd podsleuth policykit polipo portmap portreserve postfix postgresql ppp
        prelink procmail psad ptchown pulseaudio qatlib qgs qmail qpid quantum quota rabbitmq radius radvd raid rasdaemon rdisc readahead realmd redfish-finder redis remotelogin rhcd rhcs
        rhgb rhnsd rhsmcertd ricci rngd roundup rpc rpcbind rpm rrdcached rshim rssh rsync rtas rtkit rwho samba sambagui sandboxX sanlock sap sasl sbd sblim screen secadm sectoolm
        selinuxutil sendmail sensord setrans setroubleshoot seunshare shorewall slocate slpd slrnpull smartmon smoltclient snapper snmp snort sosreport soundserver spamassassin
        speech-dispatcher squid ssh sslh sssd staff stalld stapserver stratisd stunnel su sudo svnserve swift switcheroo sysadm sysadm_secadm sysnetwork sysstat systemd tangd targetd
        telepathy telnet tftp tgtd thin thumb tmpreaper tomcat tuned tvtime udev ulogd uml unconfined unconfineduser unlabelednet unprivuser updfstab usbmodules usbmuxd userdomain
        userhelper usermanage usernetctl uucp uuidd varnishd vdagent vhostmd virt virt_supplementary vlock vmtools vmware w3c watchdog wdmd webadm webalizer wine wireguard wireshark xen
        xguest xserver zarafa zoneminder zosremote
        """;

    private static readonly char[] BetweenModules = [' ', '\n', '\r'];

    private static Result Semodule(List<string> args, string user)
    {
        if (args.Count == 0) return Fail("At least one mode must be specified.\nusage:  semodule [option]... MODE...");
        if (user != "root") return Fail("semodule:  SELinux policy is not managed or store cannot be accessed.");
        var priority = 400;
        for (var i = 0; i < args.Count; i++)
        {
            var next = args.ElementAtOrDefault(i + 1);
            switch (args[i])
            {
                case "-X" or "--priority" when int.TryParse(next, out var given) && given is > 0 and < 1000: priority = given; i++; break;
                case "-l" or "--list-modules" or "-lstandard": return new Result(Join(PolicyModules.Split(BetweenModules, StringSplitOptions.RemoveEmptyEntries)));
                case "-lfull" or "--list-modules=full":
                    return new Result(Join(PolicyModules.Split(BetweenModules, StringSplitOptions.RemoveEmptyEntries).OrderBy(m => m == "cockpit" ? 0 : 1)
                        .Select(m => $"{(m == "cockpit" ? 200 : 100)} {m,-20} pp          ")));
                case "-B" or "-R" or "-D" or "-DB" or "-N" or "-n" or "--build" or "--reload" or "--disable_dontaudit": break;
                case "-i" or "--install" when next is not null:
                    return Fail($"libsemanage.map_compressed_file: Unable to open {next}. (No such file or directory).\nlibsemanage.semanage_direct_install_file: Unable to read file {next}. (No such file or directory).\nsemodule:  Failed on {next}!");
                case "-r" or "--remove" when next is not null:
                    return Fail($"libsemanage.semanage_direct_remove_key: Unable to remove module {next} at priority {priority}. (No such file or directory).\nsemodule:  Failed!");
                default: return Fail($"semodule: the simulated server does not have {args[i]}");
            }
        }
        return new Result("");
    }
}
