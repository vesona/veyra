using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>Starts pipelines and runs them on this server, as the account of the one self-hosted runner.</summary>
internal sealed partial class SimHub
{
    private const string RunnerHome = "/home/" + Runner + "/actions-runner", Work = RunnerHome + "/_work";
    // What the runner offers itself for. A job that asks for anything else waits for a runner that never comes.
    public static readonly string[] Labels = ["self-hosted", "linux", "x64"];

    private string Workspace => $"{Work}/{Name.Split('/')[1]}/{Name.Split('/')[1]}";

    /// <summary>All runs, newest first.</summary>
    public List<HubRun> Runs() => [.. _repo.Names("hub/runs/").Where(n => !n.Contains('/')).Select(n => HubRun.Read(_repo.Get("hub/runs/" + n)!)).OrderByDescending(r => r.Id)];

    public string Log(HubRun run, HubJob job) => _repo.Get($"hub/logs/{run.Id}/{job.Id}") ?? "";

    private void Save(HubRun run) => _repo.Set($"hub/runs/{run.Id}", run.Write());

    // ---- what starts a run ---------------------------------------------------------------------

    private static readonly string[] Skips = ["[skip ci]", "[ci skip]", "[no ci]", "[skip actions]", "[actions skip]"];

    private void OnPush(string branch, string? old, string now, string user)
    {
        var commit = _repo.Commit(now)!;
        if (Skips.Any(s => commit.Message.Contains(s, StringComparison.Ordinal))) return;
        var changed = Changed(old is not null && _repo.Commit(old) is not null ? TreeOf(old) : commit.Parents.Count > 0 ? TreeOf(commit.Parents[0]) : new(StringComparer.Ordinal), TreeOf(now));
        Start("push", branch, changed, new HubRun { Title = commit.Subject, Branch = branch, Actor = user, Commit = now, Head = now, Before = old ?? "", Ref = "refs/heads/" + branch });
    }

    private void OnPull(HubPull pull, string user)
    {
        // It is the branch merged into its base that is tested. When they clash there is nothing to test.
        if (Together(pull) is not { } files || _repo.BranchId(pull.Base) is not { } onto) return;
        var last = _repo.Commit(pull.HeadId)!;
        if (Skips.Any(s => last.Message.Contains(s, StringComparison.Ordinal))) return;
        var merge = _repo.Save(files, [onto, pull.HeadId], last.Author, Clock, $"Merge {pull.HeadId} into {onto}");
        _repo.Set($"refs/pull/{pull.Number}/merge", merge.Id + "\n");
        Start("pull_request", pull.Base, Changed(TreeOf(onto), files), new HubRun { Title = pull.Title, Branch = pull.Head, Actor = user, Commit = merge.Id, Head = pull.HeadId, Pull = pull.Number, Ref = $"refs/pull/{pull.Number}/merge" });
    }

    private static List<string> Changed(SortedDictionary<string, GitEntry> old, SortedDictionary<string, GitEntry> now) => [.. old.Keys.Union(now.Keys).Where(k => old.GetValueOrDefault(k) != now.GetValueOrDefault(k))];

    /// <summary>The pipeline files of a commit, with what is wrong with those that cannot be read.</summary>
    public List<(string File, Workflow? Workflow, string Problem)> Workflows(string commit)
    {
        var found = new List<(string, Workflow?, string)>();
        foreach (var (path, entry) in TreeOf(commit).Where(f => f.Key.StartsWith(".github/workflows/", StringComparison.Ordinal) && (f.Key.EndsWith(".yml", StringComparison.Ordinal) || f.Key.EndsWith(".yaml", StringComparison.Ordinal)) && f.Key.Count(c => c == '/') == 2))
            try { found.Add((path, WorkflowReader.Read(path, _repo.Blob(entry.Blob)), "")); }
            catch (WorkflowProblem wrong) { found.Add((path, null, wrong.Message)); }
        return found;
    }

    private void Start(string name, string branch, List<string> changed, HubRun like)
    {
        // As on GitHub, where a push made with a job's own token starts nothing.
        if (Machine.PipelineAtWork) return;
        foreach (var (file, workflow, problem) in Workflows(like.Commit))
        {
            // A file that cannot be read fails on every push, whatever it asks for.
            if (workflow is null ? name != "push" : !workflow.On.TryGetValue(name, out var trigger) || !WorkflowReader.Starts(trigger, branch, changed)) continue;
            var run = new HubRun { Title = like.Title, Branch = like.Branch, Actor = like.Actor, Commit = like.Commit, Head = like.Head, Before = like.Before, Ref = like.Ref, Pull = like.Pull, Event = name };
            Begin(run, file, workflow, problem);
        }
    }

    private void Begin(HubRun run, string file, Workflow? workflow, string problem)
    {
        (run.Id, run.File, run.Workflow, run.Created) = (FirstRun + Next("run"), file, workflow?.Name ?? file, Time);
        run.Number = Runs().Count(r => r.File == file) + 1;
        if (workflow is null)
        {
            (run.Status, run.Conclusion, run.Problem) = ("completed", "failure", problem);
            Save(run);
            return;
        }
        run.Jobs = [.. workflow.Jobs.Select(j => new HubJob { Id = j.Id, Name = j.Name })];
        Save(run);
        Run(run, workflow);
    }

    /// <summary>"Run workflow" by hand. Null when it started, or why it did not.</summary>
    public string? Dispatch(string name, string reference, string user, Dictionary<string, string> inputs)
    {
        if (_repo.BranchId(reference) is not { } commit) return $"HTTP 422: No ref found for: {reference}";
        var (file, workflow, _) = Workflows(commit).FirstOrDefault(w => w.File.EndsWith("/" + name, StringComparison.Ordinal) || w.Workflow?.Name == name);
        if (workflow is null || !workflow.On.TryGetValue("workflow_dispatch", out var trigger)) return "HTTP 422: Workflow does not have 'workflow_dispatch' trigger";
        if (inputs.Keys.FirstOrDefault(k => !trigger.Inputs.ContainsKey(k)) is { } extra) return $"HTTP 422: Unexpected inputs provided: [\"{extra}\"]";
        var run = new HubRun { Title = workflow.Name, Branch = reference, Actor = user, Commit = commit, Head = commit, Ref = "refs/heads/" + reference, Event = "workflow_dispatch" };
        run.Inputs = [.. trigger.Inputs.Select(i => $"{i.Key}={inputs.GetValueOrDefault(i.Key, i.Value)}")];
        Begin(run, file, workflow, "");
        return null;
    }

    /// <summary>Runs it once more, with the same commit and the same pipeline file. Only what failed, if asked.</summary>
    public void Again(HubRun run, bool failedOnly)
    {
        var workflow = Workflows(run.Commit).First(w => w.File == run.File).Workflow!;
        run.Attempt++;
        foreach (var job in run.Jobs.Where(j => !failedOnly || j.Conclusion != "success")) (job.Status, job.Conclusion, job.Steps, job.Notes, job.Outputs) = ("queued", "", [], [], []);
        (run.Status, run.Conclusion) = ("queued", "");
        Run(run, workflow);
    }

    // ---- jobs ----------------------------------------------------------------------------------

    private void Run(HubRun run, Workflow workflow)
    {
        while (true)
        {
            var waiting = run.Jobs.Where(j => j.Conclusion == "" && j.Status != "waiting").ToList();
            var next = waiting.FirstOrDefault(j => Behind(workflow, j.Id).TrueForAll(b => run.Jobs.Single(o => o.Id == b).Conclusion.Length > 0));
            if (next is null) break;
            var plan = workflow.Jobs.Single(j => j.Id == next.Id);
            RunJob(run, workflow, plan, next);
        }
        foreach (var job in run.Jobs.Where(j => j.Status == "waiting")) job.Status = "queued";
        if (run.Jobs.TrueForAll(j => j.Conclusion.Length > 0))
            (run.Status, run.Conclusion) = ("completed", run.Jobs.Exists(j => j.Conclusion == "failure") ? "failure" : run.Jobs.TrueForAll(j => j.Conclusion == "skipped") ? "skipped" : "success");
        Save(run);
    }

    // All jobs a job waits for, also through others.
    private static List<string> Behind(Workflow workflow, string id)
    {
        var found = new List<string>();
        void Add(string at) { foreach (var need in workflow.Jobs.Single(j => j.Id == at).Needs) if (!found.Contains(need)) { found.Add(need); Add(need); } }
        Add(id);
        return found;
    }

    private void RunJob(HubRun run, Workflow workflow, WorkflowJob plan, HubJob job)
    {
        var before = Behind(workflow, plan.Id).Select(b => run.Jobs.Single(j => j.Id == b).Conclusion).ToList();
        var went = before.Contains("failure") ? "failure" : before.Contains("skipped") ? "skipped" : "success";
        var scope = new Scope(this, run, plan, job);
        job.Started = job.Ended = Time;
        try
        {
            if (!new WorkflowValues(scope.Find, went).Goes(plan.If)) { (job.Status, job.Conclusion) = ("completed", "skipped"); return; }
            var labels = plan.RunsOn.Select(l => new WorkflowValues(scope.Find, went).Filled(l).ToLowerInvariant()).ToList();
            if (labels.Exists(l => !Labels.Contains(l)))
            {
                job.Status = "waiting";
                job.Notes.Add($"notice\tWaiting for a runner with the label '{labels.First(l => !Labels.Contains(l))}'. This server has one runner, with the labels {string.Join(", ", Labels)}.");
                return;
            }
            foreach (var (name, value) in workflow.Env.Concat(plan.Env)) scope.Env[name] = new WorkflowValues(scope.Find, went).Filled(value);
            Machine.PipelineAtWork = true;
            job.Conclusion = scope.Steps() ? "success" : "failure";
        }
        catch (WorkflowProblem wrong)
        {
            job.Conclusion = "failure";
            job.Notes.Add("error\t" + wrong.Message);
        }
        finally { Machine.PipelineAtWork = false; }
        (job.Status, job.Ended) = ("completed", Time);
        foreach (var (name, value) in plan.Outputs) job.Outputs[name] = new WorkflowValues(scope.Find, "success").Filled(value);
        _repo.Set($"hub/logs/{run.Id}/{job.Id}", scope.Log);
    }

    /// <summary>One job at work: what its steps can ask for, and the log they write.</summary>
    private sealed partial class Scope(SimHub hub, HubRun run, WorkflowJob plan, HubJob job)
    {
        private readonly StringBuilder _log = new();
        private readonly Dictionary<string, (string Outcome, string Conclusion, Dictionary<string, string> Outputs)> _steps = new(StringComparer.Ordinal);
        private Dictionary<string, string> _stepEnv = [];
        private bool _failed;
        private readonly List<string> _hidden = [.. hub.Kept("secrets").Values.Where(v => v.Trim().Length > 0)];
        private SimMachine Machine => hub.Machine;

        public Dictionary<string, string> Env { get; } = new(StringComparer.Ordinal);
        public string Log => _log.ToString();

        // ---- names ----

        public string? Find(string name)
        {
            var parts = name.Split('.', 3);
            var (place, key, rest) = (parts[0], parts.ElementAtOrDefault(1) ?? "", parts.ElementAtOrDefault(2) ?? "");
            return place switch
            {
                "github" => key == "event" ? Event(rest) : Github(key),
                "env" => _stepEnv.GetValueOrDefault(key) ?? Env.GetValueOrDefault(key),
                "secrets" => key == "GITHUB_TOKEN" ? "ghs_simulated" : hub.Kept("secrets").GetValueOrDefault(key),
                "vars" => hub.Kept("variables").GetValueOrDefault(key),
                // Only a job named under "needs" can be asked for anything.
                "needs" => plan.Needs.Contains(key) && run.Jobs.Single(j => j.Id == key) is var other ? rest == "result" ? other.Conclusion : rest.StartsWith("outputs.", StringComparison.Ordinal) ? other.Outputs.GetValueOrDefault(rest[8..]) : null : null,
                "steps" => _steps.TryGetValue(key, out var step) ? rest switch { "outcome" => step.Outcome, "conclusion" => step.Conclusion, _ => rest.StartsWith("outputs.", StringComparison.Ordinal) ? step.Outputs.GetValueOrDefault(rest[8..]) : null } : null,
                "job" => key == "status" ? _failed ? "failure" : "success" : null,
                "runner" => key switch { "os" => "Linux", "arch" => "X64", "name" => Machine.Name, "temp" => Work + "/_temp", "workspace" => hub.Workspace[..hub.Workspace.LastIndexOf('/')], _ => null },
                "inputs" => Input(key),
                _ => null,
            };
        }

        private string? Input(string name) => run.Inputs.FirstOrDefault(i => i.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

        private string? Github(string key) => key switch
        {
            "sha" => run.Commit, "ref" => run.Ref, "ref_name" => run.Pull > 0 ? $"{run.Pull}/merge" : run.Branch, "ref_type" => "branch",
            "head_ref" => run.Pull > 0 ? run.Branch : "", "base_ref" => run.Pull > 0 ? hub.Pull(run.Pull)?.Base : "", "event_name" => run.Event, "actor" or "triggering_actor" => run.Actor,
            "repository" => hub.Name, "repository_owner" => hub.Name.Split('/')[0], "workflow" => run.Workflow, "job" => plan.Id, "workspace" => hub.Workspace, "server_url" => "http://" + Host,
            "run_id" => run.Id.ToString(CultureInfo.InvariantCulture), "run_number" => run.Number.ToString(CultureInfo.InvariantCulture), "run_attempt" => run.Attempt.ToString(CultureInfo.InvariantCulture),
            "token" => "ghs_simulated", _ => null,
        };

        private string? Event(string key)
        {
            if (key.StartsWith("inputs.", StringComparison.Ordinal)) return Input(key[7..]);
            if (run.Pull > 0 && hub.Pull(run.Pull) is { } pull)
                return key switch
                {
                    "number" or "pull_request.number" => pull.Number.ToString(CultureInfo.InvariantCulture), "pull_request.title" => pull.Title, "pull_request.head.sha" => run.Head,
                    "pull_request.head.ref" => pull.Head, "pull_request.base.ref" => pull.Base, "pull_request.merged" => pull.State == "MERGED" ? "true" : "false", _ => null,
                };
            return key switch { "before" => run.Before.Length > 0 ? run.Before : new string('0', 40), "after" => run.Commit, "ref" => run.Ref, "head_commit.message" => hub.Repo.Commit(run.Commit)?.Message, "head_commit.id" => run.Commit, _ => null };
        }

        // ---- steps ----

        /// <summary>Runs the steps in turn. Whether the job went well.</summary>
        public bool Steps()
        {
            var checkouts = new List<string>();
            Begin("Set up job");
            Say($"Runner name: '{Machine.Name}'", $"Machine name: '{Machine.Name}'");
            foreach (var step in plan.Steps.Where(s => s.Uses is { } uses && !uses.StartsWith("actions/checkout@", StringComparison.Ordinal)))
            {
                Say($"##[error]The simulated runner only has actions/checkout, not {step.Uses}. Write the same as a \"run\" step.");
                job.Notes.Add($"error\tThe simulated runner only has actions/checkout, not {step.Uses}. Write the same as a \"run\" step.");
                job.Steps.Add(new("Set up job", "failure"));
                return false;
            }
            Say($"Complete job name: {job.Name}");
            job.Steps.Add(new("Set up job", "success"));
            // The folder is there from the start, and keeps what the last job left in it until a checkout clears it.
            if (!Machine.Files.ContainsKey(hub.Workspace)) Machine.Put(hub.Workspace + "/x", "", Runner, Runner);
            Machine.Files.Remove(hub.Workspace + "/x");
            foreach (var folder in (string[])[hub.Workspace, hub.Workspace[..hub.Workspace.LastIndexOf('/')]]) (Machine.Files[folder].Owner, Machine.Files[folder].Group) = (Runner, Runner);
            foreach (var step in plan.Steps)
            {
                var values = new WorkflowValues(Find, _failed ? "failure" : "success");
                var name = values.Filled(step.Title);
                Begin(name);
                bool goes;
                _stepEnv = [];
                foreach (var (key, value) in step.Env) _stepEnv[key] = values.Filled(value);
                goes = values.Goes(step.If);
                if (!goes)
                {
                    job.Steps.Add(new(name, "skipped"));
                    if (step.Id is not null) _steps[step.Id] = ("skipped", "skipped", []);
                    continue;
                }
                var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
                var well = step.Uses is not null ? Checkout(step, values) : Shell(step, values, outputs);
                if (step.Uses is not null && well) checkouts.Add(name);
                _stepEnv = [];
                if (step.Id is not null) _steps[step.Id] = (well ? "success" : "failure", well || step.GoesOn ? "success" : "failure", outputs);
                job.Steps.Add(new(name, well || step.GoesOn ? "success" : "failure"));
                if (!well && !step.GoesOn) _failed = true;
            }
            foreach (var name in Enumerable.Reverse(checkouts)) job.Steps.Add(new("Post " + name, "success"));
            job.Steps.Add(new("Complete job", "success"));
            return !_failed;
        }

        private string _step = "";
        private void Begin(string name) => _step = name;

        private void Say(params string[] lines)
        {
            foreach (var line in lines) _log.Append(_step.Replace('\t', ' ')).Append('\t').Append(hub.Time.ToString("yyyy-MM-ddTHH:mm:ss.0000000Z ", CultureInfo.InvariantCulture)).Append(Hidden(line)).Append('\n');
        }

        // Nobody gets to read a secret in a log.
        private string Hidden(string line) => _hidden.Aggregate(line, (text, secret) => text.Replace(secret, "***", StringComparison.Ordinal));

        private bool Fails(string why)
        {
            Say("##[error]" + why);
            job.Notes.Add("error\t" + Hidden(why));
            return false;
        }

        private bool Checkout(WorkflowStep step, WorkflowValues values)
        {
            if (step.With.Keys.FirstOrDefault(k => k is not ("ref" or "fetch-depth" or "clean" or "persist-credentials")) is { } other) return Fails($"The simulated actions/checkout takes ref and fetch-depth, not {other}.");
            var asked = values.Filled(step.With.GetValueOrDefault("ref", ""));
            var (from, place) = (hub.Repo, hub.Workspace);
            var id = asked.Length == 0 ? run.Commit : from.Find(asked) ?? from.Find("refs/heads/" + asked);
            Say("##[group]Run " + step.Uses, "with:", $"  repository: {hub.Name}", $"  fetch-depth: {step.With.GetValueOrDefault("fetch-depth", "1")}", "##[endgroup]", $"Syncing repository: {hub.Name}");
            if (id is null || from.Commit(id) is null) return Fails($"A branch or tag with the name '{asked}' could not be found");
            foreach (var path in Machine.Files.Keys.Where(k => k.StartsWith(place + "/", StringComparison.Ordinal)).ToList()) Machine.Files.Remove(path);
            var repo = new SimGitRepo(Machine, place, Runner);
            repo.Set("config", $"[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n\tbare = false\n\tlogallrefupdates = true\n[remote \"origin\"]\n\turl = {hub.Address}\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n");
            repo.Take(from, id);
            if (step.With.GetValueOrDefault("fetch-depth", "1") == "0")
            {
                foreach (var name in from.Branches) { repo.Take(from, from.BranchId(name)!); repo.Set("refs/remotes/origin/" + name, from.BranchId(name) + "\n"); }
                foreach (var name in from.Tags) { repo.Take(from, from.RefId("refs/tags/" + name)!); repo.Set("refs/tags/" + name, from.RefId("refs/tags/" + name) + "\n"); }
            }
            else repo.Set("shallow", id + "\n");
            var branch = asked.Length == 0 ? run.Pull > 0 ? null : run.Branch : from.BranchId(asked) is not null ? asked : null;
            if (branch is null) repo.Set("HEAD", id + "\n");
            else
            {
                repo.Set("refs/remotes/origin/" + branch, id + "\n");
                repo.Set("refs/heads/" + branch, id + "\n");
                repo.Attach(branch);
            }
            var tree = repo.Tree(repo.Commit(id)!.Tree);
            foreach (var (file, entry) in tree) repo.Put(file, entry);
            repo.Index = tree;
            foreach (var (path, folder) in Machine.Files.Where(f => f.Key.StartsWith(place, StringComparison.Ordinal) && f.Value.IsDirectory)) (folder.Owner, folder.Group) = (Runner, Runner);
            Say(branch is null ? $"HEAD is now at {id[..7]} {repo.Commit(id)!.Subject}" : $"Switched to a new branch '{branch}'", id);
            return true;
        }

        private bool Shell(WorkflowStep step, WorkflowValues values, Dictionary<string, string> outputs)
        {
            var script = values.Filled(step.Run!);
            var asked = values.Filled(step.Shell ?? plan.Shell ?? "");
            // GitHub stops a script at the first command that fails. Asked for by name, bash also minds the middle of a pipe.
            var (shell, options, shown) = asked switch
            {
                "" => ("bash", "set -e; ", "/usr/bin/bash -e {0}"),
                "bash" => ("bash", "set -e; set -o pipefail; ", "/usr/bin/bash --noprofile --norc -e -o pipefail {0}"),
                "sh" => ("sh", "set -e; ", "/usr/bin/sh -e {0}"),
                _ => ("", "", ""),
            };
            if (shell.Length == 0) return Fails($"The simulated runner has the shells bash and sh, not {asked}.");
            var env = new Dictionary<string, string>(Env, StringComparer.Ordinal);
            foreach (var (key, value) in _stepEnv) env[key] = value;
            var folder = values.Filled(step.Folder ?? plan.Folder ?? "");
            folder = folder.Length == 0 ? hub.Workspace : folder.StartsWith('/') ? folder : $"{hub.Workspace}/{folder.Trim('.').Trim('/')}".TrimEnd('/');
            Say("##[group]Run " + script.Trim().Split('\n')[0]);
            Say([.. script.TrimEnd('\n').Split('\n'), "shell: " + shown]);
            if (env.Count > 0) Say(["env:", .. env.Select(e => $"  {e.Key}: {e.Value}")]);
            Say("##[endgroup]");
            if (!Machine.Files.TryGetValue(folder, out var there) || !there.IsDirectory)
                return Fails($"An error occurred trying to start process '/usr/bin/{shell}' with working directory '{folder}'. No such file or directory");

            var given = $"{Work}/_temp/_runner_file_commands";
            foreach (var name in (string[])["env", "output", "path", "summary"]) Machine.Put($"{given}/set_{name}", "", Runner, Runner);
            var all = new Dictionary<string, string>(env, StringComparer.Ordinal)
            {
                ["CI"] = "true", ["GITHUB_ACTIONS"] = "true", ["GITHUB_ENV"] = given + "/set_env", ["GITHUB_OUTPUT"] = given + "/set_output", ["GITHUB_PATH"] = given + "/set_path", ["GITHUB_STEP_SUMMARY"] = given + "/set_summary",
                ["RUNNER_TEMP"] = Work + "/_temp", ["RUNNER_OS"] = "Linux", ["RUNNER_ARCH"] = "X64", ["RUNNER_NAME"] = Machine.Name,
            };
            foreach (var key in (string[])["sha", "ref", "ref_name", "ref_type", "head_ref", "base_ref", "event_name", "actor", "repository", "repository_owner", "workflow", "job", "workspace", "server_url", "run_id", "run_number", "run_attempt"])
                all["GITHUB_" + key.ToUpperInvariant()] = Github(key) ?? "";
            var file = $"{Work}/_temp/{run.Id}-{job.Steps.Count}.sh";
            Machine.Put(file, script.EndsWith('\n') ? script : script + "\n", Runner, Runner);
            var ran = new SimCommands(Machine) { Interactive = false }.RunStep(shell, file, options, all, folder, Runner);
            Machine.Files.Remove(file);
            foreach (var raw in (ran.Mixed ?? ran.Output + ran.Error).Split('\n') is [.. var lines, ""] ? lines : [ran.Mixed ?? ran.Output + ran.Error])
                if (raw.Length > 0 || (ran.Mixed ?? ran.Output + ran.Error).Length > 0) Command(raw);
            Take(given + "/set_env", Env);
            Take(given + "/set_output", outputs);
            return ran.Code == 0 || Fails($"Process completed with exit code {ran.Code}.");
        }

        // "::error::text" in the output is shown above the log too.
        private void Command(string line)
        {
            if (Spoken().Match(line) is not { Success: true } word) { Say(line); return; }
            var (kind, text) = (word.Groups[1].Value, word.Groups[2].Value);
            if (kind == "add-mask") { if (text.Trim().Length > 0) _hidden.Add(text); return; }
            Say($"##[{kind}]{text}");
            if (kind is "error" or "warning" or "notice") job.Notes.Add($"{kind}\t{Hidden(text)}");
        }

        [GeneratedRegex(@"\A::(error|warning|notice|debug|group|endgroup|add-mask)(?: [^:]*)?::(.*)\z")] private static partial Regex Spoken();

        // "name=value", or a value of several lines between two marks: "name<<END".
        private void Take(string path, Dictionary<string, string> into)
        {
            var lines = (Machine.Files.GetValueOrDefault(path)?.Content ?? "").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].IndexOf("<<", StringComparison.Ordinal) is > 0 and var mark && !lines[i][..mark].Contains('='))
                {
                    var (name, end, body) = (lines[i][..mark], lines[i][(mark + 2)..], new List<string>());
                    while (++i < lines.Length && lines[i] != end) body.Add(lines[i]);
                    into[name] = string.Join('\n', body);
                }
                else if (lines[i].IndexOf('=') is > 0 and var equals) into[lines[i][..equals]] = lines[i][(equals + 1)..];
                else if (lines[i].Length > 0) throw new WorkflowProblem($"Unable to process file command '{path[(path.LastIndexOf('/') + 5)..]}' successfully. Invalid format '{lines[i]}'");
            }
        }
    }
}
