using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Work with a repository somewhere else: clone, remote, fetch, pull and push.</summary>
public sealed partial class SimCommands
{
    private const string NoAccess = "fatal: Could not read from remote repository.\n\nPlease make sure you have the correct access rights\nand the repository exists.\n";

    /// <summary>A repository reached by its address. Shown is how Git writes the address in what it prints.</summary>
    private sealed record GitServer(SimGitRepo Repo, string Url, SimHub? Hub)
    {
        public string Shown => Url.StartsWith("git@", StringComparison.Ordinal) ? Url[4..] : Url.Replace("ssh://git@", "ssh://", StringComparison.Ordinal);
        public string Source => Shown.TrimEnd('/') is var bare && bare.EndsWith(".git", StringComparison.Ordinal) ? bare[..^4] : Shown.TrimEnd('/');
    }

    // The team's Git server stands on this machine too, so its address leads to a folder.
    private (GitServer? Server, string Error) ReachServer(string url, string here, string user)
    {
        var path = url;
        var host = "";
        foreach (var start in (string[])["ssh://git@", "https://", "http://", "file://"])
            if (url.StartsWith(start, StringComparison.Ordinal))
            {
                path = url[start.Length..];
                if (start != "file://") { host = path.Split('/')[0]; path = path[host.Length..]; }
            }
        if (host.Length == 0 && url.IndexOf(':') is var colon and > 0 && !url[..colon].Contains('/') && !url.Contains("://", StringComparison.Ordinal))
            (host, path) = (url[..colon].Split('@')[^1], url[(colon + 1)..]);
        if (host.Length > 0 && host != SimHub.Host)
            return (null, url.StartsWith("http", StringComparison.Ordinal) ? $"fatal: unable to access '{url}/': Could not resolve host: {host}\n" : $"ssh: Could not resolve hostname {host}: Name or service not known\r\n{NoAccess}");
        var full = host.Length > 0 ? SimHub.Folder + "/" + path.Trim('/') : Resolve(path.StartsWith('/') ? path : here.TrimEnd('/') + "/" + path, followLast: true);
        var owner = host.Length > 0 ? "git" : user;
        foreach (var each in (string[])[full, full + ".git"])
        {
            var bare = machine.Files.ContainsKey(each + "/HEAD") && machine.Files.ContainsKey(each + "/config");
            if (!bare && !machine.Files.ContainsKey(each + "/.git/HEAD")) continue;
            if (!machine.Allows(machine.Files[each], owner, 5)) return (null, $"fatal: '{path}' does not appear to be a git repository\n{NoAccess}");
            return (new(new SimGitRepo(machine, each, owner, bare), url, SimHub.At(machine, each)), "");
        }
        return (null, host.Length > 0 ? $"ERROR: Repository not found.\n{NoAccess}" : $"fatal: '{url}' does not appear to be a git repository\n{NoAccess}");
    }

    private Result GitListRemote(GitWork git, List<string> args)
    {
        var heads = args.Remove("--heads") | args.Remove("-h") | args.Remove("--branches");
        var tags = args.Remove("--tags") | args.Remove("-t");
        if (args.Count > 2 || args is [['-', ..], ..]) return Fail("git: the simulated server only has git ls-remote [--heads] [--tags] [REMOTE] [NAME]", 129);
        var remote = args.FirstOrDefault() ?? "origin";
        var (server, error) = ReachServer(RemoteUrl(git.Repo, remote) ?? remote, git.Here, git.User);
        if (server is null) return new Result("", 128, error);
        var from = server.Repo;
        List<string> names = [.. !tags || heads ? from.Branches.Select(b => "refs/heads/" + b) : [], .. !heads || tags ? from.Tags.Select(t => "refs/tags/" + t) : []];
        if (!heads && !tags && from.HeadId is not null) names.Insert(0, "HEAD");
        return new Result(string.Concat(names.Where(n => args.Count < 2 || n == args[1] || n.EndsWith("/" + args[1], StringComparison.Ordinal))
            .Select(n => $"{(n == "HEAD" ? from.HeadId : from.RefId(n))}\t{n}\n")));
    }

    private static string? RemoteUrl(SimGitRepo repo, string remote) =>
        ReadConfig(repo.Get("config")).LastOrDefault(v => v.Key == Section("remote", remote) + ".url").Value;

    private static List<string> Remotes(SimGitRepo repo) =>
        [.. ReadConfig(repo.Get("config")).Where(v => v.Key.StartsWith("remote \"", StringComparison.Ordinal) && v.Key.EndsWith("\".url", StringComparison.Ordinal)).Select(v => v.Key[8..^5])];

    private string Signed(SimGitRepo? repo, string user)
    {
        var now = GitNow();
        var name = ConfigValue("user.name", repo, user) ?? user;
        var email = ConfigValue("user.email", repo, user) ?? $"{user}@{machine.Name}";
        return $"{name} <{email}> {now.ToUnixTimeSeconds()} {(now.Offset < TimeSpan.Zero ? "-" : "+")}{now.Offset.ToString("hhmm", CultureInfo.InvariantCulture)}";
    }

    // ---- clone and remote -------------------------------------------------------------------------

    private Result GitClone(List<string> args, string here, string user)
    {
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        var bare = args.Remove("--bare");
        string? branch = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-b" or "--branch" && i + 1 < args.Count) { branch = args[i + 1]; args.RemoveRange(i--, 2); }
            else if (args[i] == "--depth" && i + 1 < args.Count) args.RemoveRange(i--, 2);
            else if (args[i].StartsWith("--depth=", StringComparison.Ordinal) || args[i] is "--single-branch" or "--no-tags") args.RemoveAt(i--);
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git clone with -b, --depth, --bare and -q, not {option}", 129);
        if (args.Count is 0 or > 2) return Fail(args.Count == 0 ? "fatal: You must specify a repository to clone.\n\nusage: git clone [<options>] [--] <repo> [<dir>]" : "fatal: Too many arguments.", 129);
        var url = args[0];
        var (server, error) = ReachServer(url, here, user);
        var name = args.Count > 1 ? args[1] : url.TrimEnd('/').Split('/', ':')[^1] is var last && last.EndsWith(".git", StringComparison.Ordinal) ? last[..^4] : url.TrimEnd('/').Split('/', ':')[^1];
        if (bare && args.Count == 1) name += ".git";
        var root = Resolve(name.StartsWith('/') ? name : here.TrimEnd('/') + "/" + name, followLast: true);
        if (machine.Files.TryGetValue(root, out var there) && (!there.IsDirectory || machine.Files.Keys.Any(k => k.StartsWith(root + "/", StringComparison.Ordinal))))
            return Fatal($"destination path '{name}' already exists and is not an empty directory.");
        var said = quiet ? "" : $"Cloning into {(bare ? "bare repository " : "")}'{name}'...\n";
        if (server is null) return url.Contains(':') ? new Result("", 128, said + error) : Fatal($"repository '{url}' does not exist");
        var above = root;
        while (above != "/" && !machine.Files.ContainsKey(above)) above = Parent(above);
        if (there is null && !machine.Allows(machine.Files[above], user, 3)) return Fatal($"could not create work tree dir '{name}': Permission denied");
        // A folder's own address is kept in full, so that the clone can be moved.
        if (!url.Contains(':')) url = server.Repo.Root;
        if (there is null)
            for (var i = above.Length; i < root.Length;)
            {
                var next = root.IndexOf('/', i + 1);
                i = next < 0 ? root.Length : next;
                machine.Files[root[..i]] = new SimFile { IsDirectory = true, Owner = user, Group = user, Mode = SimMachine.Octal("775"), Modified = machine.Now };
            }
        var repo = new SimGitRepo(machine, root, user, bare) { Stamp = Signed(null, user) };
        var from = server.Repo;
        repo.Set("config", $"[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n\tbare = {(bare ? "true" : "false")}\n" + (bare ? "" : "\tlogallrefupdates = true\n") + $"[remote \"origin\"]\n\turl = {url}\n" + (bare ? "" : "\tfetch = +refs/heads/*:refs/remotes/origin/*\n"));
        var first = branch ?? from.Branch ?? "master";
        foreach (var each in from.Branches)
        {
            repo.Take(from, from.BranchId(each)!);
            repo.Set((bare ? "refs/heads/" : "refs/remotes/origin/") + each, from.BranchId(each) + "\n");
        }
        foreach (var tag in from.Tags)
        {
            repo.Take(from, from.RefId("refs/tags/" + tag)!);
            repo.Set("refs/tags/" + tag, from.RefId("refs/tags/" + tag) + "\n");
        }
        repo.Attach(first);
        var done = url.Contains(':') || quiet ? "" : "done.\n";
        if (bare) return new Result("", 0, said + done);
        if (from.Branches.Count == 0)
        {
            repo.Follow(first, "origin", first);
            return new Result("", 0, said + "warning: You appear to have cloned an empty repository.\n" + done);
        }
        if (from.BranchId(first) is not { } id)
        {
            if (branch is null) return new Result("", 0, said + done + "warning: remote HEAD refers to nonexistent ref, unable to checkout.\n");
            foreach (var path in machine.Files.Keys.Where(k => k == root || k.StartsWith(root + "/", StringComparison.Ordinal)).ToList()) machine.Files.Remove(path);
            return new Result("", 128, $"{said}warning: Could not find remote branch {branch} to clone.\nfatal: Remote branch {branch} not found in upstream origin\n");
        }
        repo.Set("refs/remotes/origin/HEAD", $"ref: refs/remotes/origin/{from.Branch ?? first}\n");
        repo.Follow(first, "origin", first);
        var tree = repo.Tree(repo.Commit(id)!.Tree);
        foreach (var (file, entry) in tree) repo.Put(file, entry);
        repo.Index = tree;
        repo.SetRef("refs/heads/" + first, id, "clone: from " + url);
        repo.Note("HEAD", null, id, "clone: from " + url);
        return new Result("", 0, said + done);
    }

    private Result GitRemote(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var settings = ReadConfig(repo.Get("config"));
        switch (args)
        {
            case []: return new Result(string.Concat(Remotes(repo).Select(r => r + "\n")));
            case ["-v" or "--verbose"]: return new Result(string.Concat(Remotes(repo).Select(r => $"{r}\t{RemoteUrl(repo, r)} (fetch)\n{r}\t{RemoteUrl(repo, r)} (push)\n")));
            case ["add", var name, var url]:
                if (RemoteUrl(repo, name) is not null) return new Result("", 3, $"error: remote {name} already exists.\n");
                settings.Add((Section("remote", name) + ".url", url));
                settings.Add((Section("remote", name) + ".fetch", $"+refs/heads/*:refs/remotes/{name}/*"));
                repo.Set("config", WriteConfig(settings));
                return new Result("");
            case ["remove" or "rm", var missing] when RemoteUrl(repo, missing) is null: return new Result("", 2, $"error: No such remote: '{missing}'\n");
            case ["rename", var before, var after] when RemoteUrl(repo, before) is not null:
                if (RemoteUrl(repo, after) is not null) return Fatal($"remote {after} already exists.", 3);
                repo.Set("config", WriteConfig([.. settings.Select(v => (v.Key.Replace(Section("remote", before) + ".", Section("remote", after) + ".", StringComparison.Ordinal),
                    v.Key.StartsWith("branch ", StringComparison.Ordinal) && v.Key.EndsWith(".remote", StringComparison.Ordinal) && v.Value == before ? after : v.Value.Replace($"refs/remotes/{before}/", $"refs/remotes/{after}/", StringComparison.Ordinal)))]));
                foreach (var known in repo.Names($"refs/remotes/{before}/").ToList())
                {
                    repo.Set($"refs/remotes/{after}/{known}", repo.Get($"refs/remotes/{before}/{known}")!.Replace($"refs/remotes/{before}/", $"refs/remotes/{after}/", StringComparison.Ordinal));
                    repo.DropRef($"refs/remotes/{before}/{known}");
                }
                return new Result("");
            case ["rename" or "get-url" or "set-url" or "remove" or "rm" or "show" or "prune", var name, ..] when RemoteUrl(repo, name) is null: return new Result("", args[0] is "show" or "prune" ? 128 : 2, $"error: No such remote '{name}'\n");
            case ["get-url", var name]: return new Result(RemoteUrl(repo, name) + "\n");
            case ["set-url", var name, var url]:
                settings[settings.FindLastIndex(v => v.Key == Section("remote", name) + ".url")] = (Section("remote", name) + ".url", url);
                repo.Set("config", WriteConfig(settings));
                return new Result("");
            case ["remove" or "rm", var name]:
                settings.RemoveAll(v => v.Key.StartsWith(Section("remote", name) + ".", StringComparison.Ordinal));
                foreach (var branch in repo.Branches.Where(b => repo.Upstream(b)?.Remote == name).ToList()) settings.RemoveAll(v => v.Key.StartsWith(Section("branch", branch) + ".", StringComparison.Ordinal));
                repo.Set("config", WriteConfig(settings));
                foreach (var known in repo.Names($"refs/remotes/{name}/")) repo.DropRef($"refs/remotes/{name}/{known}");
                return new Result("");
            case ["prune", var name]: return GitFetch(git, ["--prune", name]);
            case ["show", var name]:
                var (server, error) = ReachServer(RemoteUrl(repo, name)!, repo.Root, git.User);
                if (server is null) return new Result("", 128, error);
                var from = server.Repo;
                var all = from.Branches.Union(repo.Names($"refs/remotes/{name}/").Where(n => n != "HEAD")).Order(StringComparer.Ordinal).ToList();
                var wide = all.Select(b => b.Length).DefaultIfEmpty(0).Max();
                var pulls = repo.Branches.Where(b => repo.Upstream(b)?.Remote == name).ToList();
                var pushes = repo.Branches.Where(b => from.BranchId(b) is not null).ToList();
                var pullWide = pulls.Select(b => b.Length).DefaultIfEmpty(0).Max();
                var pushWide = pushes.Select(b => b.Length).DefaultIfEmpty(0).Max();
                string State(string b) => from.BranchId(b) == repo.BranchId(b) ? "up to date" : repo.Commit(from.BranchId(b)!) is null || !repo.Holds(repo.BranchId(b), from.BranchId(b)!) ? "local out of date" : "fast-forwardable";
                return new Result($"* remote {name}\n  Fetch URL: {server.Url}\n  Push  URL: {server.Url}\n  HEAD branch: {from.Branch}\n  Remote branch{(all.Count == 1 ? "" : "es")}:\n"
                    + string.Concat(all.Select(b => $"    {b.PadRight(wide)} {(from.BranchId(b) is null ? $"stale (use 'git remote prune' to remove)" : repo.RefId($"refs/remotes/{name}/{b}") is null ? $"new (next fetch will store in remotes/{name})" : "tracked")}\n"))
                    + (pulls.Count == 0 ? "" : $"  Local branch{(pulls.Count == 1 ? "" : "es")} configured for 'git pull':\n" + string.Concat(pulls.Select(b => $"    {b.PadRight(pullWide)} merges with remote {repo.Upstream(b)!.Value.Branch}\n")))
                    + (pushes.Count == 0 ? "" : $"  Local ref{(pushes.Count == 1 ? "" : "s")} configured for 'git push':\n" + string.Concat(pushes.Select(b => $"    {b.PadRight(pushWide)} pushes to {b.PadRight(pushWide)} ({State(b)})\n"))));
        }
        return Fail("git: the simulated server only has git remote with -v, show, add, rename, remove, get-url, set-url and prune", 129);
    }

    // ---- fetch and pull -----------------------------------------------------------------------------

    private Result GitFetch(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var prune = args.Remove("-p") | args.Remove("--prune") || ConfigValue("fetch.prune", repo, git.User) == "true";
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        var tags = args.Remove("--tags") | args.Remove("-t");
        if (args.Remove("--all"))
        {
            var all = Remotes(repo).Select(r => GitFetch(git, [.. prune ? (string[])["-p"] : [], r])).ToList();
            return new Result("", all.Select(r => r.Code).DefaultIfEmpty(0).Max(), string.Concat(all.Select(r => r.Error)));
        }
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git fetch with --prune, --all, --tags and -q, not {option}", 129);
        var follows = repo.Branch is { } here ? repo.Upstream(here) : null;
        var remote = args.FirstOrDefault() ?? follows?.Remote ?? "origin";
        var url = RemoteUrl(repo, remote) ?? (remote.Contains('/') || remote.Contains(':') ? remote : null);
        if (url is null) return new Result("", 128, $"fatal: '{remote}' does not appear to be a git repository\n{NoAccess}");
        var (server, error) = ReachServer(url, repo.Root, git.User);
        if (server is null) return new Result("", 128, error);
        var from = server.Repo;
        var named = url != remote;
        var lines = new List<(char Mark, string What, string From, string To, string Note)>();
        var got = new List<string>();
        var wanted = args.Skip(1).ToList();
        foreach (var ask in wanted)
        {
            var name = ask.TrimStart('+').Split(':')[0];
            if (name.StartsWith("refs/heads/", StringComparison.Ordinal)) name = name[11..];
            if (from.BranchId(name) is not { } id) return new Result("", 128, $"fatal: couldn't find remote ref {name}\n");
            repo.Take(from, id);
            got.Add($"{id}\t\tbranch '{name}' of {server.Source}\n");
            if (ask.Contains(':'))
            {
                var to = ask.Split(':')[1];
                if (to == repo.Branch) return Fatal($"refusing to fetch into branch 'refs/heads/{to}' checked out at '{repo.Root}'");
                var had = repo.BranchId(to);
                if (had is not null && !repo.Holds(id, had) && !ask.StartsWith('+')) return new Result("", 1, $"From {server.Source}\n ! [rejected]        {name,-10} -> {to}  (non-fast-forward)\n");
                repo.SetRef("refs/heads/" + to, id, "fetch: storing head");
                if (had != id) lines.Add((had is null ? '*' : ' ', had is null ? "[new branch]" : $"{had[..7]}..{id[..7]}", name, to, ""));
            }
            else lines.Add(('*', "branch", name, "FETCH_HEAD", ""));
        }
        if (named)
        {
            if (prune)
                foreach (var gone in repo.Names($"refs/remotes/{remote}/").Where(b => b != "HEAD" && from.BranchId(b) is null).ToList())
                {
                    repo.DropRef($"refs/remotes/{remote}/{gone}");
                    lines.Add(('-', "[deleted]", "(none)", $"{remote}/{gone}", ""));
                }
            foreach (var branch in from.Branches.Where(b => wanted.Count == 0 || wanted.Contains(b)).OrderBy(b => follows?.Branch == b ? 0 : 1))
            {
                var id = from.BranchId(branch)!;
                var full = $"refs/remotes/{remote}/{branch}";
                var had = repo.RefId(full);
                repo.Take(from, id);
                if (wanted.Count == 0)
                    got.Add($"{id}\t{(follows?.Remote == remote && follows?.Branch == branch ? "" : "not-for-merge")}\tbranch '{branch}' of {server.Source}\n");
                if (had == id) continue;
                var forced = had is not null && !repo.Holds(id, had);
                var typed = args.Count == 0 ? "fetch" : "fetch " + string.Join(' ', args);
                repo.SetRef(full, id, had is null ? $"{typed}: storing head" : forced ? $"{typed}: forced-update" : $"{typed}: fast-forward");
                lines.Add(had is null ? ('*', "[new branch]", branch, $"{remote}/{branch}", "")
                    : (forced ? '+' : ' ', $"{had[..7]}{(forced ? "..." : "..")}{id[..7]}", branch, $"{remote}/{branch}", forced ? "  (forced update)" : ""));
            }
        }
        // A tag comes along when the commit it names does.
        foreach (var tag in from.Tags.Where(t => repo.RefId("refs/tags/" + t) is null))
        {
            var id = from.RefId("refs/tags/" + tag)!;
            if (!tags && repo.Commit(id) is null) continue;
            repo.Take(from, id);
            repo.Set("refs/tags/" + tag, id + "\n");
            lines.Add(('*', "[new tag]", tag, tag, ""));
        }
        repo.Set("FETCH_HEAD", string.Concat(got.OrderBy(g => g.Contains("not-for-merge", StringComparison.Ordinal))));
        if (lines.Count == 0 || quiet) return new Result("");
        var wide = Math.Max(10, lines.Max(l => l.From.Length));
        return new Result("", 0, $"From {server.Source}\n" + string.Concat(lines.Select(l => $" {l.Mark} {l.What,-17} {l.From.PadRight(wide)} -> {l.To}{l.Note}\n")));
    }

    private Result GitPull(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var typed = string.Join(' ', ["pull", .. args]);
        string? Setting(string key) => ConfigValue(key, repo, git.User);
        // A branch's own setting wins over the general one.
        var set = (repo.Branch is { } at ? Setting(Section("branch", at) + ".rebase") : null) ?? Setting("pull.rebase");
        bool? rebase = set is null ? null : set is "true" or "merges";
        if (args.Remove("--rebase") | args.Remove("-r") | args.Remove("--rebase=true")) rebase = true;
        if (args.Remove("--no-rebase") | args.Remove("--rebase=false")) rebase = false;
        var how = new MergeHow { Own = args.Remove("--no-ff"), OnlyForward = args.Remove("--ff-only") || rebase is null && Setting("pull.ff") == "only" };
        var forward = args.Remove("--ff") || Setting("pull.ff") is not null;
        args.Remove("--no-edit");
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        var prune = args.Remove("-p") | args.Remove("--prune");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git pull with --rebase, --no-rebase, --ff-only, --no-ff and --prune, not {option}", 129);
        if (repo.Unmerged.Count > 0)
            return new Result("", 128, "error: Pulling is not possible because you have unmerged files.\nhint: Fix them up in the work tree, and then use 'git add/rm <file>'\nhint: as appropriate to mark resolution and make a commit.\nfatal: Exiting because of an unresolved conflict.\n");
        if (repo.Get("MERGE_HEAD") is not null) return Fatal("You have not concluded your merge (MERGE_HEAD exists).\nPlease, commit your changes before you merge.");
        if (rebase == true && (Compare(repo.HeadTree, repo.Index).Count > 0 || Compare(repo.Index, repo.WorkTree(repo.Index)).Any(c => c.Kind != 'A')))
            return new Result("", 128, $"error: cannot pull with rebase: {(Compare(repo.Index, repo.WorkTree(repo.Index)).Any(c => c.Kind != 'A') ? "You have unstaged changes" : "Your index contains uncommitted changes")}.\nerror: Please commit or stash them.\n");
        var follows = repo.Branch is { } here ? repo.Upstream(here) : null;
        var fetched = GitFetch(git, [.. prune ? (string[])["-p"] : [], .. args]);
        if (fetched.Code != 0) return fetched with { Code = 1 };
        var said = quiet ? "" : fetched.Error;
        if (args.Count < 2 && follows is null)
        {
            if (repo.Branch is null) return new Result("", 1, said + "You are not currently on a branch.\nPlease specify which branch you want to merge with.\nSee git-pull(1) for details.\n\n    git pull <remote> <branch>\n\n");
            return new Result("", 1, said + $"There is no tracking information for the current branch.\nPlease specify which branch you want to {(rebase == true ? "rebase against" : "merge with")}.\nSee git-pull(1) for details.\n\n    git pull <remote> <branch>\n\n"
                + $"If you wish to set tracking information for this branch you can do so with:\n\n    git branch --set-upstream-to={(Remotes(repo) is [var one] ? one : "<remote>")}/<branch> {repo.Branch}\n\n");
        }
        var line = (repo.Get("FETCH_HEAD") ?? "").Split('\n')[0];
        if (line.Length < 40 || line.Contains("not-for-merge", StringComparison.Ordinal))
            return new Result("", 1, said + $"Your configuration specifies to merge with the ref 'refs/heads/{follows?.Branch}'\nfrom the remote, but no such ref was fetched.\n");
        var id = line[..40];
        var head = repo.HeadId;
        if (head is not null && rebase is null && !forward && !how.Own && !how.OnlyForward && !repo.Holds(head, id) && !repo.Holds(id, head))
            return new Result("", 128, said + "hint: You have divergent branches and need to specify how to reconcile them.\nhint: You can do so by running one of the following commands sometime before\nhint: your next pull:\nhint: \n"
                + "hint:   git config pull.rebase false  # merge\nhint:   git config pull.rebase true   # rebase\nhint:   git config pull.ff only       # fast-forward only\nhint: \n"
                + "hint: You can replace \"git config\" with \"git config --global\" to set a default\nhint: preference for all repositories. You can also pass --rebase, --no-rebase,\nhint: or --ff-only on the command line to override the configured default per\nhint: invocation.\n"
                + "fatal: Need to specify how to reconcile divergent branches.\n");
        Result result;
        if (rebase == true && head is not null && !how.OnlyForward)
            result = repo.Holds(id, head) ? Join(git, id, id, how, typed) : Rebase(git, id, id, anew: false, $"{typed} (start): checkout {id}");
        else result = Join(git, id, id, how with { Message = MergeMessage(repo, line[(line.LastIndexOf('\t') + 1)..]) }, typed);
        return new Result(quiet ? "" : result.Output, result.Code, said + result.Error);
    }

    // ---- push -------------------------------------------------------------------------------------------

    // One name to change on the server. New is null to take it away.
    private sealed record PushItem(string? New, string Source, string Target, bool Force);

    private Result GitPush(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var follow = args.Remove("-u") | args.Remove("--set-upstream");
        var force = args.Remove("-f") | args.Remove("--force");
        var lease = args.RemoveAll(a => a == "--force-with-lease" || a.StartsWith("--force-with-lease=", StringComparison.Ordinal) || a == "--force-if-includes") > 0;
        var delete = args.Remove("-d") | args.Remove("--delete");
        var tags = args.Remove("--tags");
        var all = args.Remove("--all");
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        var pretend = args.Remove("-n") | args.Remove("--dry-run");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git push with -u, --force, --force-with-lease, --delete, --tags, --all, --dry-run and -q, not {option}", 129);
        var upstream = repo.Branch is { } on ? repo.Upstream(on) : null;
        var remote = args.FirstOrDefault() ?? upstream?.Remote ?? (Remotes(repo) is [var single] ? single : "origin");
        var url = RemoteUrl(repo, remote) ?? (remote.Contains('/') || remote.Contains(':') ? remote : null);
        if (url is null)
            return args.Count > 0 ? new Result("", 128, $"fatal: '{remote}' does not appear to be a git repository\n{NoAccess}")
                : Fatal("No configured push destination.\nEither specify the URL from the command-line or configure a remote repository using\n\n    git remote add <name> <url>\n\nand then push using the remote name\n\n    git push <name>\n");
        var way = ConfigValue("push.default", repo, git.User) ?? "simple";
        var auto = ConfigValue("push.autoSetupRemote", repo, git.User) == "true";
        if (args.Count == 0 && !all && !tags && upstream is null && !auto && (way is "simple" or "upstream") && repo.Branch is { } branchless && repo.BranchId(branchless) is not null)
            return Fatal($"The current branch {branchless} has no upstream branch.\nTo push the current branch and set the remote as upstream, use\n\n    git push --set-upstream {remote} {branchless}\n\nTo have this happen automatically for branches without a tracking\nupstream, see 'push.autoSetupRemote' in 'git help config'.\n");
        var (server, error) = ReachServer(url, repo.Root, git.User);
        if (server is null) return new Result("", 128, error);
        var to = server.Repo;
        var lost = $"error: failed to push some refs to '{url}'\n";

        // ---- which names ----
        var items = new List<PushItem>();
        var asks = args.Skip(1).ToList();
        if (delete && asks.Count == 0) return Fatal("--delete doesn't make sense without any refs");
        foreach (var ask in asks)
        {
            var plus = ask.StartsWith('+');
            var parts = ask.TrimStart('+').Split(':', 2);
            var (source, target) = (delete ? "" : parts[0], delete ? parts[0] : parts.Length > 1 ? parts[1] : parts[0]);
            if (source.Length > 0 && repo.Find(source) is null) return new Result("", 1, $"error: src refspec {source} does not match any\n{lost}");
            if (target is "HEAD" or "@") { if (repo.Branch is not { } mine) return new Result("", 1, "fatal: You are not currently on a branch.\n"); target = mine; }
            var tag = source.Length > 0 ? repo.FullName(source)?.StartsWith("refs/tags/", StringComparison.Ordinal) == true : to.BranchId(target) is null && to.RefId("refs/tags/" + target) is not null;
            var full = target.StartsWith("refs/", StringComparison.Ordinal) ? target : (tag ? "refs/tags/" : "refs/heads/") + target;
            if (source.Length == 0 && to.RefId(full) is null) return new Result("", 1, $"error: unable to delete '{target}': remote ref does not exist\n{lost}");
            items.Add(new(source.Length == 0 ? null : repo.Find(source), source is "HEAD" or "@" && parts.Length == 1 ? target : source, full, plus || force));
        }
        if (all) items.AddRange(repo.Branches.Select(b => new PushItem(repo.BranchId(b), b, "refs/heads/" + b, force)));
        if (tags) items.AddRange(repo.Tags.Select(t => new PushItem(repo.RefId("refs/tags/" + t), t, "refs/tags/" + t, force)));
        if (items.Count == 0 && !all && !tags)
        {
            if (repo.Branch is not { } branch)
                return Fatal($"You are not currently on a branch.\nTo push the history leading to the current (detached HEAD)\nstate now, use\n\n    git push {remote} HEAD:<name-of-remote-branch>\n");
            if (repo.BranchId(branch) is not { } tip) return new Result("", 1, $"error: src refspec {branch} does not match any\n{lost}");
            if (upstream is null && auto) follow = true;
            if (way == "simple" && upstream is { } other && other.Remote == remote && other.Branch != branch)
                return Fatal($"The upstream branch of your current branch does not match\nthe name of your current branch.  To push to the upstream branch\non the remote, use\n\n    git push {remote} HEAD:{other.Branch}\n\nTo push to the branch of the same name on the remote, use\n\n    git push {remote} HEAD\n\n"
                    + "To choose either option permanently, see push.default in 'git help config'.\n\nTo avoid automatically configuring an upstream branch when its name\nwon't match the local branch, see option 'simple' of branch.autoSetupMerge\nin 'git help config'.\n");
            items.Add(new(tip, branch, way == "upstream" && upstream is { } its ? "refs/heads/" + its.Branch : "refs/heads/" + branch, force));
        }

        // ---- what the server makes of each ----
        var lines = new StringBuilder();
        var told = new StringBuilder();
        var hint = "";
        var failed = false;
        var moved = new List<(string Target, string? Old, string? New)>();
        foreach (var item in items)
        {
            var old = to.RefId(item.Target);
            var isTag = item.Target.StartsWith("refs/tags/", StringComparison.Ordinal);
            var shown = isTag || item.Target.StartsWith("refs/heads/", StringComparison.Ordinal) ? item.Target[11..].TrimStart('/') : item.Target;
            if (isTag) shown = item.Target[10..];
            if (old == item.New) continue;
            var pair = item.New is null ? shown : $"{item.Source} -> {shown}";
            void Refuse(string what, string why) { failed = true; lines.Append($" ! {what,-17} {pair} ({why})\n"); }
            var have = old is not null && repo.Commit(old) is not null;
            var ahead = old is null || item.New is null || have && repo.Holds(item.New, old);
            var tracking = $"refs/remotes/{remote}/{shown}";
            if (lease && !isTag && old != repo.RefId(tracking)) { Refuse("[rejected]", "stale info"); continue; }
            if (isTag && old is not null && item.New is not null && !item.Force) { Refuse("[rejected]", "already exists"); hint = "hint: Updates were rejected because the tag already exists in the remote.\n"; continue; }
            if (!ahead && !item.Force && !lease)
            {
                Refuse("[rejected]", have ? "non-fast-forward" : "fetch first");
                hint = !have ? "hint: Updates were rejected because the remote contains work that you do not\nhint: have locally. This is usually caused by another repository pushing to\nhint: the same ref. If you want to integrate the remote changes, use\nhint: 'git pull' before pushing again.\n"
                    : item.Source == repo.Branch ? "hint: Updates were rejected because the tip of your current branch is behind\nhint: its remote counterpart. If you want to integrate the remote changes,\nhint: use 'git pull' before pushing again.\n"
                    : "hint: Updates were rejected because a pushed branch tip is behind its remote\nhint: counterpart. If you want to integrate the remote changes, use 'git pull'\nhint: before pushing again.\n";
                hint += "hint: See the 'Note about fast-forwards' in 'git push --help' for details.\n";
                continue;
            }
            if (!to.Bare && item.Target == "refs/heads/" + to.Branch) { Refuse("[remote rejected]", "branch is currently checked out"); continue; }
            if (server.Hub?.Refusal(item.Target, old, item.New, ahead) is { } no)
            {
                told.Append(no);
                Refuse("[remote rejected]", item.New is null && old == null ? "deletion prohibited" : "protected branch hook declined");
                continue;
            }
            if (!machine.Allows(machine.Files[to.Dir], server.Hub is not null && url.Contains(':') ? "git" : git.User, 2)) return new Result("", 128, $"error: remote unpack failed: unable to create temporary object directory\nTo {server.Shown}\n ! [remote rejected] {pair} (unpacker error)\n{lost}");
            lines.Append(item.New is null ? $" - [deleted]         {pair}\n" : old is null ? $" * {(isTag ? "[new tag]" : "[new branch]"),-17} {pair}\n"
                : ahead ? $"   {old[..7]}..{item.New[..7]}  {pair}\n" : $" + {old[..7]}...{item.New[..7]} {pair} (forced update)\n");
            if (pretend) continue;
            if (item.New is null) to.DropRef(item.Target);
            else
            {
                to.Take(repo, item.New);
                to.Set(item.Target, item.New + "\n");
            }
            if (!isTag && RemoteUrl(repo, remote) is not null)
            {
                if (item.New is null) repo.DropRef(tracking);
                else repo.SetRef(tracking, item.New, "update by push");
            }
            moved.Add((item.Target, old, item.New));
        }
        var set = "";
        if (follow && !pretend)
            foreach (var item in items.Where(i => i.New is not null && to.RefId(i.Target) == i.New && i.Target.StartsWith("refs/heads/", StringComparison.Ordinal) && repo.BranchId(i.Source) is not null))
            {
                repo.Follow(item.Source, remote, item.Target[11..]);
                set += $"branch '{item.Source}' set up to track '{remote}/{item.Target[11..]}'.\n";
            }
        // The server starts its pipelines once everything is in place.
        foreach (var (target, old, now) in moved) told.Append(server.Hub?.Pushed(target, old, now, git.User));
        if (lines.Length == 0) return new Result(set, 0, quiet ? "" : "Everything up-to-date\n");
        return new Result(quiet ? "" : set, failed ? 1 : 0, (quiet && !failed ? "" : $"{told}To {server.Shown}\n{lines}") + (failed ? lost + hint : ""));
    }
}
