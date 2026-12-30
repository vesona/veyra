using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Looking at what a repository names: branch, tag, reflog, blame and the small commands scripts use.</summary>
public sealed partial class SimCommands
{
    internal static string Section(string kind, string name) => $"{kind} \"{name}\"";

    /// <summary>How a branch stands to the one it follows, as status and switch say it. "" when it follows none.</summary>
    private static string Standing(SimGitRepo repo)
    {
        if (repo.Branch is not { } branch || repo.Upstream(branch) is not { } follows) return "";
        var name = follows.Ref[(follows.Remote == "." ? 11 : 13)..];
        if (repo.RefId(follows.Ref) is not { } there) return $"Your branch is based on '{name}', but the upstream is gone.\n  (use \"git branch --unset-upstream\" to fixup)\n";
        if (repo.HeadId is not { } head) return "";
        var (ahead, behind) = (repo.Beyond(head, there).Count, repo.Beyond(there, head).Count);
        static string Commits(int n) => n == 1 ? "1 commit" : $"{n} commits";
        if (ahead == 0 && behind == 0) return $"Your branch is up to date with '{name}'.\n";
        if (behind == 0) return $"Your branch is ahead of '{name}' by {Commits(ahead)}.\n  (use \"git push\" to publish your local commits)\n";
        if (ahead == 0) return $"Your branch is behind '{name}' by {Commits(behind)}, and can be fast-forwarded.\n  (use \"git pull\" to update your local branch)\n";
        return $"Your branch and '{name}' have diverged,\nand have {ahead} and {behind} different commits each, respectively.\n  (use \"git pull\" if you want to integrate the remote branch with yours)\n";
    }

    // "[origin/main: ahead 1, behind 2]", for branch -vv. Without the name for -v.
    private static string Track(SimGitRepo repo, string branch, bool named)
    {
        if (repo.Upstream(branch) is not { } follows) return "";
        var name = follows.Ref[(follows.Remote == "." ? 11 : 13)..];
        var parts = new List<string>();
        if (repo.RefId(follows.Ref) is not { } there) parts.Add("gone");
        else
        {
            if (repo.Beyond(repo.BranchId(branch), there).Count is > 0 and var ahead) parts.Add($"ahead {ahead}");
            if (repo.Beyond(there, repo.BranchId(branch)).Count is > 0 and var behind) parts.Add($"behind {behind}");
        }
        var state = string.Join(", ", parts);
        return named ? $"[{name}{(state.Length > 0 ? ": " + state : "")}] " : state.Length > 0 ? $"[{state}] " : "";
    }

    // ---- branch ----------------------------------------------------------------------------------

    private Result GitBranch(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var head = repo.HeadId;
        if (args is ["--show-current"]) return new Result(repo.Branch is { } current ? current + "\n" : "");
        if (args is ["-d" or "-D" or "--delete", .. var doomed] && doomed.Count > 0) return DeleteBranches(repo, doomed, args[0] == "-D");
        if (args is ["-m" or "-M" or "--move", .. var names] && names.Count is 1 or 2)
        {
            var from = names.Count == 2 ? names[0] : repo.Branch;
            var to = names[^1];
            if (!BranchName(to)) return Fatal($"'{to}' is not a valid branch name");
            if (from is null || (repo.BranchId(from) is null && from != repo.Branch)) return Fatal($"no branch named '{from}'");
            if (args[0] != "-M" && from != to && repo.BranchId(to) is not null) return Fatal($"a branch named '{to}' already exists");
            var checkedOut = from == repo.Branch;
            var follows = repo.Upstream(from);
            if (repo.BranchId(from) is { } id)
            {
                var moves = repo.Moves("refs/heads/" + from);
                repo.DropRef("refs/heads/" + from);
                repo.Set("refs/heads/" + to, id + "\n");
                repo.SetMoves("refs/heads/" + to, moves);
            }
            repo.Forget(from);
            if (follows is { } its) repo.Follow(to, its.Remote, its.Branch);
            if (checkedOut) repo.Attach(to);
            return new Result("");
        }
        // "-u origin/main", "--set-upstream-to=origin/main" and "--unset-upstream".
        var upstream = args.FindIndex(a => a is "-u" or "--set-upstream-to" || a.StartsWith("--set-upstream-to=", StringComparison.Ordinal));
        if (upstream >= 0 || args.Contains("--unset-upstream"))
        {
            var rest = args.ToList();
            string? wanted = null;
            if (upstream >= 0)
            {
                wanted = args[upstream].Contains('=') ? args[upstream][(args[upstream].IndexOf('=') + 1)..] : args.ElementAtOrDefault(upstream + 1);
                rest.RemoveRange(upstream, args[upstream].Contains('=') || wanted is null ? 1 : 2);
            }
            rest.Remove("--unset-upstream");
            var branch = rest.FirstOrDefault() ?? repo.Branch;
            if (branch is null) return Fatal("could not set upstream of HEAD to " + wanted + " when it does not point to any branch.");
            if (upstream < 0)
            {
                if (repo.Upstream(branch) is null) return Fatal($"Branch '{branch}' has no upstream information");
                repo.Forget(branch);
                return new Result("");
            }
            if (wanted is null || repo.FullName(wanted) is not { } full || repo.Find(wanted) is null)
                return Fatal($"the requested upstream branch '{wanted}' does not exist\nhint: \nhint: If you are planning on basing your work on an upstream\nhint: branch that already exists at the remote, you may need to\nhint: run \"git fetch\" to retrieve it.\nhint: \n"
                    + "hint: If you are planning to push out a new local branch that\nhint: will track its remote counterpart, you may want to use\nhint: \"git push -u\" to set the upstream config as you push.\nhint: Disable this message with \"git config advice.setUpstreamFailure false\"");
            if (repo.BranchId(branch) is null) return Fatal($"branch '{branch}' does not exist");
            if (full.StartsWith("refs/remotes/", StringComparison.Ordinal)) repo.Follow(branch, full[13..].Split('/')[0], full[(13 + full[13..].IndexOf('/') + 1)..]);
            else if (full.StartsWith("refs/heads/", StringComparison.Ordinal)) repo.Follow(branch, ".", full[11..]);
            else return Fatal($"cannot set up tracking information; starting point '{wanted}' is not a branch");
            return new Result($"branch '{branch}' set up to track '{wanted}'.\n");
        }

        // ---- the list ----
        var all = args.Remove("-a") | args.Remove("--all");
        var far = args.Remove("-r") | args.Remove("--remotes");
        var more = args.RemoveAll(a => a is "-vv") * 2 + args.RemoveAll(a => a is "-v" or "--verbose");
        foreach (var joined in args.Where(a => a is "-av" or "-avv" or "-rv" or "-rvv" or "-va" or "-vva" or "-vr").ToList())
        {
            args.Remove(joined);
            all |= joined.Contains('a');
            far |= joined.Contains('r');
            more += joined.Count(c => c == 'v');
        }
        var listing = args.Remove("--list") | args.Remove("-l") | all | far | more > 0;
        Func<string, bool> wantedOnly = _ => true;
        foreach (var filter in (string[])["--merged", "--no-merged", "--contains", "--no-contains"])
        {
            var at = args.IndexOf(filter);
            if (at < 0) continue;
            var name = args.ElementAtOrDefault(at + 1) is { } next && !next.StartsWith('-') ? next : "HEAD";
            args.RemoveRange(at, name == "HEAD" && args.ElementAtOrDefault(at + 1) != "HEAD" ? 1 : 2);
            if (repo.Find(name) is not { } mark) return Fatal($"malformed object name {name}");
            var behind = repo.History(mark).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var (earlier, not) = (wantedOnly, filter.StartsWith("--no", StringComparison.Ordinal));
            wantedOnly = id => earlier(id) && not != (filter.EndsWith("merged", StringComparison.Ordinal) ? behind.Contains(id) : repo.Holds(id, mark));
            listing = true;
        }
        if (args.Count > 0 && !listing)
        {
            var replace = args.Remove("-f") | args.Remove("--force");
            if (args.Count == 0 || args[0].StartsWith('-') || args.Count > 2) return Fail($"git: the simulated server only has git branch with -a, -r, -v, -vv, -d, -D, -m, -f, -u, --merged, --contains and --show-current, not {args.FirstOrDefault()}", 129);
            if (replace && args[0] == repo.Branch) return Fatal($"cannot force update the branch '{args[0]}' used by worktree at '{repo.Root}'");
            var start = args.Count > 1 ? args[1] : "HEAD";
            if (CreateBranch(repo, args[0], start, replace) is { } refused) return refused;
            if (repo.FullName(start) is not { } full || !full.StartsWith("refs/remotes/", StringComparison.Ordinal)) return new Result("");
            repo.Follow(args[0], full[13..].Split('/')[0], full[(13 + full[13..].IndexOf('/') + 1)..]);
            return new Result($"branch '{args[0]}' set up to track '{full[13..]}'.\n");
        }
        var rows = new List<(string Mark, string Name, string? Id, string Link, string? Branch)>();
        if (!far)
        {
            if (repo.Branch is null && head is not null)
                rows.Add(("* ", repo.Get("rebase-merge/head-name") is { } busy ? $"(no branch, rebasing {busy.Trim()})" : $"(HEAD detached at {DetachedAt(repo)})", head, "", null));
            rows.AddRange(repo.Branches.Where(b => wantedOnly(repo.BranchId(b)!)).Select(b => (b == repo.Branch ? "* " : "  ", b, repo.BranchId(b), "", (string?)b)));
        }
        if (far || all)
            foreach (var name in repo.RemoteBranches)
            {
                var link = repo.Get("refs/remotes/" + name)!.Trim() is var text && text.StartsWith("ref: refs/remotes/", StringComparison.Ordinal) ? text[18..] : "";
                if (link.Length > 0 || wantedOnly(repo.RefId("refs/remotes/" + name)!)) rows.Add(("  ", (all && !far ? "remotes/" : "") + name, link.Length > 0 ? null : repo.RefId("refs/remotes/" + name), link, null));
            }
        var wide = rows.Select(r => r.Name.Length).DefaultIfEmpty(0).Max();
        return new Result(string.Concat(rows.Select(r => r.Mark + (more == 0 || r.Link.Length > 0 ? (r.Link.Length > 0 ? $"{(more > 0 ? r.Name.PadRight(wide) : r.Name)} -> {r.Link}" : r.Name)
            : $"{r.Name.PadRight(wide)} {r.Id![..7]} {(r.Branch is { } b ? Track(repo, b, more > 1) : "")}{repo.Commit(r.Id)!.Subject}") + "\n")));
    }

    // What was checked out when HEAD left its branch: a tag or origin/main by name, anything else by its id.
    private static string DetachedAt(SimGitRepo repo)
    {
        var id = repo.HeadId ?? "";
        var to = repo.Moves("HEAD").Select(m => m.Why).FirstOrDefault(w => w.StartsWith("checkout: moving from ", StringComparison.Ordinal))?.Split(" to ")[^1];
        return to is not null && repo.FullName(to) is not null and not "HEAD" && repo.Find(to) == id ? to : id.Length > 7 ? id[..7] : id;
    }

    private static Result DeleteBranches(SimGitRepo repo, List<string> doomed, bool anyway)
    {
        var far = doomed.Remove("-r");
        var output = new StringBuilder();
        foreach (var name in doomed)
        {
            var full = (far ? "refs/remotes/" : "refs/heads/") + name;
            if (repo.RefId(full) is not { } id) return Fail($"error: {(far ? "remote-tracking " : "")}branch '{name}' not found");
            if (!far && name == repo.Branch) return Fail($"error: cannot delete branch '{name}' used by worktree at '{repo.Root}'");
            if (!far && !anyway)
            {
                // Merged means: into the branch it follows, or else into the one checked out.
                var follows = repo.Upstream(name) is { } its && repo.RefId(its.Ref) is { } there ? (its.Ref, Id: there) : ((string Ref, string Id)?)null;
                var inHead = repo.Holds(repo.HeadId, id);
                if (!(follows is { } known ? repo.Holds(known.Id, id) : inHead))
                    return Fail((follows is { } its2 && inHead ? $"warning: not deleting branch '{name}' that is not yet merged to\n         '{its2.Ref}', even though it is merged to HEAD\n" : "")
                        + $"error: the branch '{name}' is not fully merged.\nIf you are sure you want to delete it, run 'git branch -D {name}'");
                if (follows is not null && !inHead) output.Append('\u0001').Append($"warning: deleting branch '{name}' that has been merged to\n         '{follows.Value.Ref}', but not yet merged to HEAD\n").Append('\u0001');
            }
            repo.DropRef(full);
            if (!far) repo.Forget(name);
            output.Append($"Deleted {(far ? "remote-tracking " : "")}branch {name} (was {id[..7]}).\n");
        }
        // Warnings go to the other stream.
        var parts = output.ToString().Split('\u0001');
        return new Result(string.Concat(parts.Where((_, i) => i % 2 == 0)), 0, string.Concat(parts.Where((_, i) => i % 2 == 1)));
    }

    // ---- taking files from somewhere ----------------------------------------------------------------

    /// <summary>"git checkout COMMIT -- FILES" writes them and stages them. Without a commit they come from the index.</summary>
    private Result RestoreFrom(GitWork git, string? name, List<string> paths)
    {
        var repo = git.Repo;
        if (name is null)
        {
            var specs = paths.Select(p => InRepo(git, p) ?? "\0").ToList();
            if (UnmergedOf(repo).Find(u => specs.Exists(s => Under(u.Name, s))) is { Name: not null } stuck) return Fail($"error: path '{stuck.Name}' is unmerged");
            var count = specs.Sum(s => repo.Index.Keys.Count(k => Under(k, s) && repo.Index[k] != repo.WorkTree(repo.Index).GetValueOrDefault(k)));
            var back = GitRestore(git, paths);
            return back.Code != 0 ? back : back with { Error = paths.Count > 0 && count >= 0 ? $"Updated {count} path{(count == 1 ? "" : "s")} from the index\n" : "" };
        }
        if (repo.Find(name) is not { } id || repo.Commit(id) is null) return Fatal($"invalid reference: {name}");
        return GitRestore(git, ["--source=" + name, "--staged", "--worktree", .. paths]) is { Code: 0 } done ? done : new Result("", 1, $"error: pathspec '{paths.FirstOrDefault()}' did not match any file(s) known to git\n");
    }

    /// <summary>"git checkout --ours FILE" while a merge waits: that side's text, still to be added.</summary>
    private Result TakeSide(GitWork git, string side, List<string> paths)
    {
        var repo = git.Repo;
        paths.Remove("--");
        var theirs = repo.Get("merge_tree") is { } tree ? repo.Tree(tree.Trim()) : new(StringComparer.Ordinal);
        var count = 0;
        foreach (var path in paths)
        {
            var names = InRepo(git, path) is { } spec ? UnmergedOf(repo).Where(u => Under(u.Name, spec)).Select(u => u.Name).ToList() : [];
            if (names.Count == 0) return new Result("", 1, $"error: pathspec '{path}' did not match any file(s) known to git\n");
            foreach (var name in names)
            {
                if ((side == "--ours" ? repo.Index : theirs).GetValueOrDefault(name) is not { } entry) return Fail($"error: path '{name}' does not have {(side == "--ours" ? "our" : "their")} version");
                repo.Put(name, entry);
                count++;
            }
        }
        return new Result("", 0, $"Updated {count} path{(count == 1 ? "" : "s")} from the index\n");
    }

    // ---- reflog, tag, blame -----------------------------------------------------------------------------

    private Result GitReflog(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        if (args.Count > 0 && args[0] == "show") args = args[1..];
        var most = int.MaxValue;
        var dated = args.RemoveAll(a => a is "--date=iso" or "--date=relative" or "--date=local") > 0;
        for (var i = 0; i < args.Count; i++)
            if (args[i] == "-n" && i + 1 < args.Count && int.TryParse(args[i + 1], out var n)) { most = n; args.RemoveRange(i--, 2); }
            else if (args[i].Length > 1 && args[i][0] == '-' && int.TryParse(args[i].TrimStart('-', 'n'), out var m)) { most = m; args.RemoveAt(i--); }
        args.Remove("--all");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git reflog [show] [NAME] with -n, not {option}", 129);
        var name = args.FirstOrDefault() ?? "HEAD";
        if (repo.FullName(name) is not { } full) return Fatal($"ambiguous argument '{name}': unknown revision or path not in the working tree.\nUse '--' to separate paths from revisions, like this:\n'git <command> [<revision>...] -- [<file>...]'");
        return new Result(string.Concat(repo.Moves(full).Take(most).Select((m, i) =>
            $"{m.To[..7]}{(repo.Commit(m.To) is { } commit ? Decoration(repo, commit) : "")} {name}@{{{(dated ? DateTimeOffset.FromUnixTimeSeconds(m.Time).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " +0000" : i)}}}: {m.Why}\n")));
    }

    private static Result GitTag(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        if (args.Count == 0 || args is ["-l" or "--list" or "-n"]) return new Result(string.Concat(repo.Tags.Select(t => t + "\n")));
        if (args is ["-d", .. var doomed])
        {
            var said = "";
            foreach (var tag in doomed)
            {
                if (repo.RefId("refs/tags/" + tag) is not { } id) return new Result(said, 1, $"error: tag '{tag}' not found.\n");
                repo.DropRef("refs/tags/" + tag);
                said += $"Deleted tag '{tag}' (was {id[..7]})\n";
            }
            return new Result(said);
        }
        // A message is taken, but the simulated tag is only a name for a commit.
        var at = args.IndexOf("-m");
        if (at >= 0 && at + 1 < args.Count) args.RemoveRange(at, 2);
        args.Remove("-a");
        var force = args.Remove("-f");
        if (args.Count is 0 or > 2 || args[0].StartsWith('-')) return Fail("git: the simulated server only has git tag NAME [COMMIT], with -a, -m, -d, -f and -l", 129);
        if (!BranchName(args[0])) return Fatal($"'{args[0]}' is not a valid tag name.");
        if (repo.RefId("refs/tags/" + args[0]) is not null && !force) return Fatal($"tag '{args[0]}' already exists");
        var name = args.ElementAtOrDefault(1) ?? "HEAD";
        if (repo.Find(name) is not { } target) return Fatal($"Failed to resolve '{name}' as a valid ref.");
        repo.Set("refs/tags/" + args[0], target + "\n");
        return new Result("");
    }

    private Result GitBlame(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        args.Remove("--");
        // "-L 1,3" shows only those lines.
        var (first, last) = (1, int.MaxValue);
        if (args.FindIndex(a => a.StartsWith("-L", StringComparison.Ordinal)) is >= 0 and var at)
        {
            var range = (args[at].Length > 2 ? args[at][2..] : args.ElementAtOrDefault(at + 1) ?? "").Split(',');
            args.RemoveRange(at, args[at].Length > 2 ? 1 : Math.Min(2, args.Count - at));
            if (range is not [var low, .. var high] || !int.TryParse(low, out first) || high.Length == 1 && !int.TryParse(high[0].TrimStart('+'), out last)) return Fatal("-L needs line numbers, such as -L 1,3");
            if (high is [['+', ..]]) last += first - 1;
        }
        if (args.Count is 0 or > 2 || args.Exists(a => a.StartsWith('-'))) return Fail("git: the simulated server only has git blame [-L FROM,TO] [COMMIT] FILE", 129);
        var from = args.Count == 2 ? repo.Find(args[0]) : repo.HeadId;
        if (from is null || InRepo(git, args[^1]) is not { } name || !repo.Tree(repo.Commit(from)!.Tree).ContainsKey(name)) return Fatal($"no such path '{args[^1]}' in HEAD");
        string TextAt(GitCommit c) => repo.Tree(c.Tree).GetValueOrDefault(name) is { } entry ? repo.Blob(entry.Blob) : "";
        var commit = repo.Commit(from)!;
        var lines = SimGitDiff.Lines(TextAt(commit));
        var origin = new GitCommit?[lines.Count];
        // Each line goes back through the parents that already had it. The commit whose parents had not is to blame.
        void Follow(GitCommit at, List<(int Here, int Final)> open)
        {
            var left = open;
            foreach (var parent in at.Parents.Select(repo.Commit).OfType<GitCommit>())
            {
                var changes = SimGitDiff.Changes(SimGitDiff.Lines(TextAt(parent)), SimGitDiff.Lines(TextAt(at)));
                var kept = new List<(int, int)>();
                var stay = new List<(int, int)>();
                foreach (var (here, final) in left)
                    if (changes.Any(c => here >= c.NewFrom && here < c.NewTo)) stay.Add((here, final));
                    else kept.Add((here - changes.Where(c => c.NewTo <= here).Sum(c => c.NewTo - c.NewFrom - (c.OldTo - c.OldFrom)), final));
                if (kept.Count > 0) Follow(parent, kept);
                left = stay;
            }
            foreach (var (_, final) in left) origin[final] = at;
        }
        Follow(commit, [.. Enumerable.Range(0, lines.Count).Select(i => (i, i))]);
        static string Name(GitCommit c) => c.Author[..c.Author.IndexOf(" <", StringComparison.Ordinal)];
        var wide = origin.Select(o => Name(o!).Length).DefaultIfEmpty(0).Max();
        var digits = Math.Min(last, lines.Count).ToString(CultureInfo.InvariantCulture).Length;
        return new Result(string.Concat(lines.Select((line, i) =>
        {
            var by = origin[i]!;
            var when = DateTimeOffset.FromUnixTimeSeconds(by.Time).ToOffset(ZoneOf(by)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return $"{(by.Parents.Count == 0 ? "^" + by.Id[..7] : by.Id[..8])} ({Name(by).PadRight(wide)} {when} {by.Zone} {(i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(digits)}) {line.TrimEnd('\n')}\n";
        }).Skip(first - 1).Take(last - first + 1)));
    }

    // ---- small commands scripts use ------------------------------------------------------------------------

    private Result GitRevParse(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var brief = 0;
        var byName = false;
        var output = new StringBuilder();
        args.Remove("-q");
        var quiet = args.Remove("--quiet");
        var verify = args.Remove("--verify");
        foreach (var a in args)
            if (a == "--short") brief = 7;
            else if (a.StartsWith("--short=", StringComparison.Ordinal) && int.TryParse(a[8..], out var length)) brief = Math.Clamp(length, 4, 40);
            else if (a == "--abbrev-ref") byName = true;
            else if (a == "--show-toplevel") output.Append(repo.Root).Append('\n');
            else if (a == "--git-dir") output.Append(git.Here == repo.Root ? ".git" : repo.Dir).Append('\n');
            else if (a == "--is-inside-work-tree") output.Append("true\n");
            else if (a.StartsWith('-')) return Fail($"git: the simulated server does not have git rev-parse {a}", 129);
            else if (byName && repo.FullName(a) is { } full) output.Append(full == "HEAD" ? repo.Branch ?? "HEAD" : full.StartsWith("refs/heads/", StringComparison.Ordinal) ? full[11..] : full.StartsWith("refs/remotes/", StringComparison.Ordinal) ? full[13..] : full).Append('\n');
            else if (byName && a is "@{u}" or "@{upstream}" && repo.Branch is { } on && repo.Upstream(on) is { } follows) output.Append(follows.Ref[13..]).Append('\n');
            else if (repo.Find(a) is { } id) output.Append(brief > 0 ? id[..brief] : id).Append('\n');
            else return quiet ? new Result("", 1) : verify ? Fatal("Needed a single revision") : new Result(a + "\n", 128, $"fatal: ambiguous argument '{a}': unknown revision or path not in the working tree.\nUse '--' to separate paths from revisions, like this:\n'git <command> [<revision>...] -- [<file>...]'\n");
        return new Result(output.ToString());
    }

    private Result GitListFiles(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var stage = args.Remove("-s") | args.Remove("--stage");
        var strict = args.Remove("--error-unmatch");
        args.Remove("--");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"git: the simulated server only has git ls-files with -s, not {option}", 129);
        var specs = args.Count == 0 ? [git.Prefix.TrimEnd('/')] : args.Select(a => InRepo(git, a) ?? "\0").ToList();
        if (strict && specs.FindIndex(s => !repo.Index.Keys.Any(k => Under(k, s))) is >= 0 and var none) return Fail($"error: pathspec '{args[none]}' did not match any file(s) known to git\nDid you forget to 'git add'?");
        return new Result(string.Concat(repo.Index.Where(f => specs.Exists(s => Under(f.Key, s))).Select(f => (stage ? $"{f.Value.Mode} {f.Value.Blob} 0\t" : "") + git.Shown(f.Key) + "\n")));
    }

    /// <summary>"git update-index --chmod=+x FILE" and "git add --chmod=+x FILE": the right to run it, as Git keeps it.</summary>
    private Result GitChmod(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var run = args.Contains("--chmod=+x");
        if (!run && !args.Contains("--chmod=-x")) return Fail("git: the simulated server only has git update-index --chmod=+x or --chmod=-x FILE", 129);
        var index = repo.Index;
        foreach (var path in args.Where(a => !a.StartsWith('-')))
        {
            if (InRepo(git, path) is not { } name || !index.TryGetValue(name, out var entry)) return new Result("", 128, $"error: {path}: cannot add to the index - missing --add option?\nfatal: Unable to process path {path}\n");
            index[name] = entry with { Mode = run ? "100755" : "100644" };
        }
        repo.Index = index;
        return new Result("");
    }

    private static Result GitMergeBase(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        if (args is ["--is-ancestor", var old, var now])
            return repo.Find(old) is not { } a || repo.Find(now) is not { } b ? Fatal($"Not a valid object name {(repo.Find(old) is null ? old : now)}") : new Result("", repo.Holds(b, a) ? 0 : 1);
        if (args is not [var left, var right]) return Fail("git: the simulated server only has git merge-base ONE OTHER, and --is-ancestor", 129);
        if (repo.Find(left) is not { } first || repo.Find(right) is not { } second) return Fatal($"Not a valid object name {(repo.Find(left) is null ? left : right)}");
        return repo.MeetingPoint(first, second) is { } id ? new Result(id + "\n") : new Result("", 1);
    }

    private Result GitRevList(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var count = args.Remove("--count");
        var sides = args.Remove("--left-right");
        if (args.FirstOrDefault(a => a.StartsWith('-') && a != "--all") is { } option || args.Count == 0) return Fail("git: the simulated server only has git rev-list [--count] [--left-right] COMMIT or A..B", 129);
        if (sides && args is [var pair] && pair.Split("...") is [var left, var right] && repo.Find(left.Length == 0 ? "HEAD" : left) is { } one && repo.Find(right.Length == 0 ? "HEAD" : right) is { } two)
        {
            var (ours, theirs) = (repo.Beyond(one, two), repo.Beyond(two, one));
            return new Result(count ? $"{ours.Count}\t{theirs.Count}\n" : string.Concat(ours.Select(c => $"<{c.Id}\n")) + string.Concat(theirs.Select(c => $">{c.Id}\n")));
        }
        var log = GitLog(git, ["--format=%H", .. args]);
        return count && log.Code == 0 ? log with { Output = log.Output.Count(c => c == '\n') + "\n" } : log;
    }

    private static Result GitDescribe(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        args.Remove("--tags");
        var always = args.Remove("--always");
        var dirty = args.Remove("--dirty") && StateOf(repo) is var state && state.Staged.Count + state.Unstaged.Count > 0 ? "-dirty" : "";
        if (args.Count > 1 || args is [['-', ..]]) return Fail("git: the simulated server only has git describe [COMMIT], with --tags, --always and --dirty", 129);
        if (repo.Find(args.FirstOrDefault() ?? "HEAD") is not { } id) return Fatal($"Not a valid object name {args.FirstOrDefault() ?? "HEAD"}");
        var named = repo.Tags.ToLookup(t => repo.RefId("refs/tags/" + t));
        // The nearest tag behind the commit, and how many commits came after it.
        if (repo.History(id).FirstOrDefault(c => named[c.Id].Any()) is { } near)
            return new Result(named[near.Id].Last() + (near.Id == id ? "" : $"-{repo.Beyond(id, near.Id).Count}-g{id[..7]}") + dirty + "\n");
        return always ? new Result(id[..7] + dirty + "\n") : Fatal("No names found, cannot describe anything.");
    }
}
