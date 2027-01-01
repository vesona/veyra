using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

// The journal: whether it outlives a restart, the level and unit of each line, and rsyslog's text files.
public sealed partial class SimMachine
{
    private const string JournalOnDisk = "/var/lib/veyralab/journal-on-disk";
    private const string JournalMeta = "/var/lib/veyralab/journal-meta";
    private const string SyslogAt = "/var/lib/veyralab/syslog-at";
    internal const string BootLine = " kernel: Linux version ";
    internal const string CommandLine = " kernel: Command line: ";
    private const string KernelStart = "Linux version 6.12.0-124.el10.x86_64";

    // The settings are those of Rocky Linux 10.3; the comments are ours.
    private const string RsyslogConf = """
        # rsyslog configuration file

        #### GLOBAL DIRECTIVES ####

        global(workDirectory="/var/lib/rsyslog")

        #### MODULES ####

        # Lines start with the traditional time stamp
        module(load="builtin:omfile" Template="RSYSLOG_TraditionalFileFormat")

        # Messages are read from the journal, not from a socket
        module(load="imuxsock"
               SysSock.Use="off")
        module(load="imjournal"
               UsePid="system"
               FileCreateMode="0644"
               StateFile="imjournal.state")

        # Files in /etc/rsyslog.d/ add their own rules
        include(file="/etc/rsyslog.d/*.conf" mode="optional")

        # Receiving messages from other machines
        #module(load="imudp")
        #input(type="imudp" port="514")
        #module(load="imtcp")
        #input(type="imtcp" port="514")

        #### RULES ####

        #kern.* action(type="omfile" file="/dev/console")
        *.info;mail.none;authpriv.none;cron.none action(type="omfile" file="/var/log/messages")
        authpriv.* action(type="omfile" file="/var/log/secure")
        mail.* action(type="omfile" file="/var/log/maillog" sync="on")
        cron.* action(type="omfile" file="/var/log/cron")
        *.emerg action(type="omusrmsg" users="*")
        uucp,news.crit action(type="omfile" file="/var/log/spooler")
        local7.* action(type="omfile" file="/var/log/boot.log")

        """;

    // A rule in the older form, "cron.* /var/log/cron", or the newer one, "cron.* action(type="omfile" file="/var/log/cron")".
    [GeneratedRegex(@"^\s*(?<what>[^\s#]+\.[^\s#]+)\s+(?:-?(?<file>/\S+)|action\(\s*(?=[^)]*\btype=""omfile"")[^)]*?\bfile=""(?<file>[^""]+)""[^)]*\))\s*(?:#.*)?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex SyslogRule();

    private void SetUpLogs()
    {
        Put("/usr/lib/systemd/journald.conf", "# See journald.conf(5) for details.\n\n[Journal]\n#Storage=auto\n#Compress=yes\n#SystemMaxUse=\n#RuntimeMaxUse=\n#MaxRetentionSec=0\n#ForwardToSyslog=no\n");
        Put("/etc/rsyslog.conf", RsyslogConf);
        // The folder is there from the start, and empty.
        Put("/etc/rsyslog.d/.keep", "");
        Files.Remove("/etc/rsyslog.d/.keep");
        foreach (var name in new[] { "messages", "secure", "cron", "maillog" }) Put("/var/log/" + name, "", "root", "root", "600");
    }

    /// <summary>Logs a line with its level (0 to 7) and the unit it came from, which the plain journal line does not carry.</summary>
    internal void Note(string source, string message, int level = 6, string unit = "", string facility = "daemon")
    {
        if (unit.Length == 0) unit = RunningUnit;
        Log(source, message);
        if (level != 6 || unit.Length > 0 || facility != "daemon")
            Put(JournalMeta, Text(JournalMeta) + $"{level}\t{unit}\t{facility}\t{Journal[^1]}\n", "root", "root", "600");
    }

    /// <summary>What sudo writes about each command, also one that it refuses. A search in /var/log/secure can find its own line.</summary>
    internal void NoteSudo(string user, string target, string folder, IEnumerable<string> command, string refusal = "", bool login = false)
    {
        var label = $"sudo[{NextPid()}]";
        Log(label, $"{user,8} : {refusal}TTY=pts/0 ; PWD={folder} ; USER={target} ; COMMAND={string.Join(' ', command.Select(Quoted))}");
        if (refusal.Length == 0) Log(label, $"pam_unix({(login ? "sudo-i" : "sudo")}:session): session opened for user {target}(uid={FindUser(target)?.Uid ?? 0}) by {user}(uid={FindUser(user)?.Uid ?? 0})");
        Syslog();

        static string Quoted(string word)
        {
            var safe = word.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
            return word.Any(char.IsWhiteSpace) ? $"'{safe}'" : safe;
        }
    }

    /// <summary>The line sudo writes when the command it ran has ended.</summary>
    internal void NoteSudoEnded(string target, bool login = false)
    {
        var opened = Journal.LastOrDefault(l => l.Contains($"session opened for user {target}(uid=", StringComparison.Ordinal) && l.Contains(" sudo[", StringComparison.Ordinal));
        if (opened is null) return;
        var from = opened.IndexOf(" sudo[", StringComparison.Ordinal) + 1;
        Log(opened[from..opened.IndexOf(':', from)], $"pam_unix({(login ? "sudo-i" : "sudo")}:session): session closed for user {target}");
        Syslog();
    }

    /// <summary>Puts older lines in front of what the journal holds.</summary>
    private void NoteEarlier(string source, IReadOnlyList<(DateTime At, int Level, string Message)> lines)
    {
        var texts = lines.Select(l => $"{l.At:MMM dd HH:mm:ss} {Name} {source}: {l.Message}").ToList();
        Journal.InsertRange(0, texts);
        Put(JournalMeta, Text(JournalMeta) + string.Concat(lines.Select((l, i) => $"{l.Level}\t\tdaemon\t{texts[i]}\n")), "root", "root", "600");
        if (int.TryParse(Text(SyslogAt), out var copied)) Put(SyslogAt, (copied + texts.Count).ToString(CultureInfo.InvariantCulture));
    }

    internal Dictionary<string, (int Level, string Unit, string Facility)> JournalFacts()
    {
        var facts = new Dictionary<string, (int, string, string)>(StringComparer.Ordinal);
        foreach (var line in Text(JournalMeta).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.Split('\t', 4) is [var level, var unit, var facility, var said]) facts[said] = (int.Parse(level, CultureInfo.InvariantCulture), unit, facility);
        return facts;
    }

    /// <summary>Storage= as journald reads it: its own file, then the drop-ins.</summary>
    internal string JournalStorage() =>
        JournalSetting("Storage")?.ToLowerInvariant() is { } storage and ("persistent" or "volatile" or "none") ? storage : "auto";

    /// <summary>A setting of journald as it reads them: its own file, then the drop-ins, the last one winning.</summary>
    internal string? JournalSetting(string name)
    {
        var paths = new List<string> { Files.ContainsKey("/etc/systemd/journald.conf") ? "/etc/systemd/journald.conf" : "/usr/lib/systemd/journald.conf" };
        paths.AddRange(Files.Keys.Where(f => (f.StartsWith("/etc/systemd/journald.conf.d/", StringComparison.Ordinal) || f.StartsWith("/usr/lib/systemd/journald.conf.d/", StringComparison.Ordinal))
            && f.EndsWith(".conf", StringComparison.Ordinal)).OrderBy(f => f[(f.LastIndexOf('/') + 1)..], StringComparer.Ordinal));
        string? value = null;
        foreach (var path in paths)
        {
            var section = "";
            foreach (var line in Text(path).Split('\n').Select(l => l.Trim()))
                if (line.StartsWith('[')) section = line;
                else if (section == "[Journal]" && line.Split('=', 2) is [var key, var given] && key.TrimEnd() == name) value = given.Trim();
        }
        return value;
    }

    internal bool JournalPersists => JournalStorage() is var storage && (storage == "persistent" || storage == "auto" && Files.ContainsKey("/var/log/journal"));

    /// <summary>What journald does when it starts or is told to flush: from here the lines are on disk, or not.</summary>
    internal void DecideJournal()
    {
        if (JournalStorage() == "persistent") MakeFolder("/var/log/journal", "root", "systemd-journal", "2755");
        if (JournalPersists)
        {
            MakeFolder("/var/log/journal/4f1c2b9a7d8e4c0f9a3b6d2e1c5a8f70", "root", "systemd-journal", "2755");
            Put(JournalOnDisk, "");
        }
        else
        {
            Files.Remove(JournalOnDisk);
            // A journal that is only kept until the next restart lives under /run.
            if (JournalStorage() != "none") MakeFolder("/run/log/journal/4f1c2b9a7d8e4c0f9a3b6d2e1c5a8f70", "root", "systemd-journal", "2755");
        }
    }

    internal void MakeFolder(string path, string owner = "root", string group = "root", string mode = "755")
    {
        if (Files.ContainsKey(path)) return;
        Put(path + "/.keep", "");
        Files.Remove(path + "/.keep");
        (Files[path].Owner, Files[path].Group, Files[path].Mode) = (owner, group, Octal(mode));
    }

    /// <summary>Puts two earlier starts in front of the journal. In each, the job reports an error with its own code.</summary>
    private void AddEarlierStarts(string job, string olderCode, string lastCode)
    {
        MakeFolder("/var/log/journal", "root", "systemd-journal", "2755");
        DecideJournal();
        var lines = new List<string>();
        void Say(DateTime at, string source, string message, int level = 6, string unit = "")
        {
            lines.Add($"{at:MMM dd HH:mm:ss} {Name} {source}: {message}");
            Put(JournalMeta, Text(JournalMeta) + $"{level}\t{unit}\tdaemon\t{lines[^1]}\n", "root", "root", "600");
        }
        foreach (var (daysAgo, code) in new[] { (2, olderCode), (1, lastCode) })
        {
            var start = Now.AddDays(-daysAgo);
            Say(start, "kernel", KernelStart);
            Say(start.AddSeconds(41), $"{job}[812]", "starting nightly synchronisation", 6, job + ".service");
            Say(start.AddSeconds(50), $"{job}[812]", $"synchronisation failed with error {code}: price list is locked", 3, job + ".service");
            Say(start.AddSeconds(51), $"{job}[812]", "finished", 6, job + ".service");
            Say(start.AddHours(8.5), "systemd[1]", "Reached target reboot.target - System Reboot.");
        }
        // The start that is running now has to begin with a line of its own.
        if (!Journal.Exists(l => l.Contains(BootLine, StringComparison.Ordinal))) Say(Now, "kernel", KernelStart);
        Journal.InsertRange(0, lines);
        if (int.TryParse(Text(SyslogAt), out var done)) Put(SyslogAt, (done + lines.Count).ToString(CultureInfo.InvariantCulture));
    }

    private void BootJournal()
    {
        // Lines that were only in /run went with the restart.
        if (!Files.ContainsKey(JournalOnDisk))
        {
            var start = Journal.FindLastIndex(l => l.Contains(BootLine, StringComparison.Ordinal));
            if (start > 0)
            {
                Journal.RemoveRange(0, start);
                var kept = Journal.ToHashSet(StringComparer.Ordinal);
                Put(JournalMeta, string.Concat(Text(JournalMeta).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => l.Split('\t', 4) is [_, _, _, var said] && kept.Contains(said)).Select(l => l + "\n")), "root", "root", "600");
                Put(SyslogAt, "0");
            }
        }
        DecideJournal();
    }

    /// <summary>Copies what is new in the journal to the files /etc/rsyslog.conf names, while rsyslog runs.</summary>
    internal void Syslog()
    {
        var done = int.TryParse(Text(SyslogAt), out var at) && at <= Journal.Count ? at : 0;
        if (done == Journal.Count) return;
        Put(SyslogAt, Journal.Count.ToString(CultureInfo.InvariantCulture));
        if (!IsUnitActive("rsyslog.service")) return;
        var rules = Files.Keys.Where(f => f.StartsWith("/etc/rsyslog.d/", StringComparison.Ordinal) && f.EndsWith(".conf", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
            .Append("/etc/rsyslog.conf").SelectMany(f => SyslogRule().Matches(Text(f)))
            .Select(m => (Selector: m.Groups["what"].Value, Path: m.Groups["file"].Value)).ToList();
        var facts = JournalFacts();
        var added = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        foreach (var line in Journal.Skip(done))
        {
            var parts = line.Split(' ', 6);
            var source = parts.Length > 4 ? parts[4] : "";
            var (level, _, facility) = facts.TryGetValue(line, out var fact) ? fact : (6, "", "daemon");
            if (facility == "daemon")
                facility = source.StartsWith("CROND", StringComparison.Ordinal) || source.StartsWith("crond", StringComparison.Ordinal) || source.StartsWith("CRON", StringComparison.Ordinal) ? "cron"
                    : source.StartsWith("sshd", StringComparison.Ordinal) || source.StartsWith("sudo", StringComparison.Ordinal) || source.StartsWith("su[", StringComparison.Ordinal) ? "authpriv"
                    : source.StartsWith("kernel", StringComparison.Ordinal) ? "kern" : "daemon";
            foreach (var (selector, path) in rules)
            {
                if (!Selects(selector, facility, level)) continue;
                if (!added.TryGetValue(path, out var text)) added[path] = text = new StringBuilder();
                // rsyslog puts no blank of its own in front of a message that starts with one.
                text.Append(parts is [.., var said] && said.StartsWith(' ') ? line[..^said.Length] + said[1..] : line).Append('\n');
            }
        }
        foreach (var (path, text) in added)
            if (Files.TryGetValue(path, out var file)) { if (!file.IsDirectory) file.Content += text.ToString(); }
            else Put(path, text.ToString(), "root", "root", "600");
    }

    private static readonly string[] Levels = ["emerg", "alert", "crit", "err", "warning", "notice", "info", "debug"];

    // "*.info;mail.none": each part adds or takes away, and a level means that one and everything more serious.
    private static bool Selects(string selector, string facility, int level)
    {
        var chosen = false;
        foreach (var part in selector.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dot = part.LastIndexOf('.');
            if (dot < 0 || !part[..dot].Split(',').Any(f => f == "*" || f == facility)) continue;
            var named = part[(dot + 1)..];
            if (named == "none") chosen = false;
            else if (named == "*") chosen = true;
            else if (named.StartsWith('=')) chosen |= Array.IndexOf(Levels, named[1..]) == level;
            else chosen |= level <= Array.IndexOf(Levels, named == "warn" ? "warning" : named == "error" ? "err" : named);
        }
        return chosen;
    }
}

public sealed partial class SimCommands
{
    private Result Logger(List<string> args, string stdin, string user)
    {
        var (level, facility, tag, unit) = (5, "user", user, "");
        var words = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-p" or "--priority" && i + 1 < args.Count)
            {
                var parts = args[++i].Split('.', 2);
                var name = parts[^1] switch { "warn" => "warning", "error" => "err", "panic" => "emerg", var n => n };
                var found = Array.IndexOf(Priorities, name);
                if (found < 0) return Fail($"logger: unknown priority name: {parts[^1]}");
                if (parts.Length == 2) facility = parts[0];
                level = found;
            }
            else if (args[i] is "-t" or "--tag" && i + 1 < args.Count) tag = args[++i];
            else if (args[i] is "-i" or "--id" or "--") continue;
            else if (args[i].StartsWith('-') && args[i].Length > 1) return Fail($"logger: invalid option -- '{args[i].TrimStart('-')}'");
            else words.Add(args[i]);
        }
        foreach (var message in words.Count > 0 ? [string.Join(' ', words)] : stdin.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList())
            machine.Note(tag, message, level, unit, facility);
        return new Result("");
    }

    private bool ReadsJournal(string user) => user is "root" or SimMachine.Learner
        || machine.GroupsOf(user).Any(g => g is "wheel" or "adm" or "systemd-journal");

    private Result RhcsaJournalctl(List<string> args, string user)
    {
        var units = new List<string>();
        var matches = new List<Func<string, (int Level, string Unit, string Facility), bool>>();
        int? count = null, boot = null, invocation = null;
        var (low, high) = (0, 7);
        bool reverse = false, iso = false, plain = false, follow = false, quiet = false;
        DateTime? since = null, until = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            var equals = a.StartsWith("--", StringComparison.Ordinal) ? a.IndexOf('=') : -1;
            var option = equals < 0 ? a : a[..equals];
            string? Next() => equals >= 0 ? a[(equals + 1)..] : i + 1 < args.Count ? args[++i] : null;
            Result? Level(string? value)
            {
                if (value is null) return Fail("journalctl: option requires an argument -- 'p'");
                var ends = value.Split("..");
                var numbers = ends.Select(e => Array.IndexOf(Priorities, e) is var n and >= 0 ? n : int.TryParse(e, NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m <= 7 ? m : -1).ToList();
                if (ends.Length > 2 || numbers.Contains(-1)) return Fail($"Unknown log level {value}");
                (low, high) = numbers.Count == 1 ? (0, numbers[0]) : (numbers.Min(), numbers.Max());
                return null;
            }
            int Boot(string attached)
            {
                if (attached.Length == 0 && i + 1 < args.Count && Regex.IsMatch(args[i + 1], @"\A[+-]?\d+\z")) attached = args[++i];
                return int.TryParse(attached, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;
            }
            int Count(string attached)
            {
                if (attached.Length == 0 && i + 1 < args.Count && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out _)) attached = args[++i];
                return int.TryParse(attached, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 10;
            }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                switch (option)
                {
                    case "--unit": if (Next() is not { } unit) return Fail("journalctl: option '--unit' requires an argument"); units.Add(unit); break;
                    case "--identifier": if (Next() is not { } tag) return Fail("journalctl: option requires an argument"); matches.Add((l, _) => Source(l).Split('[')[0] == tag); break;
                    case "--lines": count = Count(equals < 0 ? "" : a[(equals + 1)..]); break;
                    case "--priority": if (Level(Next()) is { } wrong) return wrong; break;
                    case "--since" or "--until":
                        var value = Next();
                        if (value is null || When(value) is not { } moment) return Fail($"Failed to parse timestamp: {value}");
                        if (option == "--since") since = moment; else until = moment;
                        break;
                    case "--grep":
                        var pattern = new Regex(Next() ?? "", RegexOptions.IgnoreCase, SimMachine.LongestMatch);
                        matches.Add((l, _) => pattern.IsMatch(Message(l)));
                        break;
                    case "--reverse": reverse = true; break;
                    case "--follow": follow = true; break;
                    case "--dmesg": matches.Add((l, _) => Source(l) == "kernel"); boot ??= 0; break;
                    case "--boot": boot = Boot(equals < 0 ? "" : a[(equals + 1)..]); break;
                    case "--invocation": invocation = int.TryParse(Next(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var asked) ? asked : 0; break;
                    case "--output": var format = Next(); if (format is not ("cat" or "short" or "short-precise" or "short-iso")) return Fail($"journalctl: the simulated server does not have the output format {format}"); plain = format == "cat"; iso = format == "short-iso"; break;
                    case "--quiet": quiet = true; break;
                    case "--list-boots": return ListBoots();
                    case "--disk-usage": return new Result($"Archived and active journals take up {(machine.JournalPersists ? "16M" : "8M")} in the file system.\n");
                    case "--vacuum-time" or "--vacuum-size" or "--vacuum-files":
                        if (Next() is { } amount && !Regex.IsMatch(amount, a.EndsWith("time", StringComparison.Ordinal) ? @"\A\d+\s*(us|ms|s|sec|m|min|minutes?|h|hours?|d|days?|w|weeks?|months?|M|y|years?)?\z" : @"\A\d+(\.\d+)?[KMGT]?\z"))
                            return Fail($"Failed to parse vacuum {(a.EndsWith("files", StringComparison.Ordinal) ? "files" : a.EndsWith("time", StringComparison.Ordinal) ? "time" : "size")}: {amount}");
                        return user == "root" ? new Result($"Vacuuming done, freed 0B of archived journals from {(machine.JournalPersists ? "/var/log/journal" : "/run/log/journal")}.\n") : Fail("Failed to vacuum: Permission denied");
                    case "--rotate": return user == "root" ? new Result("") : Fail("Failed to rotate: Interactive authentication required.");
                    case "--flush" or "--sync" or "--relinquish-var":
                        if (user != "root") return Fail("Failed to flush journal: Interactive authentication required.");
                        if (option == "--flush") machine.DecideJournal();
                        return new Result("");
                    case "--no-pager" or "--pager-end" or "--catalog" or "--full" or "--no-hostname" or "--system" or "--all": break;
                    default: return Fail($"journalctl: unrecognized option '{a}'");
                }
            }
            else if (a.Length > 1 && a[0] == '-')
            {
                for (var j = 1; j < a.Length; j++)
                {
                    var letter = a[j];
                    var rest = a[(j + 1)..];
                    string? Value() => rest.Length > 0 ? rest : i + 1 < args.Count ? args[++i] : null;
                    if (letter is 'e' or 'x' or 'l' or 'a') continue;
                    if (letter == 'q') { quiet = true; continue; }
                    if (letter == 'r') { reverse = true; continue; }
                    if (letter == 'f') { follow = true; continue; }
                    if (letter == 'k') { matches.Add((l, _) => Source(l) == "kernel"); boot ??= 0; continue; }
                    if (letter == 'b') { boot = Boot(rest); break; }
                    if (letter == 'I') { invocation = 0; continue; }
                    if (letter == 'n') { count = Count(rest); break; }
                    if (letter == 'u') { if (Value() is not { } unit) return Fail("journalctl: option requires an argument -- 'u'"); units.Add(unit); break; }
                    if (letter == 't') { if (Value() is not { } tag) return Fail("journalctl: option requires an argument -- 't'"); matches.Add((l, _) => Source(l).Split('[')[0] == tag); break; }
                    if (letter == 'g') { var pattern = new Regex(Value() ?? "", RegexOptions.IgnoreCase, SimMachine.LongestMatch); matches.Add((l, _) => pattern.IsMatch(Message(l))); break; }
                    if (letter == 'p') { if (Level(Value()) is { } wrong) return wrong; break; }
                    if (letter == 'o') { var format = Value(); if (format is not ("cat" or "short" or "short-precise" or "short-iso")) return Fail($"journalctl: the simulated server does not have the output format {format}"); plain = format == "cat"; iso = format == "short-iso"; break; }
                    return Fail($"journalctl: invalid option -- '{letter}'");
                }
            }
            else if (a.StartsWith("_COMM=", StringComparison.Ordinal) || a.StartsWith("SYSLOG_IDENTIFIER=", StringComparison.Ordinal))
            {
                var name = a[(a.IndexOf('=') + 1)..];
                matches.Add((l, _) => Source(l).Split('[')[0].Equals(name, StringComparison.OrdinalIgnoreCase));
            }
            else if (a.StartsWith("_SYSTEMD_UNIT=", StringComparison.Ordinal)) units.Add(a[14..]);
            else if (a.StartsWith("_PID=", StringComparison.Ordinal)) { var pid = a[5..]; matches.Add((l, _) => Source(l).Contains($"[{pid}]", StringComparison.Ordinal)); }
            else if (a == "_UID=0") continue;
            else if (a.StartsWith("PRIORITY=", StringComparison.Ordinal))
            {
                // This one level only, where -p takes the worse ones along.
                var level = int.TryParse(a[9..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
                matches.Add((_, fact) => fact.Level == level);
            }
            // Any other field is a fair question, with nothing to find here.
            else if (Regex.IsMatch(a, @"\A[A-Z_][A-Z0-9_]*=")) matches.Add((_, _) => false);
            else if (a.StartsWith('/'))
            {
                var name = a[(a.LastIndexOf('/') + 1)..];
                matches.Add((l, _) => Source(l).Split('[')[0].Equals(name, StringComparison.OrdinalIgnoreCase));
            }
            else return Fail($"Failed to add match '{a}': Invalid argument");
        }

        if (!ReadsJournal(user))
            return Fail((quiet ? "" : "Hint: You are currently not seeing messages from other users and the system.\n      Users in groups 'adm', 'systemd-journal', 'wheel' can see all messages.\n      Pass -q to turn off this notice.\n")
                + "No journal files were opened due to insufficient permissions.");

        var facts = machine.JournalFacts();
        (int Level, string Unit, string Facility) Fact(string line) => facts.TryGetValue(line, out var fact) ? fact : (Priority(line), "", "daemon");
        var boots = Boots();
        IEnumerable<string> lines = machine.Journal;
        if (boot is { } offset)
        {
            // 0 or -0 is this boot, -1 the one before; 1 is the oldest that is kept.
            var index = offset <= 0 ? boots.Count - 1 + offset : offset - 1;
            if (offset != 0 && !machine.JournalPersists && boots.Count == 1) return Fail("Specifying boot ID or boot offset has no effect, no persistent journal was found.");
            if (index < 0 || index >= boots.Count) return Fail($"No journal boot entry found for the specified boot ({offset:+0;-0}).");
            var (start, end) = boots[index];
            lines = machine.Journal.Skip(start).Take(end - start);
        }
        if (units.Count > 0)
        {
            var names = units.Select(u => u.Contains('.') ? u : u + ".service").ToList();
            var mentioned = units.SelectMany(UnitLines).ToHashSet(StringComparer.Ordinal);
            lines = lines.Where(l => mentioned.Contains(l) || names.Contains(Fact(l).Unit));
        }
        if (invocation is not null && units.Count == 0)
            return Fail("Using -I/--invocation= with an offset requires a unit. Please specify a unit name with -u/--unit=/--user-unit=.");
        if (invocation is { } which) lines = OneStart([.. lines], which);
        lines = lines.Where(l => Fact(l).Level is var level && level >= low && level <= high && Between(l, since, until) && matches.All(m => m(l, Fact(l))));
        if (follow && count is null) count = 10;
        if (count is { } last) lines = lines.TakeLast(last);
        if (reverse) lines = lines.Reverse();
        var text = Join(plain ? lines.Select(Message) : iso ? lines.Select(IsoStamped) : lines);
        var note = follow ? "journalctl: the simulated server does not follow the log; this is what is in it now.\n" : "";
        return new Result(text.Length == 0 ? "-- No entries --\n" : text, 0, note);
    }

    // One start of a unit with all that follows, up to its next start: 0 is the last one, -1 the one before.
    private static List<string> OneStart(List<string> lines, int offset)
    {
        var starts = new List<int>();
        var starting = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var said = Source(lines[i]).StartsWith("systemd[", StringComparison.Ordinal) ? Message(lines[i]).Split(' ')[0] : "";
            // A service that takes a while to start says "Starting" first and "Started" later.
            if (said == "Starting" || said == "Started" && !starting) starts.Add(i);
            if (said is "Starting" or "Started" or "Finished" or "Failed") starting = said == "Starting";
        }
        var index = offset > 0 ? offset - 1 : starts.Count - 1 + offset;
        if (index < 0 || index >= starts.Count) return [];
        var end = index + 1 < starts.Count ? starts[index + 1] : lines.Count;
        return lines[starts[index]..end];
    }

    // 2026-12-29T21:18:17+00:00 in front, in place of the month and day.
    private string IsoStamped(string line)
    {
        if (TimeOf(line) is not { } when) return line;
        var offset = SimMachine.ZoneOffset(machine.ZoneName, machine.Clock.GetUtcNow());
        return when.ToString("s", CultureInfo.InvariantCulture) + (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString(@"hh\:mm", CultureInfo.InvariantCulture) + line[15..];
    }

    private List<(int Start, int End)> Boots()
    {
        var starts = machine.Journal.Select((line, at) => (line, at)).Where(x => x.line.Contains(SimMachine.BootLine, StringComparison.Ordinal)).Select(x => x.at).ToList();
        if (starts.Count == 0) starts.Add(0);
        starts[0] = 0;
        return [.. starts.Select((start, n) => (start, n + 1 < starts.Count ? starts[n + 1] : machine.Journal.Count))];
    }

    private Result ListBoots()
    {
        var boots = Boots();
        var text = new StringBuilder("IDX BOOT ID                          FIRST ENTRY                 LAST ENTRY\n");
        string Stamped(int at) => at >= 0 && at < machine.Journal.Count && TimeOf(machine.Journal[at]) is { } when
            ? when.ToString("ddd yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + ZoneLabel() : "";
        for (var i = 0; i < boots.Count; i++)
            text.Append($"{i - boots.Count + 1,3} {SimMachine.Sha256($"boot {i} {Stamped(boots[i].Start)}")[..32]} {Stamped(boots[i].Start)} {Stamped(boots[i].End - 1)}\n");
        return new Result(text.ToString());
    }
}
