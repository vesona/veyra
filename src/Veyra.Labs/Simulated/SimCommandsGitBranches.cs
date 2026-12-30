using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Branches, and moving between commits: branch, switch, checkout, merge, revert and reset.</summary>
public sealed partial class SimCommands
{
    private static bool BranchName(string name) =>
        name.Length > 0 && name[0] is not ('-' or '.' or '/') && name[^1] is not ('.' or '/') && !name.Contains("..", StringComparison.Ordinal)
        && !name.Any(c => char.IsWhiteSpace(c) || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\') && name != "HEAD";

    private static Result? CreateBranch(SimGitRepo repo, string name, string start, bool replace = false)
    {
        if (!BranchName(name)) return Fatal($"'{name}' is not a valid branch name");
        if (repo.BranchId(name) is not null && !replace) return Fatal($"a branch named '{name}' already exists");
        if (repo.Find(start) is not { } id) return Fatal($"not a valid object name: '{(start == "HEAD" ? repo.Branch : start)}'");
        repo.SetRef("refs/heads/" + name, id, $"branch: {(replace ? "Reset to" : "Created from")} {start}");
        return null;
    }

    private Result GitSwitch(GitWork git, string command, List<string> args)
    {
        var repo = git.Repo;
        var checkout = command == "checkout";
        // With "--", what follows are files: "git checkout main -- file" takes them from there.
        if (checkout && args.IndexOf("--") is >= 0 and var dashes)
        {
            var back = RestoreFrom(git, dashes == 0 ? null : args[0], args[(dashes + 1)..]);
            return back.Code == 0 ? back with { Error = "" } : back;
        }
        if (checkout && args is ["--ours" or "--theirs", .. var sided]) return TakeSide(git, args[0], sided);
        // "-qc" is "-q -c".
        if (args.FindIndex(a => a is "-qc" or "-qb" or "-qC" or "-qB") is >= 0 and var joined) { args[joined] = "-" + args[joined][2]; args.Add("-q"); }
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        var replace = args.Count > 0 && args[0] == (checkout ? "-B" : "-C");
        var create = replace || args.Count > 0 && (args[0] == (checkout ? "-b" : "-c") || args[0] == "--create");
        if (create) args = args[1..];
        var detach = args.Remove("--detach") | (!checkout && args.Remove("-d"));
        var follow = args.Remove("--track") | args.Remove("-t");
        var alone = args.Remove("--no-track");
        if (args.Count == 0 || args[0].StartsWith('-') && args[0] != "-" || args.Count > (create ? 2 : 1))
            return checkout && args.Count > 1 && !create ? repo.Find(args[0]) is null ? RestoreFrom(git, null, args) : RestoreFrom(git, args[0], args[1..])
                : Fail($"git: the simulated server only has git {command} with a branch, or {(checkout ? "-b" : "-c")} NAME", 129);
        var name = args[0];
        var start = args.Count > 1 ? args[1] : "HEAD";
        if (name == "-")
        {
            if (repo.Moves("HEAD").Select(m => LeftBranch().Match(m.Why)).FirstOrDefault(m => m.Success) is not { } left_)
                return checkout ? new Result("", 1, "error: pathspec '-' did not match any file(s) known to git\n") : Fatal("invalid reference: @{-1}");
            name = left_.Groups[1].Value;
        }
        if (!checkout && repo.Get("rebase-merge/onto") is not null) return Fatal("cannot switch branch while rebasing\nConsider \"git rebase --quit\" or \"git worktree add\".");
        if (repo.Unmerged.Count > 0)
            return new Result(string.Concat(UnmergedOf(repo).Select(u => $"{u.Name}: needs merge\n")), 1, "error: you need to resolve your current index first\n");
        // "git switch -t origin/x", and "git switch x" for a branch only the server has: a new branch that follows it.
        if (follow && !create && repo.RemoteBranches.Contains(name)) (create, start, name) = (true, name, name[(name.IndexOf('/') + 1)..]);
        else if (!create && !detach && repo.BranchId(name) is null && repo.Find(name) is null
            && repo.RemoteBranches.Where(b => b[(b.IndexOf('/') + 1)..] == name).ToList() is [var only])
            (create, start) = (true, only);
        var known = "";
        if (create)
        {
            if (repo.HeadId is null && args.Count == 1 && start == "HEAD")
            {
                if (!BranchName(name)) return Fatal($"'{name}' is not a valid branch name");
                repo.Attach(name);
                return new Result("", 0, quiet ? "" : $"Switched to a new branch '{name}'\n");
            }
            if (replace && repo.BranchId(name) is not null) known = "reset";
            if (repo.Find(start) is null) return checkout || start != "HEAD" ? Fatal(checkout ? $"'{start}' is not a commit and a branch '{name}' cannot be created from it" : $"invalid reference: {start}") : Fatal($"invalid reference: {start}");
            if (!BranchName(name)) return Fatal($"'{name}' is not a valid branch name");
            if (repo.BranchId(name) is not null && !replace) return Fatal($"a branch named '{name}' already exists");
        }
        var isBranch = create || repo.BranchId(name) is not null && !detach;
        if (!isBranch && repo.Find(name) is null)
        {
            if (checkout && InRepo(git, name) is { } spec && repo.Index.Keys.Any(k => Under(k, spec))) return RestoreFrom(git, null, args);
            return checkout ? new Result("", 1, $"error: pathspec '{name}' did not match any file(s) known to git\n") : Fatal($"invalid reference: {name}");
        }
        if (!isBranch && !checkout && !detach)
            return Fatal($"a branch is expected, got {(repo.FullName(name) is { } full && full.StartsWith("refs/remotes/", StringComparison.Ordinal) ? "remote branch" : repo.FullName(name)?.StartsWith("refs/tags/", StringComparison.Ordinal) == true ? "tag" : "commit")} '{name}'\nhint: If you want to detach HEAD at the commit, try again with the --detach option.");
        if (!checkout && Halfway(repo) is { } doing)
            return Fatal($"cannot switch branch {doing}");
        if (isBranch && !create && name == repo.Branch) return new Result(quiet ? "" : Standing(repo), 0, quiet ? "" : $"Already on '{name}'\n");
        var id = repo.Find(create ? start : name)!;
        var left = repo.Branch is null && repo.HeadId is { } was && was != id ? $"Previous HEAD position was {was[..7]} {repo.Commit(was)!.Subject}\n" : "";
        var carried = Compare(repo.HeadTree, repo.WorkTree(repo.Index)).Where(c => repo.Index.ContainsKey(c.Name) || c.Kind == 'D').ToList();
        if (Move(repo, repo.Commit(id) is { } commit ? repo.Tree(commit.Tree) : new(StringComparer.Ordinal), "checkout") is { } blocked) return blocked;
        var from = repo.Branch ?? repo.HeadId ?? "";
        var before = repo.HeadId;
        var tracking = "";
        if (create)
        {
            CreateBranch(repo, name, start, replace);
            // A branch made from one of the server's follows it, unless told otherwise.
            if (!alone && repo.FullName(start) is { } full && full.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                var there = full[13..];
                repo.Follow(name, there[..there.IndexOf('/')], there[(there.IndexOf('/') + 1)..]);
                tracking = $"branch '{name}' set up to track '{there}'.\n";
            }
        }
        if (isBranch) repo.Attach(name);
        else repo.Set("HEAD", id + "\n");
        repo.Note("HEAD", before, id, $"checkout: moving from {from} to {name}");
        var kept = string.Concat(carried.Where(c => repo.Index.GetValueOrDefault(c.Name) != repo.HeadTree.GetValueOrDefault(c.Name)
            || repo.WorkTree(repo.Index).GetValueOrDefault(c.Name) != repo.Index.GetValueOrDefault(c.Name)).Select(c => $"{c.Kind}\t{c.Name}\n"));
        var note = isBranch || detach ? "" : $"Note: switching to '{name}'.\n\nYou are in 'detached HEAD' state. You can look around, make experimental\n"
            + "changes and commit them, and you can discard any commits you make in this\nstate without impacting any branches by switching back to a branch.\n\n"
            + "If you want to create a new branch to retain commits you create, you may\ndo so (now or later) by using -c with the switch command. Example:\n\n"
            + "  git switch -c <new-branch-name>\n\nOr undo this operation with:\n\n  git switch -\n\n"
            + "Turn off this advice by setting config variable advice.detachedHead to false\n\n";
        var said = !isBranch ? $"{note}HEAD is now at {id[..7]} {repo.Commit(id)!.Subject}\n"
            : known.Length > 0 ? $"Reset branch '{name}'\n" : create ? $"Switched to a new branch '{name}'\n" : $"Switched to branch '{name}'\n";
        return quiet ? new Result("") : new Result(kept + tracking + (create || !isBranch ? "" : Standing(repo)), 0, left + said);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\Acheckout: moving from (\S+) to ")]
    private static partial System.Text.RegularExpressions.Regex LeftBranch();

    // What "git switch" will not leave half done.
    private static string? Halfway(SimGitRepo repo) =>
        repo.Get("MERGE_HEAD") is not null ? "while merging\nConsider \"git merge --quit\" or \"git worktree add\"."
        : repo.Get("rebase-merge/onto") is not null ? "while rebasing\nConsider \"git rebase --quit\" or \"git worktree add\"."
        : repo.Get("CHERRY_PICK_HEAD") is not null ? "while cherry-picking\nConsider \"git cherry-pick --quit\" or \"git worktree add\"."
        : repo.Get("REVERT_HEAD") is not null ? "while reverting\nConsider \"git revert --quit\" or \"git worktree add\"." : null;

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
    internal static (SortedDictionary<string, GitEntry> Files, Dictionary<string, string> Marked, List<string> Unmerged, string Said) ThreeWay(
        SimGitRepo repo, SortedDictionary<string, GitEntry> start, SortedDictionary<string, GitEntry> ours, SortedDictionary<string, GitEntry> theirs, string theirName, string ourName = "HEAD")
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
                var deleted = mine is null ? ourName : theirName;
                var modified = mine is null ? theirName : ourName;
                said.Append($"CONFLICT (modify/delete): {name} deleted in {deleted} and modified in {modified}.  Version {modified} of {name} left in tree.\n");
                unmerged.Add($"{(mine is null ? "DU" : "UD")} {name}");
                if (mine is null) marked[name] = repo.Blob(other!.Blob);
            }
            else
            {
                said.Append($"Auto-merging {name}\n");
                var (text, clash) = SimGitDiff.Merge(was is null ? "" : repo.Blob(was.Blob), repo.Blob(mine.Blob), repo.Blob(other.Blob), ourName, theirName);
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
        foreach (var (name, text) in marked) repo.Write(name, text, theirs.GetValueOrDefault(name)?.Mode == "100755" ? "100755" : "100644");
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
        var how = new MergeHow { Own = args.Remove("--no-ff"), OnlyForward = args.Remove("--ff-only"), Squash = args.Remove("--squash"), NoCommit = args.Remove("--no-commit") };
        args.Remove("--no-edit");
        args.Remove("--ff");
        var at = args.IndexOf("-m");
        if (at >= 0 && at + 1 < args.Count) { how = how with { Message = args[at + 1] }; args.RemoveRange(at, 2); }
        // Without a name, the branch this one follows.
        if (args.Count == 0 && repo.Branch is { } here) args = repo.Upstream(here) is { } follows ? [follows.Ref[13..]] : [];
        if (args.Count == 0) return Fatal("No remote for the current branch.");
        if (args.Count != 1 || args[0].StartsWith('-')) return Fail("git: the simulated server only has git merge BRANCH, with --no-ff, --ff-only, --squash, --no-commit, -m, --abort and --continue", 129);
        var name = args[0];
        if (repo.Find(name) is not { } id || repo.Commit(id) is null) return Fail($"merge: {name} - not something we can merge");
        var full = repo.FullName(name) ?? "";
        var kind = full.StartsWith("refs/heads/", StringComparison.Ordinal) ? $"branch '{name}'" : full.StartsWith("refs/remotes/", StringComparison.Ordinal) ? $"remote-tracking branch '{name}'"
            : full.StartsWith("refs/tags/", StringComparison.Ordinal) ? $"tag '{name}'" : $"commit '{name}'";
        return Join(git, id, name, how with { Message = how.Message ?? MergeMessage(repo, kind) }, $"merge {name}");
    }

    /// <summary>How a merge is wanted. Own: with a commit of its own even where none is needed.</summary>
    private sealed record MergeHow
    {
        public bool Own { get; init; }
        public bool OnlyForward { get; init; }
        public bool Squash { get; init; }
        public bool NoCommit { get; init; }
        public string? Message { get; init; }
    }

    private static string MergeMessage(SimGitRepo repo, string what) => $"Merge {what}" + (repo.Branch is null or "master" or "main" ? "" : $" into {repo.Branch}");

    /// <summary>Brings a commit and what is behind it into the current branch: what "merge" and "pull" do.</summary>
    private Result Join(GitWork git, string id, string name, MergeHow how, string why)
    {
        var repo = git.Repo;
        if (repo.Unmerged.Count > 0)
            return new Result("", 128, "error: Merging is not possible because you have unmerged files.\nhint: Fix them up in the work tree, and then use 'git add/rm <file>'\n"
                + "hint: as appropriate to mark resolution and make a commit.\nfatal: Exiting because of an unresolved conflict.\n");
        if (repo.Get("MERGE_HEAD") is not null) return Fatal("You have not concluded your merge (MERGE_HEAD exists).\nPlease, commit your changes before you merge.");
        var theirs = repo.Commit(id)!;
        var head = repo.HeadId;
        if (repo.Holds(head, id)) return new Result("Already up to date.\n");
        var start = head is null ? null : repo.MeetingPoint(head, id);
        if (head is not null && start is null) return Fatal("refusing to merge unrelated histories");
        var before = repo.HeadTree;
        var now = repo.Tree(theirs.Tree);
        if (start == head && !how.Own)
        {
            if (Move(repo, now, "merge") is { } blocked) return head is null ? blocked : blocked with { Output = $"Updating {head[..7]}..{id[..7]}\n" };
            if (head is not null) repo.Set("ORIG_HEAD", head + "\n");
            if (!how.Squash) repo.MoveHead(id, $"{why}: Fast-forward");
            return new Result((head is null ? "" : $"Updating {head[..7]}..{id[..7]}\nFast-forward\n") + (how.Squash ? "Squash commit -- not updating HEAD\n" : "") + Stat(repo, before, now) + Modes(before, now));
        }
        if (how.OnlyForward)
            return new Result("", 128, "hint: Diverging branches can't be fast-forwarded, you need to either:\nhint: \nhint: \tgit merge --no-ff\nhint: \nhint: or:\nhint: \nhint: \tgit rebase\nhint: \n"
                + "hint: Disable this message with \"git config advice.diverging false\"\nfatal: Not possible to fast-forward, aborting.\n");
        var (who, refused) = Identity(git);
        if (refused is not null) return refused;
        if (Compare(before, repo.Index).Count > 0)
            return Fail("error: Your local changes to the following files would be overwritten by merge:\n"
                + string.Concat(Compare(before, repo.Index).Select(c => $"  {c.Name}\n")) + "Merge with strategy ort failed.", 2);
        var (files, marked, unmerged, said) = ThreeWay(repo, repo.Tree(repo.Commit(start!)!.Tree), before, now, name);
        if (Move(repo, WithMarks(repo, files, marked, before, now), "merge") is { } overwritten) return overwritten with { Error = overwritten.Error + "Merge with strategy ort failed.\n", Code = 2 };
        repo.Set("ORIG_HEAD", head + "\n");
        if (unmerged.Count > 0)
        {
            KeepOurs(repo, marked.Keys, before);
            if (!how.Squash) repo.Set("MERGE_HEAD", id + "\n");
            repo.Set("MERGE_MSG", how.Message + "\n");
            LeaveConflicts(repo, files, marked, unmerged, now);
            return new Result(said + (how.Squash ? "Squash commit -- not updating HEAD\n" : "") + "Automatic merge failed; fix conflicts and then commit the result.\n", 1);
        }
        if (how.Squash) return new Result(said + "Squash commit -- not updating HEAD\nAutomatic merge went well; stopped before committing as requested\n");
        if (how.NoCommit)
        {
            repo.Set("MERGE_HEAD", id + "\n");
            repo.Set("MERGE_MSG", how.Message + "\n");
            return new Result(said + "Automatic merge went well; stopped before committing as requested\n");
        }
        var commit = repo.Save(files, [head!, id], who!, GitNow(), how.Message!);
        repo.MoveHead(commit.Id, $"{why}: Merge made by the 'ort' strategy.");
        return new Result(said + "Merge made by the 'ort' strategy.\n" + Stat(repo, before, files) + Modes(before, files));
    }

    // The files of a merge, with those that clashed as they are left for a person: with both sides marked.
    private static SortedDictionary<string, GitEntry> WithMarks(SimGitRepo repo, SortedDictionary<string, GitEntry> files, Dictionary<string, string> marked,
        SortedDictionary<string, GitEntry> ours, SortedDictionary<string, GitEntry> theirs)
    {
        var all = new SortedDictionary<string, GitEntry>(files, StringComparer.Ordinal);
        foreach (var (path, text) in marked) all[path] = new GitEntry((ours.GetValueOrDefault(path) ?? theirs.GetValueOrDefault(path))?.Mode ?? "100644", repo.Store(text));
        return all;
    }

    private static void KeepOurs(SimGitRepo repo, IEnumerable<string> paths, SortedDictionary<string, GitEntry> ours)
    {
        var index = repo.Index;
        foreach (var path in paths)
            if (ours.TryGetValue(path, out var mine)) index[path] = mine;
            else index.Remove(path);
        repo.Index = index;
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

    private Result GitReset(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var hard = args.Remove("--hard");
        var soft = args.Remove("--soft");
        var mixed = args.Remove("--mixed");
        var quietly = args.Remove("-q") | args.Remove("--quiet");
        args.Remove("--");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git reset with --soft, --mixed and --hard, not {option}", 129);
        var name = args.Count > 0 && repo.Find(args[0]) is not null ? args[0] : null;
        var paths = args.Skip(name is null ? 0 : 1).ToList();
        if (paths.Count > 0)
        {
            if (hard || soft) return Fatal($"Cannot do {(hard ? "hard" : "soft")} reset with paths.");
            if (paths.FirstOrDefault(p => InRepo(git, p) is not { } spec || !repo.Index.Keys.Union(repo.HeadTree.Keys).Any(n => Under(n, spec))) is { } unknown)
                return Fatal($"ambiguous argument '{unknown}': unknown revision or path not in the working tree.");
            var one = GitRestore(git, [.. name is null ? (string[])[] : ["--source=" + name], "--staged", .. paths]);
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
        if (id is not null)
        {
            if (repo.HeadId is { } was) repo.Set("ORIG_HEAD", was + "\n");
            repo.MoveHead(id, $"reset: moving to {name ?? "HEAD"}");
        }
        if (soft) return new Result("");
        repo.Index = target;
        EndMerge(repo);
        if (quietly) return new Result("");
        return new Result(hard ? id is null ? "" : $"HEAD is now at {id[..7]} {repo.Commit(id)!.Subject}\n" : mixed || !soft ? Unstaged(repo) : "");
    }

    private static string Unstaged(SimGitRepo repo)
    {
        var changed = StateOf(repo).Unstaged;
        return changed.Count == 0 ? "" : "Unstaged changes after reset:\n" + string.Concat(changed.Select(c => $"{c.Kind}\t{c.Name}\n"));
    }
}
