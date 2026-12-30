using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>What the tools tasks put on the server, and what they look at after the restart.</summary>
public sealed partial class SimMachine
{
    private bool ApplyToolsTask(StepSpec step)
    {
        var a = step.Args;
        switch (step.Op)
        {
            case RhcsaCatalog.ToolsRedirect:
                Folder("/srv/configs/web");
                Folder("/srv/configs/db");
                Folder("/srv/configs/vault", mode: "700");
                Folder("/srv/configs/db/keys", mode: "700");
                Put("/srv/configs/site.conf", "name=intranet\n");
                Put("/srv/configs/web/httpd-extra.conf", "Listen 8080\n");
                Put("/srv/configs/web/notes.txt", "Old settings are in the vault.\n");
                Put("/srv/configs/db/pool.conf", "max=40\n");
                Put("/srv/configs/db/keys/replica.conf", "secret\n", "root", "root", "600");
                Put("/srv/configs/vault/legacy.conf", "secret\n", "root", "root", "600");
                Put($"/home/{Learner}/audit.txt", "Audit notes for servera\nStarted by the night shift.\n", Learner, Learner);
                return true;
            case RhcsaCatalog.ToolsLog:
                Folder("/var/log/orders");
                Folder("/etc/orders");
                Put("/var/log/orders/app.log", OrdersLog);
                Put("/etc/orders/orders.conf", "# Orders service\n\nqueue=main\nworkers=4\n# workers=16\n\ncurrency=EUR\ntag=#priority\n# end of file\n");
                return true;
            case RhcsaCatalog.ToolsFind:
                AddRhcsaUser("mlopez");
                AddRhcsaUser("kchen");
                Folder("/srv/projects/atlas/build");
                Folder("/srv/projects/borealis/data");
                Folder("/srv/projects/borealis/tmp");
                Aged("/srv/projects/atlas/plan.txt", "Atlas plan\nphase one\n", "mlopez", "640", 12);
                Aged("/srv/projects/atlas/build/release.sh", "#!/bin/bash\necho release\n", "mlopez", "750", 45);
                Aged("/srv/projects/atlas/build/output.bin", new string('a', 24_000), "kchen", "644", 3);
                Aged("/srv/projects/borealis/data/samples.csv", "id,value\n" + new string('7', 15_000) + "\n", "mlopez", "600", 80);
                Aged("/srv/projects/borealis/data/readme.txt", "Ask kchen.\n", "kchen", "644", 80);
                Aged("/srv/projects/borealis/tmp/run-41.tmp", "old run\n", "kchen", "644", 75);
                Aged("/srv/projects/borealis/tmp/run-58.tmp", "old run\n", "root", "644", 41);
                Aged("/srv/projects/borealis/tmp/run-90.tmp", "new run\n", "kchen", "644", 2);
                Aged("/srv/projects/atlas/build/cache.tmp", "new cache\n", "root", "644", 9);
                return true;
            case RhcsaCatalog.ToolsArchive:
                Folder("/srv/webapp/conf");
                Folder("/srv/webapp/static");
                Put("/srv/webapp/conf/app.ini", "[app]\nport=8000\n");
                Put("/srv/webapp/static/index.html", "<h1>Web shop</h1>\n");
                Put("/srv/webapp/VERSION", "4.2\n");
                var old = new SimCommands(this) { Interactive = false };
                Folder("/var/tmp/release/conf");
                Put("/var/tmp/release/conf/settings.ini", OldSettings);
                Put("/var/tmp/release/conf/mail.ini", "relay=mail.lab.example.com\n");
                Put("/var/tmp/release/notes.txt", "Release 4.0\n");
                old.Run("tar -cJf /root/old-release.tar.xz -C /var/tmp release", "root");
                foreach (var path in Files.Keys.Where(k => k.StartsWith("/var/tmp/release", StringComparison.Ordinal)).ToList()) Files.Remove(path);
                return true;
            case RhcsaCatalog.ToolsLinks:
                Folder("/srv/data/releases/2026.12");
                Folder("/srv/data/releases/2027.01");
                Folder("/opt/shop");
                Put("/srv/data/releases/2026.12/VERSION", "2026.12\n");
                Put("/srv/data/releases/2027.01/VERSION", "2027.01\n");
                Put("/srv/data/prices.csv", "item,price\nkettle,24.90\nlamp,18.00\n");
                Files["/opt/shop/current"] = new SimFile { Link = "/srv/data/releases/2026.11", Mode = Octal("777"), Modified = Now };
                return true;
            case RhcsaCatalog.ToolsTeam:
                AddRhcsaUser("amira");
                AddRhcsaUser("bogdan");
                return true;
            case RhcsaCatalog.ToolsBrokenReport:
                AddRhcsaUser("reporter");
                Folder("/opt/reports", mode: "700");
                Folder("/etc/reports");
                Folder("/var/lib/reports");
                Put("/opt/reports/collect.sh", "#!/bin/bash\nset -e\nname=$(grep '^DB_NAME=' /etc/reports/db.conf | cut -d= -f2)\necho \"report for $name\" > /var/lib/reports/latest.txt\necho done\n");
                Put("/etc/reports/db.conf", "DB_NAME=orders\nDB_PASSWORD=Tr4ns-port-91\n", "root", "root", "600");
                return true;
            case RhcsaCatalog.ToolsDocs:
                Folder("/usr/share/doc/veyra-backup/examples");
                Put("/usr/share/doc/veyra-backup/README", "veyra-backup\n============\n\nCopy examples/backup.conf.sample to /etc/veyra-backup.conf before the first run.\n\nThe sample keeps backups for 3 days. Company policy is 14 days: change KEEP_DAYS.\n");
                Put("/usr/share/doc/veyra-backup/CHANGELOG", "1.4 - first packaged release\n");
                Put("/usr/share/doc/veyra-backup/examples/backup.conf.sample", "# veyra-backup configuration\nSOURCE=/srv\nTARGET=/var/backups\nKEEP_DAYS=3\n");
                return true;
            case RhcsaCatalog.ToolsSshCopy:
                Folder("/srv/reports/2026");
                Aged("/srv/reports/summary.txt", "All sites reported.\n", "root", "644", 30);
                Aged("/srv/reports/2026/november.csv", "site,orders\nnorth,412\n", "root", "644", 40);
                Aged("/srv/reports/2026/october.csv", "site,orders\nnorth,388\n", "root", "644", 70);
                var peer = Peers["serverb"];
                peer.Folder("/srv/stock");
                peer.Put("/srv/stock/inventory.txt", "kettle 14\nlamp 3\ndesk 0\n");
                Folder($"/home/{Learner}/incoming", Learner);
                return true;
            case RhcsaCatalog.ToolsNames:
                Put("/root/names.txt", "root\nstudent\nghost\nnobody\n");
                return true;
            case RhcsaCatalog.ToolsNothing:
                return true;
            default: return false;
        }
    }

    private const string OrdersLog =
        "2026-12-28 09:00:01 INFO service: started\n"
        + "2026-12-28 09:00:04 INFO report: 0 ERROR lines yesterday\n"
        + "2026-12-28 09:12:40 WARN payment: slow answer for user=jdoe\n"
        + "2026-12-28 09:14:02 ERROR payment: card declined for user=jdoe\n"
        + "2026-12-28 09:20:11 INFO login: user=asmith signed in\n"
        + "2026-12-28 09:31:55 CRITICAL queue: main queue is not answering\n"
        + "2026-12-28 09:32:10 INFO queue: retrying, last CRITICAL event 15 seconds ago\n"
        + "2026-12-28 10:05:37 ERROR export: no such file for user=JDoe\n"
        + "2026-12-28 10:40:00 WARN disk: 81% used\n"
        + "2026-12-28 11:02:19 ERROR login: bad password for user=asmith\n"
        + "2026-12-28 11:03:00 INFO login: user=jdoe signed in\n"
        + "2026-12-28 11:30:45 INFO service: stopped\n";

    private const string OldSettings = "[release]\nversion=4.0\ncache=/var/cache/webshop\n";

    private void Folder(string path, string owner = "root", string mode = "755")
    {
        if (!Files.ContainsKey(path))
        {
            Put(path + "/.new", "");
            Files.Remove(path + "/.new");
        }
        (Files[path].Owner, Files[path].Group, Files[path].Mode) = (owner, owner, Octal(mode));
    }

    private void Aged(string path, string content, string owner, string mode, int days)
    {
        Put(path, content, owner, owner, mode);
        Files[path].Modified = Now.AddDays(-days);
    }

    // ---- grading -------------------------------------------------------------------------------

    private SimCommands.Result RunAs(string command, string user) => new SimCommands(this) { Interactive = false }.Run(command, user);

    private SimFile? Plain(string path)
    {
        for (var hops = 0; hops < 20 && Files.TryGetValue(path, out var file); hops++)
        {
            if (file.Link is not { } to) return file;
            path = to.StartsWith('/') ? to : path[..(path.LastIndexOf('/') + 1)] + to;
            path = Normalise(path);
        }
        return null;
    }

    private static string Normalise(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (part != ".") parts.Add(part);
        return "/" + string.Join('/', parts);
    }

    private string[] TextLines(string path) => Plain(path) is { IsDirectory: false } file
        ? file.Content.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray() : [];

    private IEnumerable<KeyValuePair<string, SimFile>> FilesUnder(string folder) =>
        Files.Where(f => f.Key.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal) && !f.Value.IsDirectory && f.Value.Link is null);

    private bool? ToolsHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        var home = $"/home/{Learner}";
        switch (type)
        {
            case RhcsaCatalog.ConfList:
                return TextLines(home + "/conf-list.txt").Order(StringComparer.Ordinal)
                    .SequenceEqual(["/srv/configs/db/pool.conf", "/srv/configs/site.conf", "/srv/configs/web/httpd-extra.conf"]);
            case RhcsaCatalog.ConfErrors:
                var complaints = TextLines(home + "/conf-errors.txt");
                return complaints.Length > 0 && complaints.All(l => l.Contains("Permission denied", StringComparison.Ordinal))
                    && new[] { "/srv/configs/vault", "/srv/configs/db/keys" }.All(f => complaints.Any(l => l.Contains(f, StringComparison.Ordinal)));
            case RhcsaCatalog.AuditLine:
                return TextLines(home + "/audit.txt") is ["Audit notes for servera", "Started by the night shift.", "search done"];
            case RhcsaCatalog.ErrorLines:
                return TextLines(home + "/errors.log").SequenceEqual(OrdersLog.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => l.Split(' ')[2] is "ERROR" or "CRITICAL"));
            case RhcsaCatalog.SettingLines:
                // Blank lines count here: the ticket asks for them to be left out.
                return Plain(home + "/settings.txt") is { IsDirectory: false } kept && kept.Content.TrimEnd('\n').Split('\n').Select(l => l.TrimEnd())
                    .SequenceEqual(["queue=main", "workers=4", "currency=EUR", "tag=#priority"]);
            case RhcsaCatalog.UserCount:
                return TextLines(home + "/jdoe-count.txt") is [var count] && count.Trim() == "4";
            case RhcsaCatalog.OwnedCopies:
                var copies = FilesUnder("/root/mlopez-files").ToDictionary(f => f.Key[(f.Key.LastIndexOf('/') + 1)..], f => f.Value);
                var originals = FilesUnder("/srv/projects").Where(f => f.Value.Owner == "mlopez").ToList();
                return originals.Count == 3 && copies.Count == 3 && originals.All(o =>
                    copies.TryGetValue(o.Key[(o.Key.LastIndexOf('/') + 1)..], out var c) && !ReferenceEquals(c, o.Value) && c.Content == o.Value.Content
                    && c.Owner == "mlopez" && c.Mode == o.Value.Mode && Math.Abs((c.Modified - o.Value.Modified).TotalMinutes) < 1);
            case RhcsaCatalog.LargeList:
                return TextLines("/root/large-files.txt").Order(StringComparer.Ordinal)
                    .SequenceEqual(["/srv/projects/atlas/build/output.bin", "/srv/projects/borealis/data/samples.csv"]);
            case RhcsaCatalog.OldTmp:
                return !Files.ContainsKey("/srv/projects/borealis/tmp/run-41.tmp") && !Files.ContainsKey("/srv/projects/borealis/tmp/run-58.tmp")
                    && Files.ContainsKey("/srv/projects/borealis/tmp/run-90.tmp") && Files.ContainsKey("/srv/projects/atlas/build/cache.tmp");
            case RhcsaCatalog.ProjectsKept:
                return new[] { "atlas/plan.txt", "atlas/build/release.sh", "atlas/build/output.bin", "borealis/data/samples.csv", "borealis/data/readme.txt" }
                    .All(p => Files.ContainsKey("/srv/projects/" + p));
            case RhcsaCatalog.ArchiveHolds:
                var magic = args["kind"] switch { "bzip2" => "BZh9\u001f\n", "xz" => "\u00fd7zXZ\n", _ => "\u001f\u008bGZ\n" };
                var source = args["source"];
                if (Plain(args["path"]) is not { IsDirectory: false } packed || !packed.Content.StartsWith(magic, StringComparison.Ordinal)) return false;
                var wanted = FilesUnder(source).Where(f => !f.Key.EndsWith("_key", StringComparison.Ordinal)).ToList();
                // Unpacked, the names end with the path below the folder, however the folder itself was named.
                var listed = RunAs($"tar -tf {args["path"]}", "root").Output.Split('\n');
                return wanted.Count > 0 && wanted.All(f => listed.Any(l => l.Length > 0 && f.Key.EndsWith(l.TrimStart('.', '/'), StringComparison.Ordinal)
                    && l.EndsWith(f.Key[(source.Length + 1)..], StringComparison.Ordinal)));
            case RhcsaCatalog.Restored:
                return FilesUnder("/root/restore").Where(f => !f.Value.IsDirectory).ToList() is [var one_] && one_.Key.EndsWith("/settings.ini", StringComparison.Ordinal) && one_.Value.Content == OldSettings;
            case RhcsaCatalog.LinesEnding:
                // A line another task may add later, named by how it starts, counts on neither side.
                IEnumerable<string> Counted(string from) => TextLines(from).Where(l => !args.TryGetValue("later", out var later) || !l.StartsWith(later, StringComparison.Ordinal)).Order(StringComparer.Ordinal);
                return Files.ContainsKey(args["path"]) && Counted(args["path"]).SequenceEqual(Counted(args["source"]).Where(l => l.EndsWith(args["ending"], StringComparison.Ordinal)));
            case RhcsaCatalog.LinkTo:
                return Files.TryGetValue(args["path"], out var link) && link.Link is not null
                    && Plain(args["path"]) is { } reached && Files.TryGetValue(args["target"], out var aim) && ReferenceEquals(reached, aim);
            case RhcsaCatalog.HardLink:
                return Files.TryGetValue(args["path"], out var one) && one.Link is null && Files.TryGetValue(args["of"], out var two) && ReferenceEquals(one, two);
            case RhcsaCatalog.TeamGroup:
                return new[] { "amira", "bogdan" }.All(u => GroupsOf(u).Contains("editors") && PrimaryGroupOf(u) == u);
            case RhcsaCatalog.TeamFolder:
                return Files.TryGetValue("/srv/editors", out var shared) && shared.IsDirectory && shared is { Owner: "root", Group: "editors" }
                    && (shared.Mode & SetGroupId) != 0 && (shared.Mode & Octal("070")) == Octal("070") && (shared.Mode & 7) == 0;
            case RhcsaCatalog.TeamWorks:
                if (RunAs("touch /srv/editors/check-a", "amira").Code != 0 || RunAs("cat /srv/editors/check-a", "bogdan").Code != 0) return false;
                return Files["/srv/editors/check-a"].Group == "editors" && RunAs("ls /srv/editors", Learner).Code != 0;
            case RhcsaCatalog.TeamSticky:
                if (RunAs("touch /srv/editors/check-b", "amira").Code != 0) return false;
                RunAs("rm -f /srv/editors/check-b", "bogdan");
                return Files.ContainsKey("/srv/editors/check-b") && RunAs("rm /srv/editors/check-b", "amira").Code == 0;
            case RhcsaCatalog.ReportRuns:
                if (Plain("/var/lib/reports/latest.txt") is { } older) older.Content = "";
                return RunAs("/opt/reports/collect.sh", "reporter").Code == 0 && TextLines("/var/lib/reports/latest.txt") is ["report for orders"];
            case RhcsaCatalog.ReportSafe:
                return Plain("/etc/reports/db.conf") is { Owner: "root", Group: "reporter" } secret && (secret.Mode & Octal("067")) == Octal("040") && RunAs("test -w /etc/reports", "reporter").Code != 0
                    && Plain("/etc/reports") is { } config && ((config.Group == "reporter" ? config.Mode >> 3 : config.Mode) & 1) != 0
                    && new[] { "/opt/reports", "/opt/reports/collect.sh", "/etc/reports", "/var/lib/reports" }.All(p => Plain(p) is { } f && (f.Mode & 2) == 0);
            case RhcsaCatalog.DocConfig:
                return TextLines("/etc/veyra-backup.conf").Where(l => !l.StartsWith('#')).Select(l => l.Replace(" ", "", StringComparison.Ordinal))
                    .SequenceEqual(["SOURCE=/srv", "TARGET=/var/backups", "KEEP_DAYS=14"]);
            case RhcsaCatalog.DocAnswer:
                return TextLines("/root/answer.txt") is [var answer] && answer.Trim() is "namei" or "namei(1)";
            case RhcsaCatalog.KeyLogin:
                return Peers.TryGetValue(args["host"], out var there) && Restarted(there)
                    && RunAs($"ssh -o BatchMode=yes -o StrictHostKeyChecking=no {args["user"]}@{args["host"]} hostname", Learner).Output.Trim() == args["host"];
            case RhcsaCatalog.SentReports:
                if (!Peers.TryGetValue("serverb", out var far)) return false;
                return FilesUnder("/srv/reports").All(f => far.Files.TryGetValue($"/home/{Learner}/reports/{f.Key["/srv/reports/".Length..]}", out var c)
                    && c.Content == f.Value.Content && Math.Abs((c.Modified - f.Value.Modified).TotalMinutes) < 1);
            case RhcsaCatalog.Fetched:
                return Peers.TryGetValue("serverb", out var from) && Plain(home + "/incoming/inventory.txt") is { } got
                    && from.Plain("/srv/stock/inventory.txt") is { } stock && got.Content == stock.Content;
            case RhcsaCatalog.RootSshOff:
                if (!Peers.TryGetValue("serverb", out var off) || !Restarted(off) || !off.IsUnitActive("sshd.service")) return false;
                // An AllowUsers list without root shuts root out just as well.
                var only = off.Sshd("allowusers", "root", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return off.Sshd("permitrootlogin", "root", "prohibit-password") == "no" || off.Sshd("denyusers", "root", "").Split(' ').Contains("root")
                    || only.Length > 0 && !only.Any(n => n.Split('@')[0] is "root" or "*");
            case RhcsaCatalog.StudentSsh:
                if (!Peers.TryGetValue("serverb", out var still) || !Restarted(still) || !still.SshListens(22)) return false;
                var allowed = still.Sshd("allowusers", Learner, "");
                return (allowed.Length == 0 || allowed.Split(' ').Any(n => n.Split('@')[0] == Learner))
                    && !still.Sshd("denyusers", Learner, "").Split(' ').Contains(Learner)
                    && (still.SshTakes("password", Learner) || still.SshTakes("publickey", Learner) || still.SshTakes("publickey,password", Learner));
            case RhcsaCatalog.PathTypes:
                // A name with a space in it, which a script without quotes takes for two words.
                const string Spaced = "/tmp/path info", SpacedFile = "/tmp/path file";
                Files[Spaced] = new SimFile { IsDirectory = true, Owner = "root", Group = "root", Mode = Octal("755"), Modified = Now };
                Files[SpacedFile] = new SimFile { Owner = "root", Group = "root", Mode = Octal("644"), Modified = Now };
                var told = Runnable("/usr/local/bin/pathinfo")
                    && new[] { ($"'{Spaced}'", "directory"), ($"'{SpacedFile}'", "file"), ("/etc", "directory"), ("/etc/passwd", "file"), ("/no/such/thing", "missing") }
                        .All(c => RunAs($"/usr/local/bin/pathinfo {c.Item1}", "nobody").Output.Trim() == c.Item2);
                Files.Remove(Spaced);
                Files.Remove(SpacedFile);
                return told;
            case RhcsaCatalog.PathUsage:
                return Runnable("/usr/local/bin/pathinfo") && RunAs("/usr/local/bin/pathinfo", "root") is { Code: 2 } usage
                    && usage.Output.Trim().Length == 0 && usage.Error.Split('\n').Contains("usage: pathinfo PATH", StringComparer.OrdinalIgnoreCase);
            case RhcsaCatalog.UsersChecked:
                // "studen" is only part of a name and "home" only of a path, so a loose search in /etc/passwd does not pass.
                var tried = Scratch();
                tried.Put("/tmp/vq", "student\nabsent1\nroot\nstuden\nhome\n");
                return Runnable("/usr/local/bin/check-users") && tried.RunAs("/usr/local/bin/check-users /tmp/vq", "root").Output.TrimEnd('\n')
                    == "student: present\nabsent1: missing\nroot: present\nstuden: missing\nhome: missing";
            case RhcsaCatalog.SysReport:
                if (!Runnable("/usr/local/bin/sysreport")) return false;
                // Numbers that change, so a script with them written in does not pass.
                RunAs("useradd -s /bin/bash extra1", "root");
                RunAs("useradd -s /sbin/nologin -c bash extra2", "root");
                Put("/etc/extra1.conf", "x\n");
                Put("/etc/hostname", "checkhost\n");
                Rename("checkhost");
                // An old report is in the way, so a script that only adds to it does not pass.
                Put("/root/sysreport.txt", "old report\n");
                RunAs("/usr/local/bin/sysreport", "root");
                var shells = TextLines("/etc/passwd").Count(l => l.EndsWith("bash", StringComparison.Ordinal));
                var confs = Files.Keys.Count(k => k.StartsWith("/etc/", StringComparison.Ordinal) && k.IndexOf('/', 5) < 0 && k.EndsWith(".conf", StringComparison.Ordinal) && !Files[k].IsDirectory);
                return TextLines("/root/sysreport.txt").Select(l => l.Trim()).SequenceEqual(
                    ["host: checkhost", $"shells: {shells.ToString(CultureInfo.InvariantCulture)}", $"confs: {confs.ToString(CultureInfo.InvariantCulture)}"]);
            default: return null;
        }
    }

    private bool Runnable(string path) => Plain(path) is { IsDirectory: false } file && (file.Mode & Octal("111")) != 0;

    // The other machine is restarted too, so that only what was made to last counts there.
    private static bool Restarted(SimMachine other)
    {
        other.Reboot();
        return other.BootStage.Length == 0;
    }
}
