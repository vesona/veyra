using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Doing changes again somewhere else, or undoing them: cherry-pick, revert, rebase and stash.</summary>
public sealed partial class SimCommands
{
    /// <summary>What a change left behind: its files, or what a person has to settle.</summary>
    private sealed record Replayed(SortedDictionary<string, GitEntry> Files, bool Clash, string Said, Result? Blocked = null);

    // Applies the change from one set of files to another onto the current commit. A clash is left in the folder.
    private static Replayed Replay(SimGitRepo repo, SortedDictionary<string, GitEntry> from, SortedDictionary<string, GitEntry> to, string toName)
    {
        var before = repo.HeadTree;
        var (files, marked, unmerged, said) = ThreeWay(repo, from, before, to, toName);
        if (Move(repo, WithMarks(repo, files, marked, before, to), "merge") is { } blocked) return new(files, false, said, blocked);
        if (unmerged.Count == 0) return new(files, false, said);
        KeepOurs(repo, marked.Keys, before);
        LeaveConflicts(repo, files, marked, unmerged, to);
        return new(files, true, said);
    }

    // Which parent of a merge counts as "before", from -m. Null with the refusal when it was needed or wrong.
    private static (GitCommit? Parent, Result? Refused) ParentFor(SimGitRepo repo, GitCommit commit, int mainline, string doing)
    {
        if (commit.Parents.Count > 1 && mainline == 0) return (null, new Result("", 128, $"error: commit {commit.Id} is a merge but no -m option was given.\nfatal: {doing} failed\n"));
        if (commit.Parents.Count < 2 && mainline > 0) return (null, new Result("", 128, $"error: mainline was specified but commit {commit.Id} is not a merge.\nfatal: {doing} failed\n"));
        if (mainline > commit.Parents.Count) return (null, new Result("", 128, $"error: commit {commit.Id} does not have parent {mainline}\nfatal: {doing} failed\n"));
        return (commit.Parents.Count == 0 ? null : repo.Commit(commit.Parents[Math.Max(mainline - 1, 0)]), null);
    }

    private static SortedDictionary<string, GitEntry> TreeOrNone(SimGitRepo repo, GitCommit? commit) => commit is null ? new(StringComparer.Ordinal) : repo.Tree(commit.Tree);

    // Takes "-m 1" or "--mainline 1" out of the arguments.
    private static int TakeMainline(List<string> args)
    {
        var at = args.FindIndex(a => a is "-m" or "--mainline");
        if (at < 0 || at + 1 >= args.Count || !int.TryParse(args[at + 1], out var mainline)) return 0;
        args.RemoveRange(at, 2);
        return mainline;
    }

    // ---- cherry-pick and revert -------------------------------------------------------------------

    private Result GitPickOrRevert(GitWork git, string command, List<string> args)
    {
        var repo = git.Repo;
        var revert = command == "revert";
        var marker = revert ? "REVERT_HEAD" : "CHERRY_PICK_HEAD";
        if (args is ["--abort" or "--continue" or "--skip" or "--quit"])
        {
            if (repo.Get(marker) is null) return new Result("", 128, $"error: no {(args[0] == "--skip" ? command : "cherry-pick or revert")} in progress\nfatal: {command} failed\n");
            if (args[0] == "--continue") return repo.Get("sequencer") is null ? GitCommitNow(git, []) : NextPicks(git, command, GitCommitNow(git, []));
            if (args[0] == "--quit") { repo.Drop(marker); repo.Drop("sequencer"); return new Result(""); }
            if (args[0] == "--abort" && repo.Get("sequencer/head") is { } start) { Abandon(repo); GitReset(git, ["-q", "--hard", start.Trim()]); }
            else Abandon(repo);
            if (args[0] == "--skip") return NextPicks(git, command, new Result(""));
            repo.Drop("sequencer");
            repo.Drop("sequencer/head");
            return new Result("");
        }
        args.Remove("--no-edit");
        var origin = args.Remove("-x");
        var leave = args.Remove("-n") | args.Remove("--no-commit");
        var mainline = TakeMainline(args);
        if (args.Count == 0 || args[0].StartsWith('-')) return Fail($"git: the simulated server only has git {command} COMMIT, with -m, -n, --no-edit, --skip, --abort and --continue", 129);
        var commits = new List<string>();
        foreach (var name in args)
            if (name.Split("..") is [var from, var to] && repo.Find(from) is { } first && repo.Find(to.Length == 0 ? "HEAD" : to) is { } last)
                commits.AddRange((revert ? repo.Beyond(last, first) : Enumerable.Reverse(repo.Beyond(last, first))).Where(c => c.Parents.Count < 2).Select(c => c.Id));
            else if (repo.Find(name) is { } id) commits.Add(id);
            else return Fatal($"bad revision '{name}'");
        if (Identity(git).Refused is { } refused) return refused;
        if (Compare(repo.HeadTree, repo.Index).Count > 0 && !leave)
            return new Result("", 128, $"error: your local changes would be overwritten by {command}.\nhint: commit your changes or stash them to proceed.\nfatal: {command} failed\n");
        if (commits.Count > 1) repo.Set("sequencer/head", repo.HeadId + "\n");
        return PickAll(git, command, commits, mainline, origin, leave);
    }

    private Result PickAll(GitWork git, string command, List<string> commits, int mainline, bool origin, bool leave)
    {
        var output = "";
        for (var i = 0; i < commits.Count; i++)
        {
            var one = PickOne(git, command, commits[i], mainline, origin, leave);
            output += one.Output;
            if (one.Code == 0) continue;
            if (i + 1 < commits.Count) git.Repo.Set("sequencer", string.Join('\n', commits.Skip(i + 1)));
            return one with { Output = output };
        }
        git.Repo.Drop("sequencer");
        git.Repo.Drop("sequencer/head");
        return new Result(output);
    }

    // After a clash in a list of commits was settled, the rest of the list follows.
    private Result NextPicks(GitWork git, string command, Result first)
    {
        if (first.Code != 0) return first;
        var rest = PickAll(git, command, [.. (git.Repo.Get("sequencer") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)], 0, origin: false, leave: false);
        return rest with { Output = first.Output + rest.Output };
    }

    private Result PickOne(GitWork git, string command, string id, int mainline, bool origin, bool leave)
    {
        var repo = git.Repo;
        var revert = command == "revert";
        var commit = repo.Commit(id)!;
        var (parent, refused) = ParentFor(repo, commit, mainline, command);
        if (refused is not null) return refused;
        var (who, unknown) = Identity(git);
        if (unknown is not null) return unknown;
        var before = repo.HeadTree;
        var (old, now) = (TreeOrNone(repo, parent), repo.Tree(commit.Tree));
        var label = $"{commit.Short} ({commit.Subject})";
        var done = revert ? Replay(repo, now, old, $"parent of {label}") : Replay(repo, old, now, label);
        if (done.Blocked is { } blocked) return new Result(done.Said, 1, blocked.Error + $"fatal: {command} failed\n");
        // Undoing an undo is called a reapply since Git 2.43.
        var message = !revert ? commit.Message + (origin ? $"\n\n(cherry picked from commit {id})" : "")
            : (commit.Subject.StartsWith("Revert \"", StringComparison.Ordinal) && !commit.Subject.StartsWith("Revert \"Revert \"", StringComparison.Ordinal) ? $"Reapply {commit.Subject[7..]}" : $"Revert \"{commit.Subject}\"")
              + $"\n\nThis reverts commit {id}" + (mainline > 0 ? $", reversing\nchanges made to {parent!.Id}." : ".");
        if (leave && !done.Clash)
        {
            if (revert) repo.Set("REVERT_HEAD", id + "\n");
            repo.Set("MERGE_MSG", message + "\n");
            return new Result(done.Said);
        }
        if (done.Clash)
        {
            if (!leave) repo.Set(revert ? "REVERT_HEAD" : "CHERRY_PICK_HEAD", id + "\n");
            repo.Set("MERGE_MSG", message + "\n");
            return new Result(done.Said, 1, $"error: could not {(revert ? "revert" : "apply")} {commit.Short}... {commit.Subject}\nhint: After resolving the conflicts, mark them with\n"
                + $"hint: \"git add/rm <pathspec>\", then run\nhint: \"git {command} --continue\".\nhint: You can instead skip this commit with \"git {command} --skip\".\n"
                + $"hint: To abort and get back to the state before \"git {command}\",\nhint: run \"git {command} --abort\".\n");
        }
        if (Compare(before, done.Files).Count == 0)
        {
            if (revert) return new Result(LongStatus(git, StateOf(repo)), 1);
            repo.Set("CHERRY_PICK_HEAD", id + "\n");
            repo.Set("MERGE_MSG", message + "\n");
            return new Result(LongStatus(git, StateOf(repo)), 1, "The previous cherry-pick is now empty, possibly due to conflict resolution.\nIf you wish to commit it anyway, use:\n\n    git commit --allow-empty\n\nOtherwise, please use 'git cherry-pick --skip'\n");
        }
        var made = repo.Save(done.Files, [repo.HeadId!], who!, GitNow(), message, revert ? null : commit);
        repo.MoveHead(made.Id, $"{command}: {made.Subject}");
        repo.Drop(revert ? "REVERT_HEAD" : "CHERRY_PICK_HEAD");
        repo.Drop("MERGE_MSG");
        return new Result(done.Said + Committed(repo, made, before, dated: true));
    }

    // ---- rebase -------------------------------------------------------------------------------------

    private Result GitRebase(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var running = repo.Get("rebase-merge/onto") is not null;
        if (args is ["--continue" or "--skip" or "--abort" or "--quit"])
        {
            if (!running) return Fatal("No rebase in progress?");
            switch (args[0])
            {
                case "--abort":
                    var (home, was) = (repo.Get("rebase-merge/head-name")!.Trim(), repo.Get("rebase-merge/orig-head")!.Trim());
                    Abandon(repo);
                    GitReset(git, ["-q", "--hard", was]);
                    if (home != "HEAD") repo.Attach(home);
                    repo.Note("HEAD", repo.HeadId, was, $"rebase (abort): returning to {(home == "HEAD" ? was : "refs/heads/" + home)}");
                    EndRebase(repo);
                    return new Result("");
                case "--quit":
                    EndRebase(repo);
                    return new Result("");
                case "--skip":
                    Abandon(repo);
                    return NextOfRebase(git, "");
            }
            if (repo.Unmerged.Count > 0)
                return new Result(string.Concat(UnmergedOf(repo).Select(u => $"{u.Name}: needs merge\n")), 1, "You must edit all merge conflicts and then\nmark them as resolved using git add\n");
            var said = "";
            if (Compare(repo.HeadTree, repo.Index).Count > 0 && repo.Get("rebase-merge/stopped-sha") is { } stopped && repo.Commit(stopped.Trim()) is { } original)
            {
                var before = repo.HeadTree;
                var made = repo.Save(repo.Index, [repo.HeadId!], Identity(git).Who!, GitNow(), original.Message, original);
                repo.MoveHead(made.Id, $"rebase (continue): {made.Subject}");
                said = Committed(repo, made, before, dated: false) + "\n";
            }
            if (Compare(repo.Index, repo.WorkTree(repo.Index)).Any(c => c.Kind != 'A'))
                return new Result(said, 1, "error: cannot rebase: You have unstaged changes.\nerror: Please commit or stash them.\n");
            EndMerge(repo);
            return NextOfRebase(git, said);
        }
        if (running) return Fatal("It seems that there is already a rebase-merge directory, and\nI wonder if you are in the middle of another rebase.  If that is the\ncase, please try\n\tgit rebase (--continue | --abort | --skip)\n"
            + "If that is not the case, please\n\trm -fr \".git/rebase-merge\"\nand run me again.  I am stopping in case you still have something\nvaluable there.\n");
        if (args.Any(a => a is "-i" or "--interactive")) return Fail("git: the simulated server has no git rebase -i, because it opens no editor. git rebase BRANCH works.", 129);
        string? onto = null;
        var at = args.IndexOf("--onto");
        if (at >= 0 && at + 1 < args.Count) { onto = args[at + 1]; args.RemoveRange(at, 2); }
        var anew = args.Remove("--no-ff") | args.Remove("--force-rebase") | args.Remove("-f");
        if (args.Count > 2 || args.Any(a => a.StartsWith('-'))) return Fail("git: the simulated server only has git rebase [--onto NEW] BRANCH, with --no-ff, --continue, --skip and --abort", 129);
        if (args.Count == 2 && GitSwitch(git, "checkout", ["-q", args[1]]) is { Code: not 0 } lost) return lost;
        string name;
        if (args.Count > 0) name = args[0];
        else if (repo.Branch is { } here && repo.Upstream(here) is { } follows) name = follows.Ref[13..];
        else return Fail($"There is no tracking information for the current branch.\nPlease specify which branch you want to rebase against.\nSee git-rebase(1) for details.\n\n    git rebase '<branch>'\n\nIf you wish to set tracking information for this branch you can do so with:\n\n    git branch --set-upstream-to=<remote>/<branch> {repo.Branch}\n");
        return Rebase(git, name, onto ?? name, anew, $"rebase (start): checkout {onto ?? name}");
    }

    /// <summary>Takes the commits that only this branch has, and makes them again on top of another commit.</summary>
    private Result Rebase(GitWork git, string upstream, string onto, bool anew, string why)
    {
        var repo = git.Repo;
        if (repo.Find(upstream) is not { } limit) return Fatal($"invalid upstream '{upstream}'");
        if (repo.Find(onto) is not { } target) return Fatal($"Does not point to a valid commit '{onto}'");
        if (repo.Unmerged.Count > 0 || Compare(repo.Index, repo.WorkTree(repo.Index)).Any(c => c.Kind != 'A'))
            return new Result("", 1, "error: cannot rebase: You have unstaged changes.\n" + (Compare(repo.HeadTree, repo.Index).Count > 0 ? "error: additionally, your index contains uncommitted changes.\n" : "") + "error: Please commit or stash them.\n");
        if (Compare(repo.HeadTree, repo.Index).Count > 0) return new Result("", 1, "error: cannot rebase: Your index contains uncommitted changes.\nerror: Please commit or stash them.\n");
        if (Identity(git).Refused is { } refused) return refused;
        var head = repo.HeadId!;
        var mine = repo.Beyond(head, limit);
        if (!anew && target == limit && repo.Holds(head, limit) && mine.TrueForAll(c => c.Parents.Count < 2))
            return new Result(repo.Branch is { } current ? $"Current branch {current} is up to date.\n" : "HEAD is up to date.\n");
        // A change that is there already, under another id, is not made twice.
        var there = repo.Beyond(limit, head).Where(c => c.Parents.Count < 2).Select(c => ChangeOf(repo, c)).ToHashSet(StringComparer.Ordinal);
        var warned = "";
        var todo = new List<string>();
        foreach (var commit in Enumerable.Reverse(mine).Where(c => c.Parents.Count < 2))
            if (there.Contains(ChangeOf(repo, commit))) warned += $"warning: skipped previously applied commit {commit.Short}\n";
            else todo.Add(commit.Id);
        if (warned.Length > 0) warned += "hint: use --reapply-cherry-picks to include skipped commits\nhint: Disable this message with \"git config advice.skippedCherryPicks false\"\n";
        if (Move(repo, repo.Tree(repo.Commit(target)!.Tree), "checkout") is { } blocked) return blocked with { Error = blocked.Error + "error: could not detach HEAD\n" };
        repo.Set("ORIG_HEAD", head + "\n");
        repo.Set("rebase-merge/head-name", (repo.Branch ?? "HEAD") + "\n");
        repo.Set("rebase-merge/orig-head", head + "\n");
        repo.Set("rebase-merge/onto", target + "\n");
        repo.Set("rebase-merge/todo", string.Join('\n', todo));
        repo.Set("rebase-merge/done", "");
        repo.Set("HEAD", target + "\n");
        repo.Note("HEAD", head, target, why);
        var ran = NextOfRebase(git, "", anew);
        return ran with { Error = warned + ran.Error };
    }

    private static string ChangeOf(SimGitRepo repo, GitCommit commit)
    {
        var lines = Patch(repo, TreeBefore(repo, commit), repo.Tree(commit.Tree), _ => true).Split('\n');
        // Where a change stands in the file, and what the file was before, do not make it another change.
        return string.Join('\n', lines.Where(l => !l.StartsWith("index ", StringComparison.Ordinal)).Select(l => l.StartsWith("@@", StringComparison.Ordinal) ? "@@" : l));
    }

    private Result NextOfRebase(GitWork git, string said, bool anew = false)
    {
        var repo = git.Repo;
        List<string> Lines(string name) => [.. (repo.Get(name) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        var dropped = "";
        while (Lines("rebase-merge/todo") is [var next, .. var rest])
        {
            repo.Set("rebase-merge/todo", string.Join('\n', rest));
            repo.Set("rebase-merge/done", string.Join('\n', [.. Lines("rebase-merge/done"), next]));
            var commit = repo.Commit(next)!;
            // Where nothing came in between, the commit itself is taken over.
            if (!anew && commit.Parents.FirstOrDefault() == repo.HeadId)
            {
                if (Move(repo, repo.Tree(commit.Tree), "checkout") is { } overwritten) return overwritten;
                repo.MoveHead(commit.Id, $"rebase (pick): {commit.Subject}");
                continue;
            }
            var before = repo.HeadTree;
            var done = Replay(repo, TreeBefore(repo, commit), repo.Tree(commit.Tree), $"{commit.Short} ({commit.Subject})");
            if (done.Blocked is { } blocked) return blocked;
            said += done.Said;
            if (done.Clash)
            {
                repo.Set("rebase-merge/stopped-sha", next + "\n");
                repo.Set("MERGE_MSG", commit.Message + "\n");
                return new Result(said, 1, $"{dropped}error: could not apply {commit.Short}... {commit.Subject}\nhint: Resolve all conflicts manually, mark them as resolved with\n"
                    + "hint: \"git add/rm <conflicted_files>\", then run \"git rebase --continue\".\nhint: You can instead skip this commit: run \"git rebase --skip\".\n"
                    + $"hint: To abort and get back to the state before \"git rebase\", run \"git rebase --abort\".\nCould not apply {commit.Short}... {commit.Subject}\n");
            }
            if (Compare(before, done.Files).Count == 0)
            {
                dropped += $"dropping {commit.Id} {commit.Subject} -- patch contents already upstream\n";
                continue;
            }
            var made = repo.Save(done.Files, [repo.HeadId!], Identity(git).Who!, GitNow(), commit.Message, commit);
            repo.MoveHead(made.Id, $"rebase (pick): {made.Subject}");
        }
        var branch = repo.Get("rebase-merge/head-name")!.Trim();
        var onto = repo.Get("rebase-merge/onto")!.Trim();
        var end = repo.HeadId!;
        EndRebase(repo);
        if (branch == "HEAD") return new Result(said, 0, dropped + "Successfully rebased and updated detached HEAD.\n");
        repo.SetRef("refs/heads/" + branch, end, $"rebase (finish): refs/heads/{branch} onto {onto}");
        repo.Attach(branch);
        repo.Note("HEAD", end, end, $"rebase (finish): returning to refs/heads/{branch}");
        return new Result(said, 0, $"{dropped}Successfully rebased and updated refs/heads/{branch}.\n");
    }

    private static void EndRebase(SimGitRepo repo)
    {
        foreach (var name in (string[])["head-name", "orig-head", "onto", "todo", "done", "stopped-sha"]) repo.Drop("rebase-merge/" + name);
        EndMerge(repo);
    }

    // ---- stash -----------------------------------------------------------------------------------------

    private Result GitStash(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var what = args.Count == 0 || args[0].StartsWith('-') ? "push" : args[0];
        var rest = args.Count > 0 && args[0] == what ? args[1..] : args;
        var moves = repo.Moves("refs/stash");
        switch (what)
        {
            case "push" or "save": return StashAway(git, rest, what == "save");
            case "list": return new Result(string.Concat(moves.Select((m, i) => $"stash@{{{i}}}: {m.Why}\n")));
            case "clear":
                repo.DropRef("refs/stash");
                return new Result("");
            case "pop" or "apply" or "drop" or "show": break;
            default: return Fail($"git: the simulated server only has git stash with push, list, show, pop, apply, drop and clear, not {what}", 129);
        }
        var patch = rest.Remove("-p") | rest.Remove("--patch");
        rest.Remove("--index");
        rest.Remove("--stat");
        if (moves.Count == 0) return Fail("No stash entries found.");
        var named = rest.FirstOrDefault() ?? "0";
        var number = StashNumber().Match(named) is { Success: true } digits ? int.Parse(digits.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
        if (number < 0) return Fail($"error: {named} is not a valid reference");
        if (number >= moves.Count) return Fail($"error: stash@{{{number}}} is not a valid reference");
        var kept = repo.Commit(moves[number].To)!;
        var (start, saved) = (TreeOrNone(repo, repo.Commit(kept.Parents[0])), repo.Tree(kept.Tree));
        if (what == "show") return new Result(patch ? Patch(repo, start, saved, _ => true) : Stat(repo, start, saved));
        if (what != "drop")
        {
            var held = "";
            if (what == "pop") held = "The stash entry is kept in case you need it again.\n";
            if (repo.Unmerged.Count > 0) return new Result(string.Concat(UnmergedOf(repo).Select(u => $"{u.Name}: needs merge\n")) + held, 1);
            var beside = kept.Parents.Count > 2 ? repo.Tree(repo.Commit(kept.Parents[2])!.Tree) : new(StringComparer.Ordinal);
            var before = repo.Index;
            var (files, marked, unmerged, said) = ThreeWay(repo, start, before, saved, "Stashed changes", "Updated upstream");
            if (Compare(start, saved).Count == 0) said = "Already up to date.\n" + said;
            var work = repo.WorkTree(before);
            var clean = WithMarks(repo, files, marked, before, saved);
            // The files are written, but not staged: only new ones are added, as they were when they were put away.
            var changed = Compare(before, clean).Select(c => c.Name).ToList();
            if (changed.Where(n => work.GetValueOrDefault(n) is { } now && now != before.GetValueOrDefault(n)).ToList() is { Count: > 0 } dirty)
                return new Result(held, 1, "error: Your local changes to the following files would be overwritten by merge:\n" + string.Concat(dirty.Select(n => $"\t{n}\n")) + "Please commit your changes or stash them before you merge.\nAborting\n");
            foreach (var name in changed) repo.Put(name, clean.GetValueOrDefault(name));
            var standing = beside.Keys.Where(n => machine.Files.ContainsKey($"{repo.Root}/{n}")).ToList();
            foreach (var (name, entry) in beside.Where(b => !standing.Contains(b.Key))) repo.Put(name, entry);
            var index = repo.Index;
            foreach (var name in changed.Where(n => !before.ContainsKey(n) && !marked.ContainsKey(n))) index[name] = clean[name];
            repo.Index = index;
            if (unmerged.Count > 0)
            {
                LeaveConflicts(repo, files, marked, unmerged, saved);
                return new Result(said + LongStatus(git, StateOf(repo)) + held, 1);
            }
            if (standing.Count > 0)
                return new Result(said + LongStatus(git, StateOf(repo)) + held, 1, string.Concat(standing.Select(n => $"{n} already exists, no checkout\n")) + "error: could not restore untracked files from stash\n");
            if (what == "apply") return new Result(said + LongStatus(git, StateOf(repo)));
            return new Result(said + LongStatus(git, StateOf(repo)) + DropStash(repo, moves, number, rest.Count > 0));
        }
        return new Result(DropStash(repo, moves, number, rest.Count > 0));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\A(?:stash@\{)?(\d+)\}?\z")]
    private static partial System.Text.RegularExpressions.Regex StashNumber();

    private static string DropStash(SimGitRepo repo, List<GitMove> moves, int number, bool named)
    {
        var id = moves[number].To;
        moves.RemoveAt(number);
        repo.SetMoves("refs/stash", moves);
        if (moves.Count == 0) repo.DropRef("refs/stash");
        else repo.Set("refs/stash", moves[0].To + "\n");
        return $"Dropped {(named ? "" : "refs/")}stash@{{{number}}} ({id})\n";
    }

    private Result StashAway(GitWork git, List<string> args, bool wordsAreMessage)
    {
        var repo = git.Repo;
        var others = args.Remove("-u") | args.Remove("--include-untracked");
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        string? note = null;
        var at = args.FindIndex(a => a is "-m" or "--message");
        if (at >= 0 && at + 1 < args.Count) { note = args[at + 1]; args.RemoveRange(at, 2); }
        if (wordsAreMessage && args.Count > 0) { note = string.Join(' ', args); args = []; }
        args.Remove("--");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git stash push with -u, -m and file names, not {option}", 129);
        if (repo.HeadId is not { } head) return Fail("You do not have the initial commit yet");
        if (repo.Unmerged.Count > 0) return Fail(string.Concat(UnmergedOf(repo).Select(u => $"{u.Name}: needs merge\n")).TrimEnd());
        var (who, refused) = Identity(git);
        if (refused is not null) return refused;
        var specs = args.Select(a => InRepo(git, a) ?? "\0").ToList();
        bool Wanted(string name) => specs.Count == 0 || specs.Exists(s => Under(name, s));
        var index = repo.Index;
        var work = repo.WorkTree(index);
        var untracked = new SortedDictionary<string, GitEntry>(StringComparer.Ordinal);
        foreach (var (name, entry) in work.Where(w => !index.ContainsKey(w.Key)).ToList())
        {
            work.Remove(name);
            if (others && Wanted(name)) untracked[name] = entry with { Blob = repo.Store(repo.Contents(name)) };
        }
        var touched = Compare(repo.HeadTree, index).Concat(Compare(index, work)).Select(c => c.Name).Where(Wanted).ToHashSet(StringComparer.Ordinal);
        if (touched.Count == 0 && untracked.Count == 0) return new Result("No local changes to save\n");
        foreach (var name in work.Keys.ToList()) repo.Store(repo.Contents(name));
        var saved = new SortedDictionary<string, GitEntry>(repo.HeadTree, StringComparer.Ordinal);
        foreach (var name in touched)
            if (work.TryGetValue(name, out var now)) saved[name] = now;
            else saved.Remove(name);
        var last = repo.Commit(head)!;
        var where = $"{repo.Branch ?? "(no branch)"}: {last.Short} {last.Subject}";
        var staged = repo.Save(index, [head], who!, GitNow(), $"index on {where}");
        List<string> parents = [head, staged.Id];
        if (untracked.Count > 0) parents.Add(repo.Save(untracked, [], who!, GitNow(), $"untracked files on {where}").Id);
        var message = note is null ? $"WIP on {where}" : $"On {repo.Branch ?? "(no branch)"}: {note}";
        var stash = repo.Save(saved, parents, who!, GitNow(), message);
        repo.SetRef("refs/stash", stash.Id, message);
        foreach (var name in touched)
        {
            var was = repo.HeadTree.GetValueOrDefault(name);
            repo.Put(name, was);
            if (was is null) index.Remove(name);
            else index[name] = was;
        }
        foreach (var name in untracked.Keys) repo.Put(name, null);
        repo.Index = index;
        if (specs.Count == 0) repo.Note("HEAD", head, head, "reset: moving to HEAD");
        return new Result(quiet ? "" : $"Saved working directory and index state {message}\n");
    }
}
