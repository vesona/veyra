using System.Globalization;
using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// essential tools, permissions, links, archives, shell scripts and vim
public sealed partial class SimMachine
{
    private const string PeerMarker = "/var/lib/veyralab/peer";

    private void SetUpTools()
    {
        SetUpSshServer();
        SetUpDocuments();
        if (!Files.ContainsKey("/root")) Put("/root/.bash_profile", "# .bash_profile\n");
        Files["/root"].Mode = Octal("550");
        // The second machine is set up as this one is, without a third.
        if (Files.ContainsKey(PeerMarker)) return;
        AddHostName("192.168.122.10", "servera");
        AddHostName("192.168.122.11", "serverb");
        if (!Peers.TryGetValue("serverb", out var other))
        {
            other = new SimMachine(Clock);
            other.Put(PeerMarker, "");
            other.SetUpRhcsa();
            other.Rename("serverb");
            other.Put("/etc/hostname", "serverb\n");
            Peers["serverb"] = other;
        }
        other.SetUpSshServer();
        other.AddHostName("192.168.122.10", "servera");
        other.SetPassword(Learner, "student");
        other.SetPassword("root", "redhat");
        other.StopUnit("sshd.service");
        other.StartUnit("sshd.service");
        SetPassword(Learner, "student");
        SetPassword("root", "redhat");
    }

    private void AddHostName(string address, string name)
    {
        var hosts = Files.GetValueOrDefault("/etc/hosts")?.Content ?? "127.0.0.1 localhost\n";
        if (hosts.Split('\n').Any(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Contains(name) && !l.StartsWith("127.", StringComparison.Ordinal))) return;
        Put("/etc/hosts", hosts.TrimEnd('\n') + $"\n{address} {name}.lab.example.com {name}\n");
    }

    private const string PasswordStore = "/var/lib/veyralab/passwords";

    /// <summary>The passwords ssh asks for. An account with none recorded takes any password that is not empty.</summary>
    internal void SetPassword(string user, string password)
    {
        var lines = (Files.GetValueOrDefault(PasswordStore)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith(user + ":", StringComparison.Ordinal)).Append($"{user}:{password}");
        Put(PasswordStore, string.Join('\n', lines) + "\n", "root", "root", "600");
    }

    internal bool PasswordFits(string user, string typed) =>
        (Files.GetValueOrDefault(PasswordStore)?.Content ?? "").Split('\n').FirstOrDefault(l => l.StartsWith(user + ":", StringComparison.Ordinal)) is { } line
            ? line[(user.Length + 1)..] == typed : typed.Length > 0;

    /// <summary>A file's inode number, the next free one the first time it is asked for.</summary>
    internal int InodeOf(SimFile file)
    {
        if (file.Inode == 0) file.Inode = Math.Max(131_000, Files.Values.Max(f => f.Inode)) + 1;
        return file.Inode;
    }

    // Numbers every file that has more than one name, just before the machine is written down.
    private Dictionary<string, SimFile> NumberHardLinks()
    {
        if (!IsRhcsa) return Files;
        var seen = new HashSet<SimFile>(ReferenceEqualityComparer.Instance);
        foreach (var file in Files.Values)
            if (!seen.Add(file)) InodeOf(file);
        return Files;
    }

    private void BootTools() { }
    private string? StartingTools(string unit) => unit == "sshd.service" ? StartingSshd() : null;
    private void StoppedTools(string unit) { }
}

public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaToolsNames =>
    [
        "ssh", "ssh-keygen", "ssh-copy-id", "scp", "sftp", "sshd", "gzip", "gunzip", "zcat", "bzip2", "bunzip2", "bzcat", "xz", "unxz", "xzcat",
        "apropos", "whatis", "man", "namei", "vi", "vim",
    ];

    private Result? RhcsaTools(string command, List<string> args, string stdin, string user)
    {
        if (args is ["--help"] && HelpFromManual(command) is { } help) return help;
        return command switch
        {
            "ssh" => Ssh(args, stdin, user),
            "ssh-keygen" => SshKeygen(args, user),
            "ssh-copy-id" => SshCopyId(args, user),
            "ssh-add" or "ssh-agent" => Fail($"{command}: the practice server does not have an ssh agent. ssh asks for the passphrase each time.", 127),
            "scp" => Scp(args, user),
            "sftp" => Sftp(args, user),
            "sshd" => SshdCommand(args, user),
            "rsync" when args.Any(IsRemote) => RemoteRsync(args, user),
            "tar" => PracticeTar(args, stdin, user),
            "star" => Fail("bash: star: command not found", 127),
            "gzip" or "gunzip" or "zcat" or "bzip2" or "bunzip2" or "bzcat" or "xz" or "unxz" or "xzcat" => Compressor(command, args, stdin, user),
            "file" => CompressedKind(args, user),
            "ln" when args.Any(a => a is "--no-dereference" || (a.Length > 1 && a[0] == '-' && a[1] != '-' && a.Contains('n'))) => ReplaceLink(args, user),
            "man" => Manual(args),
            "apropos" or "whatis" => Apropos(command, args),
            "mandb" => user == "root" ? new Result("Processing manual pages under /usr/share/man...\n0 man subdirectories contained newer manual pages.\n0 manual pages were added.\n")
                : Fail("mandb: can't update the index cache: Permission denied"),
            "info" => Fail("info: the practice server has manual pages (man) and /usr/share/doc, not info pages", 127),
            "namei" => Namei(args, user),
            "stat" => PracticeStat(args, user),
            "grep" or "egrep" or "fgrep" => PracticeGrep(command, args, stdin, user),
            "bash" or "sh" when args.Count > 0 && args[0] is "-x" or "-n" or "-v" => Fail($"{command}: the practice server does not trace or syntax-check scripts ({args[0]}). Run the script itself.", 2),
            _ => ScriptOnPath(command, args, stdin, user),
        };
    }

    // The sticky bit: in such a folder only the owner of a file, the owner of the folder or root takes it away.
    private bool Stuck(string path, string user) => machine.IsRhcsa && user != "root" && machine.Files.TryGetValue(Parent(path), out var folder)
        && (folder.Mode & Sticky) != 0 && folder.Owner != user && machine.Files[path].Owner != user;

    // ln -n: a link that points to a folder is itself replaced, not the folder filled.
    private Result ReplaceLink(List<string> args, string user)
    {
        var plain = args.Where(a => a != "--no-dereference").Select(a => a.Length > 1 && a[0] == '-' && a[1] != '-' ? a.Replace("n", "", StringComparison.Ordinal) : a)
            .Where(a => a != "-").ToList();
        var names = plain.Where(a => !a.StartsWith('-')).ToList();
        var forced = plain.Any(a => a == "--force" || (a.StartsWith('-') && a.Contains('f')));
        if (names.Count == 2 && machine.Files.TryGetValue(Full(names[1]), out var there) && there.Link is not null)
        {
            if (!forced) return Fail($"ln: failed to create symbolic link '{names[1]}': File exists");
            if (machine.Files.TryGetValue(Parent(Full(names[1])), out var folder) && machine.Allows(folder, user, 2) && !Stuck(Full(names[1]), user))
                machine.Files.Remove(Full(names[1]));
        }
        return MakeLink(plain, user);
    }

    // grep -f FILE reads the patterns from a file, and egrep and fgrep are grep -E and -F.
    private Result PracticeGrep(string command, List<string> args, string stdin, string user)
    {
        var words = new List<string>();
        if (command != "grep") words.Add(command == "egrep" ? "-E" : "-F");
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            var at = a.Length > 1 && a[0] == '-' && a[1] != '-' ? a.IndexOf('f') : -1;
            string? file = null;
            if (at > 0)
            {
                file = at + 1 < a.Length ? a[(at + 1)..] : i + 1 < args.Count ? args[++i] : "";
                if (at > 1) words.Add(a[..at]);
            }
            else if (a.StartsWith("--file=", StringComparison.Ordinal)) file = a[7..];
            else { words.Add(a); continue; }
            var (content, why) = file == "-" ? (stdin, null) : Read(Full(file), user);
            if (why is not null) return Fail($"grep: {file}: {why}", 2);
            var patterns = Lines(content!);
            if (patterns.Count == 0) return new Result("", 1);
            foreach (var pattern in patterns) words.AddRange(["-e", pattern]);
        }
        return GrepCommand(words, stdin, user);
    }

    private Result PracticeStat(List<string> args, string user)
    {
        var at = args.IndexOf("-c");
        if (at >= 0 && at + 1 < args.Count && args[at + 1].Contains("%i", StringComparison.Ordinal))
        {
            var names = args.Where((_, i) => i != at && i != at + 1).ToList();
            var results = names.Select(n => machine.Files.TryGetValue(Full(n), out var found)
                ? StatAll(["-c", args[at + 1].Replace("%i", machine.InodeOf(found).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal), n], user)
                : Fail($"stat: cannot statx '{n}': No such file or directory")).ToList();
            return new Result(string.Concat(results.Select(r => r.Output)), results.Select(r => r.Code).DefaultIfEmpty(1).Max(), string.Concat(results.Select(r => r.Error)));
        }
        if (at >= 0) return StatAll(args, user);
        var said = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        foreach (var name in args.Where(a => !a.StartsWith('-')))
        {
            var one = StatAll([name], user);
            errors.Append(one.Error);
            code = Math.Max(code, one.Code);
            if (one.Code != 0) continue;
            var file = machine.Files[Full(name)];
            var lines = one.Output.Split('\n').ToList();
            lines.Insert(2, $"Device: 8,2\tInode: {machine.InodeOf(file),-11} Links: {LinkCount(Full(name), file)}");
            said.Append(string.Join('\n', lines));
        }
        return args.All(a => a.StartsWith('-')) ? Missing("stat", "missing operand") : new Result(said.ToString(), code, errors.ToString());
    }

    private Result Namei(List<string> args, string user)
    {
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (names.Count == 0 || args.Any(a => a is not ("-l" or "-m" or "-o") && a.StartsWith('-')))
            return Fail("Usage:\n namei [options] <pathname>...\n\n(The practice server has -l, -m and -o.)");
        var text = new StringBuilder();
        var code = 0;
        foreach (var name in names)
        {
            var path = name.StartsWith('/') ? name : Cwd.TrimEnd('/') + "/" + name;
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var rows = new List<(SimFile? File, string Part)> { (machine.Files.GetValueOrDefault("/"), "/") };
            var walked = "";
            foreach (var part in parts)
            {
                walked += "/" + part;
                rows.Add((machine.Files.GetValueOrDefault(walked), part));
            }
            text.Append($"f: {name}\n");
            var owners = rows.Max(r => r.File?.Owner.Length ?? 4);
            var groups = rows.Max(r => r.File?.Group.Length ?? 4);
            foreach (var (file, part) in rows)
            {
                var mode = part == "/" && file is null ? "dr-xr-xr-x" : file is null ? "" : Symbolic(file);
                if (mode.Length == 0) { text.Append($"             {part} - No such file or directory\n"); code = 1; break; }
                text.Append(args.Contains("-l") ? $"{mode} {(file?.Owner ?? "root").PadRight(owners)} {(file?.Group ?? "root").PadRight(groups)} {part}\n"
                    : args.Contains("-m") ? $" {mode} {part}\n" : args.Contains("-o") ? $" {mode[0]} {(file?.Owner ?? "root").PadRight(owners)} {(file?.Group ?? "root").PadRight(groups)} {part}\n" : $" {mode[0]} {part}\n");
            }
        }
        return new Result(text.ToString(), code);
    }

    // "myscript" is found in the folders on the path, as bash finds it.
    private Result? ScriptOnPath(string command, List<string> args, string stdin, string user)
    {
        if (command.Contains('/') || AllNames.Contains(command)) return null;
        var home = HomeOf(user);
        foreach (var folder in new[] { $"{home}/.local/bin", $"{home}/bin", "/usr/local/sbin", "/usr/local/bin" })
        {
            var path = Follow(folder + "/" + command);
            if (machine.Files.TryGetValue(path, out var file) && !file.IsDirectory && Reachable(path, user) && machine.Allows(file, user, 1)
                && (file.Mode & 0b001_001_001) != 0)
                return RunScriptFile("bash", folder + "/" + command, args, stdin, user);
        }
        return null;
    }
}
