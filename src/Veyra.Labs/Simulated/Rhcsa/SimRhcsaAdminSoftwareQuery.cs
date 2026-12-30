using System.Globalization;
using System.Text;
using Installed = Veyra.Labs.Simulated.SimMachine.Installed;
using Offer = Veyra.Labs.Simulated.SimMachine.Offer;
using Package = Veyra.Labs.Simulated.SimMachine.Package;

namespace Veyra.Labs.Simulated;

// The dnf commands that only look: list, info, search, provides, repolist, check-update, repoquery.
public sealed partial class SimCommands
{
    private Result ListPackages(DnfOptions o, List<string> specs)
    {
        specs = [.. specs];
        var only = o.Flags.Contains("--installed") || specs.Remove("installed") ? "installed" : o.Flags.Contains("--available") || specs.Remove("available") ? "available"
            : o.Flags.Contains("--upgrades") || o.Flags.Contains("--updates") || specs.Remove("upgrades") || specs.Remove("updates") ? "upgrades" : "";
        specs.Remove("all");
        var installed = machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey").ToList();
        var sources = only == "installed" ? new Sources([], [], "", "", null) : LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        bool Wanted(string name, string evr, string arch) => specs.Count == 0 || specs.Any(s => Matches(s, name, evr, arch));
        static string Row(string name, string evr, string repo) => $"{name,-37} {evr,-28} {repo}\n";
        var text = new StringBuilder(sources.Said);
        var any = false;
        void Section(string title, IEnumerable<string> rows)
        {
            var list = rows.ToList();
            if (list.Count == 0) return;
            any = true;
            text.Append(title).Append('\n').Append(string.Concat(list));
        }
        if (only == "upgrades") Section("Available Upgrades", Updates(installed, sources).Where(u => Wanted(u.Offer.Name, u.Offer.Evr, u.Offer.Arch))
            .Select(u => Row($"{u.Offer.Name}.{u.Offer.Arch}", u.Offer.Evr, u.Offer.Repo)));
        else
        {
            if (only != "available") Section("Installed Packages", installed.Where(p => Wanted(p.Name, p.Evr, p.Arch))
                .Select(p => Row($"{p.Name}.{p.Arch}", p.Evr, "@" + p.Repo)));
            // The newest of each package, when it is newer than the installed one; --showduplicates lists every version there is.
            bool Newer(Offer f) => sources.Offers.All(other => other.Name != f.Name || other.Arch != f.Arch || SimMachine.CompareVersions(other.Evr, f.Evr) <= 0)
                && installed.All(p => p.Name != f.Name || SimMachine.CompareVersions(p.Evr, f.Evr) < 0);
            if (only != "installed") Section("Available Packages", sources.Offers.Where(f => Wanted(f.Name, f.Evr, f.Arch) && (o.Flags.Contains("--showduplicates") || Newer(f)))
                .OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => Row($"{f.Name}.{f.Arch}", f.Evr, f.Repo)));
        }
        return any ? new Result(text.ToString(), 0, sources.Warnings) : new Result(text.ToString(), only == "upgrades" && specs.Count == 0 ? 0 : 1,
            sources.Warnings + (only == "upgrades" && specs.Count == 0 ? "" : "Error: No matching Packages to list\n"));
    }

    private Result Info(DnfOptions o, List<string> specs)
    {
        if (specs.Count == 0) return Fail("dnf: the simulated server needs a package name: dnf info PACKAGE");
        var installed = machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey").ToList();
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var text = new StringBuilder(sources.Said);
        var have = installed.Where(p => specs.Any(s => Matches(s, p.Name, p.Evr, p.Arch))).ToList();
        var there = sources.Offers.Where(f => specs.Any(s => Matches(s, f.Name, f.Evr, f.Arch)) && !have.Any(p => p.Name == f.Name && p.Evr == f.Evr)).ToList();
        void One(string name, string evr, string arch, string? from)
        {
            var p = SimMachine.Catalog[name];
            var bare = SimMachine.WithoutEpoch(evr);
            var dash = bare.IndexOf('-');
            if (evr.IndexOf(':') is var colon and > 0) text.Append($"Name         : {name}\nEpoch        : {evr[..colon]}\n");
            else text.Append($"Name         : {name}\n");
            text.Append($"Version      : {bare[..dash]}\nRelease      : {bare[(dash + 1)..]}\nArchitecture : {arch}\nSize         : {SizeText(from is null && p.Download > 0 ? p.Download : p.Size)}\n"
                + $"Source       : {name}-{bare}.src.rpm\n"
                + (from is null ? $"Repository   : {sources.Offers.FirstOrDefault(f => f.Name == name)?.Repo}\n" : $"Repository   : @System\nFrom repo    : {from}\n")
                + $"Summary      : {p.Summary}\nURL          : {p.Url}\nLicense      : {p.License}\nDescription  : {p.Summary}.\n\n");
        }
        if (have.Count > 0) { text.Append("Installed Packages\n"); foreach (var p in have) One(p.Name, p.Evr, p.Arch, p.Repo); }
        if (there.Count > 0) { text.Append("Available Packages\n"); foreach (var f in there) One(f.Name, f.Evr, f.Arch, null); }
        return have.Count + there.Count > 0 ? new Result(text.ToString(), 0, sources.Warnings) : new Result(text.ToString(), 1, sources.Warnings + "Error: No matching Packages to list\n");
    }

    private Result Search(DnfOptions o, List<string> words)
    {
        var all = o.Flags.Contains("--all") || words.Remove("all");
        if (words.Count == 0) return Fail("usage: dnf search KEYWORD\ndnf search: error: the following arguments are required: KEYWORD", 2);
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var names = sources.Offers.Select(f => (f.Name, f.Arch)).Concat(machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey").Select(p => (p.Name, p.Arch))).Distinct();
        bool Has(string text) => words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        var found = names.Select(n => (n.Name, n.Arch, P: SimMachine.Catalog[n.Name]))
            .Select(n => (n.Name, n.Arch, n.P, Rank: words.Any(w => n.Name.Equals(w, StringComparison.OrdinalIgnoreCase)) ? 0
                : Has(n.Name) && Has(n.P.Summary) ? 1 : Has(n.Name) ? 2 : Has(n.P.Summary) ? 3 : all && Has(n.Name + " " + n.P.Summary + " " + n.P.Url) ? 4 : 9))
            .Where(n => n.Rank < 9).OrderBy(n => n.Rank).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
        if (found.Count == 0) return new Result(sources.Said + "No matches found.\n", 0, sources.Warnings);
        var text = new StringBuilder(sources.Said);
        var key = string.Join(", ", words);
        foreach (var group in found.GroupBy(f => f.Rank))
        {
            var title = group.Key switch { 0 => "Name Exactly Matched", 1 => "Name & Summary Matched", 2 => "Name Matched", 3 => "Summary Matched", _ => "Description Matched" };
            text.Append($"{new string('=', 16)} {title}: {key} {new string('=', 16)}\n");
            foreach (var f in group) text.Append($"{f.Name}.{f.Arch} : {f.P.Summary}\n");
        }
        return new Result(text.ToString(), 0, sources.Warnings);
    }

    private Result Provides(DnfOptions o, List<string> specs)
    {
        if (specs.Count == 0) return Fail("usage: dnf provides SOMETHING\ndnf provides: error: the following arguments are required: PROVIDE", 2);
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var installed = machine.InstalledPackages();
        var text = new StringBuilder(sources.Said);
        var count = 0;
        foreach (var spec in specs)
        {
            var isPath = spec.StartsWith('/') || spec.StartsWith("*/", StringComparison.Ordinal);
            var matches = isPath ? [.. Holding(spec)] : SimMachine.Catalog.Values.Where(p => Glob(spec, p.Name)).ToList();
            // A bare command name is looked for where programs live.
            if (!isPath && matches.Count == 0) matches = [.. Holding("/usr/bin/" + spec)];
            foreach (var p in matches.OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                var file = isPath ? p.Files.Concat(SimMachine.ConfigFilesOf(p.Name)).FirstOrDefault(f => Glob(spec, f) || Glob(spec, f.Replace("/usr/sbin/", "/usr/bin/", StringComparison.Ordinal))
                    || f == "/usr" + spec) : p.Name == spec ? null : p.Files.FirstOrDefault(f => f.EndsWith("/bin/" + spec, StringComparison.Ordinal) || f.EndsWith("/sbin/" + spec, StringComparison.Ordinal));
                void Block(string evr, string repo)
                {
                    count++;
                    text.Append($"{p.Name}-{evr}.{p.Arch} : {p.Summary}\nRepo        : {repo}\nMatched from:\n")
                        .Append(file is null ? $"Provide    : {p.Name} = {evr}\n\n" : $"Filename    : {file}\n\n");
                }
                if (installed.FirstOrDefault(i => i.Name == p.Name) is { } have) Block(have.Evr, "@System");
                if (sources.Offers.FirstOrDefault(f => f.Name == p.Name) is { } offer) Block(offer.Evr, offer.Repo);
            }
        }
        return count > 0 ? new Result(text.ToString(), 0, sources.Warnings) : new Result(text.ToString(), 1,
            sources.Warnings + "Error: No matches found. If searching for a file, try specifying the full path or using a wildcard prefix (\"*/\") at the beginning.\n");
    }

    private Result RepoList(DnfOptions o, List<string> ids)
    {
        ids = [.. ids];
        var all = o.Flags.Contains("--all") || ids.Remove("all");
        var disabled = o.Flags.Contains("--disabled") || ids.Remove("disabled");
        ids.Remove("enabled");
        var (repos, warnings) = Chosen(o);
        var shown = repos.Where(r => ids.Count > 0 ? ids.Any(i => Glob(i, r.Id)) : all || (disabled ? !r.Enabled : r.Enabled)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        if (shown.Count == 0) return new Result(repos.Any(r => r.Enabled) || all ? "" : "No repositories available\n", 0, warnings);
        var text = new StringBuilder();
        if (o.Verbose)
        {
            var total = 0;
            foreach (var repo in shown)
            {
                var (offers, error) = repo.Enabled ? machine.Metadata(repo) : ([], null);
                if (error is not null && !Setting(o, repo, "skip_if_unavailable")) return Fail(warnings + error.TrimEnd('\n'));
                total += offers.Count;
                text.Append($"Repo-id            : {repo.Id}\nRepo-name          : {Variables10(repo.Name)}\n"
                    + (o.Words[0] == "repoinfo" ? $"Repo-status        : {(repo.Enabled ? "enabled" : "disabled")}\n" : "")
                    + (repo.Enabled ? $"Repo-pkgs          : {offers.Count}\n" : "")
                    + (repo.Mirrors.Length > 0 ? $"Repo-mirrors       : {repo.Mirrors}\n" : $"Repo-baseurl       : {repo.BaseUrl}\n")
                    + $"Repo-filename      : {repo.File}\n\n");
            }
            return new Result(text.ToString() + $"Total packages: {total}\n", 0, warnings);
        }
        var wide = Math.Max(30, shown.Max(r => r.Id.Length) + 2);
        var names = Math.Max(30, shown.Max(r => r.Name.Length));
        var status = all || disabled || ids.Count > 0;
        text.Append($"{"repo id".PadRight(wide)}  {(status ? "repo name".PadRight(names) + " status" : "repo name")}\n");
        foreach (var repo in shown)
            text.Append($"{repo.Id.PadRight(wide)}  {(status ? Variables10(repo.Name).PadRight(names) + (repo.Enabled ? " enabled" : " disabled") : Variables10(repo.Name))}\n");
        return new Result(text.ToString(), 0, warnings);

        static string Variables10(string name) => name.Replace("$releasever", "10", StringComparison.Ordinal);
    }

    private Result CheckUpdate(DnfOptions o, List<string> specs)
    {
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var updates = Updates(machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey").ToList(), sources)
            .Where(u => specs.Count == 0 || specs.Any(s => Glob(s, u.Offer.Name))).ToList();
        if (updates.Count == 0) return new Result(sources.Said, 0, sources.Warnings);
        return new Result(sources.Said + "\n" + string.Concat(updates.Select(u => $"{u.Offer.Name + "." + u.Offer.Arch,-41} {u.Offer.Evr,-28} {u.Offer.Repo}\n")), 100, sources.Warnings);
    }

    private Result Download(DnfOptions o, List<string> specs, string user)
    {
        if (specs.Count == 0) return Fail("usage: dnf download PACKAGE\ndnf download: error: the following arguments are required: PACKAGE", 2);
        if (!machine.IsInstalled("dnf-plugins-core")) return NoPlugin("download");
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var folder = o.Destination is null ? Cwd : Full(o.Destination);
        var text = new StringBuilder(sources.Said);
        var errors = new StringBuilder(sources.Warnings);
        var code = 0;
        var chosen = new List<Offer>();
        foreach (var spec in specs)
            if (Newest(sources.Offers.Where(f => Matches(spec, f.Name, f.Evr, f.Arch))) is { } offer) chosen.Add(offer);
            else { errors.Append($"No package {spec} available.\n"); code = 1; }
        if (o.Words.Count > 0 && (o.Flags.Contains("--requires") || _dnfLine.Contains("--resolve")))
            foreach (var requirement in chosen.SelectMany(c => SimMachine.Catalog[c.Name].Requires).ToList())
                if (Newest(sources.Offers.Where(f => f.Name == requirement.TrimStart('?'))) is { } needed) chosen.Add(needed);
        foreach (var offer in chosen.DistinctBy(c => c.Name))
        {
            var name = SimMachine.RpmFileName(offer.Name, offer.Evr, offer.Arch);
            if (Write($"{folder.TrimEnd('/')}/{name}", SimMachine.RpmFile(offer.Name, offer.Evr, offer.Arch), user) is { } why) { errors.Append($"{name}: {why}\n"); code = 1; }
            else text.Append($"{name,-60} 1.2 MB/s | {SizeText(SimMachine.Catalog[offer.Name].Download),7}     00:00    \n");
        }
        return new Result(text.ToString(), code, errors.ToString());
    }

    private static Result NoPlugin(string verb) =>
        Fail($"No such command: {verb}. Please use /usr/bin/dnf --help\nIt could be a DNF plugin command, try: \"dnf install 'dnf-command({verb})'\"");

    private Result RepoQuery(DnfOptions o, List<string> specs)
    {
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var installed = o.Flags.Contains("--installed") ? machine.InstalledPackages().Where(p => p.Name != "gpg-pubkey").Select(p => new Offer(p.Name, p.Evr, p.Arch, "@System")) : sources.Offers;
        var found = installed.Where(f => specs.Count == 0 || specs.Any(s => Matches(s, f.Name, f.Evr, f.Arch))).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
        var lines = o.Flags.Contains("-l") || o.Flags.Contains("--list") ? found.SelectMany(f => SimMachine.Catalog[f.Name].Files)
            : o.Flags.Contains("--requires") ? found.SelectMany(f => SimMachine.Catalog[f.Name].Requires.Select(r => r.TrimStart('?'))).Distinct()
            : o.Flags.Contains("--whatrequires") ? sources.Offers.Where(f => SimMachine.Catalog[f.Name].Requires.Any(r => specs.Contains(r.TrimStart('?')))).Select(Full_)
            : found.Select(Full_);
        return new Result(string.Concat(lines.Select(l => l + "\n")), 0, sources.Warnings);

        static string Full_(Offer f) => $"{f.Name}-{(f.Evr.Contains(':') ? "" : "0:")}{f.Evr}.{f.Arch}";
    }
}
