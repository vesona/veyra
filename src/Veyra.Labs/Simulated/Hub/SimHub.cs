namespace Veyra.Labs.Simulated;

/// <summary>
/// The team's Git server: a small stand-in for GitHub, with a protected branch, pull requests and pipelines. It keeps all it
/// knows as files beside the repository, so a copy or a snapshot of the server has it too.
/// </summary>
internal sealed partial class SimHub(SimMachine machine, string root)
{
    public const string Host = "git.veyra.internal", Folder = "/srv/git", Runner = "runner", Program = "/usr/bin/gh";
    private DateTime Time => Pretend?.DateTime ?? machine.Now;
    // Numbers as long as the real ones, so that nobody takes them for the count of runs.
    private const long FirstRun = 21503000000;

    /// <summary>The time to write down, for what happened before the learner came.</summary>
    public DateTimeOffset? Pretend { get; init; }
    private DateTimeOffset Clock => Pretend ?? TimeZoneInfo.ConvertTime(machine.Clock.GetUtcNow(), machine.Clock.LocalTimeZone);

    private readonly SimGitRepo _repo = new(machine, root, "git", bare: true);

    public SimGitRepo Repo => _repo;
    private SimMachine Machine => machine;

    /// <summary>"ops/start-page".</summary>
    public string Name { get; } = root[(Folder.Length + 1)..].Replace(".git", "", StringComparison.Ordinal);
    public string Address => $"http://{Host}/{Name}";

    /// <summary>The hub of a repository, or null when it is only a folder.</summary>
    public static SimHub? At(SimMachine machine, string root) =>
        root.StartsWith(Folder + "/", StringComparison.Ordinal) && machine.Files.ContainsKey(root + "/hub/settings") ? new(machine, root) : null;

    /// <summary>Turns a repository into one the team works with.</summary>
    /// <param name="branch">The protected branch: it changes through pull requests only.</param>
    /// <param name="checks">Jobs that have to succeed before a pull request goes in.</param>
    public static SimHub Create(SimMachine machine, string root, string branch, IEnumerable<string> checks)
    {
        machine.Put(root + "/hub/settings", new RecordText().Add("protected", branch).All("check", checks).ToString(), "git", "git");
        return new(machine, root);
    }

    // ---- settings ----------------------------------------------------------------------------

    private RecordText Settings => RecordText.Read(_repo.Get("hub/settings") ?? "");
    public string Protected => Settings.One("protected");
    public List<string> Required => Settings.Many("check");

    private int Next(string what)
    {
        var number = int.Parse(_repo.Get("hub/next-" + what)?.Trim() ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        _repo.Set("hub/next-" + what, $"{number + 1}\n");
        return number;
    }

    /// <summary>Secrets and variables: names with a value, kept for the pipelines.</summary>
    /// <param name="kind">"secrets" or "variables".</param>
    public Dictionary<string, string> Kept(string kind) => RecordText.Read(_repo.Get("hub/" + kind) ?? "").Lines.ToDictionary(l => l.Name, l => l.Value, StringComparer.OrdinalIgnoreCase);

    public void Keep(string kind, string name, string? value)
    {
        var kept = Kept(kind);
        kept.Remove(name);
        if (value is not null) kept[name.ToUpperInvariant()] = value;
        var text = new RecordText();
        foreach (var (key, each) in kept.OrderBy(k => k.Key, StringComparer.Ordinal)) text.All(key, [each]);
        _repo.Set("hub/" + kind, text.ToString());
        machine.Files[$"{root}/hub/{kind}"].Mode = SimMachine.Octal("600");
    }

    // ---- pushes ------------------------------------------------------------------------------

    /// <summary>What the server says when it does not take a push, or null when it does.</summary>
    public string? Refusal(string target, string? old, string? now, bool forward)
    {
        if (target != "refs/heads/" + Protected || old is null) return null;
        var why = now is null ? "Cannot delete this branch" : !forward ? "Cannot force-push to this branch" : "Changes must be made through a pull request.";
        return $"remote: error: GH006: Protected branch update failed for {target}.\nremote: error: {why}\n";
    }

    /// <summary>After a push: pull requests follow their branch, and pipelines start. Returns what the server says.</summary>
    public string Pushed(string target, string? old, string? now, string user)
    {
        if (!target.StartsWith("refs/heads/", StringComparison.Ordinal)) return "";
        var branch = target[11..];
        var open = Pulls().Where(p => p.State == "OPEN" && (p.Head == branch || p.Base == branch)).ToList();
        if (now is null)
        {
            foreach (var pull in open.Where(p => p.Head == branch)) Close(pull);
            return "";
        }
        // A pull request whose commits came in another way is done too.
        foreach (var pull in open.Where(p => p.Base == branch && _repo.Holds(now, p.HeadId))) Merged(pull, now, user);
        OnPush(branch, old, now, user);
        foreach (var pull in open.Where(p => p.Head == branch))
        {
            pull.HeadId = now;
            if (_repo.Holds(_repo.BranchId(pull.Base), now)) { Merged(pull, now, user); continue; }
            Save(pull);
            OnPull(pull, user);
        }
        if (old is not null || branch == Protected || open.Exists(p => p.Head == branch)) return "";
        return $"remote: \nremote: Create a pull request for '{branch}' by visiting:\nremote:      {Address}/pull/new/{branch}\nremote: \n";
    }

    // ---- pull requests -----------------------------------------------------------------------

    public List<HubPull> Pulls() => [.. _repo.Names("hub/pulls/").Select(n => HubPull.Read(_repo.Get("hub/pulls/" + n)!)).OrderByDescending(p => p.Number)];

    public HubPull? Pull(int number) => _repo.Get("hub/pulls/" + number) is { } text ? HubPull.Read(text) : null;

    private void Save(HubPull pull)
    {
        _repo.Set($"hub/pulls/{pull.Number}", pull.Write());
        _repo.Set($"refs/pull/{pull.Number}/head", pull.HeadId + "\n");
    }

    public HubPull Open(string title, string body, string head, string into, string who)
    {
        var id = _repo.BranchId(head)!;
        var pull = new HubPull(Next("pull"), title, body, head, into, who, Time) { HeadId = id, BaseId = _repo.MeetingPoint(_repo.BranchId(into)!, id) ?? "" };
        Save(pull);
        OnPull(pull, who);
        return pull;
    }

    public void Close(HubPull pull)
    {
        (pull.State, pull.Closed) = ("CLOSED", Time);
        Save(pull);
    }

    public void Reopen(HubPull pull)
    {
        pull.State = "OPEN";
        Save(pull);
    }

    private void Merged(HubPull pull, string commit, string who)
    {
        (pull.State, pull.MergedAs, pull.MergedBy, pull.Closed) = ("MERGED", commit, who, Time);
        Save(pull);
    }

    /// <summary>The branch put together with its base as both are now, or null when they clash.</summary>
    private SortedDictionary<string, GitEntry>? Together(HubPull pull)
    {
        if (_repo.BranchId(pull.Base) is not { } onto || _repo.MeetingPoint(onto, pull.HeadId) is not { } start) return null;
        var (files, _, unmerged, _) = SimCommands.ThreeWay(_repo, TreeOf(start), TreeOf(onto), TreeOf(pull.HeadId), pull.Head);
        return unmerged.Count == 0 ? files : null;
    }

    private SortedDictionary<string, GitEntry> TreeOf(string id) => _repo.Tree(_repo.Commit(id)!.Tree);

    public bool Clashes(HubPull pull) => Together(pull) is null;

    /// <summary>The result of each job for the last commit of a branch. A job that ran twice counts as it went last.</summary>
    public List<(HubRun Run, HubJob Job)> Checks(string head) =>
        [.. Runs().Where(r => r.Head == head).SelectMany(r => r.Jobs.Select(j => (Run: r, Job: j))).GroupBy(c => (c.Run.File, c.Run.Event, c.Job.Id)).Select(g => g.First())
            .OrderBy(c => c.Job.Conclusion == "failure" ? 0 : c.Job.Conclusion == "" ? 1 : 2).ThenBy(c => c.Job.Name, StringComparer.Ordinal)];

    /// <summary>Why a pull request cannot go in yet, in the words of the gh command, or null when it can.</summary>
    public string? Blocked(HubPull pull)
    {
        if (Clashes(pull)) return "the merge commit cannot be cleanly created";
        var checks = Checks(pull.HeadId);
        // A job that was skipped does not stand in the way, as on GitHub.
        return Required.TrueForAll(name => checks.Where(c => c.Job.Name == name).Select(c => c.Job.Conclusion).ToList() is { Count: > 0 } went && went.TrueForAll(w => w is "success" or "skipped"))
            ? null : "the base branch policy prohibits the merge";
    }

    /// <summary>Puts a pull request into its base. The pipeline of the base starts, as after a push.</summary>
    /// <param name="how">merge, squash or rebase.</param>
    /// <param name="who">"Name &lt;email&gt;" of the person who merges.</param>
    public void Merge(HubPull pull, string how, string who, string user, string? subject = null, string? body = null)
    {
        var onto = _repo.BranchId(pull.Base)!;
        var files = Together(pull)!;
        string made;
        if (how == "rebase")
        {
            made = onto;
            foreach (var commit in Enumerable.Reverse(_repo.Beyond(pull.HeadId, onto)).Where(c => c.Parents.Count == 1))
            {
                var (each, _, _, _) = SimCommands.ThreeWay(_repo, TreeOf(commit.Parents[0]), TreeOf(made), _repo.Tree(commit.Tree), pull.Head);
                made = _repo.Save(each, [made], who, Clock, commit.Message, commit).Id;
            }
        }
        else
        {
            var own = _repo.Beyond(pull.HeadId, onto).Where(c => c.Parents.Count == 1).Reverse().ToList();
            var title = subject ?? (how == "squash" ? $"{(own is [var only] ? only.Subject : pull.Title)} (#{pull.Number})" : $"Merge pull request #{pull.Number} from {Name.Split('/')[0]}/{pull.Head}");
            var text = body ?? (how == "squash" ? own.Count > 1 ? string.Join("\n\n", own.Select(c => "* " + c.Message)) : "" : pull.Title);
            made = _repo.Save(files, how == "squash" ? [onto] : [onto, pull.HeadId], who, Clock, text.Length > 0 ? $"{title}\n\n{text}" : title).Id;
        }
        _repo.Set("refs/heads/" + pull.Base, made + "\n");
        Merged(pull, made, user);
        Pushed("refs/heads/" + pull.Base, onto, made, user);
    }

    /// <summary>Opens a pull request that takes a merged one back, or returns null when what came later is in the way.</summary>
    public HubPull? Revert(HubPull pull, string? title, string? body, string who, string user)
    {
        var last = _repo.Commit(pull.MergedAs)!;
        // A merge and a squash are one commit on the branch. A rebase left one for each commit of the pull request.
        var many = last.Parents.Count > 1 || last.Subject.EndsWith($"(#{pull.Number})", StringComparison.Ordinal) ? 1 : Math.Max(1, _repo.Beyond(pull.HeadId, pull.BaseId).Count(c => c.Parents.Count == 1));
        var before = last;
        for (var i = 0; i < many; i++) before = _repo.Commit(before.Parents[0])!;
        var onto = _repo.BranchId(pull.Base)!;
        var (files, _, unmerged, _) = SimCommands.ThreeWay(_repo, _repo.Tree(last.Tree), TreeOf(onto), _repo.Tree(before.Tree), pull.Base);
        var made = $"revert-{pull.Number}-{pull.Head}";
        if (unmerged.Count > 0 || files.SequenceEqual(TreeOf(onto)) || _repo.BranchId(made) is not null) return null;
        title ??= $"Revert \"{pull.Title}\"";
        var note = last.Parents.Count > 1 ? $"This reverts commit {last.Id}, reversing\nchanges made to {last.Parents[0]}." : $"This reverts commit {last.Id}.";
        var commit = _repo.Save(files, [onto], who, Clock, $"{title}\n\n{note}");
        _repo.Set("refs/heads/" + made, commit.Id + "\n");
        Pushed("refs/heads/" + made, null, commit.Id, user);
        return Open(title, body ?? $"Reverts {Name}#{pull.Number}", made, pull.Base, user);
    }
}
