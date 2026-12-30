using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>"git" for work in one folder: recording, looking back and undoing. SimCommandsGitRemote.cs has the work with other copies.</summary>
public sealed partial class SimCommands
{
    private const string NoChangesHint = "no changes added to commit (use \"git add\" and/or \"git commit -a\")\n";

    private static readonly HashSet<string> GitElsewhere = new(StringComparer.Ordinal)
    {
        "am", "apply", "archive", "bisect", "cat-file", "filter-branch", "gc", "grep", "maintenance", "mergetool", "notes", "range-diff",
        "send-email", "shortlog", "show-ref", "submodule", "worktree",
    };

    // In the order the help shows them.
    private static readonly string[] GitCommands =
    [
        "init", "clone", "config", "status", "add", "mv", "rm", "commit", "log", "show", "diff", "blame", "branch", "switch", "checkout", "merge", "rebase", "cherry-pick",
        "restore", "revert", "reset", "stash", "clean", "tag", "reflog", "remote", "ls-remote", "fetch", "pull", "push", "rev-parse", "ls-files", "update-index", "merge-base", "rev-list", "describe",
    ];

    private static Result Fatal(string message, int code = 128) => new("", code, $"fatal: {message}\n");

    private Result Git(List<string> args, string user)
    {
        var here = Cwd;
        while (args is ["-C", var to, .. var after])
        {
            here = Resolve(to.StartsWith('/') ? to : here.TrimEnd('/') + "/" + to, followLast: true);
            if (!machine.Files.TryGetValue(here, out var folder) || !folder.IsDirectory) return Fatal($"cannot change to '{to}': No such file or directory");
            args = after;
        }
        if (args.Count == 0 || args[0] is "help" or "--help")
            return new Result($"usage: git <command> [<args>]\n\nThe simulated server has:\n{string.Concat(GitCommands.Chunk(12).Select(row => "  " + string.Join(", ", row) + "\n"))}", args.Count == 0 ? 1 : 0);
        if (args[0] is "--version" or "version") return new Result("git version 2.43.0\n");

        var (command, rest) = (args[0], args.Skip(1).ToList());
        if (command == "init") return GitInit(rest, here, user);
        var repo = FindRepo(here, user);
        if (command == "config") return GitConfig(rest, repo, user);
        if (command == "clone") return GitClone(rest, here, user);
        if (GitElsewhere.Contains(command)) return Fail($"git: the simulated server does not have git {command}");
        if (!GitCommands.Contains(command)) return Fail($"git: '{command}' is not a git command. See 'git --help'.");
        if (repo is null) return Fatal("not a git repository (or any of the parent directories): .git");
        // Git will not work in a folder that someone else owns: its settings could run their programs.
        if (machine.Files.TryGetValue(repo.Root, out var top) && top.Owner != user && !SafeDirectory(repo.Root, user))
            return Fatal($"detected dubious ownership in repository at '{repo.Root}'\nTo add an exception for this directory, call:\n\n\tgit config --global --add safe.directory {repo.Root}");

        if (repo.Bare && command is "status" or "add" or "mv" or "clean" or "rm" or "commit" or "switch" or "checkout" or "merge" or "rebase" or "cherry-pick" or "restore" or "revert" or "reset" or "stash" or "pull")
            return Fatal("this operation must be run in a work tree");
        var git = new GitWork(repo, here, user);
        repo.Stamp = Signed(repo, user);
        return command switch
        {
            "remote" => GitRemote(git, rest),
            "ls-remote" => GitListRemote(git, rest),
            "fetch" => GitFetch(git, rest),
            "pull" => GitPull(git, rest),
            "push" => GitPush(git, rest),
            "rebase" => GitRebase(git, rest),
            "stash" => GitStash(git, rest),
            "tag" => GitTag(git, rest),
            "reflog" => GitReflog(git, rest),
            "blame" => GitBlame(git, rest),
            "rev-parse" => GitRevParse(git, rest),
            "ls-files" => GitListFiles(git, rest),
            "update-index" => GitChmod(git, rest),
            "merge-base" => GitMergeBase(git, rest),
            "add" when rest.Exists(a => a.StartsWith("--chmod=", StringComparison.Ordinal)) => GitAdd(git, [.. rest.Where(a => !a.StartsWith("--chmod=", StringComparison.Ordinal))]) is { Code: not 0 } failed ? failed : GitChmod(git, rest),
            "status" => GitStatus(git, rest),
            "add" => GitAdd(git, rest),
            "mv" => GitMove(git, rest),
            "clean" => GitClean(git, rest),
            "rev-list" => GitRevList(git, rest),
            "describe" => GitDescribe(git, rest),
            "rm" => GitRemove(git, rest),
            "commit" => GitCommitNow(git, rest),
            "restore" => GitRestore(git, rest),
            "log" => GitLog(git, rest),
            "show" => GitShow(git, rest),
            "diff" => GitDiff(git, rest),
            "branch" => GitBranch(git, rest),
            "switch" or "checkout" => GitSwitch(git, command, rest),
            "merge" => GitMerge(git, rest),
            "revert" or "cherry-pick" => GitPickOrRevert(git, command, rest),
            _ => GitReset(git, rest),
        };
    }

    /// <summary>A repository, and where in it the command was typed.</summary>
    private sealed record GitWork(SimGitRepo Repo, string Here, string User)
    {
        // "" at the top, "docs/" below it.
        public string Prefix => Here == Repo.Root ? "" : Here[(Repo.Root.Length + 1)..] + "/";

        /// <summary>A path from the top of the repository, as written from where the person stands.</summary>
        public string Shown(string name) => Prefix.Length == 0 ? name
            : name.StartsWith(Prefix, StringComparison.Ordinal) ? name[Prefix.Length..]
            : string.Concat(Enumerable.Repeat("../", Prefix.Count(c => c == '/'))) + name;
    }

    private SimGitRepo? FindRepo(string from, string user)
    {
        for (var at = from; ; at = Parent(at))
        {
            if (machine.Files.ContainsKey(at.TrimEnd('/') + "/.git/HEAD")) return new SimGitRepo(machine, at, user);
            if (machine.Files.ContainsKey(at.TrimEnd('/') + "/HEAD") && machine.Files.ContainsKey(at.TrimEnd('/') + "/config")) return new SimGitRepo(machine, at, user, bare: true);
            if (at == "/") return null;
        }
    }

    /// <summary>A path the person typed, as a path from the top of the repository. "" is all of it.</summary>
    private string? InRepo(GitWork git, string path)
    {
        var full = Resolve(path.StartsWith('/') ? path : git.Here.TrimEnd('/') + "/" + path, followLast: false);
        return full == git.Repo.Root ? "" : full.StartsWith(git.Repo.Root + "/", StringComparison.Ordinal) ? full[(git.Repo.Root.Length + 1)..] : null;
    }

    private static bool Under(string name, string spec) => spec.Length == 0 || name == spec || name.StartsWith(spec + "/", StringComparison.Ordinal);

    // ---- init and config --------------------------------------------------------------------

    private Result GitInit(List<string> args, string here, string user)
    {
        string? branch = null;
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        var bare = args.Remove("--bare");
        var at = args.FindIndex(a => a is "-b" or "--initial-branch");
        if (at >= 0 && at + 1 < args.Count) { branch = args[at + 1]; args.RemoveRange(at, 2); }
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git init with -b, --bare and -q, not {option}", 129);
        var root = args.Count == 0 ? here : Resolve(args[0].StartsWith('/') ? args[0] : here.TrimEnd('/') + "/" + args[0], followLast: true);
        var above = root;
        while (above != "/" && !machine.Files.ContainsKey(above)) above = Parent(above);
        if (machine.Files.TryGetValue(above, out var folder) && (!folder.IsDirectory || (!machine.Files.ContainsKey(root + "/.git/HEAD") && !machine.Allows(folder, user, 2))))
            return Fatal($"cannot mkdir {root}: {(folder.IsDirectory ? "Permission denied" : "File exists")}");
        if (!machine.Files.ContainsKey(root)) machine.Files[root] = new SimFile { IsDirectory = true, Owner = user, Group = user, Mode = SimMachine.Octal("775"), Modified = machine.Now };
        var repo = new SimGitRepo(machine, root, user, bare);
        if (repo.Get("HEAD") is not null) return new Result(quiet ? "" : $"Reinitialized existing Git repository in {repo.Dir}/\n");
        var hint = "";
        branch ??= ConfigValue("init.defaultBranch", null, user);
        if (branch is null)
        {
            branch = "master";
            if (!quiet)
                hint = "hint: Using 'master' as the name for the initial branch. This default branch name\nhint: is subject to change. To configure the initial branch name to use in all\n"
                    + "hint: of your new repositories, which will suppress this warning, call:\nhint: \nhint: \tgit config --global init.defaultBranch <name>\nhint: \n"
                    + "hint: Names commonly chosen instead of 'master' are 'main', 'trunk' and\nhint: 'development'. The just-created branch can be renamed via this command:\nhint: \nhint: \tgit branch -m <name>\n";
        }
        repo.Attach(branch);
        repo.Set("config", "[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n" + (bare ? "\tbare = true\n" : "\tbare = false\n\tlogallrefupdates = true\n"));
        return new Result(quiet ? "" : $"{hint}Initialized empty Git repository in {repo.Dir}/\n");
    }

    internal static List<(string Key, string Value)> ReadConfig(string? text)
    {
        var values = new List<(string, string)>();
        var section = "";
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1];
            else if (line.Length > 0 && line[0] is not ('#' or ';') && line.IndexOf('=') is var equals and > 0)
                values.Add(($"{section}.{line[..equals].Trim()}", line[(equals + 1)..].Trim().Trim('"')));
        }
        return values;
    }

    internal static string WriteConfig(List<(string Key, string Value)> values) => string.Concat(values.GroupBy(v => v.Key[..v.Key.LastIndexOf('.')])
        .Select(section => $"[{section.Key}]\n" + string.Concat(section.Select(v => $"\t{v.Key[(section.Key.Length + 1)..]} = {v.Value}\n"))));

    private string? GlobalConfig(string user) => machine.Files.TryGetValue(HomeOf(user) + "/.gitconfig", out var file) ? file.Content : null;

    private string? ConfigValue(string key, SimGitRepo? repo, string user) =>
        ReadConfig(GlobalConfig(user)).Concat(ReadConfig(repo?.Get("config")))
            .LastOrDefault(v => v.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;

    private bool SafeDirectory(string root, string user) =>
        ReadConfig(GlobalConfig(user)).Any(v => v.Key.Equals("safe.directory", StringComparison.OrdinalIgnoreCase) && (v.Value == root || v.Value == "*"));

    // "branch.main.remote" as it is typed stands under [branch "main"] in the file.
    private static string KeyOf(string typed)
    {
        var (first, last) = (typed.IndexOf('.'), typed.LastIndexOf('.'));
        return first == last ? typed : $"{Section(typed[..first], typed[(first + 1)..last])}{typed[last..]}";
    }

    private static string Typed(string key)
    {
        var (open, close) = (key.IndexOf(" \"", StringComparison.Ordinal), key.LastIndexOf('"'));
        return open < 0 ? key.ToLowerInvariant() : $"{key[..open].ToLowerInvariant()}.{key[(open + 2)..close]}{key[(close + 1)..].ToLowerInvariant()}";
    }

    private Result GitConfig(List<string> args, SimGitRepo? repo, string user)
    {
        var global = args.Remove("--global");
        var add = args.Remove("--add");
        var list = args.Remove("--list") | args.Remove("-l");
        var unset = args.Remove("--unset");
        args.Remove("--get");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"error: unknown option `{option.TrimStart('-')}'", 129);
        if (list)
            return new Result(string.Concat(ReadConfig(global ? GlobalConfig(user) : null)
                .Concat(global ? [] : ReadConfig(GlobalConfig(user)).Concat(ReadConfig(repo?.Get("config")))).Select(v => $"{Typed(v.Key)}={v.Value}\n")));
        if (args.Count is 0 or > 2) return Fail("usage: git config [<options>]", 129);
        if (!args[0].Contains('.')) return Fail($"error: key does not contain a section: {args[0]}");
        var key = KeyOf(args[0]);
        if (args.Count == 1 && !unset)
            return (global ? ReadConfig(GlobalConfig(user)).LastOrDefault(v => v.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value : ConfigValue(key, repo, user))
                is { } value ? new Result(value + "\n") : new Result("", 1);
        if (!global && repo is null) return Fatal("not in a git directory");
        var values = ReadConfig(global ? GlobalConfig(user) : repo!.Get("config"));
        if (!add && values.RemoveAll(v => v.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) == 0 && unset) return new Result("", 5);
        if (!unset) values.Add((key, args[1]));
        if (!global) repo!.Set("config", WriteConfig(values));
        else if (Write(HomeOf(user) + "/.gitconfig", WriteConfig(values), user) is { } why) return Fail($"error: could not write config file: {why}", 4);
        return new Result("");
    }

    // ---- what has changed -------------------------------------------------------------------

    private sealed record GitState(
        List<(char Kind, string Name)> Staged, List<(char Kind, string Name)> Unstaged, List<string> Untracked, List<(string Code, string Name)> Unmerged);

    private static List<(char Kind, string Name)> Compare(SortedDictionary<string, GitEntry> old, SortedDictionary<string, GitEntry> now) =>
        [.. old.Keys.Union(now.Keys).Order(StringComparer.Ordinal)
            .Where(n => !old.TryGetValue(n, out var a) || !now.TryGetValue(n, out var b) || a != b)
            .Select(n => (!old.ContainsKey(n) ? 'A' : !now.ContainsKey(n) ? 'D' : 'M', n))];

    private static List<(string Code, string Name)> UnmergedOf(SimGitRepo repo) => [.. repo.Unmerged.Select(u => (u[..2], u[3..]))];

    private static GitState StateOf(SimGitRepo repo)
    {
        var index = repo.Index;
        var work = repo.WorkTree(index);
        var unmerged = UnmergedOf(repo);
        var clash = unmerged.Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        var staged = Compare(repo.HeadTree, index).Where(c => !clash.Contains(c.Name)).ToList();
        var changes = Compare(index, work).Where(c => !clash.Contains(c.Name)).ToList();
        // A folder in which nothing is tracked is named once, not file by file.
        var untracked = new List<string>();
        foreach (var (_, name) in changes.Where(c => c.Kind == 'A'))
        {
            var shown = name;
            for (var slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
                if (!index.Keys.Any(k => k.StartsWith(name[..(slash + 1)], StringComparison.Ordinal))) { shown = name[..(slash + 1)]; break; }
            if (!untracked.Contains(shown)) untracked.Add(shown);
        }
        return new GitState(staged, [.. changes.Where(c => c.Kind != 'A')], untracked, unmerged);
    }

    private Result GitStatus(GitWork git, List<string> args)
    {
        var brief = args.Remove("-s") | args.Remove("--short") | args.Remove("--porcelain");
        var branch = args.Remove("-b") | args.Remove("--branch");
        if (args.Remove("-sb")) brief = branch = true;
        if (args.Count > 0) return Fail($"git: the simulated server only has git status with -s, not {args[0]}", 129);
        var state = StateOf(git.Repo);
        if (!brief) return new Result(LongStatus(git, state));
        var lines = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (kind, name) in state.Staged) lines[name] = $"{kind} ";
        foreach (var (kind, name) in state.Unstaged) lines[name] = (lines.TryGetValue(name, out var two) ? two[..1] : " ") + kind;
        foreach (var (code, name) in state.Unmerged) lines[name] = code;
        var top = !branch ? "" : $"## {(git.Repo.Branch is not { } on ? "HEAD (no branch)" : git.Repo.Upstream(on) is { } follows ? $"{on}...{follows.Ref[13..]} {Track(git.Repo, on, named: false)}".TrimEnd() : on)}\n";
        return new Result(top + string.Concat(lines.Select(l => $"{l.Value} {git.Shown(l.Key)}\n")) + string.Concat(state.Untracked.Select(n => $"?? {git.Shown(n)}\n")));
    }

    private static string RebaseStatus(SimGitRepo repo, string onto, bool clash)
    {
        List<string> Lines(string name) => [.. (repo.Get(name) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(id => $"   pick {id[..7]} {repo.Commit(id)?.Subject}\n")];
        var (done, todo) = (Lines("rebase-merge/done"), Lines("rebase-merge/todo"));
        static string Commands(int n) => n == 1 ? "command" : "commands";
        var text = $"interactive rebase in progress; onto {onto[..7]}\n"
            + (done.Count == 0 ? "No commands done.\n" : $"Last {(done.Count == 1 ? "command" : "commands")} done ({done.Count} {Commands(done.Count)} done):\n{string.Concat(done.TakeLast(2))}" + (done.Count > 2 ? "  (see more in file .git/rebase-merge/done)\n" : ""))
            + (todo.Count == 0 ? "No commands remaining.\n" : $"Next {(todo.Count == 1 ? "command" : "commands")} to do ({todo.Count} remaining {Commands(todo.Count)}):\n{string.Concat(todo.Take(2))}  (use \"git rebase --edit-todo\" to view and edit)\n");
        var name = repo.Get("rebase-merge/head-name")!.Trim();
        return text + (name == "HEAD" ? "You are currently rebasing.\n" : $"You are currently rebasing branch '{name}' on '{onto[..7]}'.\n")
            + (clash ? "  (fix conflicts and then run \"git rebase --continue\")\n  (use \"git rebase --skip\" to skip this patch)\n  (use \"git rebase --abort\" to check out the original branch)\n\n"
                : "  (all conflicts fixed: run \"git rebase --continue\")\n\n");
    }

    private static string LongStatus(GitWork git, GitState state)
    {
        var repo = git.Repo;
        var born = repo.HeadId is not null;
        var merging = repo.Get("MERGE_HEAD") is not null;
        var reverting = repo.Get("REVERT_HEAD")?.Trim();
        var picking = repo.Get("CHERRY_PICK_HEAD")?.Trim();
        var rebasing = repo.Get("rebase-merge/onto")?.Trim();
        var text = new StringBuilder(repo.Branch is { } branch ? $"On branch {branch}\n" : rebasing is null ? $"HEAD detached at {DetachedAt(repo)}\n" : "");
        if (rebasing is not null) text.Append(RebaseStatus(repo, rebasing, state.Unmerged.Count > 0));
        if (born && rebasing is null && Standing(repo) is { Length: > 0 } standing) text.Append(standing).Append('\n');
        if (!born) text.Append("\nNo commits yet\n\n");
        if (merging)
            text.Append(state.Unmerged.Count > 0 ? "You have unmerged paths.\n  (fix conflicts and run \"git commit\")\n  (use \"git merge --abort\" to abort the merge)\n\n"
                : "All conflicts fixed but you are still merging.\n  (use \"git commit\" to conclude merge)\n\n");
        if (reverting is not null)
            text.Append($"You are currently reverting commit {reverting[..7]}.\n")
                .Append(state.Unmerged.Count > 0 ? "  (fix conflicts and run \"git revert --continue\")\n" : "  (all conflicts fixed: run \"git revert --continue\")\n")
                .Append("  (use \"git revert --skip\" to skip this patch)\n  (use \"git revert --abort\" to cancel the revert operation)\n\n");
        if (picking is not null)
            text.Append($"You are currently cherry-picking commit {picking[..7]}.\n")
                .Append(state.Unmerged.Count > 0 ? "  (fix conflicts and run \"git cherry-pick --continue\")\n" : "  (all conflicts fixed: run \"git cherry-pick --continue\")\n")
                .Append("  (use \"git cherry-pick --skip\" to skip this patch)\n  (use \"git cherry-pick --abort\" to cancel the cherry-pick operation)\n\n");
        static string Word(char kind) => kind == 'A' ? "new file:   " : kind == 'D' ? "deleted:    " : "modified:   ";
        if (state.Staged.Count > 0)
        {
            text.Append("Changes to be committed:\n");
            if (!merging) text.Append(born ? "  (use \"git restore --staged <file>...\" to unstage)\n" : "  (use \"git rm --cached <file>...\" to unstage)\n");
            foreach (var (kind, name) in state.Staged) text.Append('\t').Append(Word(kind)).Append(git.Shown(name)).Append('\n');
            text.Append('\n');
        }
        if (state.Unmerged.Count > 0)
        {
            text.Append("Unmerged paths:\n");
            if (!merging) text.Append("  (use \"git restore --staged <file>...\" to unstage)\n");
            text.Append(state.Unmerged.Any(u => u.Code is "UD" or "DU") ? "  (use \"git add/rm <file>...\" as appropriate to mark resolution)\n"
                : "  (use \"git add <file>...\" to mark resolution)\n");
            foreach (var (code, name) in state.Unmerged)
                text.Append('\t').Append(code switch { "AA" => "both added:      ", "UD" => "deleted by them: ", "DU" => "deleted by us:   ", _ => "both modified:   " })
                    .Append(git.Shown(name)).Append('\n');
            text.Append('\n');
        }
        if (state.Unstaged.Count > 0)
        {
            var gone = state.Unstaged.Any(c => c.Kind == 'D');
            text.Append($"Changes not staged for commit:\n  (use \"git {(gone ? "add/rm" : "add")} <file>...\" to update what will be committed)\n")
                .Append("  (use \"git restore <file>...\" to discard changes in working directory)\n");
            foreach (var (kind, name) in state.Unstaged) text.Append('\t').Append(Word(kind)).Append(git.Shown(name)).Append('\n');
            text.Append('\n');
        }
        if (state.Untracked.Count > 0)
        {
            text.Append("Untracked files:\n  (use \"git add <file>...\" to include in what will be committed)\n");
            foreach (var name in state.Untracked) text.Append('\t').Append(git.Shown(name)).Append('\n');
            text.Append('\n');
        }
        if (state.Staged.Count == 0)
            text.Append(state.Unstaged.Count > 0 || state.Unmerged.Count > 0 ? NoChangesHint
                : state.Untracked.Count > 0 ? "nothing added to commit but untracked files present (use \"git add\" to track)\n"
                : born ? "nothing to commit, working tree clean\n" : "nothing to commit (create/copy files and use \"git add\" to track)\n");
        return text.ToString();
    }

    // ---- the index --------------------------------------------------------------------------

    private Result GitAdd(GitWork git, List<string> args)
    {
        var all = args.Remove("-A") | args.Remove("--all");
        var tracked = args.Remove("-u") | args.Remove("--update");
        var force = args.Remove("-f") | args.Remove("--force");
        args.Remove("--");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git add with -A, -u and -f, not {option}", 129);
        if (args.Count == 0 && !all && !tracked) return new Result("", 0, "Nothing specified, nothing added.\nhint: Maybe you wanted to say 'git add .'?\n");
        var repo = git.Repo;
        var index = repo.Index;
        var work = repo.WorkTree(index);
        var unmerged = UnmergedOf(repo);
        var specs = new List<string>();
        foreach (var path in args)
        {
            if (InRepo(git, path) is not { } spec) return Fatal($"{path}: '{path}' is outside repository at '{repo.Root}'");
            if (!work.Keys.Concat(index.Keys).Any(n => Under(n, spec)))
            {
                if (spec.Length > 0 && machine.Files.TryGetValue($"{repo.Root}/{spec}", out var file) && !file.IsDirectory)
                {
                    if (!force) return new Result("", 1, $"The following paths are ignored by one of your .gitignore files:\n{spec}\nhint: Use -f if you really want to add them.\nhint: Turn this message off by running\nhint: \"git config advice.addIgnoredFile false\"\n");
                    work[spec] = new GitEntry("100644", SimGitRepo.BlobId(file.Content));
                }
                else if (spec.Length > 0 && !machine.Files.ContainsKey($"{repo.Root}/{spec}")) return Fatal($"pathspec '{path}' did not match any files");
            }
            specs.Add(spec);
        }
        foreach (var name in index.Keys.Union(work.Keys).Union(unmerged.Select(u => u.Name)).ToList())
        {
            if (specs.Count > 0 ? !specs.Any(s => Under(name, s)) : tracked && !index.ContainsKey(name)) continue;
            if (work.TryGetValue(name, out var entry))
            {
                repo.Store(repo.Contents(name));
                index[name] = entry;
            }
            else index.Remove(name);
            unmerged.RemoveAll(u => u.Name == name);
        }
        repo.Index = index;
        repo.Unmerged = [.. unmerged.Select(u => $"{u.Code} {u.Name}")];
        return new Result("");
    }

    private Result GitRemove(GitWork git, List<string> args)
    {
        var cached = args.Remove("--cached");
        var deep = args.Remove("-r");
        var force = args.Remove("-f") | args.Remove("--force");
        args.Remove("--");
        if (args.Count == 0 || args[0].StartsWith('-')) return Fail("usage: git rm [--cached] [-r] [-f] <pathspec>...", 129);
        var repo = git.Repo;
        var index = repo.Index;
        var head = repo.HeadTree;
        var work = repo.WorkTree(index);
        var names = new List<string>();
        foreach (var path in args)
        {
            var spec = InRepo(git, path);
            var found = spec is null ? [] : index.Keys.Where(n => Under(n, spec)).ToList();
            if (found.Count == 0) return Fatal($"pathspec '{path}' did not match any files");
            if (!deep && !(found.Count == 1 && found[0] == spec)) return Fatal($"not removing '{path}' recursively without -r");
            names.AddRange(found);
        }
        if (!force)
        {
            var staged = names.Where(n => index[n] != head.GetValueOrDefault(n)).ToList();
            var edited = cached ? [] : names.Where(n => work.TryGetValue(n, out var w) && w != index[n]).ToList();
            var risky = (cached ? staged.Where(n => work.GetValueOrDefault(n) != index[n]) : edited.Union(staged)).ToList();
            if (risky.Count > 0)
                return Fail($"error: the following file{(risky.Count > 1 ? "s have" : " has")} {(edited.Count > 0 ? "local modifications" : "changes staged in the index")}:\n"
                    + string.Concat(risky.Select(n => $"    {n}\n")) + (cached ? "(use -f to force removal)" : "(use --cached to keep the file, or -f to force removal)"));
        }
        var output = new StringBuilder();
        foreach (var name in names)
        {
            index.Remove(name);
            if (!cached) repo.Put(name, null);
            output.Append($"rm '{name}'\n");
        }
        repo.Index = index;
        return new Result(output.ToString());
    }

    private Result GitRestore(GitWork git, List<string> args)
    {
        var staged = args.Remove("--staged") | args.Remove("-S");
        var worktree = args.Remove("--worktree") | args.Remove("-W");
        string? source = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i].StartsWith("--source=", StringComparison.Ordinal)) { source = args[i][9..]; args.RemoveAt(i--); }
            else if (args[i] is "-s" or "--source" && i + 1 < args.Count) { source = args[i + 1]; args.RemoveRange(i--, 2); }
        args.Remove("--");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git restore with --staged, --worktree and --source, not {option}", 129);
        if (args.Count == 0) return Fatal("you must specify path(s) to restore");
        var repo = git.Repo;
        var index = repo.Index;
        // Staged files go back to the last commit, others to what is staged, unless a commit is named.
        if (source is not null && repo.Find(source) is null) return Fatal($"could not resolve {source}");
        var from = source is not null ? repo.Tree(repo.Commit(repo.Find(source)!)!.Tree) : staged ? repo.HeadTree : index;
        foreach (var path in args)
        {
            var spec = InRepo(git, path);
            var names = spec is null ? [] : index.Keys.Union(from.Keys).Where(n => Under(n, spec)).ToList();
            if (names.Count == 0) return new Result("", 1, $"error: pathspec '{path}' did not match any file(s) known to git\n");
            foreach (var name in names)
            {
                var entry = from.GetValueOrDefault(name);
                if (!staged || worktree) repo.Put(name, entry);
                if (!staged) continue;
                if (entry is not null) index[name] = entry;
                else index.Remove(name);
            }
        }
        repo.Index = index;
        // A file taken back from a commit is no longer in dispute.
        if (staged) repo.Unmerged = [.. repo.Unmerged.Where(u => !args.Exists(a => InRepo(git, a) is { } spec && Under(u[3..], spec)))];
        return new Result("");
    }

    private Result GitMove(GitWork git, List<string> args)
    {
        var force = args.Remove("-f") | args.Remove("--force");
        if (args.Count < 2 || args.Exists(a => a.StartsWith('-'))) return Fail("usage: git mv [-v] [-f] [-n] [-k] <source> <destination>\n   or: git mv [-v] [-f] [-n] [-k] <source> ... <destination-directory>", 129);
        var repo = git.Repo;
        var index = repo.Index;
        var target = InRepo(git, args[^1]);
        if (target is null) return Fatal($"{args[^1]}: '{args[^1]}' is outside repository at '{repo.Root}'");
        var into = machine.Files.TryGetValue($"{repo.Root}/{target}".TrimEnd('/'), out var there) && there.IsDirectory;
        if (args.Count > 2 && !into) return Fatal($"destination '{args[^1]}' is not a directory");
        var moves = new List<(string From, string To)>();
        foreach (var path in args[..^1])
        {
            var from = InRepo(git, path);
            var names = from is null ? [] : index.Keys.Where(n => Under(n, from)).ToList();
            var to = into ? $"{target}/{path.TrimEnd('/').Split('/')[^1]}".TrimStart('/') : target;
            if (names.Count == 0) return Fatal($"{(from is not null && machine.Files.ContainsKey($"{repo.Root}/{from}") ? "not under version control" : "bad source")}, source={from}, destination={to}");
            if (!into && there is not null && !force) return Fatal($"destination exists, source={from}, destination={to}");
            moves.AddRange(names.Select(n => (n, to + n[from!.Length..])));
        }
        foreach (var (from, to) in moves)
        {
            var full = $"{repo.Root}/{to}";
            if (!machine.Files.TryGetValue(Parent(full), out var folder) || !folder.IsDirectory) return Fatal($"renaming '{from}' failed: No such file or directory");
            // The file moves as it is, with changes that are not staged yet.
            machine.Files[full] = machine.Files[$"{repo.Root}/{from}"];
            repo.Put(from, null);
            index[to] = index[from];
            index.Remove(from);
        }
        repo.Index = index;
        return new Result("");
    }

    private Result GitClean(GitWork git, List<string> args)
    {
        // "-fd" is "-f -d".
        var options = args.Where(a => a.StartsWith('-')).SelectMany(a => a == "--dry-run" ? "n" : a == "--force" ? "f" : a == "--quiet" ? "q" : a[1..]).ToHashSet();
        if (options.Except("nfdq").Any()) return Fail("git: the simulated server only has git clean with -n, -f, -d and -q", 129);
        if (!options.Contains('n') && !options.Contains('f')) return Fatal("clean.requireForce defaults to true and neither -i, -n, nor -f given; refusing to clean");
        var repo = git.Repo;
        var specs = args.Where(a => !a.StartsWith('-')).Select(a => InRepo(git, a) ?? "\0").ToList();
        var output = "";
        foreach (var name in StateOf(repo).Untracked)
        {
            if (specs.Count > 0 && !specs.Exists(s => Under(name.TrimEnd('/'), s)) || name.EndsWith('/') && !options.Contains('d')) continue;
            if (!options.Contains('q') || options.Contains('n')) output += $"{(options.Contains('n') ? "Would remove" : "Removing")} {git.Shown(name)}\n";
            if (options.Contains('n')) continue;
            var full = $"{repo.Root}/{name}".TrimEnd('/');
            foreach (var path in machine.Files.Keys.Where(k => k == full || k.StartsWith(full + "/", StringComparison.Ordinal)).ToList()) machine.Files.Remove(path);
        }
        return new Result(output);
    }
}
