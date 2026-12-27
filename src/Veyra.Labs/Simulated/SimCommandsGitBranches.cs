using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Branches, and moving between commits: branch, switch, checkout, merge, revert and reset.</summary>
public sealed partial class SimCommands
{
    private static bool BranchName(string name) =>
        name.Length > 0 && name[0] is not ('-' or '.' or '/') && name[^1] is not ('.' or '/') && !name.Contains("..", StringComparison.Ordinal)
        && !name.Any(c => char.IsWhiteSpace(c) || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\') && name != "HEAD";

    private Result GitBranch(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var head = repo.HeadId;
        if (args.Count == 0 || args is ["--list"])
        {
            var lines = repo.Branch is null && head is not null ? $"* (HEAD detached at {head[..7]})\n" : "";
            return new Result(lines + string.Concat(repo.Branches.Select(b => (b == repo.Branch ? "* " : "  ") + b + "\n")));
        }
        if (args is ["--show-current"]) return new Result(repo.Branch is { } current ? current + "\n" : "");
        if (args is ["-d" or "-D" or "--delete", .. var doomed] && doomed.Count > 0)
        {
            var reached = repo.History(head).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var output = new StringBuilder();
            foreach (var name in doomed)
            {
                if (repo.BranchId(name) is not { } id) return Fail($"error: branch '{name}' not found");
                if (name == repo.Branch) return Fail($"error: Cannot delete branch '{name}' checked out at '{repo.Root}'");
                if (args[0] != "-D" && !reached.Contains(id))
                    return Fail($"error: the branch '{name}' is not fully merged.\nIf you are sure you want to delete it, run 'git branch -D {name}'");
                repo.Drop("refs/heads/" + name);
                output.Append($"Deleted branch {name} (was {id[..7]}).\n");
            }
            return new Result(output.ToString());
        }
        if (args is ["-m" or "-M" or "--move", .. var names] && names.Count is 1 or 2)
        {
            var from = names.Count == 2 ? names[0] : repo.Branch;
            var to = names[^1];
            if (!BranchName(to)) return Fatal($"'{to}' is not a valid branch name");
            if (from is null || (repo.BranchId(from) is null && from != repo.Branch)) return Fatal($"no branch named '{from}'");
            if (args[0] != "-M" && from != to && repo.BranchId(to) is not null) return Fatal($"a branch named '{to}' already exists");
            var checkedOut = from == repo.Branch;
            if (repo.BranchId(from) is { } id)
            {
                repo.Drop("refs/heads/" + from);
                repo.Set("refs/heads/" + to, id + "\n");
            }
            if (checkedOut) repo.Attach(to);
            return new Result("");
        }
        if (args[0].StartsWith('-') || args.Count > 2) return Fail($"git: the simulated server only has git branch with -d, -D, -m and --show-current, not {args[0]}", 129);
        return CreateBranch(repo, args[0], args.Count > 1 ? args[1] : "HEAD") ?? new Result("");
    }

    private static Result? CreateBranch(SimGitRepo repo, string name, string start)
    {
        if (!BranchName(name)) return Fatal($"'{name}' is not a valid branch name");
        if (repo.BranchId(name) is not null) return Fatal($"a branch named '{name}' already exists");
        if (repo.Find(start) is not { } id) return Fatal($"not a valid object name: '{(start == "HEAD" ? repo.Branch : start)}'");
        repo.Set("refs/heads/" + name, id + "\n");
        return null;
    }

    private Result GitSwitch(GitWork git, string command, List<string> args)
    {
        var repo = git.Repo;
        var checkout = command == "checkout";
        // "git checkout -- file" brings files back from the index, as "git restore" does.
        if (checkout && args is ["--", .. var files]) return GitRestore(git, files);
        var create = args.Count > 0 && args[0] == (checkout ? "-b" : "-c");
        if (create) args = args[1..];
        var detach = !checkout && args.Remove("--detach");
        if (args.Count == 0 || args[0].StartsWith('-') || args.Count > (create ? 2 : 1))
            return checkout && args.Count > 1 && !create ? GitRestore(git, args)
                : Fail($"git: the simulated server only has git {command} with a branch, or {(checkout ? "-b" : "-c")} NAME", 129);
        var name = args[0];
        if (repo.Unmerged.Count > 0)
            return new Result(string.Concat(UnmergedOf(repo).Select(u => $"{u.Name}: needs merge\n")), 1, "error: you need to resolve your current index first\n");
        if (create)
        {
            var start = args.Count > 1 ? args[1] : "HEAD";
            if (repo.HeadId is null && args.Count == 1)
            {
                if (!BranchName(name)) return Fatal($"'{name}' is not a valid branch name");
                repo.Attach(name);
                return new Result("", 0, $"Switched to a new branch '{name}'\n");
            }
            if (CreateBranch(repo, name, start) is { } refused) return refused;
        }
        var isBranch = repo.BranchId(name) is not null && !detach;
        if (!isBranch && repo.Find(name) is null)
        {
            if (checkout && InRepo(git, name) is { } spec && repo.Index.Keys.Any(k => Under(k, spec))) return GitRestore(git, args);
            return checkout ? new Result("", 1, $"error: pathspec '{name}' did not match any file(s) known to git\n") : Fatal($"invalid reference: {name}");
        }
        if (!isBranch && !checkout && !detach) return Fatal($"a branch is expected, got commit '{name}'\nhint: If you want to detach HEAD at the commit, try again with the --detach option.");
        if (isBranch && name == repo.Branch) return new Result("", 0, $"Already on '{name}'\n");
        var id = repo.Find(name)!;
        var left = repo.Branch is null && repo.HeadId is { } was && was != id ? $"Previous HEAD position was {was[..7]} {repo.Commit(was)!.Subject}\n" : "";
        var carried = Compare(repo.HeadTree, repo.WorkTree(repo.Index)).Where(c => repo.Index.ContainsKey(c.Name) || c.Kind == 'D').ToList();
        if (Move(repo, repo.Commit(id) is { } commit ? repo.Tree(commit.Tree) : new(StringComparer.Ordinal), "checkout") is { } blocked) return blocked;
        var target = repo.HeadTree;
        if (isBranch) repo.Attach(name);
        else repo.Set("HEAD", id + "\n");
        var kept = string.Concat(carried.Where(c => repo.Index.GetValueOrDefault(c.Name) != repo.HeadTree.GetValueOrDefault(c.Name)
            || repo.WorkTree(repo.Index).GetValueOrDefault(c.Name) != repo.Index.GetValueOrDefault(c.Name)).Select(c => $"{c.Kind}\t{c.Name}\n"));
        var note = isBranch || detach ? "" : $"Note: switching to '{name}'.\n\nYou are in 'detached HEAD' state. You can look around, make experimental\n"
            + "changes and commit them, and you can discard any commits you make in this\nstate without impacting any branches by switching back to a branch.\n\n"
            + "If you want to create a new branch to retain commits you create, you may\ndo so (now or later) by using -c with the switch command. Example:\n\n"
            + "  git switch -c <new-branch-name>\n\nOr undo this operation with:\n\n  git switch -\n\n"
            + "Turn off this advice by setting config variable advice.detachedHead to false\n\n";
        var said = !isBranch ? $"{note}HEAD is now at {id[..7]} {repo.Commit(id)!.Subject}\n"
            : create ? $"Switched to a new branch '{name}'\n" : $"Switched to branch '{name}'\n";
        return new Result(kept, 0, left + said);
    }

    /// <summary>
    /// Brings the folder and the index from the last commit to another set of files. Changes not yet committed stay,
    /// unless they are in a file that would have to be replaced; then nothing happens and the refusal is returned.
    /// </summary>
    private static Result? Move(SimGitRepo repo, SortedDictionary<string, GitEntry> target, string doing)
    {
        var head = repo.HeadTree;
        var index = repo.Index;
        var work = repo.WorkTree(index);
        var differing = Compare(head, target).Select(c => c.Name).ToList();
        var changed = differing.Where(n => (index.GetValueOrDefault(n) != head.GetValueOrDefault(n) || work.GetValueOrDefault(n) != index.GetValueOrDefault(n))
            && index.ContainsKey(n) && work.GetValueOrDefault(n) != target.GetValueOrDefault(n)).ToList();
        var inTheWay = differing.Where(n => !index.ContainsKey(n) && work.TryGetValue(n, out var there) && there != target.GetValueOrDefault(n)).ToList();
        if (changed.Count > 0 || inTheWay.Count > 0)
        {
            var what = changed.Count > 0 ? "Your local changes to the following files" : "The following untracked working tree files";
            var advice = changed.Count > 0 ? "Please commit your changes or stash them" : "Please move or remove them";
            var before = doing == "merge" ? "before you merge" : "before you switch branches";
            return Fail($"error: {what} would be overwritten by {doing}:\n" + string.Concat((changed.Count > 0 ? changed : inTheWay).Select(n => $"\t{n}\n"))
                + $"{advice} {before}.\nAborting");
        }
        foreach (var name in differing)
        {
            var entry = target.GetValueOrDefault(name);
            repo.Put(name, entry);
            if (entry is null) index.Remove(name);
            else index[name] = entry;
        }
        repo.Index = index;
        return null;
    }

    /// <summary>Puts "theirs" together with the current commit, taking "base" as where both started.</summary>
    private static (SortedDictionary<string, GitEntry> Files, Dictionary<string, string> Marked, List<string> Unmerged, string Said) ThreeWay(
        SimGitRepo repo, SortedDictionary<string, GitEntry> start, SortedDictionary<string, GitEntry> ours, SortedDictionary<string, GitEntry> theirs, string theirName)
    {
        var files = new SortedDictionary<string, GitEntry>(ours, StringComparer.Ordinal);
        var marked = new Dictionary<string, string>(StringComparer.Ordinal);
        var unmerged = new List<string>();
        var said = new StringBuilder();
        foreach (var name in start.Keys.Union(theirs.Keys).Union(ours.Keys).Order(StringComparer.Ordinal))
        {
            var (was, mine, other) = (start.GetValueOrDefault(name), ours.GetValueOrDefault(name), theirs.GetValueOrDefault(name));
            if (mine == other || other == was) continue;
            if (mine == was)
            {
                if (other is null) files.Remove(name);
                else files[name] = other;
            }
            else if (mine is null || other is null)
            {
                var deleted = mine is null ? "HEAD" : theirName;
                var modified = mine is null ? theirName : "HEAD";
                said.Append($"CONFLICT (modify/delete): {name} deleted in {deleted} and modified in {modified}.  Version {modified} of {name} left in tree.\n");
                unmerged.Add($"{(mine is null ? "DU" : "UD")} {name}");
                if (mine is null) marked[name] = repo.Blob(other!.Blob);
            }
            else
            {
                said.Append($"Auto-merging {name}\n");
                var (text, clash) = SimGitDiff.Merge(was is null ? "" : repo.Blob(was.Blob), repo.Blob(mine.Blob), repo.Blob(other.Blob), "HEAD", theirName);
                var mode = mine.Mode == was?.Mode ? other.Mode : mine.Mode;
                if (clash)
                {
                    said.Append($"CONFLICT ({(was is null ? "add/add" : "content")}): Merge conflict in {name}\n");
                    unmerged.Add($"{(was is null ? "AA" : "UU")} {name}");
                    marked[name] = text;
                }
                else files[name] = new GitEntry(mode, repo.Store(text));
            }
        }
        return (files, marked, unmerged, said.ToString());
    }

    // Leaves a half-done merge for the person to finish: the clean parts staged, the rest marked in the files.
    private static void LeaveConflicts(SimGitRepo repo, SortedDictionary<string, GitEntry> files, Dictionary<string, string> marked, List<string> unmerged,
        SortedDictionary<string, GitEntry> theirs)
    {
        foreach (var (name, text) in marked) repo.Write(name, text);
        repo.Unmerged = unmerged;
        repo.Set("clashed", string.Concat(unmerged.Select(u => $"#\t{u[3..]}\n")));
        repo.Set("merge_tree", repo.Save(theirs, [], "merge <merge>", DateTimeOffset.UnixEpoch, "merge").Tree + "\n");
    }

    private Result GitMerge(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        if (args is ["--abort"])
        {
            if (repo.Get("MERGE_HEAD") is null) return Fatal("There is no merge to abort (MERGE_HEAD missing).");
            Abandon(repo);
            return new Result("");
        }
        if (args is ["--continue"]) return repo.Get("MERGE_HEAD") is null ? Fatal("There is no merge in progress (MERGE_HEAD missing).") : GitCommitNow(git, []);
        var own = args.Remove("--no-ff");
        var onlyForward = args.Remove("--ff-only");
        args.Remove("--no-edit");
        string? message = null;
        var at = args.IndexOf("-m");
        if (at >= 0 && at + 1 < args.Count) { message = args[at + 1]; args.RemoveRange(at, 2); }
        if (args.Count != 1 || args[0].StartsWith('-')) return Fail("git: the simulated server only has git merge BRANCH, with --no-ff, --ff-only, -m, --abort and --continue", 129);
        if (repo.Unmerged.Count > 0)
            return new Result("", 128, "error: Merging is not possible because you have unmerged files.\nhint: Fix them up in the work tree, and then use 'git add/rm <file>'\n"
                + "hint: as appropriate to mark resolution and make a commit.\nfatal: Exiting because of an unresolved conflict.\n");
        if (repo.Get("MERGE_HEAD") is not null) return Fatal("You have not concluded your merge (MERGE_HEAD exists).\nPlease, commit your changes before you merge.");
        var name = args[0];
        if (repo.Find(name) is not { } id || repo.Commit(id) is not { } theirs) return Fail($"merge: {name} - not something we can merge");
        var head = repo.HeadId;
        var mineBefore = head is null ? [] : repo.History(head);
        if (mineBefore.Any(c => c.Id == id)) return new Result("Already up to date.\n");
        var reached = repo.History(id).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var start = mineBefore.FirstOrDefault(c => reached.Contains(c.Id));
        if (head is not null && start is null) return Fatal("refusing to merge unrelated histories");
        var before = repo.HeadTree;
        var forward = start?.Id == head && !own;
        if (forward)
        {
            if (Move(repo, repo.Tree(theirs.Tree), "merge") is { } blocked) return blocked;
            repo.MoveHead(id);
            var now = repo.Tree(theirs.Tree);
            return new Result((head is null ? "" : $"Updating {head[..7]}..{id[..7]}\nFast-forward\n") + Stat(repo, before, now) + Modes(before, now));
        }
        if (onlyForward) return Fatal("Not possible to fast-forward, aborting.");
        var (who, refused) = Identity(git);
        if (refused is not null) return refused;
        if (Compare(before, repo.Index).Count > 0)
            return Fail("error: Your local changes to the following files would be overwritten by merge:\n"
                + string.Concat(Compare(before, repo.Index).Select(c => $"  {c.Name}\n")) + "Merge with strategy ort failed.", 2);
        var (files, marked, unmerged, said) = ThreeWay(repo, repo.Tree(start!.Tree), before, repo.Tree(theirs.Tree), name);
        // The files in question are first given their clean result, which refuses over uncommitted work.
        var clean = new SortedDictionary<string, GitEntry>(files, StringComparer.Ordinal);
        foreach (var path in marked.Keys) clean[path] = new GitEntry("100644", repo.Store(marked[path]));
        if (Move(repo, clean, "merge") is { } overwritten) return overwritten;
        var kind = repo.BranchId(name) is not null ? $"branch '{name}'" : $"commit '{name}'";
        message ??= $"Merge {kind}" + (repo.Branch is null or "master" or "main" ? "" : $" into {repo.Branch}");
        if (unmerged.Count > 0)
        {
            var index = repo.Index;
            foreach (var path in marked.Keys)
                if (before.TryGetValue(path, out var mine)) index[path] = mine;
                else index.Remove(path);
            repo.Index = index;
            repo.Set("MERGE_HEAD", id + "\n");
            repo.Set("MERGE_MSG", message + "\n");
            LeaveConflicts(repo, files, marked, unmerged, repo.Tree(theirs.Tree));
            return new Result(said + "Automatic merge failed; fix conflicts and then commit the result.\n", 1);
        }
        var commit = repo.Save(files, [head!, id], who!, GitNow(), message);
        repo.MoveHead(commit.Id);
        return new Result(said + "Merge made by the 'ort' strategy.\n" + Stat(repo, before, files) + Modes(before, files));
    }

    // Puts the index and the files a merge touched back to the last commit.
    private static void Abandon(SimGitRepo repo)
    {
        var head = repo.HeadTree;
        var index = repo.Index;
        foreach (var name in Compare(head, index).Select(c => c.Name).Union(UnmergedOf(repo).Select(u => u.Name)).ToList())
        {
            var was = head.GetValueOrDefault(name);
            repo.Put(name, was);
            if (was is null) index.Remove(name);
            else index[name] = was;
        }
        repo.Index = index;
        EndMerge(repo);
    }

    private Result GitRevert(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        if (args is ["--abort"] or ["--continue"])
        {
            if (repo.Get("REVERT_HEAD") is null) return new Result("", 128, "error: no cherry-pick or revert in progress\nfatal: revert failed\n");
            if (args[0] == "--continue") return GitCommitNow(git, []);
            Abandon(repo);
            return new Result("");
        }
        args.Remove("--no-edit");
        if (args.Count != 1 || args[0].StartsWith('-')) return Fail("git: the simulated server only has git revert COMMIT, with --no-edit, --abort and --continue", 129);
        if (repo.Find(args[0]) is not { } id || repo.Commit(id) is not { } commit) return Fatal($"bad revision '{args[0]}'");
        if (commit.Parents.Count > 1) return new Result("", 128, $"error: commit {id} is a merge but no -m option was given.\nfatal: revert failed\n");
        var (who, refused) = Identity(git);
        if (refused is not null) return refused;
        var before = repo.HeadTree;
        var earlier = TreeBefore(repo, commit);
        var (files, marked, unmerged, said) = ThreeWay(repo, repo.Tree(commit.Tree), before, earlier, $"parent of {commit.Short} ({commit.Subject})");
        var clean = new SortedDictionary<string, GitEntry>(files, StringComparer.Ordinal);
        foreach (var path in marked.Keys) clean[path] = new GitEntry("100644", repo.Store(marked[path]));
        if (Compare(before, repo.Index).Count > 0 || Move(repo, clean, "merge") is not null)
            return new Result("", 128, "error: your local changes would be overwritten by revert.\nhint: commit your changes or stash them to proceed.\nfatal: revert failed\n");
        var message = $"Revert \"{commit.Subject}\"\n\nThis reverts commit {id}.";
        if (unmerged.Count > 0)
        {
            var index = repo.Index;
            foreach (var path in marked.Keys)
                if (before.TryGetValue(path, out var mine)) index[path] = mine;
                else index.Remove(path);
            repo.Index = index;
            repo.Set("REVERT_HEAD", id + "\n");
            repo.Set("MERGE_MSG", message + "\n");
            LeaveConflicts(repo, files, marked, unmerged, earlier);
            return new Result(said, 1, $"error: could not revert {commit.Short}... {commit.Subject}\nhint: After resolving the conflicts, mark them with\n"
                + "hint: \"git add/rm <pathspec>\", then run\nhint: \"git revert --continue\".\nhint: You can instead skip this commit with \"git revert --skip\".\nhint: To abort and get back to the state before \"git revert\",\nhint: run \"git revert --abort\".\n");
        }
        if (Compare(before, files).Count == 0) return new Result(LongStatus(git, StateOf(repo)), 1);
        var made = repo.Save(files, [repo.HeadId!], who!, GitNow(), message);
        repo.MoveHead(made.Id);
        return new Result(Committed(repo, made, before, dated: true));
    }

    private Result GitReset(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var hard = args.Remove("--hard");
        var soft = args.Remove("--soft");
        var mixed = args.Remove("--mixed");
        args.Remove("--");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git reset with --soft, --mixed and --hard, not {option}", 129);
        var name = args.Count > 0 && repo.Find(args[0]) is not null ? args[0] : null;
        var paths = args.Skip(name is null ? 0 : 1).ToList();
        if (paths.Count > 0)
        {
            if (hard || soft) return Fatal($"Cannot do {(hard ? "hard" : "soft")} reset with paths.");
            if (paths.FirstOrDefault(p => InRepo(git, p) is not { } spec || !repo.Index.Keys.Union(repo.HeadTree.Keys).Any(n => Under(n, spec))) is { } unknown)
                return Fatal($"ambiguous argument '{unknown}': unknown revision or path not in the working tree.");
            var one = GitRestore(git, ["--staged", .. paths]);
            return one.Code != 0 ? one : new Result(Unstaged(repo));
        }
        var id = name is null ? repo.HeadId : repo.Find(name);
        var target = id is not null && repo.Commit(id) is { } commit ? repo.Tree(commit.Tree) : new(StringComparer.Ordinal);
        if (soft && repo.Get("MERGE_HEAD") is not null) return Fatal("Cannot do a soft reset in the middle of a merge.");
        if (hard)
        {
            var index = repo.Index;
            foreach (var path in index.Keys.Union(repo.HeadTree.Keys).Union(target.Keys).Union(UnmergedOf(repo).Select(u => u.Name)).ToList())
                repo.Put(path, target.GetValueOrDefault(path));
        }
        if (id is not null) repo.MoveHead(id);
        if (soft) return new Result("");
        repo.Index = target;
        EndMerge(repo);
        return new Result(hard ? id is null ? "" : $"HEAD is now at {id[..7]} {repo.Commit(id)!.Subject}\n" : mixed || !soft ? Unstaged(repo) : "");
    }

    private static string Unstaged(SimGitRepo repo)
    {
        var changed = StateOf(repo).Unstaged;
        return changed.Count == 0 ? "" : "Unstaged changes after reset:\n" + string.Concat(changed.Select(c => $"{c.Kind}\t{c.Name}\n"));
    }
}
