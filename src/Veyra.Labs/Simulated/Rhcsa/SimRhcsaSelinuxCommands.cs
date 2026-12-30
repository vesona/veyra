using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>The SELinux commands of the practice server.</summary>
public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaSelinuxNames =
        ["ausearch", "chcon", "fixfiles", "getenforce", "getsebool", "matchpathcon", "restorecon", "semanage", "semodule", "sestatus", "setenforce", "setsebool"];

    private Result? RhcsaSelinux(string command, List<string> args, string stdin, string user) => command switch
    {
        "getenforce" => new Result(machine.SelinuxDisabled ? "Disabled\n" : machine.SelinuxEnforcing ? "Enforcing\n" : "Permissive\n"),
        "setenforce" when machine.SelinuxDisabled => Fail("setenforce: SELinux is disabled"),
        "setenforce" => SetEnforce(args, user),
        "getsebool" or "setsebool" when machine.SelinuxDisabled => Fail($"{command}:  SELinux is disabled"),
        "sestatus" => SeStatus(),
        "getsebool" => GetSebool(args),
        "setsebool" => SetSebool(args, user),
        "restorecon" => Restorecon(args, user),
        "fixfiles" => FixFiles(args, user),
        "chcon" => Chcon(args, user),
        "matchpathcon" => MatchPathCon(args),
        "semanage" => Semanage(args, user),
        "semodule" => Semodule(args, user),
        "ausearch" => AuSearch(args, user),
        "id" when args is ["-Z"] => new Result("unconfined_u:unconfined_r:unconfined_t:s0-s0:c0.c1023\n"),
        "ps" when args.Any(a => a.Contains('Z')) => PsContexts(),
        _ => null,
    };

    private Result SeStatus() => machine.SelinuxDisabled ? new("SELinux status:                 disabled\n") : new(
        "SELinux status:                 enabled\nSELinuxfs mount:                /sys/fs/selinux\nSELinux root directory:         /etc/selinux\n"
        + "Loaded policy name:             targeted\n"
        + $"Current mode:                   {(machine.SelinuxEnforcing ? "enforcing" : "permissive")}\n"
        + $"Mode from config file:          {machine.SelinuxConfigMode}\n"
        + "Policy MLS status:              enabled\nPolicy deny_unknown status:     allowed\nMemory protection checking:     actual (secure)\nMax kernel policy version:      33\n");

    // ---- Booleans ----------------------------------------------------------------------------

    private Result GetSebool(List<string> args)
    {
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (args.Contains("-a")) names = [.. SimMachine.Booleans.Keys];
        if (names.Count == 0) return Fail("usage: getsebool -a or getsebool boolean...", 1);
        var said = new StringBuilder();
        foreach (var name in names)
        {
            if (!SimMachine.Booleans.ContainsKey(name)) return Fail($"Error getting active value for {name}", 255);
            said.Append($"{name} --> {(machine.BooleanOn(name) ? "on" : "off")}\n");
        }
        return new Result(said.ToString());
    }

    private Result SetSebool(List<string> args, string user)
    {
        var keep = args.Contains("-P");
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        var pairs = words.All(w => w.Contains('=')) ? words.Select(w => w.Split('=', 2)).ToList() : words is [var one, var value] ? [[one, value]] : [];
        if (pairs.Count == 0) return Fail("\nUsage:  setsebool [ -NPV ] boolean value | bool1=val1 bool2=val2...\n", 1);
        if (user != "root") return Fail(keep ? "Cannot set persistent booleans, please try as root." : "Could not change active booleans. Please try as root: Permission denied", 255);
        foreach (var pair in pairs)
        {
            if (!SimMachine.Booleans.ContainsKey(pair[0])) return Fail(keep ? $"Boolean {pair[0]} is not defined" : "Could not change active booleans: Invalid boolean", 255);
            bool? on = pair[1] is "on" or "1" or "true" ? true : pair[1] is "off" or "0" or "false" ? false : null;
            if (on is null) return Fail($"setsebool: illegal value {pair[1]} for boolean {pair[0]}", 255);
            machine.SetBoolean(pair[0], on.Value, keep);
        }
        return new Result("");
    }

    // ---- file labels -------------------------------------------------------------------------

    private IEnumerable<string> Tree(string root, bool deep) => !deep ? [root]
        : machine.Files.Keys.Where(k => k == root || k.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();

    private Result Restorecon(List<string> args, string user)
    {
        var flags = string.Concat(args.Where(a => a.StartsWith('-')).Select(a => a.TrimStart('-')));
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (names.Count == 0) return Fail("usage:  restorecon [-ciIDFUmnprRv0xT] [-e excludedir] pathname...", 255);
        if (flags.FirstOrDefault(c => !"rRvnFiDp".Contains(c)) is var bad and not '\0') return Fail($"restorecon: invalid option -- '{bad}'", 1);
        var (verbose, dry, deep) = (flags.Contains('v') || flags.Contains('n'), flags.Contains('n'), flags.Contains('r') || flags.Contains('R'));
        var said = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var name in names)
        {
            var root = Full(name);
            if (!machine.Files.ContainsKey(root)) { errors.Append($"restorecon: open({root}) failed: No such file or directory\n"); continue; }
            foreach (var path in Tree(root, deep))
            {
                var had = machine.TypeOf(path);
                if (machine.ExpectedType(path) is not { } wanted)
                {
                    if (path == root) errors.Append($"Warning no default label for {path}\n");
                    continue;
                }
                // Files on a share have no labels to restore.
                if (had == wanted || had == "nfs_t") continue;
                if (user != "root" && machine.Files[path].Owner != user) { errors.Append($"restorecon: set context {path} failed: 'Operation not permitted'\n"); continue; }
                if (!dry) machine.SetType(path, wanted);
                if (verbose) said.Append($"{(dry ? "Would relabel" : "Relabeled")} {path} from {machine.Context(path, had)} to {machine.Context(path, wanted)}\n");
            }
        }
        return new Result(said.ToString(), errors.ToString().Contains("failed", StringComparison.Ordinal) ? 255 : 0, errors.ToString());
    }

    // Labels for the whole system: now, or at the next start.
    private Result FixFiles(List<string> args, string user)
    {
        if (user != "root") return Fail("fixfiles: must be root");
        switch (args.LastOrDefault(a => !a.StartsWith('-')))
        {
            case "onboot":
                machine.Put(SimMachine.AutoRelabel, "");
                return new Result("System will relabel on next boot\n");
            case "relabel" or "restore":
                machine.RelabelAll();
                return new Result("Relabeling / /boot /boot/efi /dev /run /sys\n");
            default: return Fail("Usage: fixfiles [-v] [-F] { onboot | relabel | restore }");
        }
    }

    private Result Chcon(List<string> args, string user)
    {
        string? type = null, reference = null;
        var (deep, verbose) = (false, false);
        var names = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.StartsWith("--type=", StringComparison.Ordinal)) type = a[7..];
            else if (a.StartsWith("--reference=", StringComparison.Ordinal)) reference = a[12..];
            else if (a is "--recursive") deep = true;
            else if (a is "--verbose") verbose = true;
            else if (a.StartsWith("--", StringComparison.Ordinal)) return Fail($"chcon: unrecognized option '{a}'", 1);
            else if (a.Length < 2 || a[0] != '-') names.Add(a);
            else
            {
                // Letters may stand together, and the last one may take a value: -Rt TYPE.
                for (var at = 1; at < a.Length; at++)
                {
                    var letter = a[at];
                    if (letter is 'R') deep = true;
                    else if (letter is 'v') verbose = true;
                    else if (letter is not ('t' or 'u' or 'r' or 'l')) return Fail($"chcon: invalid option -- '{letter}'", 1);
                    else
                    {
                        var joined = a[(at + 1)..];
                        if (joined.Length == 0 && i + 1 == args.Count) return Fail($"chcon: option requires an argument -- '{letter}'", 1);
                        var value = joined.Length > 0 ? joined : args[++i];
                        // Only the type decides anything here. The user, the role and the range are read and left as they are.
                        if (letter == 't') type = value;
                        break;
                    }
                }
            }
        }
        if (reference is not null)
        {
            if (!machine.Files.ContainsKey(Full(reference))) return Fail($"chcon: failed to get security context of '{reference}': No such file or directory", 1);
            type = machine.TypeOf(Full(reference));
        }
        // "chcon CONTEXT FILE" without an option gives the whole context first.
        if (type is null && names.Count > 1 && names[0].Split(':') is [_, _, var named, ..]) (type, names) = (named, names[1..]);
        if (type is null || names.Count == 0) return Fail("chcon: missing operand", 1);
        if (!SimMachine.IsFileType(type)) return Fail($"chcon: failed to change context of '{names[0]}' to ‘unconfined_u:object_r:{type}:s0’: Invalid argument", 1);
        var said = new StringBuilder();
        foreach (var name in names)
        {
            var root = Full(name);
            if (!machine.Files.ContainsKey(root)) return Fail($"chcon: cannot access '{name}': No such file or directory", 1);
            foreach (var path in Tree(root, deep))
            {
                if (user != "root" && machine.Files[path].Owner != user) return Fail($"chcon: failed to change context of '{path}' to '{type}': Operation not permitted", 1);
                if (machine.TypeOf(path) == "nfs_t") return Fail($"chcon: failed to change context of '{path}' to 'system_u:object_r:{type}:s0': Operation not supported", 1);
                machine.SetType(path, type);
                if (verbose) said.Append($"changing security context of '{path}'\n");
            }
        }
        return new Result(said.ToString());
    }

    private Result MatchPathCon(List<string> args)
    {
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (names.Count == 0) return Fail("usage:  matchpathcon [-V] path...", 1);
        var said = new StringBuilder();
        var wrong = false;
        foreach (var name in names)
        {
            var path = Full(name);
            var want = machine.ExpectedType(path) is { } type ? $"{(path.StartsWith("/home/", StringComparison.Ordinal) ? "unconfined_u" : "system_u")}:object_r:{type}:s0" : "<<none>>";
            wrong |= args.Contains("-V") && machine.Files.ContainsKey(path) && machine.TypeOf(path) != machine.ExpectedType(path);
            said.Append(args.Contains("-V") && machine.Files.ContainsKey(path)
                ? machine.TypeOf(path) == machine.ExpectedType(path) ? $"{path} verified.\n" : $"{path} has context {machine.ContextOf(path)}, should be {want}\n"
                : $"{path}\t{want}\n");
        }
        return new Result(said.ToString(), wrong ? 1 : 0);
    }

    private static bool IsPortType(string type) => SimMachine.ShippedPorts().Any(p => p.Type == type);

    // ---- semanage ----------------------------------------------------------------------------

    private sealed record SemanageWords(char Verb, string? Type, string? Protocol, string? Equal, bool Local, bool On, bool Off, List<string> Rest);

    private Result Semanage(List<string> args, string user)
    {
        const string usage = "usage: semanage [-h] {import,export,login,user,port,ibpkey,ibendport,interface,module,node,fcontext,boolean,permissive,dontaudit} ...";
        if (args.Count == 0) return Fail(usage, 2);
        if (args[0] is not ("fcontext" or "port" or "boolean")) return Fail(args.Contains("-h") || args.Contains("--help") ? usage : $"semanage: the practice server has fcontext, port and boolean", 2);
        var (noun, verb, type, protocol, equal, local, on, off, rest) = (args[0], ' ', (string?)null, (string?)null, (string?)null, false, false, false, new List<string>());
        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Count ? args[++i] : "";
            if (a is "-a" or "--add") verb = 'a';
            else if (a is "-m" or "--modify") verb = 'm';
            else if (a is "-d" or "--delete") verb = 'd';
            else if (a is "-l" or "--list") verb = 'l';
            else if (a is "-D" or "--deleteall") verb = 'D';
            else if (a is "-C" or "--locallist") local = true;
            else if (a is "-t" or "--type") type = Next();
            else if (a is "-p" or "--proto") protocol = Next();
            else if (a is "-e" or "--equal") equal = Next();
            else if (a is "--on" or "-1") on = true;
            else if (a is "--off" or "-0") off = true;
            else if (a is "-f" or "--ftype" or "-S" or "--store" or "-s" or "--seuser" or "-r" or "--range") Next();
            else if (a is "-n" or "--noheading") continue;
            // Letters written together, as in -lC or -at TYPE. A letter that takes a value comes last.
            else if (Regex.IsMatch(a, @"\A-[almdCn]+[tp]?\z") && a.Length > 2)
            {
                foreach (var letter in a[1..])
                {
                    if (letter is 'a' or 'l' or 'm' or 'd') verb = letter;
                    else if (letter == 'C') local = true;
                    else if (letter == 't') type = Next();
                    else if (letter == 'p') protocol = Next();
                }
            }
            else if (a.StartsWith('-')) return Fail($"semanage: error: unrecognized arguments: {a}", 2);
            else rest.Add(a);
        }
        if (user != "root") return Fail("ValueError: SELinux policy is not managed or store cannot be accessed.", 1);
        if (verb == ' ') return Fail($"usage: semanage {noun} [-h] [-n] [-N] [-S STORE] [ --add | --delete | --deleteall | --extract | --list | --modify ]", 2);
        var words = new SemanageWords(verb, type, protocol, equal, local, on, off, rest);
        return noun switch { "fcontext" => SemanageContext(words), "port" => SemanagePort(words), _ => SemanageBoolean(words) };
    }

    private Result SemanageContext(SemanageWords w)
    {
        var rules = machine.ContextRules();
        if (w.Verb == 'l')
        {
            var text = new StringBuilder();
            void Row(string spec, string type) => text.Append($"{spec,-50} {"all files",-18} system_u:object_r:{type}:s0 \n");
            if (!w.Local)
            {
                text.Append($"{"SELinux fcontext",-50} {"type",-18} Context\n\n");
                // The shipped policy has thousands of lines; these are the ones the practice server knows.
                foreach (var (spec, type) in new[] { ("/var/www(/.*)?", "httpd_sys_content_t"), ("/var/www/cgi-bin(/.*)?", "httpd_sys_script_exec_t"),
                    ("/home/[^/]+/public_html(/.*)?", "httpd_user_content_t"), ("/home/[^/]+/\\.ssh(/.*)?", "ssh_home_t"), ("/srv/.*", "var_t"), ("/var/log/httpd(/.*)?", "httpd_log_t") })
                    Row(spec, type);
            }
            if (rules.Count > 0)
            {
                text.Append($"{(w.Local ? "" : "\n")}{"SELinux fcontext",-50} {"type",-18} Context\n\n");
                foreach (var (spec, type) in rules) Row(spec, type);
            }
            if (machine.Equivalences() is { Count: > 0 } same)
                text.Append("\nSELinux Local fcontext Equivalence \n\n").Append(string.Concat(same.Select(s => $"{s.Path} = {s.Like}\n")));
            return new Result(text.ToString());
        }
        if (w.Verb == 'D') { machine.SaveContextRules([]); machine.Files.Remove(SimMachine.LocalEquivalences); return new Result(""); }
        if (w.Rest is not [var target]) return Fail("file_spec option is needed for add", 2);
        if (w.Equal is { } like)
        {
            var same = machine.Equivalences().Where(e => e.Path != target).ToList();
            if (w.Verb != 'd') same.Add((target, like));
            machine.Put(SimMachine.LocalEquivalences, string.Concat(same.Select(e => $"{e.Path} {e.Like}\n")));
            return new Result("");
        }
        var exists = rules.Any(r => r.Spec == target);
        if (w.Verb == 'd')
        {
            if (!exists) return Fail($"ValueError: File context for {target} is not defined", 1);
            machine.SaveContextRules(rules.Where(r => r.Spec != target));
            return new Result("");
        }
        if (w.Type is null) return w.Verb == 'a' ? Fail("type option is needed for add", 2) : Fail("ValueError: SELinux Type is required", 1);
        if (!SimMachine.IsFileType(w.Type)) return Fail($"ValueError: Type {w.Type} is invalid, must be a file or device type", 1);
        if (w.Verb == 'm' && !exists) return Fail($"ValueError: File context for {target} is not defined", 1);
        machine.SaveContextRules(rules.Where(r => r.Spec != target).Append((target, w.Type)));
        return new Result(w.Verb == 'a' && exists ? $"File context for {target} already defined, modifying instead\n" : "");
    }

    private Result SemanagePort(SemanageWords w)
    {
        var local = machine.PortRules();
        if (w.Verb == 'l')
        {
            var rows = (w.Local ? local : SimMachine.ShippedPorts().Concat(local))
                .GroupBy(r => (r.Type, r.Protocol))
                .OrderBy(g => g.Key.Type, StringComparer.Ordinal)
                // The administrator's ports are listed first.
                .Select(g => $"{g.Key.Type,-30} {g.Key.Protocol,-8} {string.Join(", ", g.Reverse().Select(r => r.Ports))}\n");
            return new Result($"{"SELinux Port Type",-30} {"Proto",-8} Port Number\n\n{string.Concat(rows)}");
        }
        if (w.Verb == 'D') { machine.SavePortRules([]); return new Result(""); }
        if (w.Protocol is not ("tcp" or "udp")) return w.Protocol is null ? Fail($"proto option is needed for {(w.Verb switch { 'a' => "add", 'd' => "delete", _ => "modify" })}", 2) : Fail("ValueError: Protocol has to be one of udp, tcp, dccp or sctp", 1);
        if (w.Rest is not [var port] || !Regex.IsMatch(port, @"\A\d{1,5}(-\d{1,5})?\z")) return Fail("ValueError: Port is required", 1);
        if (port.Split('-').Any(p => int.Parse(p, CultureInfo.InvariantCulture) is < 1 or > 65535)) return Fail("ValueError: Invalid Port", 1);
        var mine = local.Any(r => r.Protocol == w.Protocol && r.Ports == port);
        var shipped = int.TryParse(port, out var number) && SimMachine.ShippedPorts()
            .Any(r => r.Protocol == w.Protocol && r.Ports.Split(", ").Contains(port));
        if (w.Verb == 'd')
        {
            if (shipped && !mine) return Fail($"ValueError: Port {w.Protocol}/{port} is defined in policy, cannot be deleted", 1);
            if (!mine) return Fail($"ValueError: Port {w.Protocol}/{port} is not defined", 1);
            machine.SavePortRules(local.Where(r => !(r.Protocol == w.Protocol && r.Ports == port)));
            return new Result("");
        }
        if (w.Type is null) return Fail("ValueError: Type is required", 1);
        if (!IsPortType(w.Type)) return Fail($"{(w.Verb == 'a' && (mine || shipped) ? $"Port {w.Protocol}/{port} already defined, modifying instead\n" : "")}ValueError: Type {w.Type} is invalid, must be a port type", 1);
        if (w.Verb == 'm' && !mine && !shipped)
            return Fail($"ValueError: Port {w.Protocol}/{port} is not defined", 1);
        machine.SavePortRules(local.Where(r => !(r.Protocol == w.Protocol && r.Ports == port)).Append((w.Type, w.Protocol, port)));
        // Rocky 10 changes a port that already has a type instead of refusing.
        return new Result(w.Verb == 'a' && (mine || shipped) ? $"Port {w.Protocol}/{port} already defined, modifying instead\n" : "");
    }

    private Result SemanageBoolean(SemanageWords w)
    {
        if (w.Verb == 'l')
        {
            var names = SimMachine.Booleans.Keys.Where(n => !w.Local || machine.SavedBoolean(n) != SimMachine.Booleans[n].Default);
            return new Result($"{"SELinux boolean",-30} {"State",-6} {"Default",-8} Description\n\n" + string.Concat(names.Select(n =>
                $"{n,-30} ({(machine.BooleanOn(n) ? "on" : "off"),-5},{(machine.SavedBoolean(n) ? "on" : "off"),5})  {SimMachine.Booleans[n].About}\n")));
        }
        if (w.Verb != 'm') return Fail("semanage boolean: error: one of the arguments -m/--modify -l/--list is required", 2);
        if (w.Rest is not [var name] || !SimMachine.Booleans.ContainsKey(name)) return Fail($"ValueError: SELinux boolean {w.Rest.FirstOrDefault()} is not defined", 1);
        if (w.On == w.Off) return Fail("ValueError: You must specify a value: --on or --off", 1);
        machine.SetBoolean(name, w.On, keep: true);
        return new Result("");
    }

    // ---- the audit log -----------------------------------------------------------------------

    private Result AuSearch(List<string> args, string user)
    {
        if (user != "root") return Fail("Error opening config file (Permission denied)\nNOTE - using built-in end_of_event_timeout", 1);
        string? comm = null;
        var interpret = false;
        DateTimeOffset since = DateTimeOffset.MinValue;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-m" or "--message" && i + 1 < args.Count) i++;
            else if (a is "-c" or "--comm" && i + 1 < args.Count) comm = args[++i];
            else if (a is "-i" or "--interpret") interpret = true;
            else if (a is "-ts" or "--start" && i + 1 < args.Count)
            {
                var when = args[++i];
                since = when switch
                {
                    "recent" => new DateTimeOffset(machine.Now).AddMinutes(-10),
                    "today" => new DateTimeOffset(machine.Now.Date),
                    "boot" or "this-week" or "this-month" or "this-year" or "week-ago" => DateTimeOffset.MinValue,
                    _ => DateTimeOffset.MinValue,
                };
            }
            else if (a is "--raw" or "-r" or "-se" or "--success" or "-sv") continue;
        }
        var found = new StringBuilder();
        foreach (var line in (machine.Files.GetValueOrDefault(SimMachine.AuditLog)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var stamp = Regex.Match(line, @"msg=audit\((\d+)\.");
            if (!stamp.Success) continue;
            var at = DateTimeOffset.FromUnixTimeSeconds(long.Parse(stamp.Groups[1].Value, CultureInfo.InvariantCulture)).ToLocalTime();
            if (at < since || (comm is not null && !line.Contains($"comm=\"{comm}\"", StringComparison.Ordinal))) continue;
            var time = at.ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture);
            found.Append($"----\ntime->{time}\n{(interpret ? line.Replace("\"", "", StringComparison.Ordinal) : line)}\n");
        }
        return found.Length > 0 ? new Result(found.ToString()) : new Result("", 1, "<no matches>\n");
    }

    private Result PsContexts()
    {
        var rows = new StringBuilder($"{"LABEL",-46} {"PID",7} TTY          TIME CMD\n");
        void Row(string label, int pid, string name, string tty = "?") => rows.Append($"{label,-46} {pid,7} {tty,-8} 00:00:00 {name}\n");
        Row("system_u:system_r:init_t:s0", 1, "systemd");
        Row("system_u:system_r:auditd_t:s0", 640, "auditd");
        if (machine.IsUnitActive("sshd.service")) Row("system_u:system_r:sshd_t:s0-s0:c0.c1023", 812, "sshd");
        if (machine.IsUnitActive("crond.service")) Row("system_u:system_r:crond_t:s0-s0:c0.c1023", 830, "crond");
        if (machine.IsUnitActive("httpd.service")) Row("system_u:system_r:httpd_t:s0", 1530, "httpd");
        Row("unconfined_u:unconfined_r:unconfined_t:s0-s0:c0.c1023", 2001, "bash", "pts/0");
        return new Result(rows.ToString());
    }
}
