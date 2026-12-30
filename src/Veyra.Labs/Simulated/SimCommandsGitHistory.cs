using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>"git commit", and looking back: log, show and diff.</summary>
public sealed partial class SimCommands
{
    /// <summary>"Name &lt;email&gt;", or what git says when it does not know who is typing.</summary>
    private (string? Who, Result? Refused) Identity(GitWork git)
    {
        var name = ConfigValue("user.name", git.Repo, git.User);
        var email = ConfigValue("user.email", git.Repo, git.User);
        return name is not null && email is not null ? ($"{name} <{email}>", null)
            : (null, new Result("", 128, "Author identity unknown\n\n*** Please tell me who you are.\n\nRun\n\n  git config --global user.email \"you@example.com\"\n"
                + "  git config --global user.name \"Your Name\"\n\nto set your account's default identity.\nOmit --global to set the identity only in this repository.\n\n"
                + $"fatal: unable to auto-detect email address (got '{git.User}@{machine.Name}.(none)')\n"));
    }

    private DateTimeOffset GitNow() => TimeZoneInfo.ConvertTime(machine.Clock.GetUtcNow(), machine.Clock.LocalTimeZone);

    private Result GitCommitNow(GitWork git, List<string> args)
    {
        var messages = new List<string>();
        var all = false;
        var keep = false;
        var quiet = false;
        var amend = args.Remove("--amend");
        var empty = args.Remove("--allow-empty");
        // Short options may be written together, as in -qam, and m takes the rest of the word or the next one.
        for (var i = 0; i < args.Count; i++)
            if (args[i] == "--all") all = true;
            else if (args[i] == "--quiet") quiet = true;
            else if (args[i] == "--no-edit") keep = true;
            else if (args[i].StartsWith("--message=", StringComparison.Ordinal)) messages.Add(args[i]["--message=".Length..]);
            else if (args[i] == "--message" || args[i] is ['-', not '-', ..] && args[i][1..].TrimStart('a', 'q').StartsWith('m'))
            {
                var at = args[i] == "--message" ? args[i].Length : args[i].IndexOf('m') + 1;
                if (args[i] != "--message") (all, quiet) = (all || args[i][..at].Contains('a'), quiet || args[i][..at].Contains('q'));
                if (at < args[i].Length) messages.Add(args[i][at..]);
                else if (i + 1 >= args.Count) return Fail("error: switch `m' requires a value", 129);
                else messages.Add(args[++i]);
            }
            else if (args[i] is ['-', not '-', ..] && args[i][1..].All(c => c is 'a' or 'q'))
                (all, quiet) = (all || args[i].Contains('a'), quiet || args[i].Contains('q'));
            else return Fail($"git: the simulated server only has git commit with -a, -m, --amend and --no-edit, not {args[i]}", 129);
        var repo = git.Repo;
        if (repo.Unmerged.Count > 0 && !all)
            return new Result(string.Concat(UnmergedOf(repo).Select(u => $"U\t{u.Name}\n")), 128,
                "error: Committing is not possible because you have unmerged files.\nhint: Fix them up in the work tree, and then use 'git add/rm <file>'\n"
                + "hint: as appropriate to mark resolution and make a commit.\nfatal: Exiting because of an unresolved conflict.\n");
        if (all && GitAdd(git, ["-u"]) is { Code: not 0 } failed) return failed;
        var merging = repo.Get("MERGE_HEAD")?.Trim();
        var reverting = repo.Get("REVERT_HEAD") is not null;
        var index = repo.Index;
        var head = repo.HeadTree;
        var (who, refused) = Identity(git);
        if (refused is not null) return refused;
        if (amend) return Amend(git, messages, quiet, who!);
        if (merging is null && !empty && Compare(head, index).Count == 0) return new Result(LongStatus(git, StateOf(repo)), 1);
        var message = messages.Count > 0 ? string.Join("\n\n", messages) : merging is not null || reverting || repo.Get("CHERRY_PICK_HEAD") is not null ? repo.Get("MERGE_MSG")?.TrimEnd('\n') : null;
        // Told not to open an editor, git keeps its list of what clashed in the message.
        if (keep && messages.Count == 0 && repo.Get("clashed") is { } clashed) message += "\n\n# Conflicts:\n" + clashed.TrimEnd('\n');
        if (message is null)
            return keep ? Fatal("there is no message to keep") : Fail("Aborting: the simulated git opens no editor. Give the message with: git commit -m \"...\"");
        if (message.Trim().Length == 0) return Fail("Aborting commit due to empty commit message.");
        var parent = repo.HeadId;
        List<string> parents = parent is null ? [] : merging is null ? [parent] : [parent, merging];
        // A picked commit keeps the author it had.
        var picked = repo.Get("CHERRY_PICK_HEAD") is { } from ? repo.Commit(from.Trim()) : null;
        var commit = repo.Save(index, parents, who!, GitNow(), message, picked);
        repo.MoveHead(commit.Id, (parent is null ? "commit (initial): " : merging is not null ? "commit (merge): " : picked is not null ? "commit (cherry-pick): " : "commit: ") + message);
        EndMerge(repo);
        return new Result(quiet ? "" : Committed(repo, commit, head, dated: reverting || picked is not null));
    }

    // Puts a new commit in the place of the last one.
    private Result Amend(GitWork git, List<string> messages, bool quiet, string who)
    {
        var repo = git.Repo;
        if (repo.HeadId is not { } id || repo.Commit(id) is not { } last) return Fatal("You have nothing yet to amend.");
        if (repo.Get("MERGE_HEAD") is not null) return Fatal("You are in the middle of a merge -- cannot amend.");
        var commit = repo.Save(repo.Index, last.Parents, who, GitNow(), messages.Count > 0 ? string.Join("\n\n", messages) : last.Message, last);
        repo.MoveHead(commit.Id, "commit (amend): " + commit.Message);
        return new Result(quiet ? "" : Committed(repo, commit, TreeBefore(repo, commit), dated: true));
    }

    private static void EndMerge(SimGitRepo repo)
    {
        repo.Drop("MERGE_HEAD");
        repo.Drop("REVERT_HEAD");
        repo.Drop("CHERRY_PICK_HEAD");
        repo.Drop("MERGE_MSG");
        repo.Drop("merge_tree");
        repo.Drop("clashed");
        repo.Unmerged = [];
    }

    private static string Committed(SimGitRepo repo, GitCommit commit, SortedDictionary<string, GitEntry> before, bool dated)
    {
        var where = repo.Branch ?? "detached HEAD";
        var text = $"[{where}{(commit.Parents.Count == 0 ? " (root-commit)" : "")} {commit.Short}] {commit.Subject}\n";
        if (commit.Parents.Count > 1) return text;
        if (dated) text += $" Date: {GitDate(commit)}\n";
        var now = repo.Tree(commit.Tree);
        return text + Summary(repo, before, now) + Modes(before, now);
    }

    private static string GitDate(GitCommit commit)
    {
        var sign = commit.Zone[0] == '-' ? -1 : 1;
        var offset = new TimeSpan(int.Parse(commit.Zone[1..3], CultureInfo.InvariantCulture), int.Parse(commit.Zone[3..], CultureInfo.InvariantCulture), 0) * sign;
        return DateTimeOffset.FromUnixTimeSeconds(commit.Time).ToOffset(offset).ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture) + " " + commit.Zone;
    }

    // Lines added and taken away, file by file.
    private static List<(string Name, int Added, int Removed)> Counts(
        SimGitRepo repo, SortedDictionary<string, GitEntry> old, SortedDictionary<string, GitEntry> now, Func<string, string>? read = null) =>
        [.. Compare(old, now).Select(change =>
        {
            var changes = SimGitDiff.Changes(
                SimGitDiff.Lines(old.TryGetValue(change.Name, out var a) ? repo.Blob(a.Blob) : ""),
                SimGitDiff.Lines(!now.TryGetValue(change.Name, out var b) ? "" : read?.Invoke(change.Name) ?? repo.Blob(b.Blob)));
            return (change.Name, changes.Sum(c => c.NewTo - c.NewFrom), changes.Sum(c => c.OldTo - c.OldFrom));
        })];

    private static string Totals(List<(string Name, int Added, int Removed)> counts)
    {
        var added = counts.Sum(c => c.Added);
        var removed = counts.Sum(c => c.Removed);
        return $" {counts.Count} file{(counts.Count == 1 ? "" : "s")} changed"
            + (added > 0 || removed == 0 ? $", {added} insertion{(added == 1 ? "" : "s")}(+)" : "")
            + (removed > 0 || added == 0 ? $", {removed} deletion{(removed == 1 ? "" : "s")}(-)" : "") + "\n";
    }

    private static string Summary(SimGitRepo repo, SortedDictionary<string, GitEntry> old, SortedDictionary<string, GitEntry> now) =>
        Compare(old, now).Count == 0 ? "" : Totals(Counts(repo, old, now));

    private static string Modes(SortedDictionary<string, GitEntry> old, SortedDictionary<string, GitEntry> now) =>
        string.Concat(Compare(old, now).Where(c => c.Kind != 'M')
            .Select(c => c.Kind == 'A' ? $" create mode {now[c.Name].Mode} {c.Name}\n" : $" delete mode {old[c.Name].Mode} {c.Name}\n"));

    /// <summary>The "| 3 ++-" table with its totals.</summary>
    private static string Stat(SimGitRepo repo, SortedDictionary<string, GitEntry> old, SortedDictionary<string, GitEntry> now, Func<string, string>? read = null)
    {
        var counts = Counts(repo, old, now, read);
        if (counts.Count == 0) return "";
        var wide = counts.Max(c => c.Name.Length);
        var most = counts.Max(c => c.Added + c.Removed);
        var digits = most.ToString(CultureInfo.InvariantCulture).Length;
        var room = Math.Max(10, 72 - wide - digits);
        int Scaled(int n) => most <= room || n == 0 ? n : Math.Max(1, n * room / most);
        return string.Concat(counts.Select(c => $" {c.Name.PadRight(wide)} | {(c.Added + c.Removed).ToString(CultureInfo.InvariantCulture).PadLeft(digits)}"
            + (c.Added + c.Removed > 0 ? " " : "") + new string('+', Scaled(c.Added)) + new string('-', Scaled(c.Removed)) + "\n")) + Totals(counts);
    }

    /// <summary>The unified diff between two sets of files. <paramref name="read"/> gives the new side when it is not stored.</summary>
    private static string Patch(
        SimGitRepo repo, SortedDictionary<string, GitEntry> old, SortedDictionary<string, GitEntry> now, Func<string, bool> wanted, Func<string, string>? read = null)
    {
        var text = new StringBuilder();
        foreach (var (kind, name) in Compare(old, now).Where(c => wanted(c.Name)))
        {
            var a = old.GetValueOrDefault(name);
            var b = now.GetValueOrDefault(name);
            text.Append($"diff --git a/{name} b/{name}\n");
            if (kind == 'A') text.Append($"new file mode {b!.Mode}\n");
            else if (kind == 'D') text.Append($"deleted file mode {a!.Mode}\n");
            else if (a!.Mode != b!.Mode) text.Append($"old mode {a.Mode}\nnew mode {b.Mode}\n");
            if (a?.Blob == b?.Blob) continue;
            text.Append($"index {a?.Blob[..7] ?? "0000000"}..{b?.Blob[..7] ?? "0000000"}{(a is not null && a.Mode == b?.Mode ? " " + a.Mode : "")}\n");
            var hunks = SimGitDiff.Hunks(a is null ? "" : repo.Blob(a.Blob), b is null ? "" : read?.Invoke(name) ?? repo.Blob(b.Blob));
            if (hunks.Length > 0) text.Append($"--- {(a is null ? "/dev/null" : "a/" + name)}\n+++ {(b is null ? "/dev/null" : "b/" + name)}\n").Append(hunks);
        }
        return text.ToString();
    }

    private string Decoration(SimGitRepo repo, GitCommit commit)
    {
        // Git names the branches only when a person is reading.
        return _toTerminal ? NamesOf(repo, commit) : "";
    }

    private static string NamesOf(SimGitRepo repo, GitCommit commit)
    {
        var names = new List<string>();
        if (repo.HeadId == commit.Id) names.Add(repo.Branch is { } current ? $"HEAD -> {current}" : "HEAD");
        names.AddRange(repo.Tags.Where(t => repo.RefId("refs/tags/" + t) == commit.Id).Select(t => "tag: " + t));
        names.AddRange(repo.RemoteBranches.Where(b => repo.Find("refs/remotes/" + b) == commit.Id));
        names.AddRange(repo.Branches.Where(b => b != repo.Branch && repo.BranchId(b) == commit.Id));
        return names.Count == 0 ? "" : $" ({string.Join(", ", names)})";
    }

    private string Entry(SimGitRepo repo, GitCommit commit, string? names = null) =>
        $"commit {commit.Id}{names ?? Decoration(repo, commit)}\n" + (commit.Parents.Count > 1 ? $"Merge: {string.Join(' ', commit.Parents.Select(p => p[..7]))}\n" : "")
        + $"Author: {commit.Author}\nDate:   {GitDate(commit)}\n\n" + string.Concat(commit.Message.Split('\n').Select(l => $"    {l}\n"));

    private static SortedDictionary<string, GitEntry> TreeBefore(SimGitRepo repo, GitCommit commit) =>
        commit.Parents.Count > 0 && repo.Commit(commit.Parents[0]) is { } parent ? repo.Tree(parent.Tree) : new(StringComparer.Ordinal);

    private Result GitLog(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        bool Take(params string[] names) => names.Aggregate(false, (found, name) => args.Remove(name) | found);
        var paths = new List<string>();
        if (args.IndexOf("--") is >= 0 and var dashes) { paths.AddRange(args.Skip(dashes + 1)); args = args[..dashes]; }
        var (oneLine, patch, stat, all) = (Take("--oneline"), Take("-p", "--patch"), Take("--stat"), Take("--all"));
        var (graph, first, merges, single) = (Take("--graph"), Take("--first-parent"), Take("--merges"), Take("--no-merges"));
        var (reverse, namesOnly, walk) = (Take("--reverse"), Take("--name-only"), Take("-g", "--walk-reflogs"));
        var named = Take("--decorate");
        Take("--no-decorate", "--no-color", "--topo-order", "--date-order", "--follow");
        if (walk) return GitReflog(git, args);
        var most = int.MaxValue;
        var (since, until) = (long.MinValue, long.MaxValue);
        string? author = null, word = null, search = null, format = null;
        var refs = new List<string>();
        var without = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "-n" && i + 1 < args.Count && int.TryParse(args[i + 1], out var n)) { most = n; i++; }
            else if (a.StartsWith("--max-count=", StringComparison.Ordinal) && int.TryParse(a[12..], out n)) most = n;
            else if (a.Length > 1 && a[0] == '-' && int.TryParse(a.StartsWith("-n", StringComparison.Ordinal) ? a[2..] : a[1..], out var short_)) most = short_;
            else if (a.StartsWith("--author=", StringComparison.Ordinal)) author = a[9..];
            else if (a.StartsWith("--grep=", StringComparison.Ordinal)) word = a[7..];
            else if (a.StartsWith("--format=", StringComparison.Ordinal) || a.StartsWith("--pretty=", StringComparison.Ordinal)) format = a[9..] is var f && f.StartsWith("format:", StringComparison.Ordinal) ? f[7..] : a[9..];
            else if (a.StartsWith("--since=", StringComparison.Ordinal) || a.StartsWith("--after=", StringComparison.Ordinal))
            {
                if (WhenOf(a[8..]) is not { } start) return Fail($"git: the simulated server does not know the time {a[8..]}. Try \"2 days ago\" or 2026-03-01.", 129);
                since = start;
            }
            else if (a.StartsWith("--until=", StringComparison.Ordinal) || a.StartsWith("--before=", StringComparison.Ordinal))
            {
                if (WhenOf(a[(a.IndexOf('=') + 1)..]) is not { } end) return Fail($"git: the simulated server does not know the time {a[(a.IndexOf('=') + 1)..]}. Try \"2 days ago\" or 2026-03-01.", 129);
                until = end;
            }
            else if (a.StartsWith("-S", StringComparison.Ordinal)) search = a.Length > 2 ? a[2..] : args.ElementAtOrDefault(++i) ?? "";
            else if (a.StartsWith("--decorate=", StringComparison.Ordinal)) named = a != "--decorate=no";
            else if (a.StartsWith('-')) return Fail($"git: the simulated server only has git log with --oneline, --graph, --all, -n, -p, --stat, --name-only, --author, --grep, -S, --merges, --no-merges, --first-parent, --reverse and --format, not {a}", 129);
            else if (a.StartsWith('^') && repo.Find(a[1..]) is not null) without.Add(repo.Find(a[1..])!);
            else if (a.Split("...") is [var left, var right] && repo.Find(left.Length == 0 ? "HEAD" : left) is { } one && repo.Find(right.Length == 0 ? "HEAD" : right) is { } two)
            {
                refs.AddRange([one, two]);
                if (repo.MeetingPoint(one, two) is { } meet) without.Add(meet);
            }
            else if (a.Split("..") is [var from, var to] && !a.Contains("...", StringComparison.Ordinal) && repo.Find(from.Length == 0 ? "HEAD" : from) is { } old && repo.Find(to.Length == 0 ? "HEAD" : to) is { } now) { without.Add(old); refs.Add(now); }
            else if (repo.Find(a) is { } id) refs.Add(id);
            else if (InRepo(git, a) is { } spec && machine.Files.ContainsKey($"{repo.Root}/{spec}".TrimEnd('/'))) paths.Add(a);
            else return Fatal($"ambiguous argument '{a}': unknown revision or path not in the working tree.\nUse '--' to separate paths from revisions, like this:\n'git <command> [<revision>...] -- [<file>...]'");
        }
        if (repo.HeadId is null && refs.Count == 0 && !all) return Fatal($"your current branch '{repo.Branch}' does not have any commits yet");
        if (all) refs.AddRange(repo.Branches.Select(repo.BranchId).Concat(repo.RemoteBranches.Select(b => repo.Find("refs/remotes/" + b))).Concat(repo.Tags.Select(t => repo.RefId("refs/tags/" + t))).Append(repo.RefId("refs/stash")).Append(repo.HeadId).OfType<string>());
        else if (refs.Count == 0) refs.Add(repo.HeadId!);
        var specs = paths.Select(p => InRepo(git, p) ?? "\0").ToList();
        var hidden = without.SelectMany(repo.History).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var told = Newest(repo, refs, first).Where(c => !hidden.Contains(c.Id)).ToList();
        bool Touches(GitCommit c) => c.Parents.Count > 1
            // A merge took a file from one side as it was: then its history is on that side.
            ? c.Parents.Select(p => repo.Tree(repo.Commit(p)!.Tree)).All(t => Compare(t, repo.Tree(c.Tree)).Any(change => specs.Any(s => Under(change.Name, s))))
            : Compare(TreeBefore(repo, c), repo.Tree(c.Tree)).Any(change => specs.Any(s => Under(change.Name, s)));
        // Both are patterns, tried on every line.
        static bool Fits(string pattern, string text) => PosixPattern.Compile(pattern, extended: false, PatternReader.Grep, out _) is { } match ? text.Split('\n').Any(match.IsMatch) : text.Contains(pattern, StringComparison.Ordinal);
        int Times(string text) => search!.Length == 0 ? 0 : text.Split(search).Length;
        bool Changes(GitCommit c) => c.Parents.Count < 2 && Compare(TreeBefore(repo, c), repo.Tree(c.Tree)).Any(change => (specs.Count == 0 || specs.Any(s => Under(change.Name, s)))
            && Times(TreeBefore(repo, c).GetValueOrDefault(change.Name) is { } a ? repo.Blob(a.Blob) : "") != Times(repo.Tree(c.Tree).GetValueOrDefault(change.Name) is { } b ? repo.Blob(b.Blob) : ""));
        var commits = told.Where(c => c.Saved >= since && c.Saved <= until && (specs.Count == 0 || Touches(c)) && (!merges || c.Parents.Count > 1) && (!single || c.Parents.Count < 2)
            && (author is null || Fits(author, c.Author)) && (word is null || Fits(word, c.Message)) && (search is null || Changes(c))).ToList();
        if (graph) commits = InTopology(commits);
        // A line leads on to commits that are not shown when only the first few were asked for.
        var known = commits.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        commits = [.. commits.Take(most)];
        if (reverse) commits.Reverse();
        var plain = format is null or "oneline" or "short" or "medium" or "full";
        if (format == "oneline") oneLine = true;
        string Named(GitCommit c) => named && !_toTerminal ? NamesOf(repo, c) : Decoration(repo, c);
        string Text(GitCommit commit)
        {
            var text = !plain ? Formatted(repo, commit, format!) : oneLine ? $"{(format == "oneline" ? commit.Id : commit.Short)}{Named(commit)} {commit.Subject}\n" : Entry(repo, commit, Named(commit));
            if (!patch && !stat && !namesOnly || commit.Parents.Count > 1) return text;
            var (before, after) = (TreeBefore(repo, commit), repo.Tree(commit.Tree));
            bool Shown(string name) => specs.Count == 0 || specs.Any(s => Under(name, s));
            return text + (oneLine ? "" : "\n") + (namesOnly ? string.Concat(Compare(before, after).Where(c => Shown(c.Name)).Select(c => c.Name + "\n")) : "") + (stat ? Stat(repo, before, after) : "") + (patch ? Patch(repo, before, after, Shown) : "");
        }
        if (graph) return new Result(SimGitGraph.Draw(commits, known, Text, spaced: plain && !oneLine));
        return new Result(string.Join(plain && !oneLine ? "\n" : "", commits.Select(Text)));
    }

    // Commits by when they were made, newest first, none before one that builds on it.
    private static List<GitCommit> Newest(SimGitRepo repo, IEnumerable<string> starts, bool firstOnly)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new PriorityQueue<GitCommit, (long, int)>();
        var found = new List<GitCommit>();
        var order = 0;
        void Add(string id) { if (seen.Add(id) && repo.Commit(id) is { } commit) queue.Enqueue(commit, (-commit.Saved, order++)); }
        foreach (var start in starts) Add(start);
        while (queue.TryDequeue(out var commit, out _))
        {
            found.Add(commit);
            foreach (var parent in firstOnly ? commit.Parents.Take(1) : commit.Parents) Add(parent);
        }
        return found;
    }

    /// <summary>One line of history at a time, as --graph wants it: a commit comes once all that build on it have.</summary>
    private static List<GitCommit> InTopology(List<GitCommit> commits)
    {
        var all = commits.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var open = commits.ToDictionary(c => c.Id, _ => 0, StringComparer.Ordinal);
        foreach (var parent in commits.SelectMany(c => c.Parents).Where(open.ContainsKey)) open[parent]++;
        // Tips wait in the order they came, and the first parent of what was shown last goes first.
        var ready = new Stack<GitCommit>(commits.Where(c => open[c.Id] == 0).Reverse());
        var sorted = new List<GitCommit>();
        while (ready.TryPop(out var commit))
        {
            sorted.Add(commit);
            foreach (var parent in commit.Parents.Where(all.ContainsKey))
                if (--open[parent] == 0) ready.Push(all[parent]);
        }
        return sorted;
    }

    // %h, %H, %s and the others people use in scripts.
    private string Formatted(SimGitRepo repo, GitCommit c, string format)
    {
        var space = c.Author.IndexOf(" <", StringComparison.Ordinal);
        var body = c.Message.Contains("\n\n", StringComparison.Ordinal) ? c.Message[(c.Message.IndexOf("\n\n", StringComparison.Ordinal) + 2)..] + "\n" : "";
        var at = DateTimeOffset.FromUnixTimeSeconds(c.Time).ToOffset(ZoneOf(c));
        return System.Text.RegularExpressions.Regex.Replace(format, "%(an|ae|ad|as|ai|ar|cd|cs|[HhPpsbBndDt%])", m => m.Groups[1].Value switch
        {
            "H" => c.Id, "h" => c.Short, "P" => string.Join(' ', c.Parents), "p" => string.Join(' ', c.Parents.Select(p => p[..7])), "t" => c.Tree[..7],
            "s" => c.Subject, "b" => body, "B" => c.Message + "\n", "n" => "\n", "an" => c.Author[..space], "ae" => c.Author[(space + 2)..^1],
            "ad" or "cd" => GitDate(c), "as" or "cs" => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "ai" => at.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + c.Zone,
            "ar" => Ago(c.Time), "d" => NamesOf(repo, c), "D" => NamesOf(repo, c).Trim().TrimStart('(').TrimEnd(')'), _ => "%",
        }) + "\n";
    }

    // "2 days ago", "yesterday", or a date.
    private long? WhenOf(string text)
    {
        if (text == "yesterday") text = "1 day ago";
        var words = text.Replace('.', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words is [var number, var unit, "ago"] && int.TryParse(number, out var n))
            return unit.TrimEnd('s') switch { "second" => 1, "minute" => 60, "hour" => 3600, "day" => 86400, "week" => 604800, "month" => 2629800, "year" => 31557600, _ => 0 } is > 0 and var size
                ? GitNow().ToUnixTimeSeconds() - n * size : null;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? new DateTimeOffset(at, GitNow().Offset).ToUnixTimeSeconds() : null;
    }

    private string Ago(long time)
    {
        var seconds = GitNow().ToUnixTimeSeconds() - time;
        static string Count(long n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")} ago";
        return seconds < 90 ? Count(seconds, "second") : seconds < 5400 ? Count((seconds + 30) / 60, "minute") : seconds < 129600 ? Count((seconds + 1800) / 3600, "hour")
            : seconds < 1209600 ? Count((seconds + 43200) / 86400, "day") : seconds < 6048000 ? Count((seconds + 302400) / 604800, "week") : Count((seconds + 1314000) / 2628000, "month");
    }

    private static TimeSpan ZoneOf(GitCommit commit) =>
        new TimeSpan(int.Parse(commit.Zone[1..3], CultureInfo.InvariantCulture), int.Parse(commit.Zone[3..], CultureInfo.InvariantCulture), 0) * (commit.Zone[0] == '-' ? -1 : 1);

    private Result GitShow(GitWork git, List<string> args)
    {
        var oneLine = args.Remove("--oneline");
        var stat = args.Remove("--stat");
        if (args.Count > 1 || args is [['-', ..]]) return Fail("git: the simulated server only has git show [--oneline] [--stat] [commit]", 129);
        var repo = git.Repo;
        var name = args.Count == 0 ? "HEAD" : args[0];
        // "git show main:file" prints the file as it was there.
        if (name.IndexOf(':') is > 0 and var colon && repo.Find(name[..colon]) is { } place)
            return repo.Tree(repo.Commit(place)!.Tree).GetValueOrDefault(name[(colon + 1)..].TrimStart('.', '/')) is { } file ? new Result(repo.Blob(file.Blob))
                : Fatal($"path '{name[(colon + 1)..]}' does not exist in '{name[..colon]}'");
        if (repo.Find(name) is not { } id || repo.Commit(id) is not { } commit) return Fatal($"ambiguous argument '{name}': unknown revision or path not in the working tree.");
        var text = oneLine ? $"{commit.Short}{Decoration(repo, commit)} {commit.Subject}\n" : Entry(repo, commit) + "\n";
        var (before, after) = (TreeBefore(repo, commit), repo.Tree(commit.Tree));
        // A merge is compared with the branch it was made on. Its patch is left out, as git does when nothing clashed.
        if (stat) text += Stat(repo, before, after);
        else if (commit.Parents.Count < 2) text += Patch(repo, before, after, _ => true);
        return new Result(text);
    }

    private Result GitDiff(GitWork git, List<string> args)
    {
        var repo = git.Repo;
        var staged = args.Remove("--staged") | args.Remove("--cached");
        var stat = args.Remove("--stat");
        var quiet = args.Remove("--quiet");
        // Both answer with the exit code: 1 when there is a difference.
        var answers = args.Remove("--exit-code") | quiet;
        var (onlyNames, withKind) = (args.Remove("--name-only"), args.Remove("--name-status"));
        // "git diff --name-only --diff-filter=U" lists the files that are still in conflict.
        if (args.Remove("--diff-filter=U")) return new Result(string.Concat(UnmergedOf(repo).Select(u => u.Name + "\n")));
        var names = new List<string>();
        var specs = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--") { specs.AddRange(args.Skip(i + 1).Select(p => InRepo(git, p) ?? "\0")); break; }
            if (a.StartsWith('-')) return Fail($"git: the simulated server only has git diff with --staged, --stat, --name-only and --name-status, not {a}", 129);
            if (a.Split("...") is [var left, var right] && repo.Find(left.Length == 0 ? "HEAD" : left) is { } one && repo.Find(right.Length == 0 ? "HEAD" : right) is { } two)
                names.AddRange([repo.MeetingPoint(one, two) ?? one, two]);
            else if (a.Split("..") is [var from, var to] && !a.Contains("...", StringComparison.Ordinal) && repo.Find(from) is not null && repo.Find(to) is not null) names.AddRange([from, to]);
            else if (repo.Find(a) is not null) names.Add(a);
            else if (InRepo(git, a) is { } spec && (spec.Length == 0 || machine.Files.ContainsKey($"{repo.Root}/{spec}") || repo.Index.ContainsKey(spec))) specs.Add(spec);
            else return Fatal($"ambiguous argument '{a}': unknown revision or path not in the working tree.");
        }
        bool Wanted(string n) => specs.Count == 0 || specs.Any(s => Under(n, s));
        SortedDictionary<string, GitEntry> TreeOf(string name) => repo.Commit(repo.Find(name)!) is { } commit ? repo.Tree(commit.Tree) : new(StringComparer.Ordinal);
        var index = repo.Index;
        SortedDictionary<string, GitEntry> old, now;
        Func<string, string>? read = null;
        if (names.Count >= 2) (old, now) = (TreeOf(names[0]), TreeOf(names[1]));
        else if (staged) (old, now) = (names.Count == 1 ? TreeOf(names[0]) : repo.HeadTree, index);
        else
        {
            var work = repo.WorkTree(index);
            // Files git does not know about are not part of a diff.
            foreach (var extra in work.Keys.Where(k => !index.ContainsKey(k)).ToList()) work.Remove(extra);
            (old, now, read) = (names.Count == 1 ? TreeOf(names[0]) : index, work, repo.Contents);
        }
        var clashes = names.Count == 0 && !staged ? UnmergedOf(repo).Where(u => Wanted(u.Name)).ToList() : [];
        var theirs = repo.Get("merge_tree") is { } tree ? repo.Tree(tree.Trim()) : null;
        var combined = string.Concat(clashes.Select(clash =>
        {
            var mine = index.GetValueOrDefault(clash.Name);
            var other = theirs?.GetValueOrDefault(clash.Name);
            if (mine is null || other is null) return $"* Unmerged path {clash.Name}\n";
            return $"diff --cc {clash.Name}\nindex {mine.Blob[..7]},{other.Blob[..7]}..0000000\n--- a/{clash.Name}\n+++ b/{clash.Name}\n"
                + SimGitDiff.Combined(repo.Blob(mine.Blob), repo.Blob(other.Blob), repo.Contents(clash.Name));
        }));
        foreach (var clash in UnmergedOf(repo))
        {
            old.Remove(clash.Name);
            now.Remove(clash.Name);
        }
        foreach (var extra in old.Keys.Where(k => !Wanted(k)).ToList()) old.Remove(extra);
        foreach (var extra in now.Keys.Where(k => !Wanted(k)).ToList()) now.Remove(extra);
        var shown = onlyNames || withKind ? string.Concat(Compare(old, now).Select(c => $"{(withKind ? c.Kind + "\t" : "")}{c.Name}\n")) : stat ? Stat(repo, old, now, read) : combined + Patch(repo, old, now, Wanted, read);
        var differs = answers && (combined.Length > 0 || Patch(repo, old, now, Wanted, read).Length > 0);
        return new Result(quiet ? "" : shown, differs ? 1 : 0);
    }
}
