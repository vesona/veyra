namespace Veyra.Labs.Simulated;

/// <summary>
/// The programs of the practice server as files, so that ls, stat, find and a script's own "[ -x /usr/bin/bash ]" see them,
/// and the links that lead to them. Sizes, modes and links are those of Rocky Linux 10.3. Only programs that work here are listed.
/// </summary>
public sealed partial class SimMachine
{
    /// <summary>What a program's file starts with, as a real one does. Its name follows, so that a copy still runs as that program.</summary>
    internal const string ProgramStart = "\x7f" + "ELF";

    // Older names of the folders below /usr and /run, which are links on Rocky.
    private static readonly (string Path, string Target)[] FolderLinks =
        [("/bin", "usr/bin"), ("/sbin", "usr/sbin"), ("/lib", "usr/lib"), ("/lib64", "usr/lib64"), ("/usr/tmp", "../var/tmp"), ("/var/run", "../run"), ("/var/mail", "spool/mail")];

    private static readonly DateTime ProgramsBuilt = new(2026, 9, 14);

    private void SetUpPrograms()
    {
        foreach (var folder in (string[])["/usr/bin", "/usr/sbin", "/usr/lib64", "/usr/libexec", "/usr/include", "/usr/src", "/var/tmp", "/var/spool/mail", "/sys"]) Folder(folder);
        foreach (var (path, target) in FolderLinks) PutLink(path, target);
        foreach (var (folder, table) in ((string, string)[])[("/usr/bin/", ProgramsInBin), ("/usr/sbin/", ProgramsInSbin)])
            foreach (var row in table.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                PutProgram(folder, row.Split(' '));
        PutProgram("/usr/lib/systemd/", ["systemd", "147856"]);
    }

    // A row is a name with its size, and its mode and group where they are not 755 and root. A link has its target instead.
    private void PutProgram(string folder, string[] row)
    {
        var path = folder + row[0];
        if (Files.ContainsKey(path)) return;
        if (!char.IsAsciiDigit(row[1][0])) PutLink(path, row[1]);
        else
        {
            Put(path, ProgramStart + row[0], group: row.ElementAtOrDefault(3) ?? "root", mode: row.ElementAtOrDefault(2) ?? "755");
            Files[path].Size = long.Parse(row[1], System.Globalization.CultureInfo.InvariantCulture);
        }
        Files[path].Modified = ProgramsBuilt;
    }

    private void PutLink(string path, string target)
    {
        if (Files.ContainsKey(path)) return;
        Put(path, "", mode: "777");
        Files[path].Link = target;
    }

    private const string ProgramsInBin = """
        alias 33, apropos 50056, at 57152 4755, atq at, atrm at, awk gawk, basename 36664, bash 1410688, bg 30, bunzip2 bzip2, bzcat bzip2, bzip2 39360, cal 53464
        cat 40744, cd 30, chage 86880 4755, chattr 15888, chcon 61864, chfn 36512 4711, chgrp 65952, chmod 61824, chown 65960, chronyc 107040, chrt 32528
        chsh 24144 4711, clear 15856, cmp 49320, column 44808, comm 40888, command 35, cp 140696, crontab 57520 4755, curl 206152, cut 53200, date 98400
        dd 65824, df 74528, diff 157016, dirname 36488, dmesg 72096, dnf dnf-3, dnf-3 2096, du 99064, echo 32376, env 49544, expr 44864, fallocate 28232
        false 28264, fg 30, find 209304, findmnt 75224, firewall-cmd 143686, firewall-offline-cmd 126906, free 24136, gawk 763792, getent 32688
        gpasswd 78000 4755, grep 165872, groups 36672, gunzip 2339, gzip 99664, head 45000, hostname 28336, hostnamectl 36680, id 44912, install 144848, jobs 32
        journalctl 87048, kill 36632, killall 33536, last 40616, less 233472, ln 61720, logger 41368, ls 141232, lsattr 15896, lsblk 156784, man 118584
        mandb 141120, md5sum 40744, mkdir 66024, mktemp 40832, more 48992, mount 48864 4755, mv 136520, namei 24160, newgrp 41864 4755, nice 36632, nl 40912
        nmcli 979304, nohup 36576, nproc 36680, passwd 91424 4755, paste 40680, pgrep 36592, pidof 24064, ping 161472, pkexec 32256 4755, pkill 36592
        printenv 36480, printf 44928, ps 120592, pwd 36696, python3 python3.12, python3.12 15800, read 32, readlink 40848, realpath 45008, renice 15888
        resolvectl 185928, rev 15880, rm 61856, rmdir 36600, rpm 20432, rsync 631240, scp 140560, sealert 28542, sed 119992, seq 40832, sestatus 24032
        sftp 161176, sh bash, sha1sum 40744, sha256sum 40752, sha384sum 40752, sha512sum 40752, sleep 36672, sort 120176, ssh 901776, ssh-copy-id 14174
        ssh-keygen 474752, stat 77960, su 57344 4755, sudo 297736 4111, sudoreplay 104048 111, sync 36544, systemctl 326656, systemd-analyze 227600
        systemd-tmpfiles 144288, tac 40704, tail 69936, tar 448184, tee 40872, test 36744, timedatectl 49120, timeout 41248, top 141040, touch 82048, tr 49120
        true 28264, truncate 40752, type 32, udevadm 697328, umask 33, umount 36504 4755, unalias 35, uname 36656, uniq 49136, unlink 36648, unxz xz
        uptime 15864, vi 1691256, w 28240, wc 57384, whatis 50056, whereis 32984, which 28464, who 44944, whoami 36656, write 24160 2755 tty, xargs 70056
        xz 95192, xzcat xz, yes 36488, yum dnf-3, zcat 1977
        """;

    private const string ProgramsInSbin = """
        NetworkManager 3886640, adduser useradd, atd 32336, ausearch 123688, blkid 57312, chpasswd 74464, chronyd 391064, crond 78312, e2fsck 373832
        e2label 111344, fatlabel 44904, fdisk 115160, firewalld 9518, fixfiles 12399, fsck 45032, fsck.ext4 373832, getenforce 15792, getsebool 15816
        groupadd 74624, groupdel 66136, groupmems 57192, groupmod 74592, grub2-install 2061072, grub2-mkconfig 9532, grubby 23646, init ../lib/systemd/systemd
        ip 826568, lvcreate lvm, lvdisplay lvm, lvextend lvm, lvm 2553384, lvreduce lvm, lvremove lvm, lvrename lvm, lvresize lvm, lvs lvm, lvscan lvm
        matchpathcon 15840, mkfs 15888, mkfs.ext2 140120, mkfs.ext3 140120, mkfs.ext4 140120, mkfs.fat 57664, mkfs.vfat mkfs.fat, mkfs.xfs 551520, mkswap 57224
        nft 28152, nologin 15864, pam_timestamp_check 15816 4755, parted 102936, partprobe 15832, pidof /usr/bin/pidof, ping ../bin/ping, pvcreate lvm
        pvdisplay lvm, pvmove lvm, pvremove lvm, pvresize lvm, pvs lvm, pvscan lvm, reboot ../bin/systemctl, resize2fs 73664, restorecon setfiles
        rsyslogd 918200, runlevel ../bin/systemctl, runuser 57352, semanage 41741, semodule 33168, sestatus ../bin/sestatus, setenforce 15816, setfiles 24080
        setsebool 19960, shutdown ../bin/systemctl, ss 134592, sshd 400592, swapoff 24184, swapon 44752, sysctl 32448, tune2fs 111344, tuned 3965
        tuned-adm 6837, udevadm ../bin/udevadm, unix_chkpwd 32384 4755, unix_update 36568 700, useradd 141376, userdel 86944, usermod 137104, vgchange lvm
        vgcreate lvm, vgdisplay lvm, vgextend lvm, vgreduce lvm, vgremove lvm, vgrename lvm, vgs lvm, vgscan lvm, vigr vipw, vipw 59592, visudo 273744
        wipefs 36504, xfs_admin 3768, xfs_growfs 36576, xfs_repair 878072
        """;
}
