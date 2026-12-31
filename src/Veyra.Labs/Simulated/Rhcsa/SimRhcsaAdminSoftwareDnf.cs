using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Offer = Veyra.Labs.Simulated.SimMachine.Offer;
using Repo = Veyra.Labs.Simulated.SimMachine.Repo;

namespace Veyra.Labs.Simulated;

// dnf: its options, the repositories it reads and the questions it asks.
public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaSoftwareNames => ["createrepo_c", "dnf", "flatpak", "rpm", "tree", "yum"];

    // Programs that are not there until their package is installed.
    private static readonly Dictionary<string, string> PackageOf = new(StringComparer.Ordinal)
    {
        ["createrepo"] = "createrepo_c", ["createrepo_c"] = "createrepo_c", ["flatpak"] = "flatpak", ["info"] = "info",
        ["sealert"] = "setroubleshoot-server", ["tree"] = "tree", ["nc"] = "nmap-ncat", ["ncat"] = "nmap-ncat",
        ["iptables"] = "iptables-nft",
    };

    private bool LacksPackage(string command) => PackageOf.TryGetValue(command, out var package) && !machine.IsInstalled(package);

    // With an answer piped in it is taken from there, at a terminal the question waits, and otherwise the default counts.
    private Result Ask(string before, string question, string stdin, Func<string, Result> then)
    {
        if (stdin.Length > 0)
        {
            var at = stdin.IndexOf('\n');
            return Before(before + question + "\n", then((at < 0 ? stdin : stdin[..at]).Trim()));
        }
        if (Interactive && Nesting == 0 && _toTerminal)
        {
            // Answered at the terminal, the command may ask again, so it is still "at the terminal" then.
            Pending = new(question, false, line =>
            {
                _toTerminal = Interactive;
                var result = then(line.Trim());
                _toTerminal = false;
                return result;
            });
            return new Result(before);
        }
        return Before(before + question + "\n", then(""));
    }

    private static Result Before(string text, Result result) => result with { Output = text + result.Output };

    private Result? RhcsaSoftware(string command, List<string> args, string stdin, string user) => command switch
    {
        "dnf" or "yum" or "dnf-3" => Dnf(args, stdin, user),
        "rpm" => Rpm(args, user),
        "flatpak" => Flatpak(args, stdin, user),
        "createrepo_c" or "createrepo" => CreateRepo(args, user),
        "tree" => Tree(args, user),
        _ => null,
    };

    private sealed class DnfOptions
    {
        public bool Yes, No, Quiet, NoGpg, CacheOnly, DownloadOnly, Verbose;
        public string? Destination;
        public readonly List<string> Words = [], Only = [], Enable = [], Disable = [], Exclude = [], Unexclude = [];
        public readonly List<(string Id, string Url)> FromPath = [];
        public readonly Dictionary<string, string> Set = new(StringComparer.Ordinal);
        public readonly HashSet<string> Flags = new(StringComparer.Ordinal);
    }

    private static readonly string[] VerbFlags =
    [
        "--installed", "--available", "--upgrades", "--updates", "--all", "--enabled", "--disabled", "--hidden", "--set-enabled", "--set-disabled",
        "--enable", "--disable", "--add-repo", "--save", "--dump", "--skip-broken", "--whatrequires", "--requires", "-l", "--list", "--resolve", "--showduplicates",
    ];

    private static string? DnfRead(List<string> args, DnfOptions o)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            var at = a.IndexOf('=');
            var (name, value) = a.StartsWith("--", StringComparison.Ordinal) && at > 0 ? (a[..at], a[(at + 1)..]) : (a, null);
            string? Next() => value ?? (i + 1 < args.Count ? args[++i] : null);
            switch (name)
            {
                case "-y" or "--assumeyes": o.Yes = true; break;
                case "--assumeno": o.No = true; break;
                case "--version": break;
                case "-q" or "--quiet": o.Quiet = true; break;
                case "-v" or "--verbose": o.Verbose = true; break;
                case "-qy" or "-yq": o.Yes = o.Quiet = true; break;
                case "--nogpgcheck": o.NoGpg = true; break;
                case "-C" or "--cacheonly": o.CacheOnly = true; break;
                case "--downloadonly": o.DownloadOnly = true; break;
                case "--refresh" or "--best" or "--nobest" or "--allowerasing": break;
                case "--destdir" or "--downloaddir":
                    if (Next() is not { } folder) return $"argument {name}: expected one argument";
                    o.Destination = folder;
                    break;
                case "--repo" or "--repoid" or "--enablerepo" or "--disablerepo" or "-x" or "--exclude":
                    if (Next() is not { } list) return $"argument {name}: expected one argument";
                    (name switch { "--enablerepo" => o.Enable, "--disablerepo" => o.Disable, "-x" or "--exclude" => o.Exclude, _ => o.Only })
                        .AddRange(list.Split(',', StringSplitOptions.RemoveEmptyEntries));
                    break;
                case "--disableexcludes" or "--disableexcludepkgs":
                    if (Next() is not { } freed) return $"argument {name}: expected one argument";
                    o.Unexclude.Add(freed);
                    break;
                case "--repofrompath":
                    if (Next()?.Split(',', 2) is not [var id, var url]) return "argument --repofrompath: expected repo,path";
                    o.FromPath.Add((id, url));
                    break;
                case "--setopt":
                    if (Next()?.Split('=', 2) is not [var key, var set]) return "argument --setopt: expected option=value";
                    o.Set[key] = set;
                    break;
                default:
                    if (VerbFlags.Contains(name)) { o.Flags.Add(name); if (value is not null) o.Words.Add(value); }
                    else if (a.StartsWith('-') && a.Length > 1) return $"unrecognized arguments: {a} (the simulated server may not have this option)";
                    else o.Words.Add(a);
                    break;
            }
        }
        return null;
    }

    private Result Dnf(List<string> args, string stdin, string user)
    {
        const string Usage = "usage: dnf [options] COMMAND\n\nCommands the simulated server has: install, remove, update, reinstall, downgrade, list, info, search, provides, repolist, repoinfo, makecache, clean, check-update, history, mark, group, autoremove, config-manager, download, repoquery\nOptions: -y, -q, --repo, --enablerepo, --disablerepo, --repofrompath, --setopt, --nogpgcheck, -x\n";
        if (args.Contains("--help") || args.Contains("-h")) return new Result(Usage);
        var o = new DnfOptions();
        if (DnfRead(args, o) is { } bad) return Fail($"usage: dnf [options] COMMAND\ndnf: error: {bad}", 2);
        if (o.Words.Count == 0)
            return args.Contains("--version") ? new Result("4.20.0\n") : Fail(Usage.TrimEnd('\n'));
        _dnfLine = args;
        var verb = o.Words[0];
        var rest = o.Words.Skip(1).ToList();
        var root = user == "root";
        Result NeedRoot() => Fail("Error: This command has to be run with superuser privileges (under the root user on most systems).");
        switch (verb)
        {
            case "install" or "in" or "localinstall": return root ? Install(o, rest, stdin) : NeedRoot();
            case "remove" or "erase" or "rm": return root ? Remove(o, rest, stdin) : NeedRoot();
            case "update" or "upgrade" or "up": return root ? Upgrade(o, rest, stdin) : NeedRoot();
            case "reinstall" or "downgrade": return root ? Again(o, verb, rest, stdin) : NeedRoot();
            case "swap": return root ? SwapPackages(o, rest, stdin) : NeedRoot();
            case "autoremove": return root ? Remove(o, rest, stdin, auto: true) : NeedRoot();
            case "groupinstall": return root ? GroupInstall(o, rest, stdin) : NeedRoot();
            case "groupremove": return root ? GroupRemove(o, rest, stdin) : NeedRoot();
            case "grouplist": return GroupList(o);
            case "groupinfo": return GroupInfo(rest);
            case "group" or "groups" or "grp":
                return rest.FirstOrDefault() switch
                {
                    null or "list" => GroupList(o),
                    "info" => GroupInfo(rest[1..]),
                    "install" => root ? GroupInstall(o, rest[1..], stdin) : NeedRoot(),
                    "remove" or "erase" => root ? GroupRemove(o, rest[1..], stdin) : NeedRoot(),
                    var other => Fail($"dnf: the simulated server does not have group {other}"),
                };
            case "history": return History(o, rest, stdin, user);
            case "mark": return root ? Mark(rest) : NeedRoot();
            case "list": return ListPackages(o, rest);
            case "info": return Info(o, rest);
            case "search": return Search(o, rest);
            case "provides" or "whatprovides": return Provides(o, rest);
            case "repolist": return RepoList(o, rest);
            case "repoinfo": o.Verbose = true; return RepoList(o, rest);
            case "makecache": return MakeCache(o, user);
            case "clean": return root ? Clean() : NeedRoot();
            case "check-update" or "check-upgrade": return CheckUpdate(o, rest);
            case "download": return Download(o, rest, user);
            case "repoquery": return RepoQuery(o, rest);
            case "config-manager": return ConfigManager(o, rest, user);
            case "module": return new Result("", 0, "WARNING: modularity is deprecated, and functionality will be removed in a future release of DNF5.\n");
            case "needs-restarting" or "updateinfo" or "distro-sync" or "deplist" or "shell" or "offline-upgrade" or "system-upgrade":
                return Fail($"dnf: the simulated server does not have dnf {verb}");
            default:
                return Fail($"No such command: {verb}. Please use /usr/bin/dnf --help\nIt could be a DNF plugin command, try: \"dnf install 'dnf-command({verb})'\"");
        }
    }

    /// <summary>Asked for every package, so it is matched directly: a pattern with a time limit could fail on a busy computer.</summary>
    private static bool Glob(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, from = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*') { star = p++; from = t; }
            else if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t])) { p++; t++; }
            else if (star >= 0) { p = star + 1; t = ++from; } // the star takes one letter more
            else return false;
        }
        return pattern.AsSpan(p).TrimEnd('*').IsEmpty;
    }

    // ---- reading the repositories ---------------------------------------------------------

    private sealed record Sources(List<Repo> Repos, List<Offer> Offers, string Said, string Warnings, Result? Failed)
    {
        public Repo? Repo(string id) => Repos.FirstOrDefault(r => r.Id == id);
    }

    /// <summary>The repositories this command uses, with the options given on the command line.</summary>
    private (List<Repo> Repos, string Warnings) Chosen(DnfOptions o)
    {
        var (all, warnings) = machine.Repositories();
        var said = new StringBuilder(warnings);
        foreach (var (id, url) in o.FromPath)
        {
            all.Add(new(id, "", new Dictionary<string, string> { ["baseurl"] = url }));
            said.Append($"Added {id} repo from {url}\n");
        }
        var chosen = new List<Repo>();
        foreach (var repo in all)
        {
            var options = new Dictionary<string, string>(repo.Options, StringComparer.Ordinal);
            var enabled = repo.Enabled;
            if (o.Disable.Any(p => Glob(p, repo.Id))) enabled = false;
            if (o.Enable.Any(p => Glob(p, repo.Id))) enabled = true;
            if (o.Only.Count > 0) enabled = o.Only.Any(p => Glob(p, repo.Id));
            foreach (var (key, value) in o.Set)
                if (key.LastIndexOf('.') is var dot and > 0) { if (Glob(key[..dot], repo.Id)) options[key[(dot + 1)..]] = value; }
                else options[key] = value;
            options["enabled"] = enabled ? "1" : "0";
            chosen.Add(repo with { Options = options });
        }
        return (chosen, said.ToString());
    }

    private bool Setting(DnfOptions o, Repo repo, string key) =>
        repo.Flag(key) ?? (o.Set.GetValueOrDefault(key) ?? machine.DnfMain().GetValueOrDefault(key))?.ToLowerInvariant() is "1" or "true" or "yes";

    private static string CacheName(Repo repo) => $"{SimMachine.DnfCache}{repo.Id}-{SimMachine.Sha256(repo.BaseUrl + repo.Mirrors)[..16]}.solv";

    /// <summary>The packages dnf must not see: those named on the line, and those in dnf's own settings.</summary>
    private IEnumerable<string> Excluded(DnfOptions o) =>
        o.Unexclude.Any(u => u is "all" or "main") ? o.Exclude
            : o.Exclude.Concat(o.Set.TryGetValue("excludepkgs", out var set) ? set.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries) : machine.DnfExcluded());

    private Sources LoadSources(DnfOptions o, bool fresh = false)
    {
        var (repos, warnings) = Chosen(o);
        var enabled = repos.Where(r => r.Enabled).ToList();
        var offers = new List<Offer>();
        var said = new StringBuilder();
        var errors = new StringBuilder(warnings);
        var skipped = new List<string>();
        var excluded = Excluded(o).ToList();
        foreach (var repo in enabled)
        {
            var cached = machine.Files.ContainsKey(CacheName(repo));
            if (o.CacheOnly && !cached) return new(repos, [], "", "", Fail($"Error: Cache-only enabled but no cache for '{repo.Id}'"));
            var (found, error) = machine.Metadata(repo);
            if (error is not null)
            {
                if (!Setting(o, repo, "skip_if_unavailable")) return new(repos, [], "", "", Fail(errors + error.TrimEnd('\n')));
                errors.Append(error);
                skipped.Add(repo.Id);
                continue;
            }
            var hidden = o.Unexclude.Contains("all") || o.Unexclude.Contains(repo.Id) ? [] : $"{repo.Options.GetValueOrDefault("exclude")} {repo.Options.GetValueOrDefault("excludepkgs")}".Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
            offers.AddRange(found.Where(f => !hidden.Concat(excluded).Any(p => Glob(p, f.Name))));
            if (!cached || fresh)
            {
                said.Append($"{Fill(repo.Name, 40)}  2.1 MB/s | {(found.Count > 100 ? "2.2 MB" : "4.1 kB"),7}     00:00    \n");
                machine.Put(CacheName(repo), "cached\n");
            }
        }
        if (skipped.Count > 0) errors.Append($"Ignoring repositories: {string.Join(", ", skipped)}\n");
        said.Append($"Last metadata expiration check: 0:00:01 ago on {machine.Now.ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture)}.\n");
        // The best repository wins: the lowest priority number, then the newest version.
        int Priority(string id) => int.TryParse(repos.FirstOrDefault(r => r.Id == id)?.Options.GetValueOrDefault("priority"), out var p) ? p : 99;
        offers = [.. offers.GroupBy(f => f.Name).SelectMany(g => g.Where(f => Priority(f.Repo) == g.Min(x => Priority(x.Repo))))];
        return new(repos, offers, o.Quiet ? "" : said.ToString(), errors.ToString(), null);

        static string Fill(string text, int width) => text.Length >= width ? text[..width] : text.PadRight(width);
    }

    private static Offer? Newest(IEnumerable<Offer> offers) => offers.Aggregate((Offer?)null, (best, next) => best is null || SimMachine.CompareVersions(next.Evr, best.Evr) > 0 ? next : best);

    private static bool Matches(string spec, string name, string evr, string arch)
    {
        var bare = SimMachine.WithoutEpoch(evr);
        var version = bare.Split('-')[0];
        return Glob(spec, name) || Glob(spec, $"{name}.{arch}") || Glob(spec, $"{name}-{bare}.{arch}") || Glob(spec, $"{name}-{bare}") || Glob(spec, $"{name}-{version}");
    }

    // The packages that hold a file, or that answer to a capability written like one.
    private static IEnumerable<SimMachine.Package> Holding(string pattern) => SimMachine.Catalog.Values
        .Where(p => p.Files.Concat(SimMachine.ConfigFilesOf(p.Name)).Any(f => Glob(pattern, f) || Glob(pattern, f.Replace("/usr/sbin/", "/usr/bin/", StringComparison.Ordinal))
            || (pattern.StartsWith("/bin/", StringComparison.Ordinal) && f == "/usr" + pattern) || (pattern.StartsWith("/sbin/", StringComparison.Ordinal) && f == "/usr" + pattern)));

    // ---- the cache --------------------------------------------------------------------------

    private Result MakeCache(DnfOptions o, string user)
    {
        var sources = LoadSources(o, fresh: true);
        if (sources.Failed is { } failed) return failed;
        return new Result(sources.Said + (o.Quiet ? "" : "Metadata cache created.\n"), 0, sources.Warnings);
    }

    private Result Clean()
    {
        var files = machine.Files.Keys.Where(k => k.StartsWith(SimMachine.DnfCache, StringComparison.Ordinal) && !machine.Files[k].IsDirectory).ToList();
        foreach (var file in files) machine.Files.Remove(file);
        return new Result($"{files.Count} files removed\n");
    }
}
