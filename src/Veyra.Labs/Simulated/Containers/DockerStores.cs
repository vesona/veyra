using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Veyra.Labs.Simulated;

/// <summary>docker volume, network, cp, top and the commands that tidy up.</summary>
public sealed partial class SimCommands
{
    private List<string> VolumeNames() => [.. machine.Files.Keys.Where(k => k.StartsWith(VolumeFolder, StringComparison.Ordinal) && k.EndsWith("/_data", StringComparison.Ordinal))
        .Select(k => k[VolumeFolder.Length..^6]).Where(n => !n.Contains('/')).Order(StringComparer.Ordinal)];

    private Result DockerVolume(List<string> args)
    {
        var (command, rest) = (args.FirstOrDefault() ?? "", args.Skip(1).ToList());
        var used = Containers().SelectMany(c => c.Mounts.Where(m => m.Kind == "volume").Select(m => (m.Source, c.Id))).ToLookup(m => m.Source, m => m.Id);
        switch (command)
        {
            case "create":
                var name = rest.LastOrDefault(a => !a.StartsWith('-')) ?? SimMachine.Sha256(machine.Now.Ticks.ToString(CultureInfo.InvariantCulture));
                if (!ContainerName().IsMatch(name)) return DockerError($"create {name}: \"{name}\" includes invalid characters for a local volume name, only \"[a-zA-Z0-9][a-zA-Z0-9_.-]\" are allowed. If you intended to pass a host directory, use absolute path");
                MakeVolume(name);
                return new Result(name + "\n");
            case "ls" or "list":
                if (rest.Contains("-q") || rest.Contains("--quiet")) return new Result(string.Concat(VolumeNames().Select(v => v + "\n")));
                return new Result(string.Concat(VolumeNames().Select(v => $"local     {v}\n").Prepend("DRIVER    VOLUME NAME\n")));
            case "rm" or "remove":
                rest.RemoveAll(a => a is "-f" or "--force");
                var output = new StringBuilder();
                var errors = new StringBuilder();
                foreach (var each in rest)
                    if (!HasVolume(each)) errors.Append($"Error response from daemon: get {each}: no such volume\n");
                    else if (used.Contains(each)) errors.Append($"Error response from daemon: remove {each}: volume is in use - [{string.Join(", ", used[each])}]\n");
                    else { RemoveTree(machine, VolumeFolder + each); output.Append(each).Append('\n'); }
                return rest.Count == 0 ? DockerUsage("volume rm", "at least 1 argument") : new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
            case "inspect":
                var found = new JsonArray();
                foreach (var each in rest)
                {
                    if (!HasVolume(each)) return new Result("[]\n", 1, $"Error response from daemon: get {each}: no such volume\n");
                    found.Add((JsonNode)InspectedVolume(each));
                }
                return new Result(Json(found) + "\n");
            case "prune":
                var all = rest.Contains("-a") || rest.Contains("--all") || rest.Contains("-af");
                var gone = VolumeNames().Where(v => !used.Contains(v) && (all || v.Length == 64)).ToList();
                foreach (var each in gone) RemoveTree(machine, VolumeFolder + each);
                return new Result((gone.Count > 0 ? "Deleted Volumes:\n" + string.Concat(gone.Select(g => g + "\n")) + "\n" : "") + "Total reclaimed space: 0B\n");
            default: return new Result("Usage:  docker volume COMMAND\n\nCommands:\n  create      Create a volume\n  inspect     Display detailed information on one or more volumes\n  ls          List volumes\n  prune       Remove unused local volumes\n  rm          Remove one or more volumes\n");
        }
    }

    private JsonObject InspectedVolume(string name) => new()
    {
        ["CreatedAt"] = machine.Files[$"{VolumeFolder}{name}/_data"].Modified.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["Driver"] = "local", ["Labels"] = null,
        ["Mountpoint"] = $"{VolumeFolder}{name}/_data", ["Name"] = name, ["Options"] = null, ["Scope"] = "local",
    };

    private Result DockerNetwork(List<string> args)
    {
        var (command, rest) = (args.FirstOrDefault() ?? "", args.Skip(1).ToList());
        switch (command)
        {
            case "create":
                for (var i = 0; i < rest.Count; i++)
                    if (rest[i] is "-d" or "--driver") { if (i + 1 < rest.Count && rest[i + 1] != "bridge") return Fail("docker: the simulated server has networks of the kind bridge only"); rest.RemoveRange(i--, Math.Min(2, rest.Count - i)); }
                if (rest is not [var name]) return DockerUsage("network create", "1 argument");
                if (HasNetwork(name)) return DockerError($"network with name {name} already exists");
                MakeNetwork(name);
                return new Result(SimMachine.Sha256("network " + name) + "\n");
            case "ls" or "list":
                List<string[]> rows = [["NETWORK ID", "NAME", "DRIVER", "SCOPE"]];
                rows.AddRange(Networks().Select(n => (Name: n.Name, Driver: "bridge")).Concat([(Name: "host", Driver: "host"), (Name: "none", Driver: "null")]).OrderBy(n => n.Name, StringComparer.Ordinal).Select(n => new[] { SimMachine.Sha256("network " + n.Name)[..12], n.Name, n.Driver, "local" }));
                return new Result(rest.Contains("-q") ? string.Concat(rows.Skip(1).Select(r => r[0] + "\n")) : Table(rows));
            case "rm" or "remove":
                var output = new StringBuilder();
                var errors = new StringBuilder();
                foreach (var each in rest)
                    if (each is "bridge" or "host" or "none") errors.Append($"Error response from daemon: {each} is a pre-defined network and cannot be removed\n");
                    else if (!HasNetwork(each)) errors.Append($"Error response from daemon: network {each} not found\nexit status 1\n");
                    else if (Containers().FirstOrDefault(c => c.Running && c.Networks.Contains(each)) is { } user)
                        errors.Append($"Error response from daemon: error while removing network: network {each} has active endpoints (name:\"{user.Name}\" id:\"{user.Short}\")\nexit status 1\n");
                    else { machine.Files.Remove(NetworkFolder + each); output.Append(each).Append('\n'); }
                return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
            case "inspect":
                if (rest is not [var asked]) return DockerUsage("network inspect", "at least 1 argument");
                if (!HasNetwork(asked)) return new Result("[]\n", 1, $"Error response from daemon: network {asked} not found\n");
                return new Result(Json(new JsonArray(InspectedNetwork(asked))) + "\n");
            case "connect" or "disconnect":
                rest.Remove("-f");
                if (rest is not [var to, var who]) return DockerUsage($"network {command}", "2 arguments");
                if (!HasNetwork(to)) return DockerError($"network {to} not found");
                if (FindContainer(who) is not { } c) return DockerError($"No such container: {who}");
                if (command == "connect" && c.Networks.Contains(to)) return DockerError($"endpoint with name {c.Name} already exists in network {to}");
                if (command == "disconnect" && !c.Networks.Contains(to)) return DockerError($"container {c.Id} is not connected to network {to}");
                if (command == "connect") c.Networks.Add(to);
                else c.Networks.Remove(to);
                SaveContainer(c);
                return new Result("");
            case "prune":
                var gone = Networks().Where(n => n.Name != "bridge" && !Containers().Exists(c => c.Networks.Contains(n.Name))).Select(n => n.Name).ToList();
                foreach (var each in gone) machine.Files.Remove(NetworkFolder + each);
                return new Result(gone.Count > 0 ? "Deleted Networks:\n" + string.Concat(gone.Select(g => g + "\n")) + "\n" : "");
            default: return new Result("Usage:  docker network COMMAND\n\nCommands:\n  connect     Connect a container to a network\n  create      Create a network\n  disconnect  Disconnect a container from a network\n  inspect     Display detailed information on one or more networks\n  ls          List networks\n  prune       Remove all unused networks\n  rm          Remove one or more networks\n");
        }
    }

    private JsonObject InspectedNetwork(string name)
    {
        var number = Networks().Find(n => n.Name == name).Number;
        var containers = new JsonObject();
        foreach (var c in Containers().Where(c => c.Running && c.Networks.Contains(name))) containers[c.Id] = new JsonObject { ["Name"] = c.Name, ["IPv4Address"] = AddressOf(c, name) + "/16" };
        return new()
        {
            ["Name"] = name, ["Id"] = SimMachine.Sha256("network " + name), ["Scope"] = "local", ["Driver"] = name is "host" ? "host" : name is "none" ? "null" : "bridge",
            ["IPAM"] = new JsonObject { ["Driver"] = "default", ["Config"] = number == 0 ? [] : new JsonArray(new JsonObject { ["Subnet"] = $"172.{number}.0.0/16", ["Gateway"] = $"172.{number}.0.1" }) }, ["Containers"] = containers,
        };
    }

    private Result DockerTop(List<string> args)
    {
        if (args is not [var name, ..]) return DockerUsage("top", "at least 1 argument");
        if (FindContainer(name) is not { } c) return DockerError($"No such container: {name}");
        if (!c.Running) return DockerError($"container {c.Id} is not running");
        var uid = Open(c).Inside.UserId(RunsAs(Open(c).Inside, c.User));
        return new Result(Table([["UID", "PID", "PPID", "C", "STIME", "TTY", "TIME", "CMD"], [c.Serves == "postgres" ? AccountWith(ImageOf(c).Alpine ? 70 : 999, AllAccounts()) : AccountWith(uid, AllAccounts()), (2400 + c.Order).ToString(CultureInfo.InvariantCulture), (2380 + c.Order).ToString(CultureInfo.InvariantCulture), "0", c.Started.ToString("HH:mm", CultureInfo.InvariantCulture), "?", "00:00:00", string.Join(' ', c.Command.SkipWhile(a => a.EndsWith("docker-entrypoint.sh", StringComparison.Ordinal)))]]));
    }

    /// <summary>docker cp, in either direction. A file that goes in keeps the number of its owner, as with real Docker.</summary>
    private Result DockerCopy(List<string> args, string user)
    {
        var keep = args.RemoveAll(a => a is "-a" or "--archive" or "-q" or "--quiet") > 0;
        if (args is not [var from, var to]) return DockerUsage("cp", "2 arguments");
        var into = to.IndexOf(':') > 0 && !to.StartsWith('/') && !to.StartsWith('.');
        var outOf = from.IndexOf(':') > 0 && !from.StartsWith('/') && !from.StartsWith('.');
        if (into == outOf) return Fail(into ? "copying between containers is not supported" : "must specify at least one container source");
        var (name, path) = (into ? to : from).Split(':', 2) is [var left, var right] ? (left, right) : ("", "");
        if (FindContainer(name) is not { } c) return DockerError($"No such container: {name}");
        var box = Open(c);
        var there = box.Shell("/", []);
        var (source, target) = into ? (this, there) : (there, this);
        var (start, end) = into ? (Follow(Full(from)), there.Follow(there.Full(path))) : (there.Follow(there.Full(path)), Follow(Full(to)));
        if (!source.machine.Files.TryGetValue(start, out var first)) return into ? Fail($"lstat {start}: no such file or directory") : DockerError($"Could not find the file {path} in container {name}");
        if (into && !source.Reachable(start, user)) return Fail($"lstat {start}: permission denied");
        // Into a folder that is there, it keeps its own name.
        if (target.machine.Files.TryGetValue(end, out var folder) && folder.IsDirectory && !(first.IsDirectory && from.EndsWith("/.", StringComparison.Ordinal))) end = end.TrimEnd('/') + "/" + NameOf(start);
        if (!target.machine.Files.ContainsKey(Parent(end))) return into ? DockerError($"Could not find the file {Parent(end)} in container {name}") : Fail($"invalid output path: directory \"{Parent(end)}\" does not exist");
        if (!into && !target.machine.Allows(target.machine.Files[Parent(end)], user, 2)) return Fail($"open {end}: permission denied");
        var size = 0.0;
        foreach (var (at, file) in source.machine.Files.Where(f => ContainerInside.Under(f.Key, start)).ToList())
        {
            var copy = target.machine.Files[end + at[start.Length..]] = CopyOf(file);
            if (into) (copy.Owner, copy.Group) = (box.Inside.UserName(Id(file.Owner)), box.Inside.GroupName(Id(file.Group)));
            else (copy.Owner, copy.Group) = keep ? (AccountWith(box.Inside.UserId(file.Owner), AllAccounts()), AccountWith(box.Inside.GroupId(file.Group), AllGroups())) : (user, machine.PrimaryGroup(user));
            if (!file.IsDirectory) size += Math.Max(file.Size, Encoding.UTF8.GetByteCount(file.Content));
        }
        if (into) box.Keep();
        return new Result("", 0, $"Successfully copied {Bytes(Math.Max(size, 1) + 1536)} to {(into ? to : end)}\n");
    }

    private Result DockerSystem(string command, List<string> args)
    {
        if (command == "system" && args is ["df", ..])
            return new Result(Table([["TYPE", "TOTAL", "ACTIVE", "SIZE", "RECLAIMABLE"], ["Images", $"{ImageNames().Count}", $"{Containers().Select(c => c.ImageId).Distinct().Count()}", Bytes(ImageNames().Select(n => n.Id).Distinct().Sum(i => Bytes(FindImage(i)!.Size))), "0B"],
                ["Containers", $"{Containers().Count}", $"{Containers().Count(c => c.Running)}", "0B", "0B"], ["Local Volumes", $"{VolumeNames().Count}", $"{Containers().SelectMany(c => c.Mounts).Count(m => m.Kind == "volume")}", "0B", "0B"]]));
        if (command == "system" && args is not ["prune", ..] || command == "builder" && args is not ["prune", ..]) return Fail($"docker: the simulated server has docker {command} {(command == "system" ? "df and " : "")}prune");
        if (command == "builder")
        {
            // A layer that no image has is only kept to make the next build faster.
            var needed = machine.Files.Where(f => f.Key.StartsWith(ImageFolder, StringComparison.Ordinal)).SelectMany(f => ContainerImage.Read(f.Value.Content).Layers).Concat(Containers().Select(c => c.Id)).ToHashSet();
            foreach (var layer in machine.Files.Keys.Where(k => k.StartsWith(LayerFolder, StringComparison.Ordinal)).Select(k => k[LayerFolder.Length..].Split('/')[0]).Distinct().Where(l => !needed.Contains(l)).ToList()) RemoveTree(machine, LayerFolder + layer);
            return new Result("Total:\t0B\n");
        }
        var gone = Containers().Where(c => !c.Running && c.Status != "restarting").ToList();
        foreach (var c in gone) RemoveContainer(c, volumes: false);
        var said = gone.Count > 0 ? "Deleted Containers:\n" + string.Concat(gone.Select(c => c.Id + "\n")) + "\n" : "";
        if (command == "container-prune") return new Result(said + "Total reclaimed space: 0B\n");
        said += DockerNetwork(["prune"]).Output;
        if (args.Contains("--volumes")) said += DockerVolume(["prune"]).Output.Replace("Total reclaimed space: 0B\n", "");
        return new Result(said + PruneImages(args).Output);
    }
}
