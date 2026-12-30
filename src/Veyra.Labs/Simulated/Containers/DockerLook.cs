using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>docker ps, logs, port and inspect: what can be seen of a container.</summary>
public sealed partial class SimCommands
{
    private static string Table(List<string[]> rows) =>
        string.Concat(rows.Select(row => string.Concat(row.Select((cell, i) =>
            i == row.Length - 1 ? cell : cell.PadRight(Math.Max(10, rows.Max(r => r[i].Length) + 3)))).TrimEnd() + "\n"));

    private string Ago(DateTime then)
    {
        var passed = machine.Now - then;
        return passed.TotalSeconds < 1 ? "Less than a second" : passed.TotalSeconds < 2 ? "1 second" : passed.TotalSeconds < 60 ? $"{(int)passed.TotalSeconds} seconds"
            : passed.TotalMinutes < 2 ? "About a minute" : passed.TotalMinutes < 60 ? $"{(int)passed.TotalMinutes} minutes"
            : passed.TotalHours < 2 ? "About an hour" : passed.TotalHours < 48 ? $"{(int)passed.TotalHours} hours" : $"{(int)passed.TotalDays} days";
    }

    private string PortList(Container c)
    {
        if (!c.Running) return "";
        var published = c.Ports.Select(p => $"{p.Address}:{p.Outside}->{p.Inside}/tcp").ToList();
        published.AddRange(ImageOf(c).Exposed.Where(e => !c.Ports.Exists(p => p.Inside.ToString(CultureInfo.InvariantCulture) == e)).Select(e => e + "/tcp"));
        return string.Join(", ", published);
    }

    private static string CommandOf(Container c)
    {
        var command = string.Join(' ', c.Command);
        return $"\"{(command.Length > 20 ? command[..19] + "…" : command)}\"";
    }

    private string? ContainerField(Container c, string field) => field switch
    {
        ".ID" => c.Short, ".Image" => c.Image, ".Names" => c.Name, ".State" => c.Status, ".Status" => StatusOf(c), ".Ports" => PortList(c), ".Command" => CommandOf(c), ".RunningFor" => Ago(c.Created) + " ago",
        ".Networks" => string.Join(',', c.Networks), ".Mounts" => string.Join(',', c.Mounts.Select(m => m.Source)), ".Name" => c.Name, ".Service" => c.Service, _ => null,
    };

    private Result DockerList(List<string> args)
    {
        var all = args.Remove("-a") | args.Remove("--all");
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        args.Remove("--no-trunc");
        if (args.Remove("-aq") | args.Remove("-qa")) all = quiet = true;
        string? format = null;
        List<(string Key, string Value)> filters = [];
        for (var i = 0; i < args.Count; i++)
        {
            var (name, value) = args[i].Split('=', 2) is [var left, var right] && left.StartsWith("--", StringComparison.Ordinal) ? (left, right)
                : (args[i], i + 1 < args.Count ? args[++i] : null);
            if (name == "--format" && value is not null) format = value;
            else if (name is "-f" or "--filter" or "-af" or "-qf" or "-aqf" && value?.Split('=', 2) is ["name" or "status" or "health" or "ancestor" or "volume" or "network" or "label", var wanted])
            {
                (all, quiet) = (all || name.Contains('a') && name[1] != '-', quiet || name.Contains('q'));
                filters.Add((value.Split('=')[0], wanted));
            }
            else return Fail($"docker: the simulated server only has docker ps with -a, -q, --format and -f name=, status=, health=, ancestor=, volume=, network= or label=, not {name}", 125);
        }
        // As docker does, asking for a status looks at stopped containers too, and a name is a pattern found anywhere.
        all |= filters.Exists(f => f.Key == "status");
        var shown = Containers().Where(c => (all || c.Running || c.Status == "restarting") && filters.GroupBy(f => f.Key).All(g => g.Any(f => f.Key switch
        {
            "status" => c.Status == f.Value, "health" => HealthOf(c) == f.Value, "ancestor" => PlainName(c.Image) == PlainName(f.Value) || c.ImageId.StartsWith(f.Value, StringComparison.Ordinal),
            "volume" => c.Mounts.Exists(m => m.Source == f.Value || m.Target == f.Value), "network" => c.Networks.Contains(f.Value), "label" => c.Labels.Exists(l => l == f.Value || !f.Value.Contains('=') && l.StartsWith(f.Value + "=", StringComparison.Ordinal)),
            _ => Regex.IsMatch(c.Name, f.Value.Replace("^/", "^"), RegexOptions.None, SimMachine.LongestMatch),
        }))).ToList();
        if (format is not null) return Formatted(format, shown);
        if (quiet) return new Result(string.Concat(shown.Select(c => c.Short + "\n")));
        List<string[]> rows = [["CONTAINER ID", "IMAGE", "COMMAND", "CREATED", "STATUS", "PORTS", "NAMES"]];
        rows.AddRange(shown.Select(c => new[] { c.Short, c.Image, CommandOf(c), Ago(c.Created) + " ago", StatusOf(c), PortList(c), c.Name }));
        return new Result(Table(rows));
    }

    private Result Formatted(string format, List<Container> shown)
    {
        var table = format.StartsWith("table ", StringComparison.Ordinal);
        if (table) format = format[6..];
        var lines = new List<string[]>();
        if (table) lines.Add([.. TemplateField().Replace(format, m => m.Groups[1].Value[1..].ToUpperInvariant()).Replace("\\t", "\t").Split('\t')]);
        foreach (var c in shown)
        {
            var line = TemplateField().Replace(format, m => ContainerField(c, m.Groups[1].Value) ?? m.Value);
            if (line.Contains("{{", StringComparison.Ordinal)) return Fail("docker: the simulated server fills in {{.ID}}, {{.Image}}, {{.Names}}, {{.State}}, {{.Status}}, {{.Ports}}, {{.Networks}} and {{.Mounts}}", 125);
            lines.Add(line.Replace("\\t", "\t").Split('\t'));
        }
        return new Result(table ? Table(lines) : string.Concat(lines.Select(l => string.Join('\t', l) + "\n")));
    }

    private Result DockerLogs(List<string> args)
    {
        var tail = int.MaxValue;
        for (var i = args.Count - 1; i >= 0; i--)
        {
            if (args[i] is "--tail" or "-n" && i + 1 < args.Count) { tail = int.TryParse(args[i + 1], out var n) ? n : int.MaxValue; args.RemoveRange(i, 2); }
            else if (args[i].StartsWith("--tail=", StringComparison.Ordinal)) { tail = int.TryParse(args[i][7..], out var n) ? n : int.MaxValue; args.RemoveAt(i); }
        }
        if (args.Remove("-f") | args.Remove("--follow")) return Fail("The simulated server shows a log as it is now. Leave out -f, and run docker logs again to see what is new.", 125);
        if (args.Count != 1 || args[0].StartsWith('-')) return Fail("docker: the simulated server only has docker logs [--tail N] CONTAINER", 125);
        if (FindContainer(args[0]) is not { } c) return DockerError($"No such container: {args[0]}");
        return new Result(string.Concat(SimGitDiff.Lines(ContainerLog(c)).TakeLast(tail)));
    }

    private Result DockerPort(List<string> args)
    {
        if (args.Count is not (1 or 2)) return DockerUsage("port", "at least 1 argument");
        if (FindContainer(args[0]) is not { } c) return DockerError($"No such container: {args[0]}");
        var ports = c.Running ? c.Ports : [];
        if (args.Count == 1) return new Result(string.Concat(ports.Select(p => $"{p.Inside}/tcp -> {p.Address}:{p.Outside}\n")));
        var asked = ports.Where(p => p.Inside.ToString(CultureInfo.InvariantCulture) == args[1].Split('/')[0]).ToList();
        return asked.Count == 0 ? Fail($"no public port '{args[1]}' published for {args[0]}") : new Result(string.Concat(asked.Select(p => $"{p.Address}:{p.Outside}\n")));
    }

    // ---- inspect -----------------------------------------------------------------------------

    private static JsonArray List(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)JsonValue.Create(v)!)]);
    private static string Time(DateTime at) => at == default ? "0001-01-01T00:00:00Z" : at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private JsonObject Inspected(Container c)
    {
        JsonObject Ports(Func<ContainerPort, JsonObject> host)
        {
            var ports = new JsonObject();
            foreach (var group in c.Ports.GroupBy(p => p.Inside)) ports[group.Key + "/tcp"] = new JsonArray([.. group.Select(p => (JsonNode)host(p))]);
            return ports;
        }
        var image = ImageOf(c);
        var entry = c.Command.Take(image.Entrypoint.Count).SequenceEqual(image.Entrypoint) ? image.Entrypoint : [];
        var state = new JsonObject
        {
            ["Status"] = c.Status, ["Running"] = c.Running, ["Restarting"] = c.Status == "restarting", ["ExitCode"] = c.Exit, ["StartedAt"] = Time(c.Started), ["FinishedAt"] = Time(c.Finished),
        };
        if (HealthOf(c) is { Length: > 0 } health)
        {
            var ran = health == "starting" ? new Result("") : RunHealth(c);
            state["Health"] = new JsonObject { ["Status"] = health, ["FailingStreak"] = health == "unhealthy" ? c.Health!.Retries : 0, ["Log"] = new JsonArray(new JsonObject { ["ExitCode"] = ran.Code, ["Output"] = ran.Output + ran.Error }) };
        }
        var networks = new JsonObject();
        foreach (var network in c.Networks) networks[network] = new JsonObject { ["Aliases"] = List(c.Aliases), ["IPAddress"] = AddressOf(c, network) };
        return new JsonObject
        {
            ["Id"] = c.Id, ["Created"] = Time(c.Created), ["Path"] = c.Command[0], ["Args"] = List(c.Command.Skip(1)), ["State"] = state, ["Image"] = "sha256:" + image.Id, ["Name"] = "/" + c.Name, ["RestartCount"] = c.Restarts,
            ["HostConfig"] = new JsonObject
            {
                ["Binds"] = List(c.Mounts.Where(m => !m.Anonymous).Select(m => $"{m.Source}:{m.Target}{(m.ReadOnly ? ":ro" : "")}")), ["NetworkMode"] = c.Networks.FirstOrDefault() ?? "none",
                ["PortBindings"] = Ports(p => new JsonObject { ["HostIp"] = p.Address == "0.0.0.0" ? "" : p.Address, ["HostPort"] = p.Outside.ToString(CultureInfo.InvariantCulture) }),
                ["RestartPolicy"] = new JsonObject { ["Name"] = c.Restart.Split(':')[0], ["MaximumRetryCount"] = c.Restart.Contains(':') ? int.Parse(c.Restart.Split(':')[1], CultureInfo.InvariantCulture) : 0 },
            },
            ["Mounts"] = new JsonArray([.. c.Mounts.Select(m => (JsonNode)(m.Kind == "volume"
                ? new JsonObject { ["Type"] = "volume", ["Name"] = m.Source, ["Source"] = SourceOf(m), ["Destination"] = m.Target, ["RW"] = !m.ReadOnly }
                : new JsonObject { ["Type"] = "bind", ["Source"] = m.Source, ["Destination"] = m.Target, ["RW"] = !m.ReadOnly }))]),
            ["Config"] = new JsonObject
            {
                ["Hostname"] = c.Host.Length > 0 ? c.Host : c.Short, ["User"] = c.User, ["Env"] = List(c.Env), ["Cmd"] = List(c.Command.Skip(entry.Count)), ["Image"] = c.Image, ["WorkingDir"] = c.WorkDir,
                ["Entrypoint"] = entry.Count > 0 ? List(entry) : null, ["Healthcheck"] = Healthcheck(c.Health), ["Labels"] = Labels(c.Labels),
            },
            ["NetworkSettings"] = new JsonObject
            {
                ["Ports"] = c.Running ? Ports(p => new JsonObject { ["HostIp"] = p.Address, ["HostPort"] = p.Outside.ToString(CultureInfo.InvariantCulture) }) : new JsonObject(), ["IPAddress"] = AddressOf(c), ["Networks"] = networks,
            },
        };
    }

    private static JsonObject Inspected(ContainerImage image) => new()
    {
        ["Id"] = "sha256:" + image.Id, ["RepoTags"] = List([image.Name]), ["Created"] = Time(image.Created),
        ["Config"] = new JsonObject
        {
            ["User"] = image.User, ["ExposedPorts"] = new JsonObject(image.Exposed.Select(e => KeyValuePair.Create(e + "/tcp", (JsonNode?)new JsonObject()))), ["Env"] = List(image.Env), ["Entrypoint"] = List(image.Entrypoint), ["Cmd"] = List(image.Command),
            ["Volumes"] = new JsonObject(image.Volumes.Select(v => KeyValuePair.Create(v, (JsonNode?)new JsonObject()))), ["WorkingDir"] = image.WorkDir,
            ["Healthcheck"] = Healthcheck(image.Health), ["Labels"] = Labels(image.Labels),
        },
        ["Architecture"] = "amd64", ["Os"] = "linux", ["Size"] = (long)Bytes(image.Size), ["RootFS"] = new JsonObject { ["Type"] = "layers", ["Layers"] = List(image.Layers.Select(l => "sha256:" + l)) },
    };

    private static JsonObject Labels(List<string> labels) =>
        new(labels.Select(l => l.Split('=', 2)).OrderBy(l => l[0], StringComparer.Ordinal).Select(l => KeyValuePair.Create(l[0], (JsonNode?)l[1])));

    private static JsonObject? Healthcheck(ContainerHealth? health) => health is null ? null : new() { ["Test"] = List(health.Test), ["Retries"] = health.Retries };

    private static string Json(JsonNode node, bool indented = true)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented, IndentSize = 4, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            node.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private Result DockerInspect(List<string> args)
    {
        string? format = null;
        if (args.FindIndex(a => a is "-f" or "--format" || a.StartsWith("--format=", StringComparison.Ordinal)) is >= 0 and var at)
        {
            var joined = args[at].Contains('=') && args[at].StartsWith("--", StringComparison.Ordinal);
            if (!joined && at + 1 >= args.Count) return Fail("flag needs an argument: " + args[at]);
            format = joined ? args[at][9..] : args[at + 1];
            args.RemoveRange(at, joined ? 1 : 2);
        }
        args.RemoveAll(a => a.StartsWith("--type", StringComparison.Ordinal));
        if (args.Count == 0 || args.Any(a => a.StartsWith('-'))) return Fail("docker: the simulated server only has docker inspect [-f TEMPLATE] NAME", 125);
        var found = new List<JsonObject>();
        var errors = new StringBuilder();
        foreach (var name in args)
            if (FindContainer(name) is { } c) found.Add(Inspected(c));
            else if (FindImage(name) is { } image) found.Add(Inspected(image));
            else if (HasVolume(name)) found.Add(InspectedVolume(name));
            else if (HasNetwork(name)) found.Add(InspectedNetwork(name));
            else errors.Append($"error: no such object: {name}\n");
        if (format is null) return new Result(Json(new JsonArray([.. found.Cast<JsonNode>()])) + "\n", errors.Length > 0 ? 1 : 0, errors.ToString());
        var output = new StringBuilder();
        foreach (var item in found)
        {
            string? missing = null;
            var line = InspectField().Replace(format, match =>
            {
                JsonNode? node = item;
                foreach (var key in match.Groups["path"].Value.Split('.', StringSplitOptions.RemoveEmptyEntries))
                    if (node is JsonObject map && map.TryGetPropertyValue(key, out var next)) node = next;
                    else { missing ??= key; return ""; }
                // "index" takes one entry out of a map. One that is not there is empty.
                if (match.Groups["entry"] is { Success: true } entry) return node is JsonObject from && from.TryGetPropertyValue(entry.Value, out var held) && held is not null ? held.ToString() : "";
                if (match.Groups["json"].Success) return node is null ? "null" : Json(node, indented: false);
                // Lists print the way Go prints them, "[a b]", and maps as "map[a:b]".
                return node switch
                {
                    null => "<nil>",
                    JsonValue value => value.ToString() is "True" or "False" ? value.ToString().ToLowerInvariant() : value.ToString(),
                    JsonArray list when list.All(i => i is JsonValue) => $"[{string.Join(' ', list.Select(i => i!.ToString()))}]",
                    JsonObject map when map.All(i => i.Value is JsonValue) => $"map[{string.Join(' ', map.Select(i => $"{i.Key}:{i.Value}"))}]",
                    _ => Json(node),
                };
            });
            if (missing is not null) return Fail($"template parsing error: template: :1: executing \"\" at <.{missing}>: map has no entry for key \"{missing}\"");
            if (line.Contains("{{", StringComparison.Ordinal)) return Fail("docker: the simulated server only fills in fields such as {{.State.Status}}");
            output.Append(line).Append('\n');
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    [GeneratedRegex(@"\{\{\s*((?:\.\w+)+)\s*\}\}")]
    private static partial Regex TemplateField();

    // {{.Name}}, {{json .Config}} and {{index .Config.Labels "name"}}.
    [GeneratedRegex("""\{\{\s*(?:(?<json>json)\s+(?<path>(?:\.\w+)+|\.)|index\s+(?<path>(?:\.\w+)+)\s+"(?<entry>[^"]*)"|(?<path>(?:\.\w+)+))\s*\}\}""")]
    private static partial Regex InspectField();
}
