using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>The images on the server: pulled, built, named and removed.</summary>
public sealed partial class SimCommands
{
    // Names point at images, so that a new build can take a name over while a container still uses the old image.
    private const string ImageFolder = DockerFolder + "image/sha256/", ImageNamesFile = DockerFolder + "image/names";

    private static string Tagged(string name) => name.LastIndexOf(':') > name.LastIndexOf('/') ? name : name + ":latest";

    // "docker.io/library/postgres:18" and "postgres:18" are the same.
    private static string PlainName(string name)
    {
        foreach (var start in (string[])["docker.io/library/", "docker.io/", "library/"])
            if (name.StartsWith(start, StringComparison.Ordinal)) name = name[start.Length..];
        return Tagged(name);
    }

    private List<(string Name, string Id)> ImageNames()
    {
        // An older version kept only the names of what was pulled.
        if (machine.Files.TryGetValue(DockerFolder + "images", out var old) && !old.IsDirectory)
        {
            machine.Files.Remove(DockerFolder + "images");
            foreach (var name in old.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries)) if (ReadyImages.Find(name) is { } ready) KeepImage(ready, PlainName(name));
        }
        return [.. (machine.Files.GetValueOrDefault(ImageNamesFile)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')).Select(w => (w[0], w[1]))];
    }

    private void SaveNames(IEnumerable<(string Name, string Id)> names) => machine.Put(ImageNamesFile, string.Concat(names.Select(n => $"{n.Name} {n.Id}\n")), "root", "root", "600");

    private void KeepImage(ContainerImage image, string name)
    {
        var kept = image.Copy();
        (kept.Repository, kept.Tag) = (name[..name.LastIndexOf(':')], name[(name.LastIndexOf(':') + 1)..]);
        if (!machine.Files.ContainsKey(ImageFolder + image.Id)) machine.Put(ImageFolder + image.Id, kept.Write(), "root", "root", "600");
        SaveNames(ImageNames().Where(n => n.Name != name).Prepend((name, image.Id)));
    }

    /// <summary>An image that is on the server, by its name or the start of its id.</summary>
    private ContainerImage? FindImage(string name)
    {
        var plain = PlainName(name);
        var id = ImageNames().Find(n => n.Name == plain).Id;
        if (id is null && name.Replace("sha256:", "") is { Length: >= 3 } start && start.All(char.IsAsciiHexDigitLower))
            id = machine.Files.Keys.FirstOrDefault(k => k.StartsWith(ImageFolder + start, StringComparison.Ordinal))?[ImageFolder.Length..];
        if (id is null || !machine.Files.TryGetValue(ImageFolder + id, out var file)) return null;
        var image = ContainerImage.Read(file.Content);
        if (ImageNames().Exists(n => n.Name == plain)) (image.Repository, image.Tag) = (plain[..plain.LastIndexOf(':')], plain[(plain.LastIndexOf(':') + 1)..]);
        return image;
    }

    private ContainerImage ImageOf(Container c) => machine.Files.TryGetValue(ImageFolder + c.ImageId, out var file) ? ContainerImage.Read(file.Content)
        : ReadyImages.Find(c.Image) ?? ReadyImages.Find("alpine")!;

    // ---- pulling -----------------------------------------------------------------------------

    private string Pull(ContainerImage ready, string name)
    {
        var plain = PlainName(name);
        var had = ImageNames().Contains((plain, ready.Id));
        KeepImage(ready, plain);
        var repository = plain[..plain.LastIndexOf(':')];
        return $"{plain[(plain.LastIndexOf(':') + 1)..]}: Pulling from library/{repository}\nDigest: sha256:{ready.Id}\nStatus: {(had ? "Image is up to date" : "Downloaded newer image")} for {plain}\n";
    }

    private static string NoSuchImage(string name)
    {
        var plain = PlainName(name);
        var repository = plain[..plain.LastIndexOf(':')];
        return (ReadyImages.All.Any(i => i.Repository == repository) ? $"failed to resolve reference \"docker.io/library/{plain}\": docker.io/library/{plain}: not found"
            : $"pull access denied for {repository}, repository does not exist or may require 'docker login'") + $"\n(The simulated registry has {ReadyImages.Names}.)";
    }

    private Result DockerPull(List<string> args)
    {
        args.Remove("-q");
        if (args is not [var name]) return DockerUsage("pull", "1 argument");
        return ReadyImages.Find(name) is { } ready ? new Result($"{Pull(ready, name)}docker.io/library/{PlainName(name)}\n") : DockerError(NoSuchImage(name));
    }

    // ---- looking -----------------------------------------------------------------------------

    /// <summary>"179MB" as bytes. Docker counts a thousand kB to the MB.</summary>
    private static double Bytes(string size)
    {
        var letters = size.Length - size.TrimEnd('B', 'k', 'M', 'G').Length;
        return double.Parse(size[..^letters], CultureInfo.InvariantCulture) * (size[^letters..] switch { "GB" => 1e9, "MB" => 1e6, "kB" => 1e3, _ => 1 });
    }

    private static string Bytes(double size)
    {
        var (value, unit) = size >= 1e9 ? (size / 1e9, "GB") : size >= 1e6 ? (size / 1e6, "MB") : size >= 1e3 ? (size / 1e3, "kB") : (size, "B");
        // Three figures, as docker writes them.
        return value.ToString(value >= 100 ? "0" : value >= 10 ? "0.#" : "0.##", CultureInfo.InvariantCulture) + unit;
    }

    private double LayerSize(string layer) => machine.Files.Where(f => f.Key.StartsWith(DiffOf(layer) + "/", StringComparison.Ordinal) && !f.Value.IsDirectory)
        .Sum(f => (double)Math.Max(f.Value.Size, Encoding.UTF8.GetByteCount(f.Value.Content)));

    private Result DockerImageList(List<string> args)
    {
        var quiet = args.Remove("-q") | args.Remove("--quiet") | args.Remove("-aq");
        args.Remove("-a");
        args.Remove("--all");
        string? format = null;
        if (args.FindIndex(a => a.StartsWith("--format", StringComparison.Ordinal)) is >= 0 and var at)
        {
            format = args[at].Contains('=') ? args[at][(args[at].IndexOf('=') + 1)..] : at + 1 < args.Count ? args[at + 1] : "";
            args.RemoveRange(at, args[at].Contains('=') ? 1 : 2);
        }
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"docker: the simulated server only has docker images with -q, --format and a name, not {option}", 125);
        var names = ImageNames().Where(n => args.Count == 0 || n.Name == PlainName(args[0]) || n.Name[..n.Name.LastIndexOf(':')] == args[0]).OrderBy(n => n.Name, StringComparer.Ordinal).ToList();
        var used = Containers().Select(c => c.ImageId).ToHashSet();
        // Nothing is stored twice: one image with two names takes its space once.
        if (quiet) return new Result(string.Concat(names.Select(n => n.Id[..12] + "\n").Distinct()));
        if (format is not null)
        {
            var lines = new StringBuilder();
            foreach (var (name, id) in names)
                lines.Append(TemplateField().Replace(format, m => m.Groups[1].Value switch
                {
                    ".Repository" => name[..name.LastIndexOf(':')], ".Tag" => name[(name.LastIndexOf(':') + 1)..], ".ID" => id[..12], ".Size" => FindImage(name)!.Size, ".CreatedSince" => Made(FindImage(name)!), _ => m.Value,
                }).Replace("\\t", "\t")).Append('\n');
            return lines.ToString().Contains("{{", StringComparison.Ordinal) ? Fail("docker: the simulated server fills in {{.Repository}}, {{.Tag}}, {{.ID}}, {{.Size}} and {{.CreatedSince}}", 125) : new Result(lines.ToString());
        }
        List<string[]> rows = [["IMAGE", "ID", "DISK USAGE", "CONTENT SIZE", "EXTRA"]];
        rows.AddRange(names.Select(n => new[] { n.Name, n.Id[..12], FindImage(n.Name)!.Size, Bytes(Bytes(FindImage(n.Name)!.Size) * 0.25), used.Contains(n.Id) ? "U" : "" }));
        return new Result(Table(rows));
    }

    private string Made(ContainerImage image) => image.Created == default ? "3 weeks ago" : Ago(image.Created) + " ago";

    private Result DockerHistory(List<string> args)
    {
        args.Remove("--no-trunc");
        if (args is not [var name]) return DockerUsage("history", "1 argument");
        if (FindImage(name) is not { } image) return DockerError($"No such image: {Tagged(name)}");
        List<string[]> rows = [["IMAGE", "CREATED", "CREATED BY", "SIZE", "COMMENT"]];
        rows.AddRange(image.Steps.AsEnumerable().Reverse().Select(s => s.Split('\u001f')).Select((s, i) => new[] { i == 0 ? image.Id[..12] : "<missing>", Made(image), s[1].Length > 45 ? s[1][..44] + "…" : s[1], s[0].Length == 0 ? "0B" : Bytes(LayerSize(s[0])), "buildkit.dockerfile.v0" }));
        rows.Add([image.Steps.Count == 0 ? image.Id[..12] : "<missing>", "3 weeks ago", $"# the {image.Kind} image", ReadyImages.All.FirstOrDefault(i => i.Id == image.Base)?.Size ?? image.Size, ""]);
        return new Result(Table(rows));
    }

    // ---- naming, saving and removing ---------------------------------------------------------

    private Result DockerTag(List<string> args)
    {
        if (args is not [var name, var other]) return DockerUsage("tag", "2 arguments");
        if (FindImage(name) is not { } image) return DockerError($"No such image: {Tagged(name)}");
        KeepImage(image, PlainName(other));
        return new Result("");
    }

    // The files of every layer, one after another: what somebody who gets the image can read, deleted or not.
    private Result DockerSave(List<string> args, string user)
    {
        var at = args.FindIndex(a => a is "-o" or "--output");
        var to = at >= 0 && at + 1 < args.Count ? args[at + 1] : null;
        if (to is not null) args.RemoveRange(at, 2);
        if (args is not [var name]) return DockerUsage("save", "at least 1 argument");
        if (FindImage(name) is not { } image) return DockerError($"No such image: {Tagged(name)}");
        if (to is null && TypedHere && _toTerminal) return Fail("cowardly refusing to save to a terminal. Use the -o flag or redirect");
        var text = new StringBuilder($"(simulated) image {image.Name}\n{string.Join('\n', image.Env)}\n{string.Join('\n', image.Steps.Select(s => s.Split('\u001f')[1]))}\n");
        foreach (var layer in image.Layers)
            foreach (var (path, file) in machine.Files.Where(f => f.Key.StartsWith(DiffOf(layer) + "/", StringComparison.Ordinal) && !f.Value.IsDirectory).OrderBy(f => f.Key, StringComparer.Ordinal))
                text.Append($"==> {path[(DiffOf(layer).Length + 1)..]} <==\n{file.Content}\n");
        if (to is null) return new Result(text.ToString());
        return Write(Full(to), text.ToString(), user) is { } why ? Fail($"open {to}: {why.ToLowerInvariant()}") : new Result("");
    }

    private Result DockerRemoveImage(List<string> args)
    {
        var force = args.Remove("-f") | args.Remove("--force");
        if (args.Count == 0) return DockerUsage("rmi", "at least 1 argument");
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var name in args)
        {
            if (FindImage(name) is not { } image) { errors.Append($"Error response from daemon: No such image: {Tagged(name)}\n"); continue; }
            var names = ImageNames();
            var mine = names.Where(n => n.Id == image.Id).ToList();
            var byId = !names.Exists(n => n.Name == PlainName(name));
            var last = byId || mine.Count == 1;
            if (last && !force && Containers().FirstOrDefault(c => c.ImageId == image.Id) is { } user)
            {
                errors.Append($"Error response from daemon: conflict: unable to delete {name} (must be forced) - container {user.Short} is using its referenced image {image.Id[..12]}\n");
                continue;
            }
            if (byId && mine.Count > 1 && !force) { errors.Append($"Error response from daemon: conflict: unable to delete {name} (must be forced) - image is referenced in multiple repositories\n"); continue; }
            SaveNames(names.Where(n => byId ? n.Id != image.Id : n.Name != PlainName(name)));
            foreach (var gone in byId ? mine.Select(n => n.Name) : [PlainName(name)]) output.Append($"Untagged: {gone}\n");
            if (!last) continue;
            output.Append($"Deleted: sha256:{image.Id}\n");
            if (!Containers().Exists(c => c.ImageId == image.Id)) DropImage(image.Id);
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    // Layers stay behind: they are the build cache.
    private void DropImage(string id) => machine.Files.Remove(ImageFolder + id);

    /// <summary>Removes the images without a name, and with -a also those no container is made from.</summary>
    private Result PruneImages(List<string> args)
    {
        if (args.Exists(a => a == "--all" || a is ['-', not '-', ..] && a.Contains('a')))
        {
            var used = Containers().Select(c => c.ImageId).ToHashSet();
            SaveNames(ImageNames().Where(n => used.Contains(n.Id)));
        }
        var kept = ImageNames().Select(n => n.Id).Concat(Containers().Select(c => c.ImageId)).ToHashSet();
        var gone = machine.Files.Keys.Where(k => k.StartsWith(ImageFolder, StringComparison.Ordinal) && !kept.Contains(k[ImageFolder.Length..])).ToList();
        foreach (var path in gone) machine.Files.Remove(path);
        return new Result((gone.Count > 0 ? "Deleted Images:\n" + string.Concat(gone.Select(g => $"deleted: sha256:{g[ImageFolder.Length..]}\n")) + "\n" : "") + "Total reclaimed space: 0B\n");
    }
}
