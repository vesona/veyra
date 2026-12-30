using System.Globalization;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// What the depth tasks set up, and how they are graded.
public sealed partial class SimMachine
{
    private bool ApplyDepthTask(StepSpec step)
    {
        string A(string key) => step.Args[key];
        switch (step.Op)
        {
            case "rhcsa_depth_folder":
                Folder(A("path"), mode: step.Args.GetValueOrDefault("mode", "755"));
                return true;
            case "rhcsa_depth_file":
                Folder(A("path")[..A("path").LastIndexOf('/')]);
                Put(A("path"), A("text").Replace('+', ' ') + "\n", A("owner"), A("owner"), A("mode"));
                return true;
            case "rhcsa_depth_lines":
                Folder(A("path")[..A("path").LastIndexOf('/')]);
                Put(A("path"), string.Join('\n', A("lines").Split(',')).Replace('+', ' ') + "\n");
                return true;
            case "rhcsa_depth_authlog":
                Folder(A("path")[..A("path").LastIndexOf('/')]);
                Put(A("path"), string.Join('\n', RhcsaCatalog.AuthLog) + "\n");
                return true;
            case "rhcsa_depth_boolean_on":
                Ran($"setsebool -P {A("name")} on");
                return true;
            case "rhcsa_depth_port_label":
                Ran($"semanage port -a -t {A("type")} -p tcp {A("port")}");
                return true;
            case "rhcsa_depth_vendor_unit":
                Put("/usr/local/bin/" + A("name"), RhcsaCatalog.ProgramScript(A("name"), "worker"), mode: "755");
                Put($"/usr/lib/systemd/system/{A("name")}.service", RhcsaCatalog.ProgramUnit(A("name"), "root"));
                return true;
            case "rhcsa_depth_unit_off":
                EnableUnit(A("unit"), false);
                StopUnit(A("unit"));
                return true;
            case "rhcsa_depth_pack":
                Ran($"{A("tool")} -f {A("path")}");
                return true;
            case "rhcsa_depth_group":
                Ran($"dnf -y group install \"{A("name").Replace('-', ' ')}\"");
                return true;
            case "rhcsa_depth_dead_repo":
                Put(A("path"), $"[{A("id")}]\nname=Old tools\nbaseurl=http://old-mirror.invalid/tools\nenabled=1\ngpgcheck=0\nskip_if_unavailable=0\n");
                return true;
            case "rhcsa_depth_old_mount":
                Folder(A("target"));
                Files["/etc/fstab"].Content += $"{A("source")} {A("target")} nfs defaults 0 0\n";
                if (MountNfs(A("source"), A("target"), "defaults") is { } why) throw new InvalidDataException(why);
                return true;
            case "rhcsa_depth_two_streams":
                Put(A("path"), RhcsaCatalog.TwoStreams, mode: "755");
                return true;
            case "rhcsa_depth_volume":
                foreach (var line in RhcsaCatalog.VolumeSteps(step.Args)) Ran(line);
                return true;
            case "rhcsa_depth_archive":
                foreach (var line in RhcsaCatalog.ArchiveSteps(step.Args)) Ran(line);
                return true;
            case "rhcsa_depth_context_rule":
                Ran($"semanage fcontext -a -t {A("type")} \"{A("path")}(/.*)?\"");
                Ran($"restorecon -R {A("path")}");
                return true;
            case "rhcsa_depth_earlier_starts":
                AddEarlierStarts(A("name"), A("older"), A("last"));
                return true;
            case "rhcsa_depth_flatpak_release":
                // The last field of a line says which build it is.
                var offers = Files[LabWeb + "/flatpak/summary"];
                offers.Content = string.Join('\n', offers.Content.Split('\n').Select(l => l.StartsWith($"app/{A("app")}/", StringComparison.Ordinal) ? l[..(l.LastIndexOf('|') + 1)] + "2" : l));
                return true;
            case "rhcsa_depth_sign_ins":
                foreach (var line in RhcsaCatalog.SignIns(A("name"), A("text"))) Ran(line);
                return true;
            default:
                return false;
        }
    }

    // A setup step that quietly did nothing would leave a task that cannot be failed, so it stops instead.
    private void Ran(string command)
    {
        if (RunAs(command, "root") is { Code: not 0 } failed) throw new InvalidDataException($"{command}: {failed.Error}{failed.Output}");
    }

    private bool? DepthHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        switch (type)
        {
            case "rhcsa_depth_unit_masked": return IsUnitMasked(A("unit")) && !IsUnitActive(A("unit"));
            case "rhcsa_depth_line": return TextLines(A("path")).Contains(A("text").Replace('+', ' '));
            case "rhcsa_depth_setting": return SettingsIn(A("path"), A("key")).LastOrDefault() == A("value").Replace('+', ' ');
            case "rhcsa_depth_no_setting": return Text(A("path")).Length > 0 && SettingsIn(A("path"), A("key")).Count == 0;
            case "rhcsa_depth_dir":
                return Files.TryGetValue(A("path"), out var folder) && folder.IsDirectory && (!args.TryGetValue("owner", out var owner) || folder.Owner == owner);
            case "rhcsa_depth_gone": return !Files.ContainsKey(A("path"));
            case "rhcsa_depth_content":
                return Plain(A("path")) is { IsDirectory: false } file && file.Content.TrimEnd('\n') == A("text").Replace('+', ' ')
                    && (!args.TryGetValue("owner", out var by) || file.Owner == by)
                    && (!args.TryGetValue("mode", out var mode) || file.Mode == Octal(mode));
            case "rhcsa_depth_tree_modes":
                return Files.TryGetValue(A("path"), out var top) && top.IsDirectory && top.Mode == Octal(A("dirs"))
                    && FilesUnder(A("path")).All(f => f.Value.Mode == Octal(A(f.Value.IsDirectory ? "dirs" : "files")));
            case "rhcsa_depth_failed_lines": return Text(A("path")).TrimEnd('\n') == string.Join('\n', FailedLines(A("source")));
            case "rhcsa_depth_failed_addresses":
                return Text(A("path")).TrimEnd('\n') == string.Join('\n', FailedLines(A("source")).Select(l => l[(l.IndexOf(" from=", StringComparison.Ordinal) + 6)..])
                    .Distinct().Order(StringComparer.Ordinal));
            case "rhcsa_depth_swap_volume": return SwapOnVolume(A("group"), A("volume"));
            case "rhcsa_depth_vg_full": return RunAs($"vgs --noheadings -o vg_free_count {A("group")}", "root") is { Code: 0 } said && said.Output.Trim() == "0"
                && (!args.ContainsKey("volumes") || RunAs($"vgs --noheadings -o lv_count {A("group")}", "root").Output.Trim() == A("volumes"));
            case "rhcsa_depth_schedule": return ScheduleIs(args);
            case "rhcsa_depth_at_gone": return !AtJobs().Any(j => j.User == A("user") && j.Commands.Contains(A("path"), StringComparison.Ordinal));
            case "rhcsa_depth_no_port_label": return !PortLabelled(A("type"), A("port"));
            case "rhcsa_depth_port_label": return PortLabelled(A("type"), A("port"));
            case "rhcsa_depth_no_group": return !TextLines("/etc/group").Any(l => l.StartsWith(A("name") + ":", StringComparison.Ordinal));
            case "rhcsa_depth_mount_option":
                return RunAs($"findmnt -no OPTIONS {A("target")}", "root").Output.Trim().Split(',').Contains(A("option"));
            case "rhcsa_depth_repo_off":
                return TextLines(A("path")).Contains($"[{A("id")}]") && RunAs("dnf -q repolist --enabled", "root") is { Code: 0 } repos
                    && !repos.Output.Split('\n').Any(l => l.Split(' ')[0] == A("id"));
            case "rhcsa_depth_packed":
                if (!args.ContainsKey("text")) return Files.ContainsKey(A("path")) && RunAs($"tar -tf {A("path")}", "root").Code == 0;
                return Files.ContainsKey(A("path")) && RunAs($"{A("tool")} -dc {A("path")}", "root") is { Code: 0 } unpacked && unpacked.Output.TrimEnd('\n') == A("text");
            case "rhcsa_depth_no_group_installed":
                return RunAs("dnf -q group list --installed", "root") is { Code: 0 } groups && !groups.Output.Split('\n').Any(l => l.Trim() == A("name").Replace('-', ' '));
            case "rhcsa_depth_lines_are": return Text(A("path")).TrimEnd('\n') == A("lines").Replace('+', ' ').Replace(',', '\n');
            case "rhcsa_depth_tree_owner":
                return Files.TryGetValue(A("path"), out var root) && root.IsDirectory
                    && FilesUnder(A("path")).Select(f => f.Value).Append(root).All(f => f.Owner == A("owner") && f.Group == A("group"));
            case "rhcsa_depth_no_volume":
                return ReadDisks().Groups.FirstOrDefault(g => g.Name == A("group")) is { } holder && holder.Lvs.All(l => l.Name != A("volume"));
            case "rhcsa_depth_group_on":
                return ReadDisks().Groups.FirstOrDefault(g => g.Name == A("group")) is { } onDisk && onDisk.Pvs.All(p => p.StartsWith(A("disk"), StringComparison.Ordinal));
            case "rhcsa_depth_timer_days": return TimerOnDays(args);
            case "rhcsa_depth_only_address":
                return RunAs($"getent ahostsv4 {A("name")}", "root").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Split(' ')[0]).Distinct().ToList() is [var answer] && answer == A("address");
            case "rhcsa_depth_dhcp":
                return ActiveOn(A("device")) is { } connection && connection.GetValueOrDefault("ipv4.method", "auto") == "auto"
                    && string.IsNullOrEmpty(connection.GetValueOrDefault("ipv4.addresses"));
            case "rhcsa_depth_flatpak_current" or "rhcsa_depth_flatpak_held":
                return FlatRefs(null).FirstOrDefault(r => r.Id == A("app")) is { } installed
                    && Remotes(null).SelectMany(r => RemoteRefs(r) ?? []).FirstOrDefault(r => r.Full == installed.Full) is { } offer
                    && (installed.Release == offer.Release) == (type == "rhcsa_depth_flatpak_current");
            case "rhcsa_depth_ssh_name":
                return Files.ContainsKey($"/home/{Learner}/.ssh/{A("key")}")
                    && Peers.TryGetValue(A("host"), out var far) && Restarted(far)
                    && RunAs($"ssh -o BatchMode=yes -o StrictHostKeyChecking=no {A("alias")} hostname", Learner).Output.Trim() == A("host")
                    && new SimCommands(this).PointsToKey(A("alias"), A("key"), Learner)
                    && far.TextLines($"/home/{Learner}/.ssh/authorized_keys").Any(l => l.Split(' ') is [_, var blob, ..] && TextLines($"/home/{Learner}/.ssh/{A("key")}.pub").Any(p => p.Split(' ').Contains(blob)));
            case "rhcsa_depth_script_services": return ScriptReportsServices(A("path"));
            case "rhcsa_depth_script_args": return ScriptJudgesSizes(A("path"));
            case "rhcsa_depth_script_accounts": return ScriptMakesAccounts(A("path"));
            case "rhcsa_depth_script_copy": return ScriptCopies(A("path"));
            default: return null;
        }
    }

    private List<string> SettingsIn(string path, string key) => [.. TextLines(path)
        .Select(l => Regex.Match(l, $@"^\s*{Regex.Escape(key)}(\s*=\s*|\s+)(.*\S)\s*$"))
        .Where(m => m.Success).Select(m => m.Groups[2].Value)];

    private IEnumerable<string> FailedLines(string path) => TextLines(path).Where(l => Regex.IsMatch(l, RhcsaCatalog.FailedPattern));

    private bool PortLabelled(string type, string port) => RunAs("semanage port -l", "root").Output.Split('\n')
        .Select(l => l.Split((char[])[' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries))
        .Any(w => w.Length > 2 && w[0] == type && w[1] == "tcp" && w.Skip(2).Contains(port));

    private bool SwapOnVolume(string group, string volume) => ActiveSwap().Contains(DiskSet.PathOf($"{group}/{volume}"));

    // Every field is compared as the set of values it names, so ranges, lists, steps and names all count.
    private bool ScheduleIs(IReadOnlyDictionary<string, string> args)
    {
        if (!IsUnitActive("crond.service") || !IsUnitEnabled("crond.service")) return false;
        var lines = CronLines().Where(l => l.User == args["user"] && l.Line.Contains(args["path"], StringComparison.Ordinal)).Select(l => l.Line).ToList();
        if (lines is not [var line] || !SimCommands.CronReads(line) || line.StartsWith('@')) return false;
        var words = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        string[] wanted = [args["minute"], args["hour"], args["dom"], args["month"], args["dow"]];
        (int Low, int High)[] ranges = [(0, 59), (0, 23), (1, 31), (1, 12), (0, 6)];
        // Once one of the two day fields is limited, the other must be a star: cron runs a job when either of them fits.
        if (args["dow"] != "x" && args["dom"] == "x" && !words[2].StartsWith('*') || args["dom"] != "x" && args["dow"] == "x" && !words[4].StartsWith('*')) return false;
        for (var field = 0; field < 5; field++)
        {
            var want = wanted[field] == "x" ? "*" : wanted[field];
            for (var value = ranges[field].Low; value <= ranges[field].High; value++)
                if (SimCommands.CronField(words[field], value, field) != SimCommands.CronField(want, value, field)) return false;
        }
        return true;
    }

    private bool TimerOnDays(IReadOnlyDictionary<string, string> args)
    {
        var due = RhcsaCatalog.DaysOf(args["days"]).Select(d => $"{d}-{args["time"]}:00").ToHashSet();
        return ActiveTimers().Where(StartsAgain).Any(timer =>
        {
            if (!UnitSettingsOf(TimerTarget(timer)).GetValueOrDefault("ExecStart", "").Contains(args["path"], StringComparison.Ordinal)) return false;
            if (UnitSettingsOf(timer).GetValueOrDefault("Persistent") is not ("true" or "yes" or "1" or "on")) return false;
            if (Triggers(timer).Item2.Count > 0) return false;
            var runs = new HashSet<string>();
            foreach (var rule in Triggers(timer).Item1)
            {
                var at = (DateTime?)Now;
                for (var i = 0; i < 14 && at is not null; i++)
                    if ((at = rule.Next(at.Value)) is { } next)
                        runs.Add($"{(next.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)next.DayOfWeek)}-{next.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}");
            }
            return runs.SetEquals(due);
        });
    }

    // The scripts run on a copy of the machine, so grading leaves nothing behind.
    private SimMachine Scratch()
    {
        var copy = new SimMachine(Clock);
        copy.Import(Export());
        return copy;
    }

    private bool ScriptJudgesSizes(string path)
    {
        var copy = Scratch();
        copy.Folder("/tmp/vq");
        copy.Put("/tmp/vq/big", new string('a', 2048));
        copy.Put("/tmp/vq/small", "0123456789");
        // Exactly 1024 bytes is not bigger than 1024.
        copy.Put("/tmp/vq/edge", new string('a', 1024));
        copy.Put("/tmp/vq/a b", "0123456789");
        copy.Put("/tmp/vq/link", "");
        copy.Files["/tmp/vq/link"].Link = "big";
        var said = copy.RunAs($"{path} /tmp/vq/small /tmp/vq/edge /tmp/vq/big '/tmp/vq/a b' /tmp/vq/link /tmp/vq/none", "root");
        var none = copy.RunAs(path, "root");
        return said.Output.TrimEnd('\n') == "small: small\nedge: small\nbig: large\na b: small\nlink: large\nnone: missing" && none.Code == 1 && none.Output.Length == 0;
    }

    private bool ScriptMakesAccounts(string path)
    {
        var copy = Scratch();
        if (!copy.TextLines("/etc/group").Any(l => l.StartsWith("trainees:", StringComparison.Ordinal))) return false;
        copy.Put("/tmp/vq", "vqa\nvqb\n");
        // One of them is there already and keeps its other group. Run twice: accounts that exist must not be an error.
        copy.RunAs("useradd -G users vqa", "root");
        if (copy.RunAs($"{path} /tmp/vq", "root").Code != 0 || copy.RunAs($"{path} /tmp/vq", "root").Code != 0) return false;
        return new[] { "vqa", "vqb" }.All(u => copy.RunAs($"id -nG {u}", "root").Output.Trim().Split(' ').Contains("trainees"))
            && new[] { "vqa", "users" }.All(copy.RunAs("id -nG vqa", "root").Output.Trim().Split(' ').Contains) && copy.RunAs(path, "root").Code != 0;
    }

    private bool ScriptCopies(string path)
    {
        var copy = Scratch();
        copy.Folder("/tmp/vq/in");
        copy.Folder("/tmp/vq/none");
        copy.Put("/tmp/vq/in/a.conf", "one\n");
        copy.Put("/tmp/vq/in/b.txt", "two\n");
        copy.Put("/tmp/vq/in/c.conf", "three\n");
        var said = copy.RunAs($"{path} /tmp/vq/in /tmp/vq/out", "root");
        var made = copy.FilesUnder("/tmp/vq/out").Select(f => f.Key).Order(StringComparer.Ordinal).ToList();
        return said.Code == 0 && said.Output.Trim() == "2" && made is ["/tmp/vq/out/a.conf", "/tmp/vq/out/c.conf"]
            && copy.Text("/tmp/vq/out/c.conf") == "three\n" && copy.RunAs($"{path} /tmp/vq/none /tmp/vq/out", "root").Output.Trim() == "0"
            && copy.RunAs($"{path} /tmp/vq/in/b.txt /tmp/vq/out2", "root").Code != 0 && copy.RunAs($"{path} /tmp/vq/nowhere /tmp/vq/out2", "root").Code != 0;
    }

    private bool ScriptReportsServices(string path)
    {
        var copy = Scratch();
        copy.Put("/tmp/vq", "# core\nsystemd-journald\n\nrescue\nsshd\n");
        var mixed = copy.RunAs($"{path} /tmp/vq", "root");
        copy.Put("/tmp/vq", "systemd-journald\nsshd\n");
        var good = copy.RunAs($"{path} /tmp/vq", "root");
        return mixed.Output.TrimEnd('\n') == "systemd-journald: up\nrescue: down\nsshd: up" && mixed.Code != 0
            && good.Output.TrimEnd('\n') == "systemd-journald: up\nsshd: up" && good.Code == 0;
    }
}
