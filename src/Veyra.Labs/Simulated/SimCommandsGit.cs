using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>"git" for work in one folder: recording, looking back and undoing. There are no other copies to push to.</summary>
public sealed partial class SimCommands
{
    private const string NoChangesHint = "no changes added to commit (use \"git add\" and/or \"git commit -a\")\n";

    private static readonly HashSet<string> GitElsewhere = new(StringComparer.Ordinal)
    {
        "am", "apply", "archive", "bisect", "blame", "cherry-pick", "clean", "describe", "grep", "mv", "notes", "rebase", "reflog",
        "shortlog", "stash", "submodule", "tag", "worktree",
    };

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
            return new Result("usage: git <command> [<args>]\n\nThe simulated server has: init, config, status, add, rm, commit, log, show, diff,\nbranch, switch, checkout, merge, restore, revert and reset.\n", args.Count == 0 ? 1 : 0);
        if (args[0] is "--version" or "version") return new Result("git version 2.43.0\n");

        var (command, rest) = (args[0], args.Skip(1).ToList());
        if (command == "init") return GitInit(rest, here, user);
        var repo = FindRepo(here, user);
        if (command == "config") return GitConfig(rest, repo, user);
        if (command is "clone" or "fetch" or "pull" or "push" or "remote")
            return Fatal($"the simulated server has no other copies of a repository, so it does not have git {command}");
        if (GitElsewhere.Contains(command)) return Fail($"git: the simulated server does not have git {command}");
        if (command is not ("status" or "add" or "rm" or "commit" or "log" or "show" or "diff" or "branch" or "switch" or "checkout" or "merge" or "restore" or "revert" or "reset"))
            return Fail($"git: '{command}' is not a git command. See 'git --help'.");
        if (repo is null) return Fatal("not a git repository (or any of the parent directories): .git");
        // Git will not work in a folder that someone else owns: its settings could run their programs.
        if (machine.Files.TryGetValue(repo.Root, out var top) && top.Owner != user && !SafeDirectory(repo.Root, user))
            return Fatal($"detected dubious ownership in repository at '{repo.Root}'\nTo add an exception for this directory, call:\n\n\tgit config --global --add safe.directory {repo.Root}");

        var git = new GitWork(repo, here, user);
        return command switch
        {
            "status" => GitStatus(git, rest),
            "add" => GitAdd(git, rest),
            "rm" => GitRemove(git, rest),
            "commit" => GitCommitNow(git, rest),
            "restore" => GitRestore(git, rest),
            "log" => GitLog(git, rest),
            "show" => GitShow(git, rest),
            "diff" => GitDiff(git, rest),
            "branch" => GitBranch(git, rest),
            "switch" or "checkout" => GitSwitch(git, command, rest),
            "merge" => GitMerge(git, rest),
            "revert" => GitRevert(git, rest),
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
        var at = args.FindIndex(a => a is "-b" or "--initial-branch");
        if (at >= 0 && at + 1 < args.Count) { branch = args[at + 1]; args.RemoveRange(at, 2); }
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git init with -b and -q, not {option}", 129);
        var root = args.Count == 0 ? here : Resolve(args[0].StartsWith('/') ? args[0] : here.TrimEnd('/') + "/" + args[0], followLast: true);
        var above = root;
        while (above != "/" && !machine.Files.ContainsKey(above)) above = Parent(above);
        if (machine.Files.TryGetValue(above, out var folder) && (!folder.IsDirectory || (!machine.Files.ContainsKey(root + "/.git/HEAD") && !machine.Allows(folder, user, 2))))
            return Fatal($"cannot mkdir {root}: {(folder.IsDirectory ? "Permission denied" : "File exists")}");
        if (!machine.Files.ContainsKey(root)) machine.Files[root] = new SimFile { IsDirectory = true, Owner = user, Group = user, Mode = SimMachine.Octal("775"), Modified = machine.Now };
        var repo = new SimGitRepo(machine, root, user);
        if (repo.Get("HEAD") is not null) return new Result(quiet ? "" : $"Reinitialized existing Git repository in {root}/.git/\n");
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
        repo.Set("config", "[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n\tbare = false\n\tlogallrefupdates = true\n");
        return new Result(quiet ? "" : $"{hint}Initialized empty Git repository in {root}/.git/\n");
    }

    private static List<(string Key, string Value)> ReadConfig(string? text)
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

    private static string WriteConfig(List<(string Key, string Value)> values) => string.Concat(values.GroupBy(v => v.Key[..v.Key.LastIndexOf('.')])
        .Select(section => $"[{section.Key}]\n" + string.Concat(section.Select(v => $"\t{v.Key[(section.Key.Length + 1)..]} = {v.Value}\n"))));

    private string? GlobalConfig(string user) => machine.Files.TryGetValue(HomeOf(user) + "/.gitconfig", out var file) ? file.Content : null;

    private string? ConfigValue(string key, SimGitRepo? repo, string user) =>
        ReadConfig(GlobalConfig(user)).Concat(ReadConfig(repo?.Get("config")))
            .LastOrDefault(v => v.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;

    private bool SafeDirectory(string root, string user) =>
        ReadConfig(GlobalConfig(user)).Any(v => v.Key.Equals("safe.directory", StringComparison.OrdinalIgnoreCase) && (v.Value == root || v.Value == "*"));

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
                .Concat(global ? [] : ReadConfig(GlobalConfig(user)).Concat(ReadConfig(repo?.Get("config")))).Select(v => $"{v.Key.ToLowerInvariant()}={v.Value}\n")));
        if (args.Count is 0 or > 2) return Fail("usage: git config [<options>]", 129);
        var key = args[0];
        if (!key.Contains('.')) return Fail($"error: key does not contain a section: {key}");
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
        if (args.Count > 0) return Fail($"git: the simulated server only has git status with -s, not {args[0]}", 129);
        var state = StateOf(git.Repo);
        if (!brief) return new Result(LongStatus(git, state));
        var lines = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (kind, name) in state.Staged) lines[name] = $"{kind} ";
        foreach (var (kind, name) in state.Unstaged) lines[name] = (lines.TryGetValue(name, out var two) ? two[..1] : " ") + kind;
        foreach (var (code, name) in state.Unmerged) lines[name] = code;
        return new Result(string.Concat(lines.Select(l => $"{l.Value} {git.Shown(l.Key)}\n")) + string.Concat(state.Untracked.Select(n => $"?? {git.Shown(n)}\n")));
    }

    private static string LongStatus(GitWork git, GitState state)
    {
        var repo = git.Repo;
        var born = repo.HeadId is not null;
        var merging = repo.Get("MERGE_HEAD") is not null;
        var reverting = repo.Get("REVERT_HEAD")?.Trim();
        var text = new StringBuilder(repo.Branch is { } branch ? $"On branch {branch}\n" : $"HEAD detached at {repo.HeadId?[..7]}\n");
        if (!born) text.Append("\nNo commits yet\n\n");
        if (merging)
            text.Append(state.Unmerged.Count > 0 ? "You have unmerged paths.\n  (fix conflicts and run \"git commit\")\n  (use \"git merge --abort\" to abort the merge)\n\n"
                : "All conflicts fixed but you are still merging.\n  (use \"git commit\" to conclude merge)\n\n");
        if (reverting is not null)
            text.Append($"You are currently reverting commit {reverting[..7]}.\n")
                .Append(state.Unmerged.Count > 0 ? "  (fix conflicts and run \"git revert --continue\")\n" : "  (all conflicts fixed: run \"git revert --continue\")\n")
                .Append("  (use \"git revert --skip\" to skip this patch)\n  (use \"git revert --abort\" to cancel the revert operation)\n\n");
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
        args.Remove("--");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git restore with --staged and --worktree, not {option}", 129);
        if (args.Count == 0) return Fatal("you must specify path(s) to restore");
        var repo = git.Repo;
        var index = repo.Index;
        var head = repo.HeadTree;
        foreach (var path in args)
        {
            var spec = InRepo(git, path);
            var names = spec is null ? [] : (staged ? index.Keys.Union(head.Keys) : index.Keys).Where(n => Under(n, spec)).ToList();
            if (names.Count == 0) return new Result("", 1, $"error: pathspec '{path}' did not match any file(s) known to git\n");
            foreach (var name in names)
            {
                if (staged)
                {
                    if (head.TryGetValue(name, out var was)) index[name] = was;
                    else index.Remove(name);
                }
                if ((!staged || worktree) && index.TryGetValue(name, out var entry)) repo.Put(name, entry);
            }
        }
        repo.Index = index;
        return new Result("");
    }
}
