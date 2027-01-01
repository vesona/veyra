using System.Globalization;
using System.Text;
using Installed = Veyra.Labs.Simulated.SimMachine.Installed;
using Offer = Veyra.Labs.Simulated.SimMachine.Offer;

namespace Veyra.Labs.Simulated;

// dnf install, remove and upgrade: what a transaction would do, the table, the question, and doing it.
public sealed partial class SimCommands
{
    private enum Act { Install, Remove, Upgrade, Reinstall, Downgrade }

    private sealed record Step(Act Act, string Name, string Evr, string Arch, string Repo, string Section, string Old = "", string Reason = "user");

    private static readonly HashSet<string> Protected = new(StringComparer.Ordinal)
        { "bash", "coreutils-single", "dnf", "glibc", "rpm", "selinux-policy-targeted", "setup", "sudo", "systemd", "systemd-udev", "yum" };

    private static string SizeText(long bytes) => bytes < 1000 * 1024
        ? $"{Math.Max(1, bytes / 1024)} k" : (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " M";

    private static long SizeOf(string name) => SimMachine.Catalog.TryGetValue(name, out var p) ? p.Size : 0;

    private Result Install(DnfOptions o, List<string> specs, string stdin, string? group = null, List<Step>? also = null)
    {
        if (specs.Count == 0) return Fail("usage: dnf install PACKAGE [PACKAGE ...]\ndnf install: error: the following arguments are required: PACKAGE", 2);
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var enabled = sources.Repos.Where(r => r.Enabled).ToList();
        var installed = machine.InstalledPackages();
        var head = new StringBuilder(sources.Said);
        var errors = new StringBuilder(sources.Warnings);
        var wanted = new List<(Offer Offer, string Section)>();
        var missing = new List<string>();
        var groups = new List<string>();
        foreach (var spec in specs)
        {
            if (spec.StartsWith('@'))
            {
                if (Group(spec[1..]) is not { } found) { errors.Append($"Error: Module or Group '{spec[1..]}' is not available.\n"); return new Result(head.ToString(), 1, errors.ToString()); }
                groups.Add(found.Name);
                foreach (var name in found.Mandatory.Concat(found.Default).Where(n => !installed.Any(i => i.Name == n)))
                    if (Newest(sources.Offers.Where(f => f.Name == name)) is { } member) wanted.Add((member, "Installing group/module packages"));
                    else if (!found.Mandatory.Contains(name)) continue;
                    else return new Result(head.ToString(), 1, errors + $"Error: {name} of the group \"{found.Name}\" is not in the enabled repositories.\n");
                continue;
            }
            if (spec.EndsWith(".rpm", StringComparison.Ordinal))
            {
                var content = spec.Contains("://", StringComparison.Ordinal) ? machine.Fetch(spec) : Read(Full(spec), "root").Content;
                if (content is null || SimMachine.ReadRpm(content) is not { } local)
                {
                    errors.Append($"Can not load RPM file: {spec}.\nCould not open: {spec}\n");
                    missing.Add(spec);
                }
                else if (installed.Any(i => i.Name == local.Name && i.Evr == local.Evr)) head.Append($"Package {Nvra(local)} is already installed.\n");
                else wanted.Add((local, "Installing"));
                continue;
            }
            var names = spec.StartsWith('/')
                ? [.. Holding(spec).Select(p => p.Name)]
                : sources.Offers.Where(f => Matches(spec, f.Name, f.Evr, f.Arch)).Select(f => f.Name).Distinct().ToList();
            var have = installed.Where(i => spec.StartsWith('/') ? names.Contains(i.Name) : Matches(spec, i.Name, i.Evr, i.Arch)).ToList();
            foreach (var each in have) head.Append($"Package {each.Nvra} is already installed.\n");
            if (spec.StartsWith('/') && have.Count > 0) continue;
            var fresh = names.Where(n => !installed.Any(i => i.Name == n)).Take(spec.StartsWith('/') ? 1 : int.MaxValue).ToList();
            foreach (var name in fresh)
                if (Newest(sources.Offers.Where(f => f.Name == name)) is { } offer) wanted.Add((offer, "Installing"));
                else missing.Add(spec);
            if (names.Count == 0 && have.Count == 0)
            {
                errors.Append(Excluded(o).Any(p => Glob(p, spec)) ? $"All matches were filtered out by exclude filtering for argument: {spec}\n" : $"No match for argument: {spec}\n");
                missing.Add(spec);
            }
        }
        if (missing.Count > 0 && !o.Flags.Contains("--skip-broken"))
            return new Result(head.ToString(), 1, errors + $"Error: Unable to find a match: {string.Join(' ', missing)}\n");

        // What the wanted packages need and the machine does not have.
        var steps = wanted.DistinctBy(w => w.Offer.Name).Select(w => new Step(Act.Install, w.Offer.Name, w.Offer.Evr, w.Offer.Arch, w.Offer.Repo, w.Section)).ToList();
        var weakToo = machine.DnfMain().GetValueOrDefault("install_weak_deps") is not ("0" or "False" or "false") && o.Set.GetValueOrDefault("install_weak_deps") is not ("0" or "False" or "false");
        for (var i = 0; i < steps.Count; i++)
            foreach (var requirement in SimMachine.Catalog[steps[i].Name].Requires)
            {
                var weak = requirement[0] == '?';
                var name = requirement.TrimStart('?');
                if ((weak && !weakToo) || installed.Any(p => p.Name == name) || steps.Any(s => s.Name == name)) continue;
                if (Newest(sources.Offers.Where(f => f.Name == name)) is { } offer)
                    steps.Add(new(Act.Install, offer.Name, offer.Evr, offer.Arch, offer.Repo, weak ? "Installing weak dependencies" : "Installing dependencies", Reason: "dep"));
                else if (!weak)
                    return new Result(head.ToString(), 1, errors + $"Error: \n Problem: conflicting requests\n  - nothing provides {name} needed by {steps[i].Name}-{SimMachine.WithoutEpoch(steps[i].Evr)}.{steps[i].Arch}\n(try to add '--skip-broken' to skip uninstallable packages)\n");
            }
        if (also is not null) steps.AddRange(also);
        return Transaction(o, steps, stdin, head.ToString(), errors.ToString(), enabled, groups);
    }

    // dnf swap: one package goes and another comes in the same transaction.
    private Result SwapPackages(DnfOptions o, List<string> specs, string stdin)
    {
        if (specs.Count != 2) return Fail($"dnf swap: error: the following arguments are required: {(specs.Count == 0 ? "remove_spec, " : "")}install_spec", 2);
        var going = machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey" && Matches(specs[0], p.Name, p.Evr, p.Arch)).ToList();
        if (going.Count == 0) return new Result("", 1, $"No match for argument: {specs[0]}\nError: No packages marked for removal.\n");
        if (going.FirstOrDefault(p => Protected.Contains(p.Name)) is { } kept)
            return Fail($"Error: \n Problem: The operation would result in removing the following protected packages: {kept.Name}");
        var removals = going.Select(p => new Step(Act.Remove, p.Name, p.Evr, p.Arch, p.Repo, "Removing", Reason: p.Reason)).ToList();
        return Install(o, [specs[1]], stdin, also: removals);
    }

    private static string Nvra(Offer f) => $"{f.Name}-{SimMachine.WithoutEpoch(f.Evr)}.{f.Arch}";

    private static string Nvra(Step s) => $"{s.Name}-{SimMachine.WithoutEpoch(s.Evr)}.{s.Arch}";

    private static string Table(List<Step> steps, List<string> groups, List<string> removedGroups)
    {
        var wide = new[] { 14, 12, 23, 16 };
        foreach (var s in steps)
            wide = [Math.Max(wide[0], s.Name.Length), Math.Max(wide[1], s.Arch.Length), Math.Max(wide[2], s.Evr.Length), Math.Max(wide[3], Source(s).Length)];
        var total = wide.Sum() + 14;
        var text = new StringBuilder();
        text.Append(new string('=', Math.Max(80, total))).Append('\n');
        text.Append($" {"Package".PadRight(wide[0])} {"Architecture".PadRight(wide[1])} {"Version".PadRight(wide[2])} {"Repository".PadRight(wide[3])} {"Size",7}\n");
        text.Append(new string('=', Math.Max(80, total))).Append('\n');
        foreach (var section in steps.GroupBy(s => s.Section).OrderBy(g => Order(g.Key)))
        {
            text.Append(section.Key).Append(":\n");
            foreach (var s in section.OrderBy(s => s.Name, StringComparer.Ordinal))
                text.Append($" {s.Name.PadRight(wide[0])} {s.Arch.PadRight(wide[1])} {s.Evr.PadRight(wide[2])} {Source(s).PadRight(wide[3])} {SizeText(s.Act == Act.Remove ? SizeOf(s.Name) : DownloadOf(s.Name)),7}\n");
        }
        if (groups.Count > 0) text.Append("Installing Groups:\n").Append(string.Concat(groups.Select(g => $" {g}\n")));
        if (removedGroups.Count > 0) text.Append("Removing Groups:\n").Append(string.Concat(removedGroups.Select(g => $" {g}\n")));
        return text.ToString();

        static int Order(string section) => section.StartsWith("Installing dep", StringComparison.Ordinal) ? 2 : section.StartsWith("Installing weak", StringComparison.Ordinal) ? 3
            : section.StartsWith("Removing unused", StringComparison.Ordinal) ? 5 : section.StartsWith("Removing dep", StringComparison.Ordinal) ? 4 : 1;
        static string Source(Step s) => s.Act == Act.Remove ? "@" + s.Repo : s.Repo;
    }

    // How large the package file is, which is what the table and the download lines show.
    private static long DownloadOf(string name) => SimMachine.Catalog[name].Download is var known and > 0 ? known : SizeOf(name) / 3;

    private Result Transaction(DnfOptions o, List<Step> steps, string stdin, string head, string errors, List<SimMachine.Repo> repos,
        List<string>? groups = null, List<string>? removedGroups = null)
    {
        groups ??= [];
        removedGroups ??= [];
        if (steps.Count == 0 && groups.Count == 0 && removedGroups.Count == 0)
            return new Result(o.Quiet ? "" : head + "Dependencies resolved.\nNothing to do.\nComplete!\n", 0, errors);
        var text = new StringBuilder(head).Append("Dependencies resolved.\n").Append(Table(steps, groups, removedGroups));
        text.Append("\nTransaction Summary\n").Append(new string('=', 80)).Append('\n');
        foreach (var (act, label) in new[] { (Act.Install, "Install"), (Act.Upgrade, "Upgrade"), (Act.Remove, "Remove"), (Act.Reinstall, "Reinstall"), (Act.Downgrade, "Downgrade") })
            if (steps.Count(s => s.Act == act) is var n and > 0) text.Append($"{label,-7}  {n} Package{(n > 1 ? "s" : "")}\n");
        text.Append('\n');
        var coming = steps.Where(s => s.Act != Act.Remove).ToList();
        if (coming.Count > 0)
        {
            var download = coming.Sum(s => DownloadOf(s.Name));
            var local = coming.All(s => repos.FirstOrDefault(r => r.Id == s.Repo)?.BaseUrl.StartsWith("file:", StringComparison.Ordinal) != false);
            text.Append($"Total {(local ? "" : "download ")}size: {SizeText(download)}\nInstalled size: {SizeText(coming.Sum(s => SizeOf(s.Name)))}\n");
        }
        else text.Append($"Freed space: {SizeText(steps.Sum(s => SizeOf(s.Name)))}\n");

        // Quiet leaves only the question, and at the end the list of what was done.
        if (o.Quiet) text.Clear();
        Result Aborted() => new("Operation aborted.\n", 1, errors);
        if (o.No) return new Result(text.ToString() + "Operation aborted.\n", 1, errors);
        if (o.Yes) return Before(text.ToString(), Fetch(o, steps, errors, repos, groups, removedGroups, ""));
        return Ask(text.ToString(), "Is this ok [y/N]: ", stdin, answer => answer.ToLowerInvariant() is "y" or "yes"
            ? Fetch(o, steps, errors, repos, groups, removedGroups, stdin.Contains('\n') ? stdin[(stdin.IndexOf('\n') + 1)..] : "") : Aborted());
    }

    // Downloading, and the signature check before anything is changed.
    private Result Fetch(DnfOptions o, List<Step> steps, string errors, List<SimMachine.Repo> repos, List<string> groups, List<string> removedGroups, string stdin)
    {
        var text = new StringBuilder();
        var coming = steps.Where(s => s.Act != Act.Remove).ToList();
        var remote = coming.Where(s => s.Repo != "@commandline").ToList();
        if (remote.Count > 0 && !o.Quiet)
        {
            text.Append("Downloading Packages:\n");
            foreach (var s in remote)
                text.Append($"{SimMachine.RpmFileName(s.Name, s.Evr, s.Arch),-60} 1.2 MB/s | {SizeText(DownloadOf(s.Name)),7}     00:00    \n");
        }
        var checkedOnes = o.NoGpg ? [] : remote.Where(s => repos.FirstOrDefault(r => r.Id == s.Repo) is { } repo && Setting(o, repo, "gpgcheck")).ToList();
        if (checkedOnes.Count > 0 && !machine.InstalledPackages().Any(p => p.Name == "gpg-pubkey" && p.Evr.StartsWith("6fedfc85", StringComparison.Ordinal)))
        {
            var repo = repos.First(r => r.Id == checkedOnes[0].Repo);
            var key = repo.Keys.FirstOrDefault(k => machine.Fetch(k)?.Contains("veyra-key: rocky", StringComparison.Ordinal) == true);
            if (key is null)
            {
                var bad = repo.Keys.FirstOrDefault();
                var why = bad is null
                    ? $"Public key for {SimMachine.RpmFileName(checkedOnes[0].Name, checkedOnes[0].Evr, checkedOnes[0].Arch)} is not installed\n"
                    : machine.Fetch(bad) is null ? $"Curl error (37): Couldn't read a file:// file for {bad} [Couldn't open file {(bad.StartsWith("file://", StringComparison.Ordinal) ? bad[7..] : bad)}]\n"
                    : $"The GPG keys listed for the \"{repo.Name}\" repository are not correct for this package.\n";
                return new Result(text.ToString(), 1, errors + why + "The downloaded packages were saved in cache until the next successful transaction.\n"
                    + "You can remove cached packages by executing 'dnf clean packages'.\nError: GPG check FAILED\n");
            }
            var shown = key.StartsWith("file://", StringComparison.Ordinal) ? key[7..] : key;
            text.Append("Importing GPG key 0x6FEDFC85:\n Userid     : \"Release Engineering (Rocky Linux 10) <releng@rockylinux.org>\"\n"
                + $" Fingerprint: FC22 6859 C086 0BF0 DDB9 5B08 5B10 6C73 6FED FC85\n From       : {shown}\n");
            Result Import()
            {
                ImportRockyKey();
                return Before("Key imported successfully\n", Apply(steps, errors, groups, removedGroups, o));
            }
            if (o.Yes) return Before(text.ToString(), Import());
            if (!Interactive && stdin.Length == 0)
                return new Result(text.ToString(), 1, errors + "Error: Refusing to automatically import keys when running unattended.\nUse \"-y\" to override.\n");
            return Ask(text.ToString(), "Is this ok [y/N]: ", stdin, answer => answer.ToLowerInvariant() is "y" or "yes"
                ? Import() : new Result("", 1, errors + "Didn't install any keys\nError: GPG check FAILED\n"));
        }
        return Before(text.ToString(), Apply(steps, errors, groups, removedGroups, o));
    }

    private void ImportRockyKey()
    {
        var all = machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey").ToList();
        all.Add(new("gpg-pubkey", "6fedfc85-682ae1a9", "(none)", "@System", "user", machine.Now));
        machine.SavePackages(all);
    }

    private Result Apply(List<Step> steps, string errors, List<string> groups, List<string> removedGroups, DnfOptions o)
    {
        if (o.DownloadOnly)
        {
            var folder = o.Destination is null ? SimMachine.DnfCache + "packages" : Full(o.Destination);
            foreach (var s in steps.Where(s => s.Act != Act.Remove))
                machine.Put($"{folder}/{SimMachine.RpmFileName(s.Name, s.Evr, s.Arch)}", SimMachine.RpmFile(s.Name, s.Evr, s.Arch));
            return new Result("The downloaded packages were saved in cache until the next successful transaction.\nComplete!\n", 0, errors);
        }
        var text = new StringBuilder();
        if (steps.Count > 0 && !o.Quiet)
        {
            text.Append("Running transaction check\nTransaction check succeeded.\nRunning transaction test\nTransaction test succeeded.\nRunning transaction\n");
            text.Append($"  {"Preparing",-17}: {"",-50} 1/1 \n");
            var n = 0;
            foreach (var s in steps)
                text.Append($"  {s.Act switch { Act.Install => "Installing", Act.Remove => "Erasing", Act.Upgrade => "Upgrading", Act.Reinstall => "Reinstalling", _ => "Downgrading" },-17}: {Nvra(s),-50} {++n}/{steps.Count} \n");
        }
        text.Append(Perform(steps));
        Record(string.Join(' ', _dnfLine), steps);
        var marked = MarkedGroups();
        marked.UnionWith(groups);
        marked.ExceptWith(removedGroups);
        machine.Put(SimMachine.DnfGroups, string.Concat(marked.Select(g => g + "\n")));
        text.Append('\n');
        foreach (var (act, label) in new[] { (Act.Upgrade, "Upgraded"), (Act.Install, "Installed"), (Act.Remove, "Removed"), (Act.Reinstall, "Reinstalled"), (Act.Downgrade, "Downgraded") })
            if (steps.Any(s => s.Act == act))
                text.Append($"{label}:\n").Append(string.Concat(steps.Where(s => s.Act == act).OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => $"  {s.Name}-{s.Evr}.{s.Arch}\n"))).Append('\n');
        if (!o.Quiet) text.Append("Complete!\n");
        return new Result(text.ToString(), 0, errors);
    }

    // Does the work, and returns what rpm warns of on the way.
    private string Perform(List<Step> steps)
    {
        var warnings = "";
        var installed = machine.InstalledPackages();
        foreach (var s in steps)
        {
            var package = SimMachine.Catalog.GetValueOrDefault(s.Name);
            // A new kernel goes in beside the old one, which stays to fall back on.
            var reason = installed.FirstOrDefault(p => p.Name == s.Name)?.Reason ?? s.Reason;
            if (s.Act == Act.Remove)
            {
                installed.RemoveAll(p => p.Name == s.Name && p.Evr == s.Evr);
                if (package is not null && !installed.Any(p => p.Name == s.Name)) warnings += machine.RemoveFiles(package);
                continue;
            }
            if (s.Name != "kernel" || s.Act != Act.Upgrade) installed.RemoveAll(p => p.Name == s.Name);
            installed.Add(new(s.Name, s.Evr, s.Arch, s.Repo, reason, machine.Now));
            if (package is not null && s.Act == Act.Reinstall) machine.RestoreFiles(package);
            if (package is not null) machine.UnpackFiles(package);
        }
        machine.SavePackages(installed);
        return warnings;
    }

    // ---- remove, upgrade, reinstall --------------------------------------------------------

    private Result Remove(DnfOptions o, List<string> specs, string stdin, bool auto = false)
    {
        if (!auto && specs.Count == 0) return Fail("usage: dnf remove PACKAGE [PACKAGE ...]\ndnf remove: error: the following arguments are required: PACKAGE", 2);
        var installed = machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey").ToList();
        var head = new StringBuilder();
        var errors = new StringBuilder();
        var asked = new List<Installed>();
        var groups = new List<string>();
        foreach (var spec in specs)
        {
            if (spec.StartsWith('@'))
            {
                if (Group(spec[1..]) is { } group)
                {
                    groups.Add(group.Name);
                    asked.AddRange(installed.Where(p => p.Reason != "base" && group.Mandatory.Concat(group.Default).Contains(p.Name)));
                }
                else errors.Append($"No match for group \"{spec[1..]}\"\n");
                continue;
            }
            var names = spec.StartsWith('/') ? Holding(spec).Select(p => p.Name).ToHashSet() : null;
            var found = installed.Where(p => names?.Contains(p.Name) ?? Matches(spec, p.Name, p.Evr, p.Arch)).ToList();
            if (found.Count == 0) errors.Append($"No match for argument: {spec}\n");
            asked.AddRange(found);
        }
        if (errors.Length > 0 && asked.Count == 0 && groups.Count == 0)
            return new Result(o.Quiet ? "" : "Dependencies resolved.\nNothing to do.\nComplete!\n", 0, o.Quiet ? "" : errors + "No packages marked for removal.\n");

        var gone = asked.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var dependents = new List<string>();
        static IEnumerable<string> Needs(string name, bool weak) => SimMachine.Catalog.TryGetValue(name, out var p)
            ? p.Requires.Where(r => weak || r[0] != '?').Select(r => r.TrimStart('?')) : [];
        for (var more = true; more;)
        {
            more = false;
            foreach (var p in installed.Where(p => !gone.Contains(p.Name) && Needs(p.Name, false).Any(gone.Contains)).ToList())
            {
                gone.Add(p.Name);
                dependents.Add(p.Name);
                more = true;
            }
        }
        var unused = new List<string>();
        if (auto || machine.DnfMain().GetValueOrDefault("clean_requirements_on_remove") is not ("0" or "False" or "false"))
        {
            // A dependency goes when nothing that stays asks for it any more.
            var candidates = installed.Where(p => p.Reason == "dep" && !gone.Contains(p.Name)
                && (auto || gone.Any(g => Needs(g, true).Contains(p.Name)) || gone.Count > 0)).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            var needed = new HashSet<string>(StringComparer.Ordinal);
            var walk = new Stack<string>(installed.Where(p => !gone.Contains(p.Name) && !candidates.Contains(p.Name)).Select(p => p.Name));
            while (walk.TryPop(out var name))
                foreach (var dependency in Needs(name, true))
                    if (candidates.Contains(dependency) && needed.Add(dependency)) walk.Push(dependency);
            unused = [.. candidates.Where(n => !needed.Contains(n))];
            gone.UnionWith(unused);
        }
        var blocked = gone.Where(n => Protected.Contains(n)).Order(StringComparer.Ordinal).ToList();
        if (blocked.Count > 0)
            return Fail($"Error: \n Problem: The operation would result in removing the following protected packages: {string.Join(", ", blocked)}\n(try to add '--skip-broken' to skip uninstallable packages)");
        var steps = installed.Where(p => gone.Contains(p.Name)).Select(p => new Step(Act.Remove, p.Name, p.Evr, p.Arch, p.Repo,
            dependents.Contains(p.Name) ? "Removing dependent packages" : unused.Contains(p.Name) ? "Removing unused dependencies" : "Removing", Reason: p.Reason)).ToList();
        return Transaction(o, steps, stdin, head.ToString(), errors.ToString(), [], removedGroups: groups);
    }

    private Result Upgrade(DnfOptions o, List<string> specs, string stdin)
    {
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var installed = machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey").ToList();
        var errors = new StringBuilder(sources.Warnings);
        var chosen = installed;
        if (specs.Count > 0)
        {
            chosen = [];
            foreach (var spec in specs)
            {
                var found = installed.Where(p => Matches(spec, p.Name, p.Evr, p.Arch)).ToList();
                if (found.Count == 0)
                    errors.Append(sources.Offers.Any(f => Glob(spec, f.Name)) ? $"Package {spec} available, but not installed.\nNo match for argument: {spec}\n" : $"No match for argument: {spec}\n");
                chosen.AddRange(found);
            }
            if (chosen.Count == 0) return new Result(sources.Said, 1, errors + "Error: No packages marked for upgrade.\n");
        }
        var steps = Updates(installed, sources).Where(u => chosen.Any(c => c.Name == u.Offer.Name))
            .Select(u => new Step(Act.Upgrade, u.Offer.Name, u.Offer.Evr, u.Offer.Arch, u.Offer.Repo, u.Offer.Name == "kernel" ? "Installing" : "Upgrading", u.Old)).ToList();
        return Transaction(o, steps, stdin, sources.Said, errors.ToString(), [.. sources.Repos.Where(r => r.Enabled)]);
    }

    private static List<(Offer Offer, string Old)> Updates(List<Installed> installed, Sources sources) =>
        [.. installed.GroupBy(p => p.Name).Select(g => g.Aggregate((a, b) => SimMachine.CompareVersions(a.Evr, b.Evr) >= 0 ? a : b))
            .Select(p => (Offer: Newest(sources.Offers.Where(f => f.Name == p.Name && SimMachine.CompareVersions(f.Evr, p.Evr) > 0)), p.Evr))
            .Where(u => u.Offer is not null).Select(u => (u.Offer!, u.Evr)).OrderBy(u => u.Item1.Name, StringComparer.Ordinal)];

    private Result Again(DnfOptions o, string verb, List<string> specs, string stdin)
    {
        if (specs.Count == 0) return Fail($"usage: dnf {verb} PACKAGE [PACKAGE ...]\ndnf {verb}: error: the following arguments are required: PACKAGE", 2);
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var installed = machine.InstalledPackages();
        var steps = new List<Step>();
        var errors = new StringBuilder(sources.Warnings);
        foreach (var spec in specs)
        {
            var found = installed.Where(p => Matches(spec, p.Name, p.Evr, p.Arch)).ToList();
            if (found.Count == 0) return new Result(sources.Said, 1, errors + $"No match for argument: {spec}\nError: No packages marked for {verb}.\n");
            foreach (var p in found)
                if (verb == "reinstall")
                {
                    if (sources.Offers.FirstOrDefault(f => f.Name == p.Name && f.Evr == p.Evr) is { } same)
                        steps.Add(new(Act.Reinstall, p.Name, p.Evr, p.Arch, same.Repo, "Reinstalling"));
                    else return new Result(sources.Said, 1, errors + $"Installed package {p.Nvra} (from {p.Repo}) not available.\nError: No packages marked for reinstall.\n");
                }
                else if (Newest(sources.Offers.Where(f => f.Name == p.Name && SimMachine.CompareVersions(f.Evr, p.Evr) < 0)) is { } older)
                    steps.Add(new(Act.Downgrade, p.Name, older.Evr, p.Arch, older.Repo, "Downgrading", p.Evr));
                else errors.Append($"Package {p.Name} of lowest version already installed, cannot downgrade it.\n");
        }
        return Transaction(o, steps, stdin, sources.Said, errors.ToString(), [.. sources.Repos.Where(r => r.Enabled)]);
    }
}
