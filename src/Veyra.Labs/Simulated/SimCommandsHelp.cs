using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>What <c>help</c> shows: the commands in groups a person can look through, and what each one does.</summary>
public sealed partial class SimCommands
{
    private static readonly (string Title, (string Name, string Does)[] Commands)[] HelpGroups =
    [
        ("Files", [("ls", "list a folder"), ("cat", "show a file"), ("less", "read a file"), ("more", "read a file"), ("head", "first lines"), ("tail", "last lines"),
            ("nano", "edit a file"), ("crontab", "jobs at set times"), ("git", "keep versions of files"), ("cp", "copy"), ("install", "copy and set the owner and mode"), ("rsync", "copy only what changed"), ("mv", "move or rename"), ("rm", "delete"), ("mkdir", "make a folder"), ("rmdir", "delete an empty folder"),
            ("touch", "make a file, or update its time"), ("ln", "make a link"), ("find", "look for files"), ("stat", "details of a file"), ("file", "what kind of file"),
            ("readlink", "where a link points"), ("realpath", "the full path of a name"), ("mktemp", "a new temporary file"), ("basename", "name without the folders"), ("dirname", "the folders of a path"), ("tee", "save and show input"),
            ("truncate", "shrink a file"), ("du", "space used by files"), ("df", "free space on disks")]),
        ("Text", [("grep", "find lines that match"), ("sed", "change text"), ("awk", "work with columns"), ("jq", "read and pick from JSON"), ("sqlite3", "ask a database with SQL"), ("cut", "pick parts of lines"), ("sort", "put lines in order"),
            ("uniq", "drop or count repeats"), ("wc", "count lines and words"), ("tr", "replace characters"), ("column", "line up columns"), ("nl", "number lines"),
            ("paste", "join lines side by side"), ("comm", "what two sorted files share"), ("rev", "reverse each line"), ("tac", "last line first"), ("cmp", "compare two files"), ("diff", "show how two files differ"), ("gzip", "compress a file"), ("gunzip", "open a compressed file"), ("zcat", "read a compressed file"), ("tar", "pack and unpack files"), ("sha256sum", "fingerprint of a file")]),
        ("Users", [("whoami", "your user name"), ("id", "a user's numbers and groups"), ("groups", "a user's groups"), ("who", "who is signed in"), ("w", "who is doing what"), ("last", "who signed in before"), ("lastb", "who was turned away"),
            ("getent", "look up users and more"), ("useradd", "add a user"), ("adduser", "add a user, or put one in a group"), ("deluser", "take a user out of a group"), ("userdel", "delete a user"), ("usermod", "change a user"), ("chsh", "change a login shell"), ("groupadd", "add a group"), ("addgroup", "add a group"), ("gpasswd", "change group members"),
            ("passwd", "set or lock a password"), ("chage", "password and account expiry"), ("sudo", "run as root or another user"), ("visudo", "check or edit sudo rules"), ("su", "run as another user")]),
        ("Access", [("chmod", "change permissions"), ("chown", "change the owner"), ("chgrp", "change the group"), ("getfacl", "show access lists"), ("setfacl", "change access lists"), ("ulimit", "show or set the limit on open files")]),
        ("Services", [("systemctl", "control services"), ("journalctl", "read logs"), ("docker", "run containers"), ("dmesg", "kernel messages")]),
        ("Processes", [("ps", "list processes"), ("top", "busiest processes"), ("pgrep", "find processes by name"), ("pidof", "process numbers of a program"),
            ("kill", "send a signal"), ("pkill", "signal by name"), ("lsof", "open files and ports"), ("free", "memory use"), ("uptime", "time since start")]),
        ("Network", [("ip", "addresses and routes"), ("ss", "listening ports"), ("netstat", "listening ports"), ("ping", "is a host answering"), ("traceroute", "the way to a host"), ("curl", "request a page"),
            ("wget", "download"), ("dig", "ask DNS"), ("host", "name to address"), ("nslookup", "name to address"), ("resolvectl", "name resolution settings"),
            ("hostnamectl", "the server's name"), ("nc", "test a port"), ("nft", "firewall rules"), ("iptables", "firewall rules, the older way"), ("timedatectl", "the server's clock and time zone"), ("ufw", "simple firewall"),
            ("nmcli", "set up network connections"), ("firewall-cmd", "open and close the firewall"), ("showmount", "what a server shares"), ("automount", "mount folders when used")]),
        ("Remote", [("ssh", "sign in to another server"), ("ssh-keygen", "make a key pair"), ("ssh-copy-id", "put your key on a server"), ("scp", "copy files to another server"), ("sftp", "move files to or from another server")]),
        ("Disks", [("findmnt", "what is mounted where"), ("umount", "take a filesystem off"), ("blkid", "what is on each device"), ("wipefs", "remove what is on a device"),
            ("parted", "partition a disk"), ("fdisk", "partition a disk"), ("partprobe", "reread partition tables"), ("udevadm", "wait for new devices"),
            ("pvcreate", "prepare a volume"), ("pvs", "list physical volumes"), ("pvdisplay", "details of physical volumes"), ("pvremove", "take a physical volume off"), ("pvresize", "tell LVM its disk grew"), ("pvmove", "move volumes to another disk"), ("pvscan", "look for physical volumes"),
            ("vgcreate", "make a volume group"), ("vgs", "list volume groups"), ("vgdisplay", "details of volume groups"), ("vgextend", "add to a volume group"), ("vgchange", "change a volume group"), ("vgreduce", "take from a volume group"), ("vgremove", "delete a volume group"), ("vgrename", "rename a volume group"), ("vgscan", "look for volume groups"),
            ("lvcreate", "make a logical volume"), ("lvs", "list logical volumes"), ("lvdisplay", "details of logical volumes"), ("lvextend", "grow a logical volume"), ("lvreduce", "shrink a logical volume"), ("lvremove", "delete a logical volume"), ("lvresize", "resize a logical volume"), ("lvrename", "rename a logical volume"), ("lvscan", "look for logical volumes"),
            ("mkfs", "make a filesystem"), ("mkfs.xfs", "make an XFS filesystem"), ("mkfs.ext4", "make an ext4 filesystem"), ("mkfs.ext3", "make an ext3 filesystem"), ("mkfs.ext2", "make an ext2 filesystem"), ("mkfs.vfat", "make a VFAT filesystem"),
            ("mkswap", "make swap space"), ("swapon", "turn swap on"), ("swapoff", "turn swap off"), ("xfs_growfs", "grow an XFS filesystem"), ("xfs_admin", "label an XFS filesystem"),
            ("resize2fs", "resize an ext filesystem"), ("e2label", "label an ext filesystem"), ("tune2fs", "settings of an ext filesystem"), ("fsck", "check a filesystem"), ("fsck.ext4", "check an ext4 filesystem"), ("e2fsck", "check an ext filesystem"), ("xfs_repair", "check an XFS filesystem")]),
        ("Boot", [("reboot", "restart the server"), ("grubby", "change what kernels start with"), ("grub2-mkconfig", "rebuild the boot menu")]),
        ("System", [("hostname", "show the server's name"), ("uname", "kernel and system"), ("date", "date and time"), ("lsblk", "disks"), ("mount", "what is mounted"),
            ("env", "environment variables"), ("printenv", "environment variables"), ("sleep", "wait a moment"), ("timeout", "end a command after a time"), ("umask", "permissions of new files"), ("which", "where a program is"), ("type", "what a name runs"), ("man", "manual page"), ("apt", "packages"), ("apt-get", "packages")]),
        ("Shell", [("cd", "change folder"), ("pwd", "current folder"), ("echo", "print text"), ("printf", "print with a format"), ("history", "what you typed"),
            ("clear", "clear the screen"), ("test", "check a condition"), ("export", "set a variable"), ("unset", "forget a variable"), ("command", "is a command there"), ("xargs", "give input to a command"), ("seq", "print a run of numbers"), ("yes", "print a line again and again"), ("expr", "work out a sum"), ("read", "take a line of input"), ("break", "leave a loop"), ("continue", "go on to the next round"), (":", "do nothing"), ("true", "succeed"), ("false", "fail"), ("exit", "leave the shell"), ("help", "this list")]),
    ];

    // The first usage line of each, as GNU coreutils 9.4 (Ubuntu 24.04) prints it.
    private static readonly Dictionary<string, string> Usage = new(StringComparer.Ordinal)
    {
        ["ls"] = "[OPTION]... [FILE]...",
        ["cat"] = "[OPTION]... [FILE]...",
        ["cp"] = "[OPTION]... SOURCE... DIRECTORY",
        ["mv"] = "[OPTION]... SOURCE... DIRECTORY",
        ["rm"] = "[OPTION]... [FILE]...",
        ["mkdir"] = "[OPTION]... DIRECTORY...",
        ["rmdir"] = "[OPTION]... DIRECTORY...",
        ["touch"] = "[OPTION]... FILE...",
        ["chmod"] = "[OPTION]... MODE[,MODE]... FILE...",
        ["chown"] = "[OPTION]... [OWNER][:[GROUP]] FILE...",
        ["chgrp"] = "[OPTION]... GROUP FILE...",
        ["ln"] = "[OPTION]... TARGET LINK_NAME",
        ["head"] = "[OPTION]... [FILE]...",
        ["tail"] = "[OPTION]... [FILE]...",
        ["wc"] = "[OPTION]... [FILE]...",
        ["sort"] = "[OPTION]... [FILE]...",
        ["uniq"] = "[OPTION]... [INPUT [OUTPUT]]",
        ["cut"] = "OPTION... [FILE]...",
        ["tee"] = "[OPTION]... [FILE]...",
        ["stat"] = "[OPTION]... FILE...",
        ["du"] = "[OPTION]... [FILE]...",
        ["df"] = "[OPTION]... [FILE]...",
    };

    /// <summary>A short "--help": the real first line, what the command does, and that a real server says more.</summary>
    private Result? ShortHelp(string command) => Usage.TryGetValue(command, out var usage)
        ? new Result($"Usage: {command} {usage}\n{Wrapped($"{Does(command)}.")}\n\n"
            + Wrapped("This simulated server shows a short help. A real server lists every option here.") + "\n")
        : null;

    private static string Does(string command)
    {
        var does = HelpGroups.SelectMany(g => g.Commands).First(c => c.Name == command).Does;
        return char.ToUpperInvariant(does[0]) + does[1..];
    }

    // Only what this server has: the disk and boot commands belong to the practice server, for example. A name added
    // elsewhere and not put in a group yet is still listed.
    private List<(string Title, (string Name, string Does)[] Commands)> Groups()
    {
        var groups = HelpGroups
            .Select(g => (g.Title, Commands: g.Commands.Where(c => Has(machine, c.Name)).ToArray()))
            .Where(g => g.Commands.Length > 0)
            .ToList();
        var other = CommandsOn(machine).Except(HelpGroups.SelectMany(g => g.Commands).Select(c => c.Name)).Select(n => (n, ManualSummary(n))).ToArray();
        if (other.Length > 0) groups.Add(("Other", other));
        return groups;
    }

    // What the practice server's manual says of a command in one line, or nothing.
    private string ManualSummary(string command) =>
        machine.IsRhcsa ? RhcsaManualPages.Names.FirstOrDefault(p => p.Word == command && p.Section[0] is '1' or '8')?.Summary ?? "" : "";

    // Only what is read on the screen is wrapped, never what goes into a pipe or a file.
    private string Wrapped(string line, int indent = 0) => _toTerminal ? Words.Wrap(line, ScreenColumns, indent) : line;

    private Result Help(List<string> args)
    {
        string Bold(string text) => _toTerminal ? $"\x1b[1m{text}\x1b[0m" : text;
        string Heading(string text) => _toTerminal ? $"\x1b[1;36m{text}\x1b[0m" : text;
        // Columns of 13, with a space after a name that is longer than that.
        static string Cell(string name) => name.PadRight(Math.Max(13, name.Length + 1));
        var text = new StringBuilder();
        if (args.FirstOrDefault() is { } wanted)
        {
            foreach (var (title, commands) in Groups())
            {
                if (title.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                {
                    text.Append(Heading(title)).Append('\n');
                    // A description that runs on starts again under itself.
                    foreach (var (name, does) in commands) text.Append(Wrapped($"  {Bold(Cell(name))}{does}", 2 + Cell(name).Length)).Append('\n');
                    return new Result(text.ToString());
                }
                if (commands.FirstOrDefault(c => c.Name == wanted) is { Name: not null } found)
                    return new Result(Wrapped($"{Bold(found.Name)}: {found.Does}") + "\n");
            }
            return Fail($"help: no help topics match '{wanted}'");
        }

        text.Append("Commands on this simulated server\n");
        foreach (var (title, commands) in Groups())
        {
            text.Append('\n').Append(Heading(title.PadRight(11)));
            // Five names to a row, or fewer where the terminal is narrower.
            var (used, inRow) = (11, 0);
            foreach (var (name, _) in commands)
            {
                if (inRow == 5 || inRow > 0 && used + name.Length > ScreenColumns)
                {
                    while (text[^1] == ' ') text.Length--;
                    text.Append('\n').Append(' ', 11);
                    (used, inRow) = (11, 0);
                }
                text.Append(Cell(name));
                (used, inRow) = (used + Cell(name).Length, inRow + 1);
            }
            // No row ends in spaces.
            while (text[^1] == ' ') text.Length--;
        }
        text.Append("\n\n").Append(Wrapped($"{Bold("help network")} says what each one in a group does, {Bold("help ss")} just one.")).Append('\n')
            .Append(Wrapped("Pipes, ;, &&, ||, >, >>, 2>&1, <, $VARIABLES, $(command) and * ? [ab] work.")).Append('\n')
            .Append("Edit files with: sudo nano FILE\n");
        return new Result(text.ToString());
    }
}
