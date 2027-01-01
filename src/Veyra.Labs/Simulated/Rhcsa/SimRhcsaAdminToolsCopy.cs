using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>Files between machines: scp, sftp and rsync over ssh.</summary>
public sealed partial class SimCommands
{
    /// <summary>One side of a copy: a shell on a machine, and who it works as.</summary>
    private sealed record End(SimCommands Shell, string User)
    {
        public SimMachine Machine => Shell.machine;

        // A path on this side: a relative one starts in the shell's folder, which on the far side is the home folder.
        public string Path(string name) => name.Length == 0 ? Shell.Cwd : Shell.Follow(Shell.Full(name));
        /// <summary>The time of a file on this side, as the other side reads it.</summary>
        public DateTime TimeFor(End other, SimFile file) => Machine.ReadOn(other.Machine, file.Modified);
        public SimFile? File(string path) => Shell.Reachable(path, User) ? Machine.Files.GetValueOrDefault(path) : null;
    }

    private static bool IsRemote(string operand) => !operand.StartsWith('-') && operand.IndexOf(':') is var colon and > 0
        && !operand[..colon].Contains('/');

    private static string Leaf(string path) => path.TrimEnd('/')[(path.TrimEnd('/').LastIndexOf('/') + 1)..];

    private sealed class Haul
    {
        public bool Recursive, Preserve, Owners, Dry, Delete;
        public readonly List<Regex> Excluded = [];
        public readonly List<string> Sent = [];
        // The files among them with their sizes, for scp's progress lines.
        public readonly List<(string Name, long Size)> Files = [];
        public readonly StringBuilder Errors = new();
        public long Bytes;
    }

    // Copies a file or a folder to the very path given. Failures are noted and the rest still goes.
    private static void CarryTo(End from, string source, End to, string target, string shown, Haul how, string tool)
    {
        if (from.File(source) is not { } file) return;
        if (how.Excluded.Any(e => e.IsMatch(Leaf(source)) || e.IsMatch(shown))) return;
        if (file.IsDirectory)
        {
            if (!to.Machine.Files.TryGetValue(target, out var existing))
            {
                if (to.Shell.CannotWrite(target, to.User) is { } no) { how.Errors.Append($"{tool}: {(tool == "scp" ? "remote mkdir" : "mkdir")} \"{target}\": {no}\n"); return; }
                if (!how.Dry)
                {
                    var above = to.Machine.Files[Parent(target)];
                    var setgid = (above.Mode & SimMachine.SetGroupId) != 0;
                    to.Machine.Files[target] = new SimFile
                    {
                        IsDirectory = true, Owner = to.User, Group = setgid ? above.Group : to.User,
                        Mode = (how.Preserve ? file.Mode : file.Mode & 0b111_101_101) | (setgid ? SimMachine.SetGroupId : 0), Modified = how.Preserve ? from.TimeFor(to, file) : to.Machine.Now,
                    };
                }
                how.Sent.Add(shown.TrimEnd('/') + "/");
            }
            else if (!existing.IsDirectory) { how.Errors.Append($"{tool}: \"{target}\": Not a directory\n"); return; }
            var children = from.Shell.Children(source).ToList();
            foreach (var child in children)
                CarryTo(from, child, to, target.TrimEnd('/') + "/" + Leaf(child), (shown.Length == 0 || shown == "./" ? "" : shown.TrimEnd('/') + "/") + Leaf(child), how, tool);
            if (how.Delete && to.Machine.Files.ContainsKey(target))
                foreach (var extra in to.Shell.Children(target).Where(c => !children.Any(s => Leaf(s) == Leaf(c))).ToList())
                {
                    if (how.Excluded.Any(e => e.IsMatch(Leaf(extra)))) continue;
                    how.Sent.Add("deleting " + Leaf(extra));
                    if (how.Dry) continue;
                    foreach (var path in to.Machine.Files.Keys.Where(k => k == extra || k.StartsWith(extra + "/", StringComparison.Ordinal)).ToList()) to.Machine.Files.Remove(path);
                }
            return;
        }
        var (content, why) = from.Shell.Read(source, from.User);
        if (why is not null) { how.Errors.Append($"{tool}: {(tool == "scp" ? $"open local \"{source}\"" : $"send_files failed to open \"{source}\"")}: {why}\n"); return; }
        how.Bytes += SizeOf(file);
        var there = to.Machine.Files.GetValueOrDefault(target);
        if (there is { IsDirectory: false } && there.Content == content && how.Preserve && there.Modified == from.TimeFor(to, file)) return;
        if (to.Shell.CannotWrite(target, to.User) is { } refused)
        {
            how.Errors.Append(tool == "scp" ? $"scp: dest open \"{target}\": {refused}\nscp: failed to upload file {shown} to {Parent(target)}/\n" : $"rsync: [receiver] mkstemp \"{target}\" failed: {refused} (13)\n");
            return;
        }
        how.Sent.Add(shown);
        how.Files.Add((Leaf(target), SizeOf(file)));
        if (how.Dry) return;
        to.Shell.Write(target, content!, to.User);
        var made = to.Machine.Files[target];
        // The length of a file made by dd or fallocate, whose bytes are not kept.
        made.Size = file.Size;
        if (how.Preserve) (made.Mode, made.Modified) = (file.Mode, from.TimeFor(to, file));
        else if (there is null) made.Mode = file.Mode & 0b111_101_101;
        if (how.Owners && to.User == "root") (made.Owner, made.Group) = (file.Owner, file.Group);
    }

    private Result Scp(List<string> args, string user)
    {
        const string Use = "usage: scp [-pqr] [-i identity_file] [-o ssh_option] [-P port] source ... target";
        var options = new SshOptions();
        var how = new Haul();
        var operands = new List<string>();
        var quiet = false;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "-P" && i + 1 < args.Count && int.TryParse(args[i + 1], out options.Port)) i++;
            else if (a == "-i" && i + 1 < args.Count) options.Identities.Add(args[++i]);
            else if (a == "-o" && i + 1 < args.Count && options.Set(args[i + 1])) i++;
            else if (a.Length > 1 && a[0] == '-')
                foreach (var letter in a[1..])
                {
                    if (letter == 'r') how.Recursive = true;
                    else if (letter == 'p') how.Preserve = true;
                    else if (letter == 'q') quiet = true;
                    else if (letter is not ('C' or 'O' or '3' or '4' or 'B')) return Fail($"scp: unknown option -- {letter}\n{Use}");
                }
            else operands.Add(a);
        }
        if (operands.Count < 2) return Fail(Use);
        var remotes = operands.Where(IsRemote).ToList();
        var target = operands[^1];
        var sources = operands[..^1];
        if (remotes.Count == 0) return Copy(operands, user, new CopyHow(how.Recursive, how.Preserve, how.Recursive, new Replacing(Replace.Yes, false)));
        var push = IsRemote(target);
        if (push && sources.Any(IsRemote)) return Fail("scp: the practice server cannot copy from one remote machine straight to another");
        var spec = remotes[0][..remotes[0].IndexOf(':')];
        if (remotes.Any(r => r[..r.IndexOf(':')] != spec)) return Fail("scp: the practice server copies from one remote machine at a time");
        if (push)
            foreach (var name in sources)
                if (!machine.Files.ContainsKey(Follow(Full(name)))) return Fail($"scp: stat local \"{name}\": No such file or directory", 255);

        return Connect(spec, options, user, (other, name) =>
        {
            var here = new End(this, user);
            var there = new End(On(other, name), name);
            var (from, to) = push ? (here, there) : (there, here);
            var into = to.Path(push ? target[(target.IndexOf(':') + 1)..] : target);
            var intoFolder = to.File(into) is { IsDirectory: true };
            var meter = new StringBuilder();
            if (sources.Count > 1 && !intoFolder) return Fail($"scp: {into}: Not a directory");
            foreach (var each in sources)
            {
                var path = push ? each : each[(each.IndexOf(':') + 1)..];
                // A pattern on the far side is matched there.
                var found = !push && (path.Contains('*') || path.Contains('?'))
                    ? from.Machine.Files.Keys.Where(k => Parent(k) == Parent(from.Path(path)) && Glob(Leaf(path), false).IsMatch(Leaf(k))).Order(StringComparer.Ordinal).ToList()
                    : [from.Path(path)];
                if (found.Count == 0) how.Errors.Append($"scp: {path}: No such file or directory\n");
                foreach (var source in found)
                {
                    if (from.File(source) is not { } file) { how.Errors.Append($"scp: {path}: No such file or directory\n"); continue; }
                    if (file.IsDirectory && !how.Recursive) { how.Errors.Append($"scp: {(push ? "local" : "download")} \"{path}\" is not a regular file\n{(push ? $"scp: failed to upload file {path} to {into}\n" : "")}"); continue; }
                    var before = how.Files.Count;
                    CarryTo(from, source, to, intoFolder ? into.TrimEnd('/') + "/" + Leaf(source) : into, Leaf(source), how, "scp");
                    foreach (var (sent, size) in how.Files.Skip(before))
                        meter.Append(CultureInfo.InvariantCulture, $"{sent,-40} 100% {size,6}     1.2MB/s   00:00\n");
                }
            }
            return new Result(quiet || !CanAsk ? "" : meter.ToString(), how.Errors.Length > 0 ? 1 : 0, how.Errors.ToString());
        }, "scp: Connection closed\n");
    }


    private Result RemoteRsync(List<string> args, string user)
    {
        var options = new SshOptions();
        var how = new Haul();
        var operands = new List<string>();
        var (verbose, parents) = (false, false);
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] != '-') { operands.Add(a); continue; }
            string? shell = null;
            if (a is "-e" or "--rsh") shell = i + 1 < args.Count ? args[++i] : "";
            else if (a.StartsWith("--rsh=", StringComparison.Ordinal)) shell = a[6..];
            else if (a.StartsWith("--exclude=", StringComparison.Ordinal)) how.Excluded.Add(Glob(a[10..].TrimEnd('/'), false));
            else if (a == "--exclude" && i + 1 < args.Count) how.Excluded.Add(Glob(args[++i].TrimEnd('/'), false));
            else if (a == "--delete") how.Delete = true;
            else if (a == "--dry-run") how.Dry = true;
            else if (a == "--archive") how.Recursive = how.Preserve = how.Owners = true;
            else if (a == "--verbose") verbose = true;
            else if (a == "--mkpath") parents = true;
            else if (a is "--compress" or "--progress" or "--human-readable" or "--quiet") continue;
            else if (a.StartsWith("--", StringComparison.Ordinal)) return Fail($"rsync: the practice server does not have {a}", 1);
            else
                for (var n = 1; n < a.Length; n++)
                {
                    var letter = a[n];
                    if (letter == 'a') how.Recursive = how.Preserve = how.Owners = true;
                    else if (letter == 'r') how.Recursive = true;
                    else if (letter is 'p' or 't') how.Preserve = true;
                    else if (letter is 'o' or 'g') how.Owners = true;
                    else if (letter == 'v') verbose = true;
                    else if (letter == 'n') how.Dry = true;
                    else if (letter == 'e') { shell = n + 1 < a.Length ? a[(n + 1)..] : i + 1 < args.Count ? args[++i] : ""; break; }
                    else if (letter is not ('z' or 'h' or 'q' or 'l' or 'D' or 'P')) return Fail($"rsync: the practice server does not have -{letter}", 1);
                }
            if (shell is null) continue;
            var words = shell.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is not ["ssh", ..]) return Fail("rsync: the practice server can only use ssh as the remote shell", 1);
            for (var n = 1; n + 1 < words.Length; n += 2)
                if (words[n] == "-p") _ = int.TryParse(words[n + 1], out options.Port);
                else if (words[n] == "-i") options.Identities.Add(words[n + 1]);
                else if (words[n] == "-o") options.Set(words[n + 1]);
        }
        if (operands.Count < 2) return Fail("rsync: the practice server needs a source and a destination: rsync -av SOURCE user@host:DESTINATION", 1);
        var target = operands[^1];
        var sources = operands[..^1];
        var push = IsRemote(target);
        if (push && sources.Any(IsRemote)) return Fail("The source and destination cannot both be remote.\nrsync error: syntax or usage error (code 1)", 1);
        var remote = push ? target : sources.First(IsRemote);
        var spec = remote[..remote.IndexOf(':')];
        if (!push && sources.Any(s => !IsRemote(s))) return Fail("rsync: the practice server cannot mix local and remote sources", 1);

        return Connect(spec, options, user, (other, name) =>
        {
            var here = new End(this, user);
            var there = new End(On(other, name), name);
            var (from, to) = push ? (here, there) : (there, here);
            var written = push ? target[(target.IndexOf(':') + 1)..] : target;
            var into = to.Path(written);
            var said = new StringBuilder();
            var existed = to.File(into);
            var asFolder = sources.Count > 1 || written.EndsWith('/') || written.Length == 0 || existed is { IsDirectory: true }
                || sources.Any(s => from.File(from.Path(push ? s : s[(s.IndexOf(':') + 1)..])) is { IsDirectory: true });
            if (parents && !how.Dry) to.Shell.Run($"mkdir -p \"{(asFolder ? into : into[..into.LastIndexOf('/')])}\"", to.User);
            if (asFolder && to.File(into) is null)
            {
                if (to.Shell.CannotWrite(into, to.User) is { } no) return Fail($"rsync: [Receiver] mkdir \"{into}\" failed: {no} (2)\nrsync error: error in file IO (code 11)", 11);
                if (!how.Dry) to.Machine.Files[into] = new SimFile { IsDirectory = true, Owner = to.User, Group = to.User, Mode = SimMachine.Octal("755"), Modified = to.Machine.Now };
                said.Append($"created directory {into}\n");
            }
            var code = 0;
            foreach (var each in sources)
            {
                var path = push ? each : each[(each.IndexOf(':') + 1)..];
                var source = from.Path(path);
                if (from.File(source) is not { } file)
                {
                    how.Errors.Append($"rsync: [sender] link_stat \"{source}\" failed: No such file or directory (2)\n");
                    code = 23;
                    continue;
                }
                if (file.IsDirectory && !how.Recursive) { said.Append($"skipping directory {Leaf(source)}\n"); continue; }
                var contents = file.IsDirectory && (path.EndsWith('/') || path.Length == 0);
                if (contents) CarryTo(from, source, to, into, "./", how, "rsync");
                else CarryTo(from, source, to, asFolder ? into.TrimEnd('/') + "/" + Leaf(source) : into, Leaf(source), how, "rsync");
            }
            if (how.Errors.Length > 0) code = 23;
            var output = verbose
                ? $"{(push ? "sending" : "receiving")} incremental file list\n{said}{Join(how.Sent)}\nsent {how.Bytes + 85:N0} bytes  received 35 bytes  {(how.Bytes + 120) * 2:N0}.00 bytes/sec\ntotal size is {how.Bytes:N0}  speedup is 1.00{(how.Dry ? " (DRY RUN)" : "")}\n"
                : said.ToString().StartsWith("skipping", StringComparison.Ordinal) ? said.ToString() : "";
            if (code != 0) how.Errors.Append($"rsync error: some files/attrs were not transferred (see previous errors) (code 23) at main.c(1394) [sender=3.5.0]\n");
            return new Result(output, code, how.Errors.ToString());
        }, "rsync: connection unexpectedly closed (0 bytes received so far) [sender]\nrsync error: unexplained error (code 255) at io.c(285) [sender=3.5.0]\n");
    }

    private Result Sftp(List<string> args, string user)
    {
        const string Use = "usage: sftp [-b batchfile] [-i identity_file] [-o ssh_option] [-P port] destination";
        var options = new SshOptions();
        string? batch = null, spec = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "-P" && i + 1 < args.Count && int.TryParse(args[i + 1], out options.Port)) i++;
            else if (a == "-i" && i + 1 < args.Count) options.Identities.Add(args[++i]);
            else if (a == "-o" && i + 1 < args.Count && options.Set(args[i + 1])) i++;
            else if (a == "-b" && i + 1 < args.Count) batch = args[++i];
            else if (!a.StartsWith('-') && spec is null) spec = a;
            else return Fail(Use);
        }
        if (spec is null) return Fail(Use);
        List<string>? commands = null;
        if (batch is not null)
        {
            var (content, why) = Read(Full(batch), user);
            if (why is not null) return Fail($"{batch}: {why}");
            commands = Lines(content!);
            options.Batch = true;
        }
        var host = spec[(spec.LastIndexOf('@') + 1)..];
        return Connect(spec, options, user, (other, name) =>
        {
            var local = new End(new SimCommands(machine) { Interactive = false, Cwd = Cwd }, user);
            var remote = new End(On(other, name), name);
            if (commands is not null)
            {
                var all = new StringBuilder();
                foreach (var line in commands)
                {
                    all.Append($"sftp> {line}\n");
                    var (said, failed, done) = SftpLine(line, local, remote, quiet: true);
                    all.Append(said);
                    if (failed is not null) return new Result(all.ToString(), 1, failed);
                    if (done) break;
                }
                return new Result(all.ToString());
            }
            if (!CanAsk) return Fail("sftp: inside a script, give the commands with -b FILE", 1);
            Result Next(string line)
            {
                var (said, failed, done) = SftpLine(line, local, remote, quiet: false);
                return done ? new Result(said) : Ask("sftp> ", false, Next, said, failed ?? "");
            }
            return Ask("sftp> ", false, Next, $"Connected to {host}.\n");
        }, "Connection closed\n");
    }

    // One line typed at "sftp>": what it says, what went wrong if anything, and whether the session is over.
    private static (string Said, string? Failed, bool Done) SftpLine(string line, End local, End remote, bool quiet)
    {
        var words = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count == 0) return ("", null, false);
        var verb = words[0];
        var flags = words.Skip(1).Where(w => w.StartsWith('-')).ToList();
        var rest = words.Skip(1).Where(w => !w.StartsWith('-')).ToList();
        var said = new StringBuilder();
        (string, string?, bool) Wrong(string what) => (said.ToString(), what + "\n", false);
        if (verb is "bye" or "exit" or "quit") return ("", null, true);
        if (verb == "help" || verb == "?")
            return ("Available commands:\nbye  cd  get  help  lcd  lls  lmkdir  lpwd  ls  mkdir  put  pwd  rename  rm  rmdir\n", null, false);
        if (verb == "pwd") return ($"Remote working directory: {remote.Shell.Cwd}\n", null, false);
        if (verb == "lpwd") return ($"Local working directory: {local.Shell.Cwd}\n", null, false);
        if (verb is "cd" or "lcd")
        {
            var side = verb == "cd" ? remote : local;
            var path = rest.Count == 0 ? side.Machine.HomeDirOf(side.User) : side.Path(rest[0]);
            if (side.File(path) is not { } file) return Wrong(verb == "cd" ? "stat remote: No such file or directory" : $"Couldn't change local directory to \"{rest[0]}\": No such file or directory");
            if (!file.IsDirectory) return Wrong($"Can't change directory: \"{path}\" is not a directory");
            side.Shell.Cwd = path;
            return ("", null, false);
        }
        if (verb is "ls" or "lls" or "mkdir" or "lmkdir" or "rm" or "rmdir" or "rename")
        {
            var side = verb.StartsWith('l') && verb != "ls" ? local : remote;
            var command = verb switch { "lls" => "ls", "lmkdir" => "mkdir", "rename" => "mv", var same => same };
            var result = side.Shell.Execute([command, .. flags, .. rest], "", side.User);
            said.Append(result.Output);
            return result.Code == 0 ? (said.ToString(), null, false) : Wrong(result.Error.TrimEnd('\n'));
        }
        if (verb is "get" or "put")
        {
            if (rest.Count == 0) return Wrong($"You must specify at least one path after a {verb} command.");
            var (from, to) = verb == "get" ? (remote, local) : (local, remote);
            var source = from.Path(rest[0]);
            if (from.File(source) is not { } file) return Wrong(verb == "get" ? $"File \"{source}\" not found." : $"stat {rest[0]}: No such file or directory");
            var how = new Haul { Recursive = flags.Any(f => f.Contains('r') || f.Contains('R')), Preserve = flags.Any(f => f.Contains('p') || f.Contains('P')) };
            if (file.IsDirectory && !how.Recursive) return Wrong($"{(verb == "get" ? "download" : "upload")} \"{source}\": not a regular file");
            var into = rest.Count > 1 ? to.Path(rest[1]) : to.Shell.Cwd;
            if (to.File(into) is { IsDirectory: true }) into = into.TrimEnd('/') + "/" + Leaf(source);
            if (!quiet) said.Append(verb == "get" ? $"Fetching {source} to {(rest.Count > 1 ? rest[1] : Leaf(source))}\n" : $"Uploading {source} to {into}\n");
            CarryTo(from, source, to, into, Leaf(source), how, "scp");
            return how.Errors.Length > 0 ? Wrong(how.Errors.ToString().Replace("scp: ", "", StringComparison.Ordinal).TrimEnd('\n')) : (said.ToString(), null, false);
        }
        return Wrong("Invalid command.");
    }
}
