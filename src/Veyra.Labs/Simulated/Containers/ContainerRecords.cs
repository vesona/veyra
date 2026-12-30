using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>A program packed with its files: a ready one from the registry, or one the learner built.</summary>
internal sealed class ContainerImage
{
    public string Id = "", Repository = "", Tag = "latest", Size = "";
    /// <summary>What the first image it was built from holds: python, postgres, nginx, alpine or hello.</summary>
    public string Kind = "";
    /// <summary>Alpine has other commands than Debian, and other error texts.</summary>
    public bool Alpine;
    public DateTime Created;
    public List<string> Entrypoint = [], Command = [], Env = [], Exposed = [], Volumes = [], Layers = [];
    /// <summary>Notes about it, each as "name=value".</summary>
    public List<string> Labels = [];
    /// <summary>For a built image: each step with the layer it made, if it made one.</summary>
    public List<string> Steps = [];
    /// <summary>The ready image it was built from, by its id.</summary>
    public string Base = "";
    /// <summary>Whether the base image is one without the everyday tools.</summary>
    public bool Slim;
    public string WorkDir = "/", User = "";
    public ContainerHealth? Health;

    public string Name => $"{Repository}:{Tag}";
    /// <summary>As docker ps writes it: without ":latest".</summary>
    public string Short => Tag == "latest" ? Repository : Name;
    public string? Setting(string name) => Env.FirstOrDefault(e => e.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    public ContainerImage Copy() => new()
    {
        Id = Id, Repository = Repository, Tag = Tag, Size = Size, Kind = Kind, Alpine = Alpine, Created = Created, WorkDir = WorkDir, User = User, Health = Health,
        Entrypoint = [.. Entrypoint], Command = [.. Command], Env = [.. Env], Exposed = [.. Exposed], Volumes = [.. Volumes], Layers = [.. Layers], Steps = [.. Steps], Labels = [.. Labels], Base = Base, Slim = Slim,
    };

    public string Write() => new RecordText()
        .Add("id", Id).Add("repository", Repository).Add("tag", Tag).Add("size", Size).Add("kind", Kind).Add("alpine", Alpine ? "yes" : "no")
        .Add("created", Created.Ticks).Add("workdir", WorkDir).Add("user", User).Add("health", Health?.Write())
        .All("entrypoint", Entrypoint).All("command", Command).All("env", Env).All("exposed", Exposed).All("volume", Volumes).All("layer", Layers).All("step", Steps).All("label", Labels).Add("base", Base).Add("slim", Slim ? "yes" : "").ToString();

    public static ContainerImage Read(string text)
    {
        var from = RecordText.Read(text);
        return new()
        {
            Id = from.One("id"), Repository = from.One("repository"), Tag = from.One("tag"), Size = from.One("size"), Kind = from.One("kind"), Alpine = from.One("alpine") == "yes",
            Created = from.Time("created"), WorkDir = from.One("workdir"), User = from.One("user"), Health = ContainerHealth.Read(from.One("health")),
            Entrypoint = from.Many("entrypoint"), Command = from.Many("command"), Env = from.Many("env"), Exposed = from.Many("exposed"), Volumes = from.Many("volume"), Layers = from.Many("layer"),
            Steps = from.Many("step"), Labels = from.Many("label"), Base = from.One("base"), Slim = from.One("slim").Length > 0,
        };
    }
}

/// <summary>A command run inside the container now and then, to ask whether it really works.</summary>
internal sealed record ContainerHealth(string[] Test, int Retries)
{
    public string Write() => $"{Retries}\u001f{string.Join('\u001f', Test)}";
    public static ContainerHealth? Read(string text) => text.Length == 0 ? null
        : text.Split('\u001f') is var parts ? new(parts[1..], int.Parse(parts[0], CultureInfo.InvariantCulture)) : null;
}

/// <summary>A folder or volume seen inside a container. Source is a path on the server, or the name of a volume.</summary>
internal sealed record ContainerMount(string Kind, string Source, string Target, bool ReadOnly, bool Anonymous = false)
{
    public string Write() => string.Join('\u001f', Kind, Source, Target, ReadOnly ? "ro" : "rw", Anonymous ? "anonymous" : "");
    public static ContainerMount Read(string text) => text.Split('\u001f') is var p ? new(p[0], p[1], p[2], p[3] == "ro", p[4].Length > 0) : throw new FormatException();
    /// <summary>As a server saved by an older version has it: "/srv/site:/usr/share/nginx/html:ro".</summary>
    public static ContainerMount ReadOlder(string text) => text.Split(':') is var p ? new("bind", p[0], p[1], p.Length > 2 && p[2] == "ro") : throw new FormatException();
}

/// <summary>A port of the server that leads into a container. Port 0 asks for any free one.</summary>
internal sealed record ContainerPort(string Address, int Outside, int Inside)
{
    public override string ToString() => $"{Address}:{Outside}:{Inside}";
    public static ContainerPort Read(string text)
    {
        var part = text.Split(':');
        // A server saved by an older version has the two ports only.
        return new(part.Length > 2 ? part[0] : "0.0.0.0", int.Parse(part[^2], CultureInfo.InvariantCulture), int.Parse(part[^1], CultureInfo.InvariantCulture));
    }
}

internal sealed class Container
{
    public string Id = "", Name = "", Image = "", ImageId = "", User = "", WorkDir = "", Restart = "no", Host = "";
    /// <summary>created, running, restarting or exited.</summary>
    public string Status = "created";
    public int Exit, Restarts;
    /// <summary>Which one it was, counted from the first.</summary>
    public int Order;
    public DateTime Created, Started, Finished;
    public List<string> Command = [], Env = [], Networks = [], Aliases = [], Labels = [];
    public List<ContainerPort> Ports = [];
    public List<ContainerMount> Mounts = [];
    public ContainerHealth? Health;
    /// <summary>What goes on running in it, such as "nginx" or "board-files 0.0.0.0 8000". Empty when nothing does.</summary>
    public string Serves = "";
    /// <summary>Set by "docker stop", which a restart policy of unless-stopped respects.</summary>
    public bool StoppedByHand;
    /// <summary>Whether it was running when the service stopped.</summary>
    public bool WasUp;
    /// <summary>For a container Compose made: its project, its service and the settings it was made with.</summary>
    public string Project = "", ProjectFile = "", Service = "", Settings = "";
    /// <summary>Made by "docker compose run", beside the service's own container.</summary>
    public bool OneOff;

    public string Short => Id[..12];
    public bool Running => Status == "running";
    public string? Setting(string name) => Env.FirstOrDefault(e => e.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    public string Write() => new RecordText()
        .Add("id", Id).Add("name", Name).Add("image", Image).Add("image-id", ImageId).Add("user", User).Add("workdir", WorkDir).Add("restart", Restart).Add("status", Status).Add("host", Host).Add("order", Order).Add("was-up", WasUp ? "yes" : "")
        .Add("exit", Exit).Add("restarts", Restarts).Add("created", Created.Ticks).Add("started", Started.Ticks).Add("finished", Finished.Ticks)
        .Add("serves", Serves).Add("stopped-by-hand", StoppedByHand ? "yes" : "").Add("project", Project).Add("project-file", ProjectFile).Add("one-off", OneOff ? "yes" : "").Add("service", Service).Add("settings", Settings).Add("health", Health?.Write())
        .All("command", Command).All("env", Env).All("network", Networks).All("alias", Aliases).All("label", Labels)
        .All("port", Ports.Select(p => p.ToString())).All("mount", Mounts.Select(m => m.Write())).ToString();

    public static Container Read(string text)
    {
        var from = RecordText.Read(text);
        return new()
        {
            Id = from.One("id"), Name = from.One("name"), Image = from.One("image"), ImageId = from.One("image-id"), User = from.One("user"), WorkDir = from.One("workdir"),
            Restart = from.One("restart") is { Length: > 0 } restart ? restart : "no", Host = from.One("host"), Order = (int)from.Number("order"), WasUp = from.One("was-up").Length > 0, Status = from.One("status"), Exit = (int)from.Number("exit"), Restarts = (int)from.Number("restarts"),
            Created = from.Time("created"), Started = from.Time("started"), Finished = from.Time("finished"), Serves = from.One("serves"), StoppedByHand = from.One("stopped-by-hand").Length > 0,
            Project = from.One("project"), ProjectFile = from.One("project-file"), OneOff = from.One("one-off").Length > 0, Service = from.One("service"), Settings = from.One("settings"), Health = ContainerHealth.Read(from.One("health")),
            Command = from.Many("command"), Env = from.Many("env"), Networks = from.Many("network") is { Count: > 0 } networks ? networks : ["bridge"], Aliases = from.Many("alias"), Labels = from.Many("label"),
            Ports = [.. from.Many("port").Select(ContainerPort.Read)], Mounts = [.. from.Many("mount").Select(ContainerMount.Read), .. from.Many("volume").Select(ContainerMount.ReadOlder)],
        };
    }
}

/// <summary>Records kept as "name=value" lines in a file of the simulated server, so they are saved with it.</summary>
internal sealed class RecordText
{
    private readonly StringBuilder _text = new();
    private readonly List<(string Name, string Value)> _lines = [];

    public RecordText Add(string name, string? value)
    {
        if (!string.IsNullOrEmpty(value)) _text.Append(name).Append('=').Append(value.Replace("\\", "\\\\").Replace("\n", "\\n")).Append('\n');
        return this;
    }

    public RecordText Add(string name, long value) => Add(name, value.ToString(CultureInfo.InvariantCulture));

    // An empty item of a list is kept: "" is a word of a command too.
    public RecordText All(string name, IEnumerable<string> values)
    {
        foreach (var value in values) _text.Append(name).Append('=').Append(value.Replace("\\", "\\\\").Replace("\n", "\\n")).Append('\n');
        return this;
    }

    public override string ToString() => _text.ToString();

    public static RecordText Read(string text)
    {
        var read = new RecordText();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.IndexOf('=') is var at and > 0) read._lines.Add((line[..at], Unescaped(line[(at + 1)..])));
        return read;
    }

    private static string Unescaped(string value)
    {
        if (!value.Contains('\\')) return value;
        var text = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
            if (value[i] == '\\' && i + 1 < value.Length) text.Append(value[++i] == 'n' ? '\n' : value[i]);
            else text.Append(value[i]);
        return text.ToString();
    }

    public IReadOnlyList<(string Name, string Value)> Lines => _lines;
    public string One(string name) => _lines.FirstOrDefault(l => l.Name == name).Value ?? "";
    public List<string> Many(string name) => [.. _lines.Where(l => l.Name == name).Select(l => l.Value)];
    public long Number(string name) => long.TryParse(One(name), CultureInfo.InvariantCulture, out var number) ? number : 0;
    public DateTime Time(string name) => new(Number(name));
}
