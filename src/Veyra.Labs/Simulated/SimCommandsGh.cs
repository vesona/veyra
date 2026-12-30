using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// "gh": pull requests, pipelines and secrets of the team's Git server from the prompt. Written from what gh 2.89 prints. It
/// asks nothing back: what the real one would ask for has to be given with an option.
/// </summary>
public sealed partial class SimCommands
{
    private const string GhHelp = """
        Work with the team's Git server from the command line.

        USAGE
          gh <command> <subcommand> [flags]

        PULL REQUESTS
          gh pr create --fill              open one for the current branch (or --title and --body)
          gh pr list                       the open ones; --state all shows every one
          gh pr view [NUMBER]              what it is and how it stands
          gh pr diff [NUMBER]              what it changes
          gh pr checks [NUMBER]            the results of its pipeline
          gh pr checkout NUMBER            get its branch
          gh pr merge [NUMBER]             put it in: --merge, --squash or --rebase; -d deletes the branch
          gh pr revert NUMBER              open one that takes a merged one back
          gh pr close NUMBER               close it without merging; gh pr reopen NUMBER opens it again

        PIPELINES
          gh run list                      the runs, newest first; -w WORKFLOW, -b BRANCH and -L NUMBER narrow it down
          gh run view [ID]                 one run, or the newest; -v shows its steps
          gh run view [ID] --log           everything it printed; --log-failed only the steps that failed
          gh run rerun ID                  run it once more; --failed only the jobs that failed
          gh workflow list                 the pipelines
          gh workflow run NAME             start one by hand; --ref BRANCH, -f NAME=VALUE

        SETTINGS
          gh secret set NAME               keep a secret: --body VALUE, or typed in through a pipe
          gh secret list                   gh secret delete NAME
          gh variable set NAME --body V    the same for values that are no secret; gh variable list, delete
          gh auth status                   who you are there

        """;

    private Result Gh(List<string> args, string stdin, string user)
    {
        if (args.Count == 0 || args[0] is "help" or "--help") return new Result(GhHelp);
        if (args[0] is "--version" or "version") return new Result("gh version 2.89.0 (2026-03-26)\n");
        if (args is ["auth", "status", ..])
            return new Result($"{SimHub.Host}\n  ✓ Logged in to {SimHub.Host} account {user} ({HomeOf(user)}/.config/gh/hosts.yml)\n  - Active account: true\n  - Git operations protocol: ssh\n  - Token: gho_************************************\n");
        if (args is [var topic, "--help" or "-h"] || args.Count == 1 && args[0] is "pr" or "run" or "workflow" or "secret" or "variable") return new Result(GhHelp);
        if (args.Count < 2 || !(args[0] is "pr" or "run" or "workflow" or "secret" or "variable")) return Fail($"unknown command \"{args[0]}\" for \"gh\"\n\nThe simulated server has gh pr, run, workflow, secret, variable and auth status. See 'gh help'.");
        if (args.Contains("--help") || args.Contains("-h")) return new Result(GhHelp);
        var words = args.Skip(2).ToList();
        // "-R ops/start-page" names a repository from anywhere.
        var named = GhTake(words, "-R", "--repo");
        SimGitRepo? repo = null;
        if (named is null)
        {
            repo = FindRepo(Cwd, user);
            if (repo is null) return new Result("", 1, "failed to determine base repo: failed to run git: fatal: not a git repository (or any of the parent directories): .git\n\n");
        }
        if (machine.PipelineAtWork && (args is ["run", "rerun", ..] or ["workflow", "run", ..]))
            return Fail("HTTP 403: Resource not accessible by integration. On the simulated server a pipeline cannot start another one.");
        var url = named is null ? Remotes(repo!).Select(r => RemoteUrl(repo!, r)!).FirstOrDefault(u => ReachServer(u, repo!.Root, user).Server?.Hub is not null) : $"git@{SimHub.Host}:{named}.git";
        if (url is null || ReachServer(url, Cwd, user).Server?.Hub is not { } hub)
            return Fail(named is null ? $"none of the git remotes configured for this repository point to a known GitHub host. This one is {SimHub.Host}." : $"GraphQL: Could not resolve to a Repository with the name '{named}'. (repository)");
        var git = repo is null ? null : new GitWork(repo, Cwd, user);
        if (repo is not null) repo.Stamp = Signed(repo, user);
        return args[0] switch
        {
            "pr" => GhPull(hub, git, args[1], words, stdin, user),
            "run" => GhRun(hub, args[1], words),
            "workflow" => GhWorkflow(hub, args[1], words, user),
            _ => GhKept(hub, args[0], args[1], words, stdin),
        };
    }

    // The value of an option, taken out of the words: "-L 5", "--limit 5" or "--limit=5".
    private static string? GhTake(List<string> words, params string[] names)
    {
        string? value = null;
        for (var i = 0; i < words.Count; i++)
            if (names.Contains(words[i]) && i + 1 < words.Count) { value = words[i + 1]; words.RemoveRange(i--, 2); }
            else if (names.FirstOrDefault(n => n.StartsWith("--", StringComparison.Ordinal) && words[i].StartsWith(n + "=", StringComparison.Ordinal)) is { } name) { value = words[i][(name.Length + 1)..]; words.RemoveAt(i--); }
        return value;
    }

    private static bool GhFlag(List<string> words, params string[] names) => words.RemoveAll(names.Contains) > 0;

    private static Result GhUnknown(string flag, string of) => Fail(flag.StartsWith("--", StringComparison.Ordinal) ? $"unknown flag: {flag}\n\nSee 'gh help' for what the simulated server has for gh {of}." : $"unknown shorthand flag: '{flag.TrimStart('-')[..1]}' in {flag}\n\nSee 'gh help' for what the simulated server has for gh {of}.");

    /// <summary>Columns as a person sees them, with tabs between them when another program reads.</summary>
    private string GhTable(string[] heads, List<string[]> rows)
    {
        if (!_toTerminal) return string.Concat(rows.Select(r => string.Join('\t', r) + "\n"));
        var wide = heads.Select((h, i) => rows.Select(r => r[i].Length).Append(h.Length).Max()).ToList();
        // As gh does, long names are cut so that a row fits on one line. Numbers and addresses are not.
        const int Line = 95, Least = 12;
        var cut = heads.Index().Where(h => h.Item is "TITLE" or "BRANCH" or "WORKFLOW").Select(h => h.Index).ToList();
        while (wide.Sum() + (2 * (wide.Count - 1)) > Line && cut.Count > 0 && cut.MaxBy(i => wide[i]) is var widest && wide[widest] > Least) wide[widest]--;
        string Fitted(string cell, int i) => cell.Length > wide[i] ? cell[..(wide[i] - 3)] + "..." : cell.PadRight(wide[i]);
        return string.Concat(rows.Prepend(heads).Select(row => string.Join("  ", row.Select(Fitted)).TrimEnd() + "\n"));
    }

    private string GhAgo(DateTime then)
    {
        var minutes = (int)(machine.Now - then).TotalMinutes;
        static string Count(int n, string unit) => $"about {n} {unit}{(n == 1 ? "" : "s")} ago";
        return minutes < 1 ? "less than a minute ago" : minutes < 60 ? Count(minutes, "minute") : minutes < 1440 ? Count(minutes / 60, "hour") : minutes < 43200 ? Count(minutes / 1440, "day") : Count(minutes / 43200, "month");
    }

    private static string GhSign(string conclusion) => conclusion switch { "success" => "✓", "skipped" => "-", "" => "*", _ => "X" };

    // ---- pull requests ------------------------------------------------------------------------------

    private Result GhPull(SimHub hub, GitWork? git, string verb, List<string> words, string stdin, string user)
    {
        if (verb is "create" or "new") return GhCreate(hub, git, words, stdin, user);
        if (verb is "list" or "ls")
        {
            var state = GhTake(words, "-s", "--state") ?? "open";
            var limit = int.TryParse(GhTake(words, "-L", "--limit"), out var most) ? most : 30;
            if (words.Count > 0) return GhUnknown(words[0], "pr list");
            var all = hub.Pulls().Where(p => state == "all" || p.State.Equals(state, StringComparison.OrdinalIgnoreCase)).ToList();
            if (all.Count == 0) return Fail(state == "open" ? $"no open pull requests in {hub.Name}" : $"no pull requests match your search in {hub.Name}");
            var rows = all.Take(limit).Select(p => _toTerminal ? (string[])["#" + p.Number, p.Title, p.Head, GhAgo(p.Created)]
                : [p.Number.ToString(CultureInfo.InvariantCulture), p.Title, p.Head, p.State, p.Created.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)]).ToList();
            return new Result((_toTerminal ? $"\nShowing {rows.Count} of {all.Count} {(state == "open" ? "open " : "")}pull request{(all.Count == 1 ? "" : "s")} in {hub.Name}\n\n" : "") + GhTable(["ID", "TITLE", "BRANCH", "CREATED AT"], rows));
        }

        // The others are about one: named by number or branch, or the one of the current branch.
        var how = (GhFlag(words, "-m", "--merge") ? "merge " : "") + (GhFlag(words, "-s", "--squash") ? "squash " : "") + (GhFlag(words, "-r", "--rebase") ? "rebase" : "");
        var (delete, names, plain) = (GhFlag(words, "-d", "--delete-branch"), GhFlag(words, "--name-only"), GhFlag(words, "--patch"));
        var (subject, body) = (GhTake(words, "-t", "--subject", "--title"), GhTake(words, "-b", "--body"));
        GhFlag(words, "--watch");
        if (GhFlag(words, "--admin")) return Fail("GraphQL: the server lets nobody go round the rules of a protected branch (mergePullRequest)");
        if (GhFlag(words, "--auto")) return Fail("GraphQL: Auto merge is not allowed for this repository (enablePullRequestAutoMerge)");
        if (words.FirstOrDefault(w => w.StartsWith('-')) is { } unknown) return GhUnknown(unknown, "pr " + verb);
        var asked = words.FirstOrDefault()?.TrimStart('#') ?? git?.Repo.Branch;
        if (asked is null) return Fail("argument required when using the --repo flag");
        if (asked.StartsWith("http", StringComparison.Ordinal)) asked = asked.TrimEnd('/').Split('/')[^1];
        var pull = int.TryParse(asked, out var number) ? hub.Pull(number) : hub.Pulls().OrderBy(p => p.State == "OPEN" ? 0 : 1).FirstOrDefault(p => p.Head == asked);
        if (pull is null) return Fail(number > 0 ? $"GraphQL: Could not resolve to a PullRequest with the number of {number}. (repository.pullRequest)" : $"no pull requests found for branch \"{asked}\"");
        var address = $"{hub.Address}/pull/{pull.Number}";
        switch (verb)
        {
            case "view": return new Result(GhPullText(hub, pull, address));
            case "diff":
                var (was, now) = (hub.Repo.Tree(hub.Repo.Commit(pull.BaseId is { Length: > 0 } start && pull.State == "MERGED" ? start : hub.Repo.MeetingPoint(hub.Repo.BranchId(pull.Base)!, pull.HeadId) ?? pull.BaseId)!.Tree), hub.Repo.Tree(hub.Repo.Commit(pull.HeadId)!.Tree));
                return new Result(names ? string.Concat(Compare(was, now).Select(c => c.Name + "\n")) : Patch(hub.Repo, was, now, _ => true));
            case "checks": return GhChecks(hub, pull);
            case "close":
                if (pull.State != "OPEN") return Fail($"X Pull request {hub.Name}#{pull.Number} ({pull.Title}) can't be closed because it was already {pull.State.ToLowerInvariant()}");
                hub.Close(pull);
                return new Result("", 0, $"✓ Closed pull request {hub.Name}#{pull.Number} ({pull.Title})\n");
            case "reopen":
                if (pull.State != "CLOSED") return Fail(pull.State == "OPEN" ? $"! Pull request {hub.Name}#{pull.Number} ({pull.Title}) is already open" : $"X Pull request {hub.Name}#{pull.Number} ({pull.Title}) can't be reopened because it was already merged", pull.State == "OPEN" ? 0 : 1);
                if (hub.Repo.BranchId(pull.Head) is null) return Fail($"API call failed: GraphQL: Could not open the pull request. The {pull.Head} branch was deleted. (reopenPullRequest)");
                hub.Reopen(pull);
                return new Result("", 0, $"✓ Reopened pull request {hub.Name}#{pull.Number} ({pull.Title})\n");
            case "checkout":
                if (git is null) return Fail("not a git repository");
                if (git.Repo.BranchId(pull.Head) is not null)
                {
                    var moved = GitSwitch(git, "checkout", [pull.Head]);
                    return moved.Code != 0 ? moved : GitPull(git, ["--ff-only"]) is var pulled ? pulled with { Output = moved.Output + pulled.Output, Error = moved.Error + pulled.Error } : moved;
                }
                var got = GitFetch(git, []);
                return got.Code != 0 ? got : GitSwitch(git, "checkout", [pull.Head]) is var there ? there with { Error = got.Error + there.Error } : got;
            case "merge": return GhMerge(hub, git, pull, how, delete, subject, body, user);
            case "revert":
                if (pull.State != "MERGED") return Fail($"X Pull request {hub.Name}#{pull.Number} ({pull.Title}) can't be reverted because it has not been merged");
                return hub.Revert(pull, subject, body, GhWho(git, user), user) is { } back ? new Result($"{hub.Address}/pull/{back.Number}\n")
                    : Fail("API call failed: GraphQL: This pull request could not be reverted automatically. It may have been reverted already, or the files may have changed since it was merged. (revertPullRequest)");
        }
        return Fail($"unknown command \"{verb}\" for \"gh pr\"\n\nThe simulated server has create, list, view, diff, checks, checkout, merge, revert, close and reopen.");
    }

    private Result GhCreate(SimHub hub, GitWork? git, List<string> words, string stdin, string user)
    {
        var (title, body) = (GhTake(words, "-t", "--title"), GhTake(words, "-b", "--body"));
        if (GhTake(words, "-F", "--body-file") is { } file)
        {
            var (text, error) = file == "-" ? (stdin, null) : Read(Full(file), user);
            if (error is not null) return Fail($"open {file}: {error.ToLowerInvariant()}");
            body = text!.TrimEnd('\n');
        }
        var into = GhTake(words, "-B", "--base") ?? hub.Repo.Branch!;
        var asked = GhTake(words, "-H", "--head");
        var fill = GhFlag(words, "-f", "--fill") | GhFlag(words, "--fill-first") | GhFlag(words, "--fill-verbose");
        if (words.Count > 0) return words[0].StartsWith('-') ? GhUnknown(words[0], "pr create") : Fail($"unknown argument \"{words[0]}\"; please quote all values that have spaces");
        if ((title is null || body is null) && !fill) return Fail("must provide `--title` and `--body` (or `--fill` or `fill-first` or `--fillverbose`) when not running interactively\n\nThe simulated gh does not ask questions, so give it these options.");
        var head = asked ?? git?.Repo.Branch;
        if (head is null) return Fail("could not determine the current branch: could not determine current branch: not on any branch");
        if (hub.Repo.BranchId(into) is not { } onto) return Fail($"pull request create failed: GraphQL: Base ref must be a branch (createPullRequest)");
        if (head == into) return Fail($"head branch \"{head}\" is the same as base branch \"{into}\", cannot create a pull request");
        if (hub.Repo.BranchId(head) is not { } tip || asked is null && git!.Repo.BranchId(head) != tip) return Fail("aborted: you must first push the current branch to a remote, or use the --head flag");
        if (hub.Pulls().Find(p => p.State == "OPEN" && p.Head == head && p.Base == into) is { } there) return Fail($"a pull request for branch \"{head}\" into branch \"{into}\" already exists:\n{hub.Address}/pull/{there.Number}");
        var own = hub.Repo.Beyond(tip, onto).Where(c => c.Parents.Count < 2).Reverse().ToList();
        if (own.Count == 0) return Fail($"pull request create failed: GraphQL: No commits between {into} and {head} (createPullRequest)");
        title ??= own is [var only] ? only.Subject : head.Replace('-', ' ').Replace('_', ' ');
        body ??= own is [var single] ? single.Message.Contains("\n\n", StringComparison.Ordinal) ? single.Message[(single.Message.IndexOf("\n\n", StringComparison.Ordinal) + 2)..] : "" : string.Concat(own.Select(c => $"- {c.Subject}\n")).TrimEnd();
        if (title.Trim().Length == 0) return Fail("title can't be blank");
        var warned = git is not null && StateOf(git.Repo) is var state && state.Staged.Count + state.Unstaged.Count + state.Untracked.Count is > 0 and var loose ? $"Warning: {loose} uncommitted change{(loose == 1 ? "" : "s")}\n" : "";
        if (_toTerminal) warned += $"\nCreating pull request for {head} into {into} in {hub.Name}\n\n";
        var pull = hub.Open(title, body, head, into, user);
        return new Result($"{hub.Address}/pull/{pull.Number}\n", 0, warned);
    }

    private string GhPullText(SimHub hub, HubPull pull, string address)
    {
        var (was, now) = (hub.Repo.Commit(pull.BaseId), hub.Repo.Commit(pull.HeadId)!);
        var (added, removed) = Counted(hub.Repo, was is null ? new(StringComparer.Ordinal) : hub.Repo.Tree(was.Tree), hub.Repo.Tree(now.Tree));
        var commits = hub.Repo.Beyond(pull.HeadId, pull.BaseId).Count;
        if (!_toTerminal)
            return $"title:\t{pull.Title}\nstate:\t{pull.State}\nauthor:\t{pull.Author}\nlabels:\t\nassignees:\t\nreviewers:\t\nprojects:\t\nmilestone:\t\nnumber:\t{pull.Number}\nurl:\t{address}\nadditions:\t{added}\ndeletions:\t{removed}\nauto-merge:\tdisabled\n--\n{pull.Body}\n";
        var checks = hub.Checks(pull.HeadId).Where(c => c.Job.Conclusion != "skipped").ToList();
        var failing = checks.Count(c => c.Job.Conclusion == "failure");
        var how = checks.Count == 0 ? "No checks" : failing == checks.Count ? "× All checks failing" : failing > 0 ? $"× {failing}/{checks.Count} checks failing" : checks.Exists(c => c.Job.Conclusion == "") ? "- Checks pending" : "✓ Checks passing";
        var stands = pull.State == "OPEN" && hub.Clashes(pull) ? " • × Has conflicts with the base branch" : "";
        var state = pull.State[..1] + pull.State[1..].ToLowerInvariant();
        return $"{pull.Title} {hub.Name}#{pull.Number}\n{state} • {pull.Author} {(pull.State == "MERGED" ? "merged" : "wants to merge")} {commits} commit{(commits == 1 ? "" : "s")} into {pull.Base} from {pull.Head} • {GhAgo(pull.Created)}\n"
            + $"+{added} -{removed} • {how}{stands}\n\n{(pull.Body.Length == 0 ? "  No description provided" : string.Join('\n', pull.Body.Split('\n').Select(l => "  " + l)))}\n\n\nView this pull request on GitHub: {address}\n";
    }

    private static (int Added, int Removed) Counted(SimGitRepo repo, SortedDictionary<string, GitEntry> was, SortedDictionary<string, GitEntry> now)
    {
        var lines = Patch(repo, was, now, _ => true).Split('\n');
        return (lines.Count(l => l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal)), lines.Count(l => l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal)));
    }

    private Result GhChecks(SimHub hub, HubPull pull)
    {
        var checks = hub.Checks(pull.HeadId);
        // A pipeline that never started has no jobs to show.
        if (checks.Count == 0) return Fail($"no checks reported on the '{pull.Head}' branch");
        int Of(string conclusion) => checks.Count(c => c.Job.Conclusion == conclusion);
        var (failed, waiting) = (Of("failure"), Of(""));
        string Link(HubRun run, HubJob job) => $"{hub.Address}/actions/runs/{run.Id}/job/{run.JobId(job)}";
        static string Took(HubJob job) => job.Conclusion is "" or "skipped" ? "" : $"{(int)(job.Ended - job.Started).TotalSeconds}s";
        var rows = checks.Select(c => _toTerminal ? (string[])[GhSign(c.Job.Conclusion), $"{c.Run.Workflow}/{c.Job.Name} ({c.Run.Event})", "", Took(c.Job), Link(c.Run, c.Job)]
            : [c.Job.Name, c.Job.Conclusion switch { "success" => "pass", "failure" => "fail", "skipped" => "skipping", _ => "pending" }, Took(c.Job) is { Length: > 0 } took ? took : "0", Link(c.Run, c.Job), ""]).ToList();
        var top = !_toTerminal ? "" : (failed > 0 ? "Some checks were not successful" : waiting > 0 ? "Some checks are still pending" : "All checks were successful")
            + $"\n0 cancelled, {failed} failing, {Of("success")} successful, {Of("skipped")} skipped, and {waiting} pending checks\n\n";
        return new Result(top + GhTable(["", "NAME", "DESCRIPTION", "ELAPSED", "URL"], rows), failed > 0 ? 1 : waiting > 0 ? 8 : 0);
    }

    // The name and address for a commit the server makes for someone.
    private string GhWho(GitWork? git, string user) => git is not null && ConfigValue("user.name", git.Repo, user) is { } called ? $"{called} <{ConfigValue("user.email", git.Repo, user) ?? user + "@" + SimHub.Host}>" : $"{user} <{user}@{SimHub.Host}>";

    private Result GhMerge(SimHub hub, GitWork? git, HubPull pull, string how, bool delete, string? subject, string? body, string user)
    {
        var name = $"{hub.Name}#{pull.Number}";
        if (how.Trim().Contains(' ')) return Fail("only one of --merge, --rebase, or --squash can be enabled");
        if (pull.State == "CLOSED") return Fail($"X Pull request {name} ({pull.Title}) can't be merged because it was already closed");
        var said = "";
        if (pull.State == "MERGED")
        {
            said = $"! Pull request {name} was already merged\n";
            if (!delete) return new Result("", 0, said);
        }
        else
        {
            how = how.Trim();
            if (how.Length == 0) return Fail("--merge, --rebase, or --squash required when not running interactively");
            if (hub.Blocked(pull) is { } why)
                return new Result("", 1, $"X Pull request {name} is not mergeable: {why}.\n" + (why.Contains("cleanly", StringComparison.Ordinal)
                    ? $"Run the following to resolve the merge conflicts locally:\n  gh pr checkout {pull.Number} && git fetch origin {pull.Base} && git {(how == "rebase" ? "rebase" : "merge")} origin/{pull.Base}\n"
                    : $"The branch {pull.Base} asks for {string.Join(" and ", hub.Required.Select(r => $"the check \"{r}\""))} to succeed first. See: gh pr checks {pull.Number}\n"));
            var who = GhWho(git, user);
            hub.Merge(pull, how, who, user, subject, body);
            said = $"✓ {(how == "squash" ? "Squashed and merged" : how == "rebase" ? "Rebased and merged" : "Merged")} pull request {name} ({pull.Title})\n";
        }
        if (!delete) return new Result("", 0, said);
        if (git is not null && git.Repo.BranchId(pull.Head) is not null)
        {
            var here = git.Repo.Branch == pull.Head;
            if (here && GitSwitch(git, "checkout", ["-q", pull.Base]) is { Code: not 0 } stuck) return stuck with { Error = said + stuck.Error };
            if (here) GitPull(git, ["-q", "--ff-only"]);
            GitBranch(git, ["-D", pull.Head]);
            said += $"✓ Deleted local branch {pull.Head}{(here ? $" and switched to branch {pull.Base}" : "")}\n";
        }
        if (hub.Repo.BranchId(pull.Head) is not null)
        {
            hub.Repo.DropRef("refs/heads/" + pull.Head);
            git?.Repo.DropRef("refs/remotes/origin/" + pull.Head);
            said += $"✓ Deleted remote branch {pull.Head}\n";
        }
        return new Result("", 0, said);
    }

    // ---- runs ----------------------------------------------------------------------------------------

    private Result GhRun(SimHub hub, string verb, List<string> words)
    {
        var runs = hub.Runs();
        if (verb is "list" or "ls")
        {
            var (workflow, branch) = (GhTake(words, "-w", "--workflow"), GhTake(words, "-b", "--branch"));
            var (state, occasion) = (GhTake(words, "-s", "--status"), GhTake(words, "-e", "--event"));
            var limit = int.TryParse(GhTake(words, "-L", "--limit"), out var most) ? most : 20;
            if (words.Count > 0) return GhUnknown(words[0], "run list");
            var shown = runs.Where(r => (workflow is null || r.Workflow == workflow || r.File.EndsWith("/" + workflow, StringComparison.Ordinal)) && (branch is null || r.Branch == branch)
                && (state is null || r.Status == state || r.Conclusion == state) && (occasion is null || r.Event == occasion)).Take(limit).ToList();
            if (shown.Count == 0) return Fail("no runs found");
            return new Result(GhTable(["STATUS", "TITLE", "WORKFLOW", "BRANCH", "EVENT", "ID", "ELAPSED", "AGE"], [.. shown.Select(r => (string[])
                [_toTerminal ? GhSign(r.Conclusion) : $"{r.Status}\t{r.Conclusion}", r.Title, r.Workflow, r.Branch, r.Event, r.Id.ToString(CultureInfo.InvariantCulture), $"{(int)(r.Ended - r.Created).TotalSeconds}s",
                    _toTerminal ? GhAgo(r.Created) : r.Created.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)])]));
        }
        var (log, onlyFailed) = (GhFlag(words, "--log"), GhFlag(words, "--log-failed", "--failed"));
        var (verbose, exits) = (GhFlag(words, "-v", "--verbose"), GhFlag(words, "--exit-status"));
        var jobId = GhTake(words, "-j", "--job");
        GhTake(words, "-i", "--interval");
        GhFlag(words, "--compact");
        if (words.FirstOrDefault(w => w.StartsWith('-')) is { } unknown) return GhUnknown(unknown, "run " + verb);
        if (!(verb is "view" or "watch" or "rerun")) return Fail($"unknown command \"{verb}\" for \"gh run\"\n\nThe simulated server has list, view, watch and rerun.");
        if (runs.Count == 0) return Fail("no runs found");
        // Without a number the real one lets you choose from a list; here it is the newest.
        var id = words.FirstOrDefault();
        var run = jobId is not null ? runs.Find(r => r.Jobs.Exists(j => r.JobId(j).ToString(CultureInfo.InvariantCulture) == jobId)) : id is null ? runs[0] : runs.Find(r => r.Id.ToString(CultureInfo.InvariantCulture) == id);
        if (run is null) return Fail($"failed to get {(jobId is null ? "run" : "job")}: HTTP 404: Not Found ({hub.Address}/actions/{(jobId is null ? $"runs/{id}" : $"jobs/{jobId}")})");
        var only = jobId is null ? null : run.Jobs.Find(j => run.JobId(j).ToString(CultureInfo.InvariantCulture) == jobId);
        if (verb == "watch") return new Result($"Run {run.Workflow} ({run.Id}) {(run.Status == "completed" ? $"has already completed with '{run.Conclusion}'" : "waits for a runner. See: gh run view " + run.Id)}\n", exits && run.Failed ? 1 : 0);
        if (verb == "rerun")
        {
            if (id is null && jobId is null) return Fail("`<run-id>` or `--job` required when not running interactively");
            if (run.Problem.Length > 0) return Fail($"run {run.Id} cannot be rerun; This workflow run cannot be retried");
            if (run.Status != "completed") return Fail($"run {run.Id} cannot be rerun; This workflow is already running");
            hub.Again(run, onlyFailed);
            return new Result($"✓ Requested rerun {(onlyFailed ? "(failed jobs) " : "")}of run {run.Id}\n");
        }
        if (log || onlyFailed)
        {
            if (run.Status != "completed") return Fail($"run {run.Id} is still in progress; logs will be available when it is complete");
            var text = new StringBuilder();
            foreach (var job in run.Jobs.Where(j => (only is null || j == only) && (log || j.Conclusion == "failure")))
            {
                var bad = job.Steps.Where(s => s.Conclusion == "failure").Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var line in hub.Log(run, job).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    if (log || bad.Contains(line.Split('\t')[0])) text.Append(job.Name).Append('\t').Append(line).Append('\n');
            }
            return text.Length > 0 ? new Result(text.ToString()) : run.Problem.Length > 0 ? Fail($"failed to get run log: log not found\nThe pipeline never started: {run.Problem}") : new Result("");
        }
        return new Result(GhRunText(hub, run, only, verbose), exits && run.Failed ? 1 : 0);
    }

    private string GhRunText(SimHub hub, HubRun run, HubJob? only, bool verbose)
    {
        var link = $"{hub.Address}/actions/runs/{run.Id}";
        var text = new StringBuilder($"\n{GhSign(run.Conclusion)} {run.Branch} {run.Workflow}{(run.Pull > 0 ? $" {hub.Name}#{run.Pull}" : "")} · {run.Id}{(run.Attempt > 1 ? $" (Attempt #{run.Attempt})" : "")}\nTriggered via {run.Event} {GhAgo(run.Created)}\n\n");
        if (run.Problem.Length > 0)
            return text.Append($"X This run likely failed because of a workflow file issue.\n\nANNOTATIONS\nX Invalid workflow file: {run.File}\n  {run.Problem}\n\nFor more information, see: {link}\n").ToString();
        text.Append(only is null ? "JOBS\n" : "");
        var shown = only is null ? run.Jobs : [only];
        foreach (var job in shown)
        {
            text.Append($"{GhSign(job.Conclusion)} {job.Name}{(job.Conclusion == "" ? "" : $" in {(int)(job.Ended - job.Started).TotalSeconds}s")} (ID {run.JobId(job)})\n");
            if (verbose || only is not null || job.Conclusion == "failure") foreach (var step in job.Steps) text.Append($"  {GhSign(step.Conclusion)} {step.Name}\n");
        }
        if (shown.Any(j => j.Notes.Count > 0))
        {
            text.Append("\nANNOTATIONS\n");
            foreach (var job in shown)
                foreach (var note in job.Notes.Select(n => n.Split('\t', 2))) text.Append($"{(note[0] == "error" ? "X" : note[0] == "warning" ? "!" : "-")} {note[1]}\n{job.Name}: .github#1\n\n");
        }
        else text.Append('\n');
        if (only is not null) text.Append(only.Conclusion == "failure" ? $"To see the logs for the failed steps, try: gh run view --log-failed --job={run.JobId(only)}\n" : $"To see the full job log, try: gh run view --log --job={run.JobId(only)}\n");
        else text.Append(run.Failed ? $"To see what failed, try: gh run view {run.Id} --log-failed\n" : run.Jobs.Count == 1 ? $"For more information about the job, try: gh run view --job={run.JobId(run.Jobs[0])}\n" : "For more information about a job, try: gh run view --job=<job-id>\n");
        return text.Append($"View this run on GitHub: {link}\n").ToString();
    }

    // ---- workflows, secrets and variables ------------------------------------------------------------

    private Result GhWorkflow(SimHub hub, string verb, List<string> words, string user)
    {
        var main = hub.Repo.Branch!;
        if (verb is "list" or "ls")
        {
            var all = hub.Repo.BranchId(main) is { } id ? hub.Workflows(id) : [];
            return all.Count == 0 ? Fail("no workflows found") : new Result(GhTable(["NAME", "STATE", "FILE"], [.. all.Select(w => (string[])[w.Workflow?.Name ?? w.File, "active", w.File[(w.File.LastIndexOf('/') + 1)..]])]));
        }
        if (verb != "run") return Fail($"unknown command \"{verb}\" for \"gh workflow\"\n\nThe simulated server has list and run.");
        var reference = GhTake(words, "-r", "--ref") ?? main;
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = words.FindIndex(w => w is "-f" or "-F" or "--field" or "--raw-field"); i >= 0 && i + 1 < words.Count; i = words.FindIndex(w => w is "-f" or "-F" or "--field" or "--raw-field"))
        {
            if (words[i + 1].IndexOf('=') is not (> 0 and var equals)) return Fail($"field \"{words[i + 1]}\" requires a value separated by an '=' sign");
            inputs[words[i + 1][..equals]] = words[i + 1][(equals + 1)..];
            words.RemoveRange(i, 2);
        }
        if (words.Count == 0) return Fail("workflow ID, name, or filename required when not running interactively");
        if (words[0].StartsWith('-')) return GhUnknown(words[0], "workflow run");
        if (hub.Repo.BranchId(main) is not { } tip || !hub.Workflows(tip).Exists(w => w.File.EndsWith("/" + words[0], StringComparison.Ordinal) || w.Workflow?.Name == words[0])) return Fail($"could not find any workflows named {words[0]}");
        if (hub.Dispatch(words[0], reference, user, inputs) is { } why) return Fail($"could not create workflow dispatch event: {why}");
        return new Result($"✓ Created workflow_dispatch event for {words[0]} at {reference}\n\nTo see runs for this workflow, try: gh run list --workflow={words[0]}\n");
    }

    private Result GhKept(SimHub hub, string what, string verb, List<string> words, string stdin)
    {
        var kind = what == "secret" ? "secrets" : "variables";
        if (verb is "list" or "ls")
        {
            var kept = hub.Kept(kind);
            if (kept.Count == 0) return Fail($"no {kind} found");
            return new Result(what == "secret" ? GhTable(["NAME"], [.. kept.Keys.Select(k => (string[])[k])]) : GhTable(["NAME", "VALUE"], [.. kept.Select(k => (string[])[k.Key, k.Value])]));
        }
        var value = GhTake(words, "-b", "--body");
        if (words.Count == 0) return Fail($"must pass name of {what}");
        var name = words[0];
        if (verb is "delete" or "remove")
        {
            if (!hub.Kept(kind).ContainsKey(name)) return Fail($"failed to delete {what} {name}: HTTP 404: Not Found");
            hub.Keep(kind, name, null);
            return new Result(_toTerminal ? $"✓ Deleted Actions {what} {name} from {hub.Name}\n" : "");
        }
        if (verb == "get" && what == "variable") return hub.Kept(kind).TryGetValue(name, out var known) ? new Result(known + "\n") : Fail($"variable {name} was not found");
        if (verb != "set") return Fail($"unknown command \"{verb}\" for \"gh {what}\"\n\nThe simulated server has set, list and delete.");
        if (!SettingName().IsMatch(name) || name.StartsWith("GITHUB_", StringComparison.OrdinalIgnoreCase)) return Fail($"failed to set {what} \"{name}\": HTTP 422: {(what == "secret" ? "Secret" : "Variable")} names can only contain alphanumeric characters ([a-z], [A-Z], [0-9]) or underscores (_). Spaces are not allowed. Must start with a letter ([a-z], [A-Z]) or underscores (_).");
        value ??= stdin.TrimEnd('\n');
        if (value.Length == 0) return Fail($"The simulated gh does not ask for the value. Give it with --body, or through a pipe: gh {what} set {name} < FILE");
        hub.Keep(kind, name, value);
        return new Result(_toTerminal ? $"✓ Set Actions {what} {name} for {hub.Name}\n" : "");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[A-Za-z_]\w*\z")] private static partial System.Text.RegularExpressions.Regex SettingName();
}
