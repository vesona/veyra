using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>rsync between the two machines, over ssh.</summary>
public sealed partial class SimCommands
{
    /// <summary>One side of a copy: a shell on a machine, and who it works as.</summary>
    private sealed record End(SimCommands Shell, string User)
    {
        public SimMachine Machine => Shell.machine;

        // A path on this side: a relative one starts in the shell's folder, which on the far side is the home folder.
        public string Path(string name) => name.Length == 0 ? Shell.Cwd : Shell.Follow(Shell.Full(name));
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
                if (to.Shell.CannotWrite(target, to.User) is { } no) { how.Errors.Append($"{tool}: mkdir \"{target}\": {no}\n"); return; }
                if (!how.Dry)
                {
                    var above = to.Machine.Files[Parent(target)];
                    var setgid = (above.Mode & SimMachine.SetGroupId) != 0;
                    to.Machine.Files[target] = new SimFile
                    {
                        IsDirectory = true, Owner = to.User, Group = setgid ? above.Group : to.User,
                        Mode = (how.Preserve ? file.Mode : file.Mode & 0b111_101_101) | (setgid ? SimMachine.SetGroupId : 0), Modified = how.Preserve ? file.Modified : to.Machine.Now,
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
        if (why is not null) { how.Errors.Append($"{tool}: send_files failed to open \"{source}\": {why}\n"); return; }
        how.Bytes += content!.Length;
        var there = to.Machine.Files.GetValueOrDefault(target);
        if (there is { IsDirectory: false } && there.Content == content && how.Preserve && there.Modified == file.Modified) return;
        if (to.Shell.CannotWrite(target, to.User) is { } refused)
        {
            how.Errors.Append($"rsync: [receiver] mkstemp \"{target}\" failed: {refused} (13)\n");
            return;
        }
        how.Sent.Add(shown);
        if (how.Dry) return;
        to.Shell.Write(target, content, to.User);
        var made = to.Machine.Files[target];
        if (how.Preserve) (made.Mode, made.Modified) = (file.Mode, file.Modified);
        else if (there is null) made.Mode = file.Mode & 0b111_101_101;
        if (how.Owners && to.User == "root") (made.Owner, made.Group) = (file.Owner, file.Group);
    }

    private Result RemoteRsync(List<string> args, string user)
    {
        var port = 22;
        string? identity = null;
        var batch = false;
        var strict = "ask";
        var how = new Haul();
        var operands = new List<string>();
        var verbose = false;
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
                if (words[n] == "-p") _ = int.TryParse(words[n + 1], out port);
                else if (words[n] == "-i") identity = Full(words[n + 1]);
                else if (words[n] == "-o")
                {
                    batch |= words[n + 1].Equals("BatchMode=yes", StringComparison.OrdinalIgnoreCase);
                    if (words[n + 1].StartsWith("StrictHostKeyChecking=", StringComparison.OrdinalIgnoreCase)) strict = words[n + 1][(words[n + 1].IndexOf('=') + 1)..];
                }
        }
        if (operands.Count < 2) return Fail("rsync: the practice server needs a source and a destination: rsync -av SOURCE user@host:DESTINATION", 1);
        var target = operands[^1];
        var sources = operands[..^1];
        var push = IsRemote(target);
        if (push && sources.Any(IsRemote)) return Fail("The source and destination cannot both be remote.\nrsync error: syntax or usage error (code 1)", 1);
        var remote = push ? target : sources.First(IsRemote);
        var spec = remote[..remote.IndexOf(':')];
        if (!push && sources.Any(s => !IsRemote(s))) return Fail("rsync: the practice server cannot mix local and remote sources", 1);

        var (peer, who, host, error) = SshTo(spec, user, port);
        const string Closed = "rsync: connection unexpectedly closed (0 bytes received so far) [sender]\nrsync error: unexplained error (code 255) at io.c(285) [sender=3.5.0]\n";
        if (error is not null) return error with { Error = error.Error + Closed };
        var signed = SignIn(peer!, who, host, user, identity, batch, strict, greeting =>
        {
            var here = new End(this, user);
            var there = new End(On(peer!, who), who);
            var (from, to) = push ? (here, there) : (there, here);
            var written = push ? target[(target.IndexOf(':') + 1)..] : target;
            var into = to.Path(written);
            var said = new StringBuilder();
            var existed = to.File(into);
            var asFolder = sources.Count > 1 || written.EndsWith('/') || written.Length == 0 || existed is { IsDirectory: true }
                || sources.Any(s => from.File(from.Path(push ? s : s[(s.IndexOf(':') + 1)..])) is { IsDirectory: true });
            if (asFolder && existed is null)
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
            return new Result(output, code, greeting + how.Errors);
        });
        return signed.Code == 255 ? signed with { Error = signed.Error + Closed } : signed;
    }
}
