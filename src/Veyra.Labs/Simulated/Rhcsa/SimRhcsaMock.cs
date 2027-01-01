using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>The set-up steps and checks of Environments/RhcsaMock.cs, on the simulated server.</summary>
public sealed partial class SimMachine
{
    private bool ApplyMockTask(StepSpec step)
    {
        var a = step.Args;
        var on = a.TryGetValue("host", out var host) ? Peers[host] : this;
        var owner = a.GetValueOrDefault("owner", "root");
        var group = a.GetValueOrDefault("group", owner);
        var path = RhcsaCatalog.MockText(a.GetValueOrDefault("path", ""));
        switch (step.Op)
        {
            case "rhcsa_mock_file":
                var had = a.GetValueOrDefault("append") == "yes" ? on.Text(path) : "";
                on.Put(path, had + RhcsaCatalog.MockText(a["text"]) + "\n", owner, group, a.GetValueOrDefault("mode", "644"));
                if (a.TryGetValue("days", out var days)) on.Files[path].Modified = on.Now.AddDays(-int.Parse(days, CultureInfo.InvariantCulture));
                return true;
            case "rhcsa_mock_folder":
                on.Folder(path, owner, a.GetValueOrDefault("mode", "755"));
                on.Files[path].Group = group;
                return true;
            case "rhcsa_mock_link":
                on.RunAs($"ln -sfn {a["to"]} {path}; chown -h {owner}: {path}", "root");
                return true;
            case "rhcsa_mock_account":
                if (a.TryGetValue("shell", out var shell)) on.RunAs($"usermod -s {shell} {a["user"]}", "root");
                if (a.TryGetValue("expire", out var expire)) on.RunAs($"chage -E {expire} {a["user"]}", "root");
                return true;
            default:
                return false;
        }
    }

    private bool? MockHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        string? Or(string key) => args.GetValueOrDefault(key);
        var path = RhcsaCatalog.MockText(Or("path") ?? "");
        switch (type)
        {
            case "rhcsa_mock_owned":
                return Files.TryGetValue(path, out var owned) && (Or("owner") is null || owned.Owner == A("owner")) && (Or("group") is null || owned.Group == A("group"))
                    && (Or("mode") is null || A("mode").Split(',').Any(m => owned.Mode == Octal(m)));
            case "rhcsa_mock_access":
                bool May(string user, string letter, string? wanted) => wanted is null || (RunAs($"test -{letter} \"{path}\"", user).Code == 0) == (wanted == "yes");
                bool Has(string user) => UserExists(user) && Files.ContainsKey(path) && May(user, "r", Or("read")) && May(user, "w", Or("write")) && May(user, "x", Or("enter"));
                return Or("group") is { } members ? WithNewMember(members, Has) : Has(A("user"));
            case "rhcsa_mock_shared_with":
            {
                var made = path + "/.veyra-new";
                var works = WithNewMember(A("group"), member =>
                    RunAs($"umask 027; echo new > {made}", A("user")).Code == 0 && RunAs("cat " + made, member).Code == 0);
                Files.Remove(made);
                return works;
            }
            case "rhcsa_mock_lines":
                IEnumerable<string> said = TextLines(path), wanted = RhcsaCatalog.MockText(A("lines")).Split('\n');
                return Files.ContainsKey(path) && (Or("order") == "no" ? said.Order(StringComparer.Ordinal).SequenceEqual(wanted.Order(StringComparer.Ordinal)) : said.SequenceEqual(wanted));
            case "rhcsa_mock_prints":
                var result = RunAs(RhcsaCatalog.MockText(A("run")), Or("user") ?? "root");
                return result.Code.ToString(CultureInfo.InvariantCulture) == (Or("code") ?? "0") && result.Output.TrimEnd('\n') == RhcsaCatalog.MockText(A("lines"))
                    && (Or("complains") != "yes" || result.Error.Trim().Length > 0);
            case "rhcsa_mock_archive":
            {
                var magic = A("kind") switch { "bzip2" => "BZh9\u001f\n", "xz" => "\u00fd7zXZ\n", _ => "\u001f\u008bGZ\n" };
                if (Plain(path) is not { IsDirectory: false } packed || !packed.Content.StartsWith(magic, StringComparison.Ordinal)) return false;
                var names = RunAs($"tar -tf {path}", "root").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(n => n.StartsWith("./", StringComparison.Ordinal) ? n[2..] : n).ToList();
                var top = A("top") + "/";
                return names.All(n => n.StartsWith(top, StringComparison.Ordinal)) && !names.Any(n => Or("lacks") is { } left && (n + "/").StartsWith($"{top}{left}/", StringComparison.Ordinal))
                    && Wanted(A("source"), Or("lacks")).All(f => names.Contains(top + f.Name));
            }
            case "rhcsa_mock_copy":
                return Files.TryGetValue(path, out var copy) && copy.IsDirectory && (Or("lacks") is not { } gone || !Files.ContainsKey($"{path}/{gone}"))
                    && Wanted(A("source"), Or("lacks")).All(f => Plain($"{path}/{f.Name}")?.Content == f.File.Content)
                    && Files.Where(f => f.Key == path || f.Key.StartsWith(path + "/", StringComparison.Ordinal))
                        .All(f => (Or("owner") is null || f.Value.Owner == A("owner")) && (Or("group") is null || f.Value.Group == A("group")));
            case "rhcsa_mock_same_on":
            {
                if (!Peers.TryGetValue(A("host"), out var far)) return false;
                var here = Listing(this, A("here"));
                var there = Listing(far, A("there"));
                return here.Count > 0 && here.Count == there.Count && here.All(f => there.TryGetValue(f.Key, out var other) && other.Content == f.Value.Content
                    && (Or("times") != "yes" || Math.Abs((far.ReadOn(this, other.Modified) - f.Value.Modified).TotalSeconds) < 2));
            }
            case "rhcsa_mock_mount_option":
                var inUse = NetworkMounts().Any(m => m.Target == A("folder"));
                Automount(A("folder") + "/.");
                var mounted = NetworkMounts().Any(m => m.Target == A("folder") && m.Options.Split(',').Contains(A("option")));
                // Another check may ask whether the folder is still waiting to be used.
                if (!inUse) UnmountNfs(A("folder"));
                return mounted;
            case "rhcsa_mock_mount_no_wait":
                bool Free(string options) => options.Split(',').Any(o => o is "nofail" or "x-systemd.automount");
                return NfsFstab().Any(f => f.Target == A("folder")) ? NfsFstab().All(f => f.Target != A("folder") || Free(f.Options))
                    : NfsUnits().Any(u => u.Target == A("folder") && (Free(u.Options) || IsUnitEnabled(u.Unit.Replace(".mount", ".automount", StringComparison.Ordinal))));
            case "rhcsa_mock_repos_on":
                return Repositories().Repos.Where(r => r.Enabled).Select(r => r.Id).ToHashSet().SetEquals(A("ids").Split(','));
            case "rhcsa_mock_repo_off":
                var same = Repositories().Repos.Where(r => r.BaseUrl.TrimEnd('/') == A("url").TrimEnd('/')).ToList();
                return same.Count > 0 && same.All(r => !r.Enabled && (r.Flag("gpgcheck") ?? DnfMain().GetValueOrDefault("gpgcheck")?.ToLowerInvariant() is "1" or "true" or "yes"));
            case "rhcsa_mock_rpm_answer":
                var full = RunAs("rpm -q " + A("name"), "root").Output.Trim();
                return TextLines(path) is [var answer] && answer.Trim() is var given && (given == full || given == full[..full.LastIndexOf('.')]);
            case "rhcsa_mock_ssh":
                return Peers.TryGetValue(A("host"), out var reached) && Restarted(reached)
                    && (Or("key") is null || new SimCommands(this).PointsToKey(A("target"), A("key"), A("user"), A("as")))
                    && RunAs($"ssh -o BatchMode=yes -o StrictHostKeyChecking=no {A("target")} \"id -un; uname -n\"", A("user")).Output
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('.')[0]).SequenceEqual([A("as"), A("host")]);
            case "rhcsa_mock_ssh_keys_only":
                return Peers.TryGetValue(A("host"), out var shut) && Restarted(shut) && shut.SshListens(22)
                    && A("user").Split(',').All(u => !shut.SshTakes("password", u) && !shut.SshTakes("publickey,password", u));
            case "rhcsa_mock_no_lvm_left":
                var disks = ReadDisks();
                return disks.FindDisk(A("disk")) is { } used && !used.Parts.Any(p => p.Type == "lvm" && p.Sectors == Number(A("mib")) * DiskSet.SectorsPerMiB)
                    && disks.Signatures.Where(s => s.Value.Type == "LVM2_member").All(s => disks.Groups.Any(g => g.Pvs.Contains(s.Key)));
            case "rhcsa_mock_swap_in":
                return ActiveSwap().Any(d => ReadDisks().Short(d).StartsWith(A("group") + "/", StringComparison.Ordinal));
            case "rhcsa_mock_units_saved":
            {
                var active = (Files.GetValueOrDefault(A("path"))?.Content ?? "").Split('\n')
                    .Select(l => l.TrimStart(' ', '●', '*').Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(w => w is [_, "loaded", "active", ..]).Select(w => w[0]).ToList();
                return A("has").Split(',').All(active.Contains) && !A("lacks").Split(',').Any(active.Contains);
            }
            case "rhcsa_mock_masked": return IsUnitMasked(A("unit"));
            case "rhcsa_mock_autoconnect": return Profile(A("name")) is { } profile && profile.GetValueOrDefault("connection.autoconnect", "yes") == A("value");
            case "rhcsa_mock_no_default_route":
                return ActiveOn(A("device")) is not { } link || string.IsNullOrEmpty(link.GetValueOrDefault("ipv4.gateway")) && string.IsNullOrEmpty(link.GetValueOrDefault("ipv6.gateway"));
            case "rhcsa_mock_dropbox":
            {
                var (o, m) = (path + "/.veyra-other", path + "/.veyra-member");
                var works = RunAs("touch " + o, A("other")).Code == 0 && RunAs("ls " + path, A("other")).Code != 0
                    && RunAs("ls " + path, A("member")).Code == 0 && RunAs("touch " + m, A("member")).Code == 0
                    && Files[o].Group == A("group") && Files[m].Group == A("group");
                if (works)
                {
                    RunAs("rm -f " + o, A("member"));
                    RunAs("rm -f " + m, A("other"));
                    works = Files.ContainsKey(o) && Files.ContainsKey(m);
                }
                Files.Remove(o);
                Files.Remove(m);
                return works;
            }
            case "rhcsa_mock_service_writes":
                var before = TextLines(path).Length;
                RunService(A("unit"));
                return UnitSettingsOf(A("unit")).GetValueOrDefault("User") == A("owner") && TextLines(path).Length > before && Plain(path)!.Owner == A("owner");
            case "rhcsa_mock_journal_age":
                var most = TimeSpan.FromDays(int.Parse(A("days"), CultureInfo.InvariantCulture));
                return Span(JournalSetting("MaxRetentionSec") ?? "") is { } kept && kept >= most && kept < most + TimeSpan.FromDays(1);
            case "rhcsa_mock_time_servers":
            {
                var sources = ChronyLines().Where(l => l[2] is "server" or "pool").ToList();
                bool Often(string[] line) => Array.IndexOf(line, "maxpoll") is > 0 and var at && at + 1 < line.Length
                    && int.TryParse(line[at + 1], CultureInfo.InvariantCulture, out var poll) && poll <= int.Parse(A("maxpoll"), CultureInfo.InvariantCulture);
                return IsUnitActive("chronyd.service") && IsUnitEnabled("chronyd.service") && ChronyRunning().Select(s => s.Name).Order(StringComparer.Ordinal).SequenceEqual(A("servers").Split(',').Order(StringComparer.Ordinal))
                    && (Or("dhcp") != "no" || !TakesTimeFromDhcp)
                    && (Or("prefer") is null || sources.Where(l => l.Skip(4).Contains("prefer")).Select(l => l[3]).SequenceEqual([A("prefer")]))
                    && (Or("maxpoll") is null || sources.All(l => Often([.. l])));
            }
            case "rhcsa_mock_comes_back":
            {
                var unit = A("unit");
                if (Procs().FirstOrDefault(p => p.Unit == unit) is not { } old) return false;
                RunAs($"kill -KILL {old.Pid}", "root");
                var back = IsUnitActive(unit) && Procs().FirstOrDefault(p => p.Unit == unit) is { } next && next.Pid != old.Pid;
                // Whether it starts with the server is another question, so it runs again afterwards.
                if (!back) StartUnit(unit);
                return back;
            }
            case "rhcsa_mock_moves_old":
            {
                const string At = "/tmp/veyra-old";
                foreach (var (name, age) in new[] { ("one.txt", 40), ("two words.txt", 40), ("keep/deep.txt", 40), ("new.txt", 9) })
                {
                    Put($"{At}/{name}", "x\n", "root", "root", "644");
                    Files[$"{At}/{name}"].Modified = Now.AddDays(-age);
                }
                var counted = $"{RunAs($"{path} {At} 30", "root").Output}{RunAs($"{path} {At} 5", "root").Output}";
                var left = FilesUnder(At).Where(f => !f.Value.IsDirectory).Select(f => f.Key[(At.Length + 1)..]).Order(StringComparer.Ordinal).ToList();
                RunAs("rm -rf " + At, "root");
                return Runnable(path) && counted == "2 files moved\n1 files moved\n" && left.SequenceEqual(["keep/deep.txt", "old/new.txt", "old/one.txt", "old/two words.txt"]);
            }
            default:
                return null;
        }
    }

    // While an account exists that is in this group and has nothing else.
    private bool WithNewMember(string group, Func<string, bool> holds)
    {
        const string Probe = "veyraprobe";
        if (FindGroup(group) is not { } shared) return false;
        SaveUser(new(Probe, 59999, 59999, "", "/home/" + Probe, "/bin/bash"));
        SaveGroup(shared with { Members = [.. shared.Members, Probe] });
        var held = holds(Probe);
        SaveGroup(shared);
        RemoveUserLines(Probe);
        return held;
    }

    // The files of a folder with their names from there on, without the ones in the part that is left out.
    private List<(string Name, SimFile File)> Wanted(string source, string? without) => [.. FilesUnder(source).Select(f => (Name: f.Key[(source.Length + 1)..], File: f.Value))
        .Where(f => without is null || !f.Name.StartsWith(without + "/", StringComparison.Ordinal))];

    // A folder's files by name, or one file on its own.
    private static Dictionary<string, SimFile> Listing(SimMachine on, string path) => on.Plain(path) switch
    {
        { IsDirectory: false } one => new() { [""] = one },
        { IsDirectory: true } => on.Wanted(path, null).ToDictionary(f => f.Name, f => f.File),
        _ => [],
    };
}
