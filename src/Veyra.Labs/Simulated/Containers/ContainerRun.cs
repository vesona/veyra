using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>What the Docker service does with containers: starts them, stops them, connects them and starts them again.</summary>
public sealed partial class SimCommands
{
    // Set while the service is stopped. As on a real server, the next docker command wakes it up again.
    private const string DockerDown = DockerFolder + "stopped";

    // ---- records -----------------------------------------------------------------------------

    private List<Container> Containers()
    {
        var found = machine.Files.Where(f => f.Key.StartsWith(DockerFolder + "containers/", StringComparison.Ordinal) && f.Key.EndsWith("/config", StringComparison.Ordinal))
            .Select(f => Container.Read(f.Value.Content)).ToList();
        foreach (var c in found.Where(c => c.Running))
        {
            // A server saved by an older version did not write down what runs in it.
            if (c.Serves.Length == 0) c.Serves = c.Command.Contains("nginx") ? "nginx" : string.Join(' ', c.Command);
            // "sleep 60" ends on its own, when the sixty seconds have passed.
            if (c.Serves.StartsWith("sleep ", StringComparison.Ordinal) && int.TryParse(c.Serves[6..].TrimEnd('s'), out var seconds) && machine.Now >= c.Started.AddSeconds(seconds))
                (c.Status, c.Exit, c.Finished) = ("exited", 0, c.Started.AddSeconds(seconds));
        }
        return [.. found.OrderByDescending(c => c.Created).ThenByDescending(c => c.Order)];
    }

    private void SaveContainer(Container c) => machine.Put($"{DockerFolder}containers/{c.Id}/config", c.Write(), "root", "root", "600");

    private string ContainerLog(Container c) => machine.Files.TryGetValue($"{DockerFolder}containers/{c.Id}/log", out var file) ? file.Content : "";

    private void AddToLog(Container c, string text)
    {
        var log = ContainerLog(c) + text;
        machine.Put($"{DockerFolder}containers/{c.Id}/log", log.Length > 100_000 ? log[^100_000..] : log, "root", "root", "600");
    }

    private Container? FindContainer(string name) =>
        Containers().FirstOrDefault(c => c.Name == name) ?? Containers().FirstOrDefault(c => name.Length >= 3 && c.Id.StartsWith(name, StringComparison.Ordinal));

    // ---- making one --------------------------------------------------------------------------

    private static string RandomName(string id)
    {
        string[] first = ["bold", "clever", "eager", "focused", "gifted", "happy", "keen", "modest", "quirky", "serene", "vigilant", "zealous"];
        string[] last = ["babbage", "curie", "darwin", "euler", "franklin", "hopper", "lamport", "lovelace", "noether", "ritchie", "shannon", "turing"];
        return first[Convert.ToInt32(id[..2], 16) % first.Length] + "_" + last[Convert.ToInt32(id[2..4], 16) % last.Length];
    }

    /// <summary>
    /// Fills in what the image says and the caller did not, makes the volumes and the folders to share, and writes the
    /// container down. Returns what the service refuses, or null.
    /// </summary>
    private string? CreateContainer(Container c, ContainerImage image, List<string>? entrypoint, List<string> command)
    {
        if (c.Name.Length == 1) return $"invalid container name ({c.Name}): name must be at least 2 characters";
        if (c.Name.Length > 0 && !ContainerName().IsMatch(c.Name)) return $"Invalid container name ({c.Name}), only [a-zA-Z0-9][a-zA-Z0-9_.-] are allowed";
        if (c.Name.Length > 0 && Containers().FirstOrDefault(o => o.Name == c.Name) is { } taken)
            return $"Conflict. The container name \"/{c.Name}\" is already in use by container \"{taken.Id}\". You have to remove (or rename) that container to be able to reuse that name.";
        foreach (var mount in c.Mounts.Where(m => m.Kind == "volume" && !m.Anonymous && !ContainerName().IsMatch(m.Source)))
            return $"create {mount.Source}: \"{mount.Source}\" includes invalid characters for a local volume name, only \"[a-zA-Z0-9][a-zA-Z0-9_.-]\" are allowed. If you intended to pass a host directory, use absolute path";
        c.Order = Containers().Select(o => o.Order).DefaultIfEmpty(0).Max() + 1;
        c.Id = SimMachine.Sha256($"{machine.Now.Ticks} {c.Order} {c.Name} {machine.Journal.Count} {string.Join(' ', command)}");
        if (c.Name.Length == 0) c.Name = RandomName(c.Id);
        // A new entrypoint also takes the image's own command away.
        c.Command = [.. entrypoint ?? image.Entrypoint, .. command.Count > 0 ? command : entrypoint is null ? image.Command : []];
        if (c.Command.Count == 0) return "no command specified";
        c.ImageId = image.Id;
        c.Env.AddRange(image.Env.Where(e => !c.Env.Any(mine => mine.Split('=')[0] == e.Split('=')[0])));
        c.Labels.AddRange(image.Labels.Where(l => !c.Labels.Any(mine => mine.Split('=')[0] == l.Split('=')[0])));
        if (c.User.Length == 0) c.User = image.User;
        if (c.WorkDir.Length == 0) c.WorkDir = image.WorkDir;
        c.Health ??= image.Health;
        if (c.Networks.Count == 0) c.Networks.Add("bridge");
        c.Created = machine.Now;
        foreach (var volume in image.Volumes.Where(v => !c.Mounts.Any(m => TargetOf(m) == v.TrimEnd('/'))))
            c.Mounts.Add(new("volume", SimMachine.Sha256(c.Id + volume), volume, ReadOnly: false, Anonymous: true));
        foreach (var mount in c.Mounts)
            if (mount.Kind == "volume") FillVolume(mount, image);
            // A folder to share that is not there yet is made, owned by root.
            else if (!machine.Files.ContainsKey(SourceOf(mount)))
            {
                machine.Put(mount.Source.TrimEnd('/') + "/.keep", "");
                machine.Files.Remove(mount.Source.TrimEnd('/') + "/.keep");
            }
        SaveContainer(c);
        return null;
    }

    // An empty volume gets what the image has at that place, with its owners.
    private void FillVolume(ContainerMount mount, ContainerImage image)
    {
        MakeVolume(mount.Source);
        var folder = $"{VolumeFolder}{mount.Source}/_data";
        if (machine.Files.Keys.Any(k => k.StartsWith(folder + "/", StringComparison.Ordinal))) return;
        var box = Open(image, "");
        foreach (var (path, file) in box.Machine.Files.Where(f => ContainerInside.Under(f.Key, TargetOf(mount))))
        {
            var copy = machine.Files[folder + path[TargetOf(mount).Length..]] = CopyOf(file);
            (copy.Owner, copy.Group) = (AccountWith(box.Inside.UserId(file.Owner), AllAccounts()), AccountWith(box.Inside.GroupId(file.Group), AllGroups()));
        }
    }

    private void MakeVolume(string name, string project = "")
    {
        if (machine.Files.ContainsKey($"{VolumeFolder}{name}/_data")) return;
        machine.Put($"{VolumeFolder}{name}/_data/x", "");
        machine.Files.Remove($"{VolumeFolder}{name}/_data/x");
        machine.Put($"{VolumeFolder}{name}/project", project);
    }

    private bool HasVolume(string name) => machine.Files.ContainsKey($"{VolumeFolder}{name}/_data");

    // ---- starting and stopping ---------------------------------------------------------------

    private List<string> SettingsOf(Container c)
    {
        var user = c.User.Split(':')[0];
        return [.. c.Env, "HOSTNAME=" + (c.Host.Length > 0 ? c.Host : c.Short), .. c.Env.Any(e => e.StartsWith("HOME=", StringComparison.Ordinal)) ? Array.Empty<string>() : ["HOME=" + Open(c).Inside.HomeOf(user.Length == 0 ? "root" : user)]];
    }

    private const string NotStarted = "failed to create task for container: failed to create shim task: OCI runtime create failed: runc create failed: unable to start container process: error during container init: ";

    /// <summary>Starts a container, or says why the service cannot give it what it asks for.</summary>
    private string? StartContainer(Container c)
    {
        var listening = Sockets().Where(s => s.Program != "docker-proxy").Select(s => s.Port).ToHashSet();
        for (var i = 0; i < c.Ports.Count; i++)
        {
            var port = c.Ports[i];
            if (port.Outside == 0) port = c.Ports[i] = port with { Outside = Enumerable.Range(32768, 1000).First(n => !Containers().Exists(o => o.Ports.Exists(p => p.Outside == n))) };
            var held = Containers().Any(o => o.Id != c.Id && o.Running && o.Ports.Exists(p => p.Outside == port.Outside && (p.Address == port.Address || p.Address == "0.0.0.0" || port.Address == "0.0.0.0")));
            if (held || listening.Contains(port.Outside))
                return $"failed to set up container networking: driver failed programming external connectivity on endpoint {c.Name} ({SimMachine.Sha256(c.Id)}): "
                    + (held ? $"Bind for {port.Address}:{port.Outside} failed: port is already allocated" : $"failed to bind host port {port.Address}:{port.Outside}/tcp: address already in use");
        }
        foreach (var network in c.Networks.Where(n => !HasNetwork(n))) return $"failed to set up container networking: network {network} not found";
        var box = Open(c, mayServe: true);
        var user = RunsAs(box.Inside, c.User);
        if (!box.Inside.HasUser(user)) return $"unable to find user {user}: no matching entries in passwd file";
        if (!box.Machine.Files.ContainsKey(c.WorkDir)) box.Shell("/", []).Execute(["mkdir", "-p", c.WorkDir], "", "root");
        var program = c.Command[0];
        if (MissingProgram(box, program, c.WorkDir, user, PathOf(c)) is { } missing)
        {
            c.Exit = missing.Contains("permission denied", StringComparison.Ordinal) ? 126 : 127;
            SaveContainer(c);
            return NotStarted + missing;
        }
        (c.Status, c.Exit, c.Started, c.Serves, c.StoppedByHand) = ("running", 0, machine.Now, "", false);
        SaveContainer(c);
        var ran = box.Shell(c.WorkDir, SettingsOf(c)).Execute(c.Command, "", user);
        box.Keep();
        if (ran.Output.Length + ran.Error.Length > 0) AddToLog(c, ran.Mixed ?? ran.Output + ran.Error);
        c.Serves = box.Inside.Serves;
        if (c.Serves.Length == 0)
        {
            (c.Status, c.Exit, c.Finished) = ("exited", ran.Code, machine.Now);
            if (StartsAgain(c)) c.Status = "restarting";
        }
        SaveContainer(c);
        return null;
    }

    private static bool StartsAgain(Container c)
    {
        var policy = c.Restart.Split(':');
        return policy[0] is "always" or "unless-stopped" || policy[0] == "on-failure" && c.Exit != 0 && (policy.Length == 1 || c.Restarts < int.Parse(policy[1], CultureInfo.InvariantCulture));
    }

    private static string? PathOf(Container c) => c.Env.FindLast(e => e.StartsWith("PATH=", StringComparison.Ordinal))?[5..];

    // What the kernel says about a program that cannot be started, or null when it can.
    private static string? MissingProgram(OpenBox box, string program, string workDir, string user, string? path = null)
    {
        if (!program.Contains('/')) return VenvOf(box.Machine, path, program) is not null || box.Inside.HasProgram(box.Machine, program) ? null : $"exec: \"{program}\": executable file not found in $PATH";
        var shell = box.Shell(workDir, []);
        var place = shell.Follow(shell.Full(program));
        if (box.Machine.Files.TryGetValue(place, out var file)) return file.IsDirectory ? $"exec: \"{program}\": is a directory" : box.Machine.Allows(file, user, 1) && (file.Mode & 0b001_001_001) != 0 ? null : $"exec: \"{program}\": permission denied";
        return ContainerInside.ProgramFolders.Contains(program[..(program.LastIndexOf('/') + 1)]) && box.Inside.HasProgram(box.Machine, program) || program is "/docker-entrypoint.sh" or "/hello" ? null
            : $"exec: \"{program}\": stat {program}: no such file or directory";
    }

    private void StopContainer(Container c, bool byHand = true, bool kill = false)
    {
        // A shell and "sleep" do not listen to the request to stop, so they are killed after ten seconds.
        if (c.Running) (c.Status, c.Exit, c.Finished) = ("exited", kill || c.Serves.StartsWith("sleep", StringComparison.Ordinal) ? 137 : 0, machine.Now);
        else if (c.Status == "restarting") c.Status = "exited";
        c.StoppedByHand = byHand;
        c.Serves = "";
        if (c.Command.Contains("postgres") && c.Exit == 0) AddToLog(c, $"{PgStamp()} [1] LOG:  received fast shutdown request\n{PgStamp()} [1] LOG:  database system is shut down\n");
        SaveContainer(c);
    }

    private void RemoveContainer(Container c, bool volumes)
    {
        RemoveTree(machine, $"{DockerFolder}containers/{c.Id}");
        RemoveTree(machine, LayerFolder + c.Id);
        if (volumes) foreach (var mount in c.Mounts.Where(m => m.Anonymous)) RemoveTree(machine, VolumeFolder + mount.Source);
    }

    /// <summary>Tries again what keeps ending, as the service does all the time.</summary>
    private void Settle()
    {
        if (machine.Files.ContainsKey(DockerDown)) StartDocker();
        foreach (var c in Containers().Where(c => c.Status == "restarting").Reverse().ToList())
        {
            c.Restarts++;
            c.Status = "exited";
            if (StartContainer(c) is not null) { c.Status = "exited"; SaveContainer(c); }
        }
    }

    /// <summary>"systemctl stop docker", or the first half of a restart: every container ends with the service.</summary>
    internal void StopDocker()
    {
        foreach (var c in Containers().Where(c => c.Running || c.Status == "restarting")) { var hand = c.StoppedByHand; StopContainer(c, hand); c.WasUp = true; SaveContainer(c); }
        machine.Put(DockerDown, "");
    }

    /// <summary>The service starts: containers whose restart policy asks for it come back, the oldest first.</summary>
    internal void StartDocker()
    {
        machine.Files.Remove(DockerDown);
        foreach (var c in Containers().AsEnumerable().Reverse().ToList())
        {
            var again = c.Restart == "always" || c.Restart == "unless-stopped" && !c.StoppedByHand || c.Restart.StartsWith("on-failure", StringComparison.Ordinal) && c.WasUp && c.Exit != 0;
            c.WasUp = false;
            if (again && !c.Running) StartContainer(c);
            else SaveContainer(c);
        }
        Settle();
    }

    // ---- health ------------------------------------------------------------------------------

    /// <summary>healthy, unhealthy or starting. Empty when nothing was said about how to ask.</summary>
    private string HealthOf(Container c)
    {
        if (c.Health is not { } health || health.Test is [] or ["NONE"] || !c.Running) return "";
        if (_warmingUp.Contains(c.Id)) return "starting";
        return RunHealth(c).Code == 0 ? "healthy" : "unhealthy";
    }

    private Result RunHealth(Container c)
    {
        var test = c.Health!.Test;
        List<string> command = test[0] == "CMD-SHELL" ? ["/bin/sh", "-c", string.Join(' ', test[1..])] : test[0] == "CMD" ? [.. test[1..]] : ["/bin/sh", "-c", string.Join(' ', test)];
        var box = Open(c);
        var user = RunsAs(box.Inside, c.User);
        if (MissingProgram(box, command[0], c.WorkDir, user, PathOf(c)) is { } missing) return new Result("", 1, $"OCI runtime exec failed: exec failed: unable to start container process: {missing}\n");
        return box.Shell(c.WorkDir, SettingsOf(c)).Execute(command, "", user);
    }

    private string StatusOf(Container c) => c.Status switch
    {
        "running" => "Up " + Ago(c.Started) + (HealthOf(c) is { Length: > 0 } health ? health == "starting" ? " (health: starting)" : $" ({health})" : ""),
        "created" => "Created", "restarting" => $"Restarting ({c.Exit}) {Ago(c.Finished)} ago", _ => $"Exited ({c.Exit}) {Ago(c.Finished)} ago",
    };

    // ---- networks ----------------------------------------------------------------------------

    private const string NetworkFolder = DockerFolder + "network/";

    /// <summary>The networks, and the number that makes their addresses: 172.17 is the first one.</summary>
    private List<(string Name, int Number, string Project)> Networks() => [("bridge", 17, ""), .. machine.Files.Where(f => f.Key.StartsWith(NetworkFolder, StringComparison.Ordinal))
        .Select(f => (f.Key[NetworkFolder.Length..], int.Parse(f.Value.Content.Split('\n')[0], CultureInfo.InvariantCulture), f.Value.Content.Split('\n')[1])).OrderBy(n => n.Item2)];

    private bool HasNetwork(string name) => name is "host" or "none" || Networks().Exists(n => n.Name == name);

    private void MakeNetwork(string name, string project = "") =>
        machine.Put(NetworkFolder + name, $"{Enumerable.Range(18, 200).First(n => !Networks().Exists(o => o.Number == n))}\n{project}\n");

    private string AddressOf(Container c, string? network = null)
    {
        network ??= c.Networks.FirstOrDefault();
        if (network is null or "host" or "none" || !c.Running) return "";
        var before = Containers().Where(o => o.Running && o.Networks.Contains(network)).OrderBy(o => o.Started).ThenBy(o => o.Order).ToList().FindIndex(o => o.Id == c.Id);
        return $"172.{Networks().First(n => n.Name == network).Number}.0.{2 + Math.Max(0, before)}";
    }

    /// <summary>The container another one finds under a name. Only networks somebody made give names, the first one does not.</summary>
    private Container? PeerNamed(Container own, string host)
    {
        var running = Containers().Where(c => c.Running).OrderBy(c => c.Started).ThenBy(c => c.Order).ToList();
        foreach (var network in own.Networks)
            foreach (var c in running.Where(c => c.Networks.Contains(network)))
                if (AddressOf(c, network) == host || network != "bridge" && (c.Name == host || c.Aliases.Contains(host) || c.Short == host || c.Host == host)) return c;
        return null;
    }

    /// <summary>What a container answers to the server itself: on a published port, or at the container's own address.</summary>
    private WebAnswer? DockerFetch(string host, int port, string path, string method, string form = "")
    {
        if (machine.Inside is not null || Containers().Count == 0 || machine.Files.ContainsKey(DockerDown)) return null;
        Settle();
        var running = Containers().Where(c => c.Running).ToList();
        if (running.Find(c => c.Networks.Exists(n => AddressOf(c, n) == host)) is { } direct) return AskContainer(direct, port, path, method, form, fromItself: false, "172.17.0.1");
        if (machine.Resolve(host) is not { } address) return null;
        var loopback = address.StartsWith("127.", StringComparison.Ordinal);
        if (!loopback && address != (machine.Wire is null ? OwnAddress : machine.Wire.Address.Address)) return null;
        foreach (var c in running)
        {
            if (c.Networks.Contains("host") && AskContainer(c, port, path, method, form, fromItself: true, "127.0.0.1") is { } own) return own;
            if (c.Ports.Find(p => p.Outside == port && (p.Address == "0.0.0.0" || p.Address == address || loopback && p.Address.StartsWith("127.", StringComparison.Ordinal))) is not { } published) continue;
            // Published, but nothing inside listens there for others: the connection is closed without an answer.
            return AskContainer(c, published.Inside, path, method, form, fromItself: false, AddressOf(c) is { Length: > 0 } at ? at[..(at.LastIndexOf('.') + 1)] + "1" : "127.0.0.1") ?? new(0, "");
        }
        return null;
    }
}
