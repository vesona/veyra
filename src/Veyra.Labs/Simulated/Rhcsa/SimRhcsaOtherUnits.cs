using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Units a real server has as well and that nothing here changes: sockets, slices, paths and targets, as Rocky Linux 10.3
/// lists them. Services, timers and mounts are not in this table, because they are files on the practice server.
/// </summary>
internal sealed record OtherUnit(string Sub, string FileState, string Description, string[] Listens, string Activates);

public sealed partial class SimMachine
{
    // Name, the second word of its state while the server runs, the state of its file, what it is, and for a socket where it listens and what it starts.
    private const string OtherUnitRows = """
        proc-sys-fs-binfmt_misc.automount|waiting|static|Arbitrary Executable File Formats File System Automount Point
        lvm-devices-import.path||disabled|lvm-devices-import to create system.devices
        systemd-ask-password-console.path|waiting|static|Dispatch Password Requests to Console Directory Watch
        systemd-ask-password-wall.path|waiting|static|Forward Password Requests to Wall Directory Watch
        init.scope|running||System and Service Manager
        session-1.scope|running||Session 1 of User student
        -.slice|active||Root Slice
        capsule.slice||static|Capsule Slice
        system-getty.slice|active||Slice /system/getty
        system-modprobe.slice|active||Slice /system/modprobe
        system-sshd\x2dkeygen.slice|active||Slice /system/sshd-keygen
        system-systemd\x2dcryptsetup.slice||static|Encrypted Volume Units Service Slice
        system-systemd\x2dveritysetup.slice||static|Verity Protection Service Slice
        system-xfs_scrub.slice||disabled|xfs_scrub background service slice
        system.slice|active||System Slice
        user-1000.slice|active||User Slice of UID 1000
        user.slice|active|static|User and Session Slice
        dbus.socket|running|enabled|D-Bus System Message Bus Socket|/run/dbus/system_bus_socket (Stream)|dbus-broker.service
        lvm2-lvmpolld.socket|listening|enabled|LVM2 poll daemon socket|/run/lvm/lvmpolld.socket (Stream)|lvm2-lvmpolld.service
        sshd-unix-local.socket|listening|generated|OpenSSH Server Socket (systemd-ssh-generator, AF_UNIX Local)|/run/ssh-unix-local/socket (Stream)|
        sshd-vsock.socket|listening|generated|OpenSSH Server Socket (systemd-ssh-generator, AF_VSOCK)|vsock::22 (Stream)|
        syslog.socket||static|Syslog Socket
        systemd-bootctl.socket|listening|static|Boot Entries Service Socket|/run/systemd/io.systemd.BootControl (Stream)|
        systemd-coredump.socket|listening|static|Process Core Dump Socket|/run/systemd/coredump (SequentialPacket)|
        systemd-creds.socket|listening|static|Credential Encryption/Decryption|/run/systemd/io.systemd.Credentials (Stream)|
        systemd-hostnamed.socket|listening|static|Hostname Service Socket|/run/systemd/io.systemd.Hostname (Stream)|systemd-hostnamed.service
        systemd-initctl.socket|listening|static|initctl Compatibility Named Pipe|/run/initctl (FIFO)|systemd-initctl.service
        systemd-journald-audit.socket||disabled|Journal Audit Socket
        systemd-journald-dev-log.socket|running|static|Journal Socket (/dev/log)|/run/systemd/journal/dev-log (Datagram)|systemd-journald.service
        systemd-journald-varlink@.socket||static|Journal Varlink Socket for Namespace %i
        systemd-journald.socket|running|static|Journal Sockets|/run/systemd/journal/socket (Datagram); /run/systemd/journal/stdout (Stream)|systemd-journald.service
        systemd-journald@.socket||disabled|Journal Sockets for Namespace %i
        systemd-pcrextend.socket||disabled|TPM PCR Measurements
        systemd-pcrlock.socket||disabled|Make TPM PCR Policy
        systemd-rfkill.socket|listening|static|Load/Save RF Kill Switch Status /dev/rfkill Watch|/dev/rfkill (Special)|systemd-rfkill.service
        systemd-sysext.socket|listening|disabled|System Extension Image Management|/run/systemd/io.systemd.sysext (Stream)|
        systemd-udevd-control.socket|running|static|udev Control Socket|/run/udev/control (SequentialPacket)|systemd-udevd.service
        systemd-udevd-kernel.socket|running|static|udev Kernel Socket|kobject-uevent 1 (Netlink)|systemd-udevd.service
        systemd-userdbd.socket|running|enabled|User Database Manager Socket|/run/systemd/userdb/io.systemd.Multiplexer (Stream)|systemd-userdbd.service
        basic.target|active|static|Basic System
        blockdev@.target||static|Block Device Preparation for %f
        bluetooth.target||static|Bluetooth Support
        boot-complete.target||static|Boot Completion Check
        cryptsetup-pre.target||static|Local Encrypted Volumes (Pre)
        cryptsetup.target|active|static|Local Encrypted Volumes
        ctrl-alt-del.target||alias|System Reboot
        emergency.target||static|Emergency Mode
        exit.target||disabled|Exit the Container
        factory-reset.target||static|Factory Reset
        final.target||static|Late Shutdown Services
        first-boot-complete.target||static|First Boot Complete
        getty-pre.target||static|Preparation for Logins
        getty.target|active|static|Login Prompts
        graphical.target||static|Graphical Interface
        halt.target||disabled|System Halt
        hibernate.target||static|System Hibernation
        hybrid-sleep.target||static|Hybrid Suspend+Hibernate
        initrd-fs.target||static|Initrd File Systems
        initrd-root-device.target||static|Initrd Root Device
        initrd-root-fs.target||static|Initrd Root File System
        initrd-switch-root.target||static|Switch Root
        initrd-usr-fs.target||static|Initrd /usr File System
        initrd.target||static|Initrd Default Target
        integritysetup-pre.target||static|Local Integrity Protected Volumes (Pre)
        integritysetup.target|active|static|Local Integrity Protected Volumes
        kexec.target||disabled|Reboot via kexec
        local-fs-pre.target|active|static|Preparation for Local File Systems
        local-fs.target|active|static|Local File Systems
        multi-user.target|active|indirect|Multi-User System
        network-online.target|active|static|Network is Online
        network-pre.target|active|static|Preparation for Network
        network.target|active|static|Network
        nss-lookup.target||static|Host and Network Name Lookups
        nss-user-lookup.target|active|static|User and Group Name Lookups
        paths.target|active|static|Path Units
        poweroff.target||disabled|System Power Off
        printer.target||static|Printer Support
        reboot.target||enabled|System Reboot
        remote-cryptsetup.target|active|enabled|Remote Encrypted Volumes
        remote-fs-pre.target||static|Preparation for Remote File Systems
        remote-fs.target|active|enabled|Remote File Systems
        remote-veritysetup.target||disabled|Remote Verity Protected Volumes
        rescue.target||static|Rescue Mode
        runlevel0.target||alias|System Power Off
        runlevel1.target||alias|Rescue Mode
        runlevel2.target||alias|Multi-User System
        runlevel3.target||alias|Multi-User System
        runlevel4.target||alias|Multi-User System
        runlevel5.target||alias|Graphical Interface
        runlevel6.target||alias|System Reboot
        selinux-autorelabel.target||static|Relabel all filesystems and reboot
        shutdown.target||static|System Shutdown
        sigpwr.target||static|Power Failure
        sleep.target||static|Sleep
        slices.target|active|static|Slice Units
        smartcard.target||static|Smart Card
        sockets.target|active|static|Socket Units
        soft-reboot.target||static|Reboot System Userspace
        sound.target||static|Sound Card
        ssh-access.target|active|static|SSH Access Available
        sshd-keygen.target|active|static|sshd-keygen.target
        suspend-then-hibernate.target||static|Suspend; Hibernate if not used for a period of time
        suspend.target||static|Suspend
        swap.target|active|static|Swaps
        sysinit.target|active|static|System Initialization
        system-update-pre.target||static|Offline System Update (Pre)
        system-update.target||static|Offline System Update
        time-set.target||static|System Time Set
        time-sync.target||static|System Time Synchronized
        timers.target|active|static|Timer Units
        tpm2.target||static|Trusted Platform Module
        umount.target||static|Unmount All Filesystems
        usb-gadget.target||static|Hardware activated USB gadget
        veritysetup-pre.target||static|Local Verity Protected Volumes (Pre)
        veritysetup.target|active|static|Local Verity Protected Volumes
        """;

    internal static readonly Dictionary<string, OtherUnit> OtherUnits = OtherUnitRows.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('|'))
        .ToDictionary(f => f[0], f => new OtherUnit(f[1], f[2], f[3], f.Length > 4 ? f[4].Split("; ") : [], f.Length > 5 ? f[5] : ""), StringComparer.Ordinal);

    /// <summary>Whether one of these is active. In the rescue and emergency targets most other targets were never reached.</summary>
    internal bool IsOtherUnitActive(string unit) => OtherUnits.TryGetValue(unit, out var other) && (!unit.EndsWith(".target", StringComparison.Ordinal) ? other.Sub.Length > 0
        : IsTargetActive(unit) || (InRescue ? IsTargetActive("rescue.target") && unit is "local-fs-pre.target" or "local-fs.target" or "swap.target" or "sysinit.target" : other.Sub.Length > 0));
}

public sealed partial class SimCommands
{
    private static Result ListSockets()
    {
        var rows = SimMachine.OtherUnits.SelectMany(u => u.Value.Listens.Select(l => (Listens: l[..l.LastIndexOf(" (", StringComparison.Ordinal)], Unit: u.Key, Starts: u.Value.Activates.Length > 0 ? u.Value.Activates : "-")))
            .OrderBy(r => r.Listens[0] == '/').ThenBy(r => r.Listens, StringComparer.Ordinal).ToList();
        var (first, second) = (rows.Max(r => r.Listens.Length), rows.Max(r => r.Unit.Length));
        var text = new StringBuilder($"{"LISTEN".PadRight(first)} {"UNIT".PadRight(second)} ACTIVATES\n");
        foreach (var (listens, unit, starts) in rows) text.Append($"{listens.PadRight(first)} {unit.PadRight(second)} {starts}\n");
        return new Result(text.Append($"\n{rows.Count} sockets listed.\nPass --all to see loaded but inactive sockets, too.\n").ToString());
    }
}
