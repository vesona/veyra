using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>What the practice server has to read: manual pages, apropos, --help and /usr/share/doc.</summary>
public sealed partial class SimMachine
{
    private void SetUpDocuments()
    {
        Put("/usr/share/doc/bash/README", "Bash is the GNU Project's shell. See bash(1) for how it expands, redirects and runs commands.\n"
            + "Special parameters in a script: $0 its name, $1 $2 ... its arguments, $# how many, \"$@\" all of them, $? the last exit status.\n");
        Put("/usr/share/doc/openssh/README", "OpenSSH: ssh, scp, sftp, ssh-keygen, ssh-copy-id and the sshd server.\n"
            + "The server reads /etc/ssh/sshd_config, which includes /etc/ssh/sshd_config.d/*.conf first. For each keyword the first value read is used.\n"
            + "Test a configuration with sshd -t and show what is in effect with sshd -T.\n");
        Put("/usr/share/doc/rsync/README.md", "rsync copies and synchronises files, locally or over ssh: rsync -av SOURCE/ user@host:DESTINATION/\n"
            + "A slash after SOURCE copies what is inside it; without the slash the folder itself is copied.\n");
        Put("/usr/share/doc/tar/README", "GNU tar. -c create, -t list, -x extract; -z gzip, -j bzip2, -J xz; -f names the archive.\n");
        Put("/usr/share/doc/sudo/README", "Sudo rules live in /etc/sudoers and /etc/sudoers.d. Edit them with visudo.\n");
    }
}

public sealed partial class SimCommands
{
    private sealed record ManPage(int Section, string Summary, string Synopsis, string Options);

    private static Dictionary<string, ManPage>? _pages;

    private static Dictionary<string, ManPage> Pages => _pages ??= new(StringComparer.Ordinal)
    {
        ["ls"] = new(1, "list directory contents", "ls [OPTION]... [FILE]...", "-a  do not ignore entries starting with .\n-d  list directories themselves, not their contents\n-h  with -l, print sizes like 1K 234M\n-i  print the index number of each file\n-l  use a long listing format\n-R  list subdirectories recursively\n-t  sort by time, newest first"),
        ["cp"] = new(1, "copy files and directories", "cp [OPTION]... SOURCE... DIRECTORY", "-a  archive: -dR and keep all attributes\n-i  prompt before overwrite\n-p  preserve mode, ownership and timestamps\n-r  copy directories recursively"),
        ["mv"] = new(1, "move (rename) files", "mv [OPTION]... SOURCE... DIRECTORY", "-i  prompt before overwrite\n-n  do not overwrite an existing file\n-v  explain what is being done"),
        ["rm"] = new(1, "remove files or directories", "rm [OPTION]... [FILE]...", "-f  ignore nonexistent files, never prompt\n-r  remove directories and their contents recursively"),
        ["ln"] = new(1, "make links between files", "ln [OPTION]... TARGET LINK_NAME", "Without options a hard link is made: a second name for the same file.\n-s  make symbolic links instead of hard links\n-f  remove existing destination files\n-n  treat LINK_NAME that is a symlink to a directory as a normal file"),
        ["chmod"] = new(1, "change file mode bits", "chmod [OPTION]... MODE[,MODE]... FILE...\nchmod [OPTION]... OCTAL-MODE FILE...", "A symbolic mode is [ugoa][+-=][rwxXst]. In a numeric mode 4 is read, 2 write, 1 execute;\nthe leading digit 4 is set-user-ID, 2 set-group-ID, 1 the sticky bit.\n-R  change files and directories recursively\n-v  report every file processed"),
        ["chown"] = new(1, "change file owner and group", "chown [OPTION]... [OWNER][:[GROUP]] FILE...", "-R  operate on files and directories recursively"),
        ["chgrp"] = new(1, "change group ownership", "chgrp [OPTION]... GROUP FILE...", "-R  operate on files and directories recursively"),
        ["stat"] = new(1, "display file or file system status", "stat [OPTION]... FILE...", "-c FORMAT  use FORMAT: %a octal mode, %A mode letters, %U owner, %G group, %h links, %i inode, %n name, %s size"),
        ["find"] = new(1, "search for files in a directory hierarchy", "find [starting-point...] [expression]", "-name PATTERN  -iname PATTERN   the file's name (quote the pattern)\n-type f|d|l                    regular file, directory, symbolic link\n-user NAME   -group NAME       who owns it\n-perm MODE   -perm -MODE  -perm /MODE   exactly, all of, or any of the bits\n-size [+-]N[ckMG]              larger (+) or smaller (-) than N units\n-mtime [+-]N   -mmin [+-]N     changed N days or minutes ago\n-newer FILE                    changed more recently than FILE\n-exec CMD {} \\;                run CMD for each file found\n-exec CMD {} +                 run CMD once with all of them\n-print  -ls  -delete"),
        ["grep"] = new(1, "print lines that match patterns", "grep [OPTION]... PATTERNS [FILE]...", "-i  ignore case\n-v  select lines that do not match\n-w  match whole words    -x  match whole lines\n-c  count matching lines\n-n  show line numbers\n-l  list names of files with a match\n-r  search directories recursively\n-o  print only the matching part\n-E  extended regular expressions (+ ? | ( ) { } without backslashes)\n-F  fixed strings\n-f FILE  take patterns from FILE\n-A N -B N -C N  lines of context\n\nREGULAR EXPRESSIONS\n^ start of line, $ end of line, . any character, * the one before any number of times,\n[abc] one of them, [^abc] none of them, [[:digit:]] [[:alpha:]] [[:space:]]"),
        ["tar"] = new(1, "an archiving utility", "tar {c|t|x}[zjJv]f ARCHIVE [FILE...]", "-c  create an archive\n-t  list an archive\n-x  extract from an archive\n-f ARCHIVE  the archive file\n-z  gzip    -j  bzip2    -J  xz    -a  choose by the suffix\n-C DIR  change to DIR first\n-v  list files as they are handled\n-p  keep permissions\n--exclude=PATTERN  leave matching files out\n\nA leading / is removed from member names, so they extract below the current directory."),
        ["gzip"] = new(1, "compress or expand files", "gzip [-cdfklv] [name ...]", "-d  decompress (gunzip)\n-k  keep the input file\n-c  write to standard output\n-l  list sizes"),
        ["bzip2"] = new(1, "a block-sorting file compressor", "bzip2 [-cdfkv] [name ...]", "-d  decompress (bunzip2)\n-k  keep the input file\n-c  write to standard output"),
        ["xz"] = new(1, "Compress or decompress .xz and .lzma files", "xz [option...] [file...]", "-d  decompress (unxz)\n-k  keep the input file\n-c  write to standard output\n-l  list information"),
        ["ssh"] = new(1, "OpenSSH remote login client", "ssh [-i identity_file] [-l login_name] [-o option] [-p port] destination [command]", "destination is user@host or host.\n-i FILE  the private key to use (default ~/.ssh/id_ed25519 and others)\n-l USER  the user to log in as\n-p PORT  the port on the server\n-o StrictHostKeyChecking=accept-new  accept a new host key without asking\n\nFILES\n~/.ssh/config, ~/.ssh/known_hosts, ~/.ssh/authorized_keys (on the server)"),
        ["ssh-keygen"] = new(1, "OpenSSH authentication key utility", "ssh-keygen [-t ed25519|rsa|ecdsa] [-b bits] [-C comment] [-f file] [-N passphrase]", "-t  the kind of key (ed25519 if not given)\n-f  where to save it (the public key gets .pub)\n-N  the new passphrase; -N \"\" for none\n-p  change the passphrase\n-y  print the public key of a private key\n-l  show the fingerprint\n-R HOST  remove a host from known_hosts"),
        ["ssh-copy-id"] = new(1, "use locally available keys to authorise logins on a remote machine", "ssh-copy-id [-f] [-i [identity_file]] [-p port] [user@]hostname", "Appends your public key to ~/.ssh/authorized_keys on the server, making the\ndirectory and file with the right permissions.\n-i FILE  the public key to install"),
        ["scp"] = new(1, "OpenSSH secure file copy", "scp [-pr] [-i identity_file] [-P port] source ... target", "A remote file is written [user@]host:[path].\n-P PORT  the port (capital P)\n-r  copy directories recursively\n-p  keep modification times and modes"),
        ["sftp"] = new(1, "OpenSSH secure file transfer", "sftp [-b batchfile] [-P port] [user@]host", "Commands at sftp>: ls, cd, pwd, lls, lcd, lpwd, get [-r], put [-r], mkdir, rm, rmdir, rename, bye"),
        ["rsync"] = new(1, "a fast, versatile, remote (and local) file-copying tool", "rsync [OPTION...] SRC... [USER@]HOST:DEST\nrsync [OPTION...] [USER@]HOST:SRC [DEST]", "-a  archive: recursive, keeping links, permissions, times and owners\n-v  verbose\n-z  compress during transfer\n-n  dry run\n--delete  remove files from DEST that are gone from SRC\n--exclude=PATTERN\n-e \"ssh -p PORT\"  the remote shell to use"),
        ["sshd"] = new(8, "OpenSSH daemon", "sshd [-tT]", "-t  test the configuration file and keys\n-T  print the effective configuration (extended test mode)"),
        ["sshd_config"] = new(5, "OpenSSH daemon configuration file", "/etc/ssh/sshd_config", "For each parameter the first obtained value is used. The file includes /etc/ssh/sshd_config.d/*.conf.\nAllowUsers, AllowGroups, DenyUsers, DenyGroups  who may log in\nPasswordAuthentication yes|no\nPermitRootLogin yes|prohibit-password|no\nPort 22\nPubkeyAuthentication yes|no\nAuthorizedKeysFile .ssh/authorized_keys\nApply changes with: systemctl reload sshd"),
        ["su"] = new(1, "run a command with substitute user and group ID", "su [options] [-] [user [argument...]]", "-, -l  start a login shell with the user's own environment\n-c COMMAND  pass one command to the shell"),
        ["sudo"] = new(8, "execute a command as another user", "sudo [-u user] command\nsudo -i", "-i  run a login shell\n-u USER  run as USER instead of root\n-l  list what you may run"),
        ["bash"] = new(1, "GNU Bourne-Again SHell", "bash [options] [command_string | file]", "REDIRECTION\n> file   send standard output to file    >> file  append\n2> file  send standard error to file     &> file  send both\n2>&1     send errors where output goes   < file   read input from file\na | b    output of a is the input of b\n\nSCRIPTS\n$0 $1 $# \"$@\" $?   if ...; then ...; elif ...; else ...; fi\nfor x in LIST; do ...; done    while ...; do ...; done    case $x in PATTERN) ...;; esac\n[ -e -f -d -r -w -x FILE ]   [ STRING = STRING ]   [ N -eq -ne -lt -le -gt -ge N ]\n$(command) is replaced by what the command prints."),
        ["man"] = new(1, "an interface to the system reference manuals", "man [section] page\nman -k keyword\nman -f name", "Sections: 1 user commands, 5 file formats, 8 system administration.\n-k  search the short descriptions (apropos)\n-f  show the short description (whatis)"),
        ["apropos"] = new(1, "search the manual page names and descriptions", "apropos keyword ...", "Same as man -k."),
        ["whatis"] = new(1, "display one-line manual page descriptions", "whatis name ...", "Same as man -f."),
        ["crontab"] = new(1, "maintains crontab files for individual users", "crontab [-u user] {-e | -l | -r} | file", "-e  edit    -l  list    -r  remove"),
        ["df"] = new(1, "report file system disk space usage", "df [OPTION]... [FILE]...", "-h  print sizes like 1K 234M 2G"),
        ["du"] = new(1, "estimate file space usage", "du [OPTION]... [FILE]...", "-h  human readable    -s  only a total for each argument"),
        ["useradd"] = new(8, "create a new user or update default new user information", "useradd [options] LOGIN", "-u UID  -g GROUP  -G GROUPS  -d HOME  -s SHELL  -c COMMENT"),
        ["usermod"] = new(8, "modify a user account", "usermod [options] LOGIN", "-aG GROUPS  add to supplementary groups    -s SHELL    -L  lock    -U  unlock"),
        ["groupadd"] = new(8, "create a new group", "groupadd [options] NEWGROUP", "-g GID"),
        ["passwd"] = new(1, "update user's authentication tokens", "passwd [options] [LOGIN]", "-l  lock    -u  unlock    -e  expire    -S  status"),
        ["systemctl"] = new(1, "Control the systemd system and service manager", "systemctl [OPTIONS...] COMMAND [UNIT...]", "status start stop restart reload enable disable --now is-active is-enabled"),
        ["journalctl"] = new(1, "Print log entries from the systemd journal", "journalctl [OPTIONS...]", "-u UNIT    -b    -e    -x    -f"),
        ["id"] = new(1, "print real and effective user and group IDs", "id [OPTION]... [USER]", "-u  -g  -G  -n"),
        ["namei"] = new(1, "follow a pathname until a terminal point is found", "namei [options] pathname...", "-l  show owner, group and mode of every part of the path"),
        ["nano"] = new(1, "Nano's ANOther editor, inspired by Pico", "nano [options] [file]", "^O save    ^X exit"),
        ["vi"] = new(1, "Vi IMproved, a programmer's text editor", "vi [options] [file ..]", "Normal mode: h j k l move, i a o insert, x dd yy p, u undo, /text search.\nEsc returns to normal mode.  :w save  :q quit  :wq save and quit  :q! quit without saving"),
    };

    private static readonly Dictionary<(string, int), ManPage> OtherSections = new()
    {
        [("crontab", 5)] = new(5, "files used to schedule the execution of programs", "/etc/crontab, /etc/cron.d/*, /var/spool/cron/*", "minute hour day-of-month month day-of-week command\nFiles in /etc also name the user before the command."),
        [("passwd", 5)] = new(5, "password file", "/etc/passwd", "name:password:UID:GID:comment:home:shell"),
    };

    private static string Heading(string name, ManPage page)
    {
        var title = $"{name.ToUpperInvariant()}({page.Section})";
        var middle = page.Section == 5 ? "File Formats" : page.Section == 8 ? "System Administration" : "User Commands";
        return $"{title,-26}{middle,-28}{title}";
    }

    private Result Manual(List<string> args)
    {
        if (args.Count > 0 && args[0] is "-k" or "--apropos") return Apropos("apropos", args[1..]);
        if (args.Count > 0 && args[0] is "-f" or "--whatis") return Apropos("whatis", args[1..]);
        int? section = null;
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (words.Count > 1 && int.TryParse(words[0], out var number)) (section, words) = (number, words[1..]);
        if (words.Count == 0) return Fail("What manual page do you want?\nFor example, try 'man man'.");
        var name = words[0] switch { "vim" => "vi", "gunzip" or "zcat" => "gzip", "bunzip2" => "bzip2", "unxz" => "xz", var other => other };
        var page = section is { } wanted && OtherSections.TryGetValue((name, wanted), out var special) ? special : Pages.GetValueOrDefault(name);
        if (page is not null && section is not null && page.Section != section) page = null;
        if (page is null)
        {
            // Older short pages of the general shell, for commands with none here.
            if (section is null && Man([name]) is { Code: 0 } general) return general;
            return Fail(section is null ? $"No manual entry for {words[0]}" : $"No manual entry for {words[0]} in section {section}", 16);
        }
        static string Indent(string text) => string.Join('\n', text.Split('\n').Select(l => l.Length > 0 ? "       " + l : l));
        return new Result($"{Heading(name, page)}\n\nNAME\n       {name} - {page.Summary}\n\nSYNOPSIS\n{Indent(page.Synopsis)}\n\nDESCRIPTION\n{Indent(page.Options)}\n\n"
            + "       This practice server keeps a shorter page than a real one.\n");
    }

    private Result Apropos(string command, List<string> args)
    {
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (words.Count == 0) return Fail($"{command} what?");
        var whole = command == "whatis";
        var all = Pages.Select(p => (Name: p.Key, p.Value)).Concat(OtherSections.Select(p => (Name: p.Key.Item1, p.Value)))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Value.Section).ToList();
        var text = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var word in words)
        {
            Regex? test = null;
            if (!whole) test = new Regex(Regex.Escape(word), RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            var found = all.Where(p => whole ? p.Name == word : test!.IsMatch(p.Name) || test.IsMatch(p.Value.Summary)).ToList();
            if (found.Count == 0) errors.Append($"{word}: nothing appropriate.\n");
            foreach (var (name, page) in found) text.Append($"{$"{name} ({page.Section})",-20} - {page.Summary}\n");
        }
        return new Result(text.ToString(), text.Length > 0 ? 0 : 16, errors.ToString());
    }

    private Result? HelpFromManual(string command) => Pages.TryGetValue(command, out var page) && command is not ("bash" or "man")
        ? new Result($"Usage: {page.Synopsis.Replace("\n", "\n  or:  ", StringComparison.Ordinal)}\n{char.ToUpperInvariant(page.Summary[0])}{page.Summary[1..]}.\n\n{page.Options}\n\n"
            + "This practice server lists the common options only.\n")
        : null;
}
