using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// What the combined tasks set up, and how they are graded.
public sealed partial class SimMachine
{
    private bool ApplyCombinedTask(StepSpec step)
    {
        string A(string key) => step.Args[key];
        switch (step.Op)
        {
            case "rhcsa_combined_folder":
                Folder(A("path"));
                return true;
            case "rhcsa_combined_script":
                Put(A("path"), RhcsaCatalog.ReportScript(A("log"), A("text")), mode: A("mode"));
                return true;
            case "rhcsa_combined_logfile":
                Folder(A("path")[..A("path").LastIndexOf('/')]);
                Put(A("path"), A("text").Replace('+', ' ') + "\n", A("owner"), A("owner"), "644");
                return true;
            case "rhcsa_combined_crontab":
                var table = CronSpool + A("user");
                Put(table, Text(table) + RhcsaCatalog.CronLine(A("minute"), A("hour"), A("days"), A("path")) + "\n", A("user"), A("user"), "600");
                return true;
            case "rhcsa_combined_crond_off":
                EnableUnit("crond.service", false);
                StopUnit("crond.service");
                return true;
            case "rhcsa_combined_sudo":
                Put($"{SudoersFolder}/{A("user")}", $"{A("user")} ALL=(ALL) NOPASSWD: {A("command")}\n", "root", "root", "440");
                return true;
            case "rhcsa_combined_at":
                RunAs($"echo {A("path")} | at {A("time")}", A("user"));
                return true;
            default:
                return false;
        }
    }

    private bool? CombinedHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        switch (type)
        {
            case "rhcsa_combined_group_folder":
            {
                if (!Files.TryGetValue(A("path"), out var folder) || !folder.IsDirectory || folder.Owner != "root" || folder.Group != A("group")
                    || (folder.Mode & SetGroupId) == 0 || (folder.Mode & Octal("070")) != Octal("070") || (folder.Mode & 7) != 0
                    || args.GetValueOrDefault("mode") is { } exact && folder.Mode != Octal(exact)) return false;
                var probe = A("path") + "/.veyra-check";
                Files.Remove(probe);
                var made = RunAs($"touch {probe}", A("member")).Code == 0 && Files.TryGetValue(probe, out var file) && file.Group == A("group");
                Files.Remove(probe);
                return made;
            }
            case "rhcsa_combined_private":
                return Files.TryGetValue(A("path"), out var own) && own.IsDirectory && own.Owner == A("owner")
                    && (own.Mode & Octal("077")) == 0 && (own.Mode & Octal("700")) == Octal("700");
            case "rhcsa_combined_not_world_writable":
                return Files.ContainsKey(A("path")) && !Files.Any(f => (f.Key == A("path") || f.Key.StartsWith(A("path") + "/", StringComparison.Ordinal))
                    && f.Value.Link is null && (f.Value.Mode & 2) != 0);
            case "rhcsa_combined_no_cron":
                return !CronLines().Any(l => l.User == A("user") && l.Line.Contains(A("path"), StringComparison.Ordinal));
            case "rhcsa_combined_no_jobs":
                return !CronLines().Any(l => l.User == A("user")) && !AtJobs().Any(j => j.User == A("user"));
            case "rhcsa_combined_cron_runs":
            {
                var line = CronLines().FirstOrDefault(l => l.User == A("user") && l.Line.Contains(A("path"), StringComparison.Ordinal)).Line;
                if (line is null) return false;
                for (var field = line.StartsWith('@') ? 1 : 5; field > 0; field--)
                {
                    var end = line.IndexOfAny([' ', '\t']);
                    if (end < 0) return false;
                    line = line[end..].TrimStart();
                }
                var before = TextLines(A("file")).Length;
                // A line added to the report on serverb has to arrive, and a line put into the file here has to stay.
                const string mark = "veyra-mark", kept = "veyra-kept";
                var report = args.TryGetValue("from", out var there) ? Peers[PeerName].Files.GetValueOrDefault(there) : null;
                var was = report?.Content;
                var log = args.ContainsKey("from") ? Files.GetValueOrDefault(A("file")) : null;
                if (report is not null) report.Content += mark + "\n";
                if (log is not null)
                {
                    log.Content += kept + "\n";
                    before++;
                }
                // From the home folder, as cron does.
                new SimCommands(this).Unattended(A("user")).Run(line, A("user"));
                if (report is not null) report.Content = was!;
                var arrived = !args.ContainsKey("from") || TextLines(A("file")).Contains(mark) && (log is null || TextLines(A("file")).Contains(kept));
                var grown = TextLines(A("file")).Length > before;
                if (args.ContainsKey("from") && Files.TryGetValue(A("file"), out var after))
                    after.Content = after.Content.Replace(mark + "\n", "", StringComparison.Ordinal).Replace(kept + "\n", "", StringComparison.Ordinal);
                return grown && arrived;
            }
            case "rhcsa_combined_no_login":
                return FindUser(A("user")) is { } person && (IsNoLoginShell(person.Shell)
                    || FindShadow(person.Name) is { } closed && (closed.Expire <= Today
                        // A locked password alone still lets an SSH key in, which "key=yes" does not accept.
                        || args.GetValueOrDefault("key") != "yes" && closed.Hash.StartsWith('!')));
            case "rhcsa_combined_shell":
                return FindUser(A("user")) is { } user && (user.Shell == "/bin/" + A("name") || user.Shell == "/usr/bin/" + A("name"));
            case "rhcsa_combined_backup":
            {
                if (args.GetValueOrDefault("as") == "service" && UnitSettingsOf(A("unit")).GetValueOrDefault("User") != A("user")) return false;
                Files.Remove(A("archive"));
                RunService(A("unit"));
                if (Plain(A("archive")) is not { IsDirectory: false } packed || packed.Owner != A("user")
                    || !packed.Content.StartsWith("\u001f\u008bGZ\n", StringComparison.Ordinal)) return false;
                var listed = RunAs($"tar -tzf {A("archive")}", "root").Output.Split('\n');
                var wanted = FilesUnder(A("source")).ToList();
                return wanted.Count > 0 && wanted.All(f => listed.Any(l => l.Length > 0 && l.EndsWith(f.Key[(A("source").Length + 1)..], StringComparison.Ordinal)));
            }
            case "rhcsa_combined_logs":
            {
                var before = Journal.Count;
                RunService(A("unit"));
                return Journal.Skip(before).Any(l => l.Contains(A("text"), StringComparison.Ordinal));
            }
            case "rhcsa_combined_daily":
                return TimerEvery(A("path"), 1440);
            default:
                return null;
        }
    }

    private void RunService(string unit)
    {
        if (UnitFileOf(unit) is null) return;
        StopUnit(unit);
        StartUnit(unit);
    }
}
