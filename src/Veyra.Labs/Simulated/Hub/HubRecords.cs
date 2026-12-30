using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>A pull request.</summary>
internal sealed record HubPull(int Number, string Title, string Body, string Head, string Base, string Author, DateTime Created)
{
    /// <summary>OPEN, MERGED or CLOSED.</summary>
    public string State { get; set; } = "OPEN";
    /// <summary>The last commit of the branch, kept when the branch is gone.</summary>
    public string HeadId { get; set; } = "";
    public string BaseId { get; set; } = "";
    public string MergedAs { get; set; } = "";
    public string MergedBy { get; set; } = "";
    public DateTime Closed { get; set; }

    public string Write() => new RecordText().Add("number", Number).Add("title", Title).Add("body", Body).Add("head", Head).Add("base", Base).Add("author", Author).Add("created", Created.Ticks)
        .Add("state", State).Add("headid", HeadId).Add("baseid", BaseId).Add("mergedas", MergedAs).Add("mergedby", MergedBy).Add("closed", Closed.Ticks).ToString();

    public static HubPull Read(string text) => RecordText.Read(text) is var from
        ? new((int)from.Number("number"), from.One("title"), from.One("body"), from.One("head"), from.One("base"), from.One("author"), from.Time("created"))
        {
            State = from.One("state"), HeadId = from.One("headid"), BaseId = from.One("baseid"), MergedAs = from.One("mergedas"), MergedBy = from.One("mergedby"), Closed = from.Time("closed"),
        } : throw new FormatException();
}

/// <summary>One time a pipeline ran. Status is queued or completed; Conclusion is success, failure or skipped.</summary>
internal sealed class HubRun
{
    public long Id, Number, Attempt = 1;
    public string Workflow = "", File = "", Title = "", Event = "", Branch = "", Actor = "", Status = "queued", Conclusion = "";
    /// <summary>The commit that is built, and the name it goes by. For a pull request that is the branch already merged into its base.</summary>
    public string Commit = "", Ref = "";
    /// <summary>The commit the result counts for: the last one of the branch.</summary>
    public string Head = "", Before = "";
    public int Pull;
    /// <summary>What is wrong with the pipeline file, when it never started.</summary>
    public string Problem = "";
    public DateTime Created;
    public List<string> Inputs = [];
    public List<HubJob> Jobs = [];

    public bool Failed => Conclusion == "failure";
    /// <summary>When its last job ended.</summary>
    public DateTime Ended => Jobs.Select(j => j.Ended).Append(Created).Max();

    public string Write()
    {
        var text = new RecordText().Add("id", Id).Add("number", Number).Add("attempt", Attempt).Add("workflow", Workflow).Add("file", File).Add("title", Title).Add("event", Event)
            .Add("branch", Branch).Add("actor", Actor).Add("status", Status).Add("conclusion", Conclusion).Add("commit", Commit).Add("ref", Ref).Add("head", Head).Add("before", Before)
            .Add("pull", Pull).Add("problem", Problem).Add("created", Created.Ticks).All("input", Inputs);
        foreach (var job in Jobs)
            text.Add("job", $"{job.Id}\t{job.Status}\t{job.Conclusion}\t{job.Started.Ticks}\t{job.Ended.Ticks}\t{job.Name}")
                .All("step", job.Steps.Select(s => $"{s.Conclusion}\t{s.Name}")).All("output", job.Outputs.Select(o => $"{o.Key}\t{o.Value}")).All("note", job.Notes);
        return text.ToString();
    }

    public static HubRun Read(string text)
    {
        var from = RecordText.Read(text);
        var run = new HubRun
        {
            Id = from.Number("id"), Number = from.Number("number"), Attempt = from.Number("attempt"), Workflow = from.One("workflow"), File = from.One("file"), Title = from.One("title"), Event = from.One("event"),
            Branch = from.One("branch"), Actor = from.One("actor"), Status = from.One("status"), Conclusion = from.One("conclusion"), Commit = from.One("commit"), Ref = from.One("ref"), Head = from.One("head"),
            Before = from.One("before"), Pull = (int)from.Number("pull"), Problem = from.One("problem"), Created = from.Time("created"), Inputs = from.Many("input"),
        };
        // Steps and outputs stand under the job they belong to.
        foreach (var (name, value) in from.Lines)
        {
            var parts = value.Split('\t');
            if (name == "job")
                run.Jobs.Add(new()
                {
                    Id = parts[0], Status = parts[1], Conclusion = parts[2], Started = new(long.Parse(parts[3], CultureInfo.InvariantCulture)), Ended = new(long.Parse(parts[4], CultureInfo.InvariantCulture)), Name = parts[5],
                });
            else if (name == "step") run.Jobs[^1].Steps.Add(new(parts[1], parts[0]));
            else if (name == "output") run.Jobs[^1].Outputs[parts[0]] = string.Join('\t', parts.Skip(1));
            else if (name == "note") run.Jobs[^1].Notes.Add(value);
        }
        return run;
    }

    /// <summary>Jobs have numbers of their own.</summary>
    public long JobId(HubJob job) => Id * 10 + Jobs.IndexOf(job);
}

internal sealed class HubJob
{
    public string Id = "", Name = "", Status = "queued", Conclusion = "";
    public DateTime Started, Ended;
    public List<HubStep> Steps = [];
    public Dictionary<string, string> Outputs = new(StringComparer.Ordinal);
    /// <summary>What is shown above the log: "error" and the text after it, for one.</summary>
    public List<string> Notes = [];
}

internal sealed record HubStep(string Name, string Conclusion);
