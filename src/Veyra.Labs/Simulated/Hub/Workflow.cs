using System.Globalization;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>A pipeline as written in .github/workflows, in the format of GitHub Actions.</summary>
internal sealed record Workflow(string File, string Name, IReadOnlyDictionary<string, WorkflowTrigger> On, IReadOnlyDictionary<string, string> Env, List<WorkflowJob> Jobs);

/// <summary>What has to be true of an event. Lists are empty when nothing was asked.</summary>
internal sealed record WorkflowTrigger(List<string> Branches, List<string> NotBranches, List<string> Tags, List<string> Paths, List<string> NotPaths, Dictionary<string, string> Inputs)
{
    /// <summary>Asked for tags only, a push of a branch does not count.</summary>
    public bool TagsOnly => Tags.Count > 0 && Branches.Count == 0 && NotBranches.Count == 0;
}

internal sealed record WorkflowJob(string Id, string Name, List<string> Needs, string? If, List<string> RunsOn, IReadOnlyDictionary<string, string> Env,
    IReadOnlyDictionary<string, string> Outputs, string? Shell, string? Folder, List<WorkflowStep> Steps);

internal sealed record WorkflowStep(string? Id, string? Name, string? If, string? Run, string? Uses, IReadOnlyDictionary<string, string> With, IReadOnlyDictionary<string, string> Env,
    string? Shell, string? Folder, bool GoesOn)
{
    /// <summary>How the step is called in the list and the log when it has no name.</summary>
    public string Title => Name ?? "Run " + (Uses ?? Run!.Trim().Split('\n')[0]);
}

/// <summary>Why a pipeline file cannot be used. GitHub shows it on the run that never started.</summary>
internal sealed class WorkflowProblem(string message) : Exception(message);

/// <summary>Reads a pipeline file, and refuses what GitHub refuses, with the line and column.</summary>
internal static partial class WorkflowReader
{
    // Accepted, though they change nothing here: there is one runner, and it does one thing at a time.
    private static readonly string[] TopKeys = ["name", "run-name", "on", "env", "defaults", "jobs", "permissions", "concurrency"];
    private static readonly string[] JobKeys = ["name", "needs", "if", "runs-on", "env", "outputs", "defaults", "steps", "permissions", "concurrency", "environment", "timeout-minutes", "continue-on-error"];
    private static readonly string[] StepKeys = ["name", "id", "if", "run", "uses", "with", "env", "shell", "working-directory", "continue-on-error", "timeout-minutes"];
    private static readonly string[] MissingKeys = ["strategy", "services", "container"];
    private static readonly string[] Events = ["push", "pull_request", "workflow_dispatch", "schedule"];

    public static Workflow Read(string file, string text)
    {
        var blocks = new List<string>();
        var (root, problem) = Yaml.Parse(YamlBlocks.SetAside(text, blocks));
        if (problem is not null) throw new WorkflowProblem($"You have an error in your yaml syntax on line {problem.Line}: {problem.Message}");
        if (root is not Yaml.Mapping top || top.Entries.Count == 0) throw new WorkflowProblem("No event triggers defined in `on`");
        return new Reading(file, blocks).Workflow(top);
    }

    /// <summary>One file being read, with the texts that were set aside from it.</summary>
    private sealed class Reading(string file, List<string> blocks)
    {
        private static WorkflowProblem At(Yaml.Node node, string what) => new($"(Line: {node.Line}, Col: {node.Column}): {what}");

        private string Text(Yaml.Node node) => node is Yaml.Scalar scalar
            ? scalar.Value.StartsWith('\u0001') ? blocks[int.Parse(scalar.Value[1..], CultureInfo.InvariantCulture)] : scalar.Value
            : throw At(node, $"A {(node is Yaml.Mapping ? "mapping" : "sequence")} was not expected");

        private string? Text(Yaml.Mapping from, string key) => from[key] is { } node ? Text(node) : null;

        // One value, or a list of them.
        private List<string> Texts(Yaml.Node? node) => node switch { null => [], Yaml.Sequence list => [.. list.Items.Select(Text)], _ => [Text(node)] };

        private Dictionary<string, string> Values(Yaml.Mapping from, string key)
        {
            if (from[key] is not { } node || node is Yaml.Scalar { Value: "" }) return [];
            if (node is not Yaml.Mapping map) throw At(node, "A mapping was expected");
            var values = map.Entries.ToDictionary(e => e.Key, e => Text(e.Value), StringComparer.Ordinal);
            foreach (var entry in map.Entries) Expressions(entry.Value, Text(entry.Value));
            return values;
        }

        private static void Known(Yaml.Mapping map, string[] keys)
        {
            foreach (var entry in map.Entries)
                if (MissingKeys.Contains(entry.Key) && !keys.Contains(entry.Key) && keys == JobKeys) throw new WorkflowProblem($"(Line: {entry.Line}, Col: {entry.Column}): the simulated server does not have '{entry.Key}'");
                else if (!keys.Contains(entry.Key)) throw new WorkflowProblem($"(Line: {entry.Line}, Col: {entry.Column}): Unexpected value '{entry.Key}'");
        }

        private static void Expressions(Yaml.Node node, string text)
        {
            foreach (Match match in WorkflowValues.Marked().Matches(text))
                if (WorkflowValues.Mistake(match.Groups[1].Value.Trim()) is { } why) throw At(node, why);
        }

        // A condition may be written with or without ${{ }}.
        private string? Condition(Yaml.Mapping from)
        {
            if (from["if"] is not { } node) return null;
            var text = Text(node).Trim();
            var bare = WorkflowValues.Bare(text);
            if (WorkflowValues.Mistake(bare) is { } why) throw At(node, why);
            return bare;
        }

        private (string? Shell, string? Folder) Defaults(Yaml.Mapping from)
        {
            if (from["defaults"] is not Yaml.Mapping defaults || defaults["run"] is not Yaml.Mapping run) return (null, null);
            Known(defaults, ["run"]);
            Known(run, ["shell", "working-directory"]);
            return (Text(run, "shell"), Text(run, "working-directory"));
        }

        public Workflow Workflow(Yaml.Mapping top)
        {
            Known(top, TopKeys);
            if (top["on"] is not { } on) throw new WorkflowProblem("No event triggers defined in `on`");
            if (top["jobs"] is not Yaml.Mapping jobs || jobs.Entries.Count == 0) throw top["jobs"] is { } empty ? At(empty, "Unexpected value ''") : At(top, "Required property is missing: jobs");
            var defaults = Defaults(top);
            var read = jobs.Entries.Select(e => Job(e, defaults)).ToList();
            foreach (var (job, entry) in read.Zip(jobs.Entries))
                foreach (var need in job.Needs)
                    if (!read.Exists(j => j.Id == need)) throw At(((Yaml.Mapping)entry.Value)["needs"]!, $"Job '{job.Id}' depends on unknown job '{need}'.");
            if (Circle(read) is { } stuck) throw new WorkflowProblem($"The workflow must contain at least one job with no dependencies. Job '{stuck}' waits for itself.");
            return new(file, Text(top, "name") is { Length: > 0 } name ? name : file, Triggers(on), Values(top, "env"), read);
        }

        private static string? Circle(List<WorkflowJob> jobs)
        {
            var done = new HashSet<string>(StringComparer.Ordinal);
            while (done.Count < jobs.Count)
            {
                var ready = jobs.Where(j => !done.Contains(j.Id) && j.Needs.TrueForAll(done.Contains)).Select(j => j.Id).ToList();
                if (ready.Count == 0) return jobs.First(j => !done.Contains(j.Id)).Id;
                done.UnionWith(ready);
            }
            return null;
        }

        private Dictionary<string, WorkflowTrigger> Triggers(Yaml.Node on)
        {
            var triggers = new Dictionary<string, WorkflowTrigger>(StringComparer.Ordinal);
            var asked = on is Yaml.Mapping map ? map.Entries.Select(e => (e.Key, Node: (Yaml.Node?)e.Value, At: e.Value)) : Texts(on).Select(t => (Key: t, Node: (Yaml.Node?)null, At: on));
            foreach (var (name, node, at) in asked)
            {
                if (!Events.Contains(name)) throw At(at, OtherEvents().IsMatch(name) ? $"the simulated server does not have the event '{name}'" : $"Unexpected value '{name}'");
                var filter = node as Yaml.Mapping;
                if (filter is not null && name != "schedule") Known(filter, name == "workflow_dispatch" ? ["inputs"] : ["branches", "branches-ignore", "tags", "tags-ignore", "paths", "paths-ignore", "types"]);
                List<string> Of(string key) => Texts(filter?[key]);
                if (Of("branches").Count > 0 && Of("branches-ignore").Count > 0) throw At(at, "you may only define one of `branches` and `branches-ignore` for a single event");
                var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
                if (filter?["inputs"] is Yaml.Mapping given)
                    foreach (var input in given.Entries) inputs[input.Key] = input.Value is Yaml.Mapping about && about["default"] is { } preset ? Text(preset) : "";
                triggers[name] = new(Of("branches"), Of("branches-ignore"), Of("tags"), Of("paths"), Of("paths-ignore"), inputs);
            }
            return triggers.Count > 0 ? triggers : throw new WorkflowProblem("No event triggers defined in `on`");
        }

        private WorkflowJob Job(Yaml.Entry entry, (string? Shell, string? Folder) above)
        {
            if (!Name().IsMatch(entry.Key)) throw new WorkflowProblem($"(Line: {entry.Line}, Col: {entry.Column}): The identifier '{entry.Key}' is invalid. IDs may only contain alphanumeric characters, '_', and '-'. IDs must start with a letter or '_' and must be less than 100 characters.");
            if (entry.Value is not Yaml.Mapping job) throw At(entry.Value, "Unexpected value ''");
            Known(job, JobKeys);
            if (job["runs-on"] is not { } where) throw At(job, "Required property is missing: runs-on");
            if (job["steps"] is not Yaml.Sequence list || list.Items.Count == 0) throw job["steps"] is { } none ? At(none, "Unexpected value ''") : At(job, "Required property is missing: steps");
            var own = Defaults(job);
            var steps = list.Items.Select(Step).ToList();
            if (steps.Where(s => s.Id is not null).GroupBy(s => s.Id).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw At(list, $"The identifier '{twice.Key}' may not be used more than once within the same scope.");
            return new(entry.Key, Text(job, "name") ?? entry.Key, Texts(job["needs"]), Condition(job), Texts(where), Values(job, "env"), Values(job, "outputs"),
                own.Shell ?? above.Shell, own.Folder ?? above.Folder, steps);
        }

        private WorkflowStep Step(Yaml.Node node)
        {
            if (node is not Yaml.Mapping step) throw At(node, "A mapping was expected");
            Known(step, StepKeys);
            var (run, uses) = (Text(step, "run"), Text(step, "uses"));
            if (run is null && uses is null) throw At(node, "Required property is missing: run, uses");
            if (run is not null && uses is not null) throw At(step["uses"]!, "Unexpected value 'uses'");
            if (run is not null) Expressions(step["run"]!, run);
            if (uses is not null && !Action().IsMatch(uses)) throw At(step["uses"]!, $"Expected format {{org}}/{{repo}}[/path]@ref. Actual '{uses}'");
            return new(Text(step, "id"), Text(step, "name"), Condition(step), run, uses, Values(step, "with"), Values(step, "env"), Text(step, "shell"), Text(step, "working-directory"), Text(step, "continue-on-error") == "true");
        }
    }

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_-]*\z")] private static partial Regex Name();
    [GeneratedRegex(@"\A[\w.-]+/[\w./-]+@[\w./-]+\z")] private static partial Regex Action();
    [GeneratedRegex(@"\A(workflow_run|workflow_call|release|issues|issue_comment|create|delete|label|merge_group|repository_dispatch|pull_request_target|pull_request_review)\z")] private static partial Regex OtherEvents();

    // ---- does an event count? ----------------------------------------------------------------

    /// <summary>Whether a push or a pull request starts the pipeline. Branch is where it was pushed, or what the pull request goes into.</summary>
    public static bool Starts(WorkflowTrigger trigger, string branch, IReadOnlyCollection<string> changed)
    {
        if (trigger.TagsOnly) return false;
        if (trigger.Branches.Count > 0 && !Matches(trigger.Branches, branch) || trigger.NotBranches.Count > 0 && Matches(trigger.NotBranches, branch)) return false;
        if (trigger.Paths.Count > 0 && !changed.Any(c => Matches(trigger.Paths, c))) return false;
        return trigger.NotPaths.Count == 0 || changed.Any(c => !Matches(trigger.NotPaths, c));
    }

    // The last pattern that fits decides, and one with "!" takes back.
    private static bool Matches(List<string> patterns, string name) => patterns.Aggregate(false, (yes, pattern) => pattern.StartsWith('!') ? yes && !Glob(pattern[1..]).IsMatch(name) : yes || Glob(pattern).IsMatch(name));

    private static Regex Glob(string pattern) => new(@"\A" + Regex.Escape(pattern).Replace(@"\*\*/", "(.*/)?", StringComparison.Ordinal).Replace(@"\*\*", ".*", StringComparison.Ordinal)
        .Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace(@"\?", "[^/]", StringComparison.Ordinal) + @"\z", RegexOptions.None, TimeSpan.FromSeconds(1));
}
