using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// "docker" with a few ready images: run, look at, stop and remove containers. A container is a record, not a real
/// process. What can be seen of it is kept true: its state, its log, its published port and its folders.
/// </summary>
public sealed partial class SimCommands
{
    private const string DockerFolder = "/var/lib/docker/";

    private sealed record DockerImage(string Name, string Tag, string Id, string Size, string[] Command, string[] Env, int? Port);

    private static readonly DockerImage[] DockerImages =
    [
        new("nginx", "alpine", "25a0ee122bb000ec1286aa01f6dd34c8e01fb1a2c730e723398c513093cdc2c8", "103MB",
            ["/docker-entrypoint.sh", "nginx", "-g", "daemon off;"], ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", "NGINX_VERSION=1.31.11"], 80),
        new("nginx", "latest", "d7651a0bea498cc758e97b83fd83bfd43971169f4a5ef8009ccda1cec48813e7", "244MB",
            ["/docker-entrypoint.sh", "nginx", "-g", "daemon off;"], ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", "NGINX_VERSION=1.31.11"], 80),
        new("alpine", "latest", "deacde40308b959536d03736c06b3d40e090189155a25fe244ec5c606cf9dc2e", "13.1MB",
            ["/bin/sh"], ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"], null),
        new("hello-world", "latest", "8c1bdbe92e92a6c632bd8ece95b3547a40c7607df1e44fd91f649a030a4abdd1", "25.9kB",
            ["/hello"], ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"], null),
    ];

    private const string NginxWelcome = "<!DOCTYPE html>\n<html>\n<head>\n<title>Welcome to nginx!</title>\n</head>\n<body>\n<h1>Welcome to nginx!</h1>\n"
        + "<p>If you see this page, nginx is successfully installed and working.\nFurther configuration is required.</p>\n<p><em>Thank you for using nginx.</em></p>\n</body>\n</html>\n";

    private const string HelloWorld = "\nHello from Docker!\nThis message shows that your installation appears to be working correctly.\n\n";

    private sealed class Container
    {
        public string Id = "", Name = "", Image = "", Status = "created";
        public int Exit;
        public DateTime Created, Started, Finished;
        public List<string> Command = [], Env = [], Ports = [], Volumes = [];
        public string Short => Id[..12];
    }

    private static Result DockerError(string message, int code = 1) => new("", code, $"Error response from daemon: {message}\n");

    private static Result RunError(string message) => new("", 125, $"docker: {message}\n\nRun 'docker run --help' for more information\n");

    private static string Ref(DockerImage image) => image.Tag == "latest" ? image.Name : $"{image.Name}:{image.Tag}";

    private static DockerImage? FindImage(string name)
    {
        var full = name.StartsWith("docker.io/library/", StringComparison.Ordinal) ? name[18..] : name;
        if (!full.Contains(':')) full += ":latest";
        return DockerImages.FirstOrDefault(i => $"{i.Name}:{i.Tag}" == full);
    }

    private List<string> PulledImages() =>
        [.. (machine.Files.TryGetValue(DockerFolder + "images", out var file) ? file.Content : "").Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    private void SavePulled(List<string> images) => machine.Put(DockerFolder + "images", string.Concat(images.Select(i => i + "\n")), "root", "root", "600");

    // ---- records ----------------------------------------------------------------------------

    private List<Container> Containers()
    {
        var found = machine.Files.Where(f => f.Key.StartsWith(DockerFolder + "containers/", StringComparison.Ordinal) && f.Key.EndsWith("/config", StringComparison.Ordinal))
            .Select(f => ReadContainer(f.Value.Content)).ToList();
        foreach (var c in found.Where(c => c.Status == "running"))
        {
            // "sleep 60" ends on its own, when the sixty seconds have passed.
            if (c.Command is ["sleep", var time] && int.TryParse(time, out var seconds) && machine.Now >= c.Started.AddSeconds(seconds))
                (c.Status, c.Exit, c.Finished) = ("exited", 0, c.Started.AddSeconds(seconds));
        }
        return [.. found.OrderByDescending(c => c.Created).ThenByDescending(c => c.Id, StringComparer.Ordinal)];
    }

    private static Container ReadContainer(string text)
    {
        var c = new Container();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var (key, value) = (line[..line.IndexOf('=')], line[(line.IndexOf('=') + 1)..]);
            DateTime Time() => new(long.Parse(value, CultureInfo.InvariantCulture));
            if (key == "id") c.Id = value;
            else if (key == "name") c.Name = value;
            else if (key == "image") c.Image = value;
            else if (key == "status") c.Status = value;
            else if (key == "exit") c.Exit = int.Parse(value, CultureInfo.InvariantCulture);
            else if (key == "created") c.Created = Time();
            else if (key == "started") c.Started = Time();
            else if (key == "finished") c.Finished = Time();
            else if (key == "command") c.Command.Add(value);
            else if (key == "env") c.Env.Add(value);
            else if (key == "port") c.Ports.Add(value);
            else if (key == "volume") c.Volumes.Add(value);
        }
        return c;
    }

    private void SaveContainer(Container c)
    {
        var lines = new List<string>
        {
            "id=" + c.Id, "name=" + c.Name, "image=" + c.Image, "status=" + c.Status, $"exit={c.Exit}",
            $"created={c.Created.Ticks}", $"started={c.Started.Ticks}", $"finished={c.Finished.Ticks}",
        };
        lines.AddRange(c.Command.Select(v => "command=" + v));
        lines.AddRange(c.Env.Select(v => "env=" + v));
        lines.AddRange(c.Ports.Select(v => "port=" + v));
        lines.AddRange(c.Volumes.Select(v => "volume=" + v));
        machine.Put($"{DockerFolder}containers/{c.Id}/config", string.Join('\n', lines) + "\n", "root", "root", "600");
    }

    private string ContainerLog(Container c) => machine.Files.TryGetValue($"{DockerFolder}containers/{c.Id}/log", out var file) ? file.Content : "";

    private void AddToLog(Container c, string text) => machine.Put($"{DockerFolder}containers/{c.Id}/log", ContainerLog(c) + text, "root", "root", "600");

    private Container? FindContainer(string name) =>
        Containers().FirstOrDefault(c => c.Name == name) ?? Containers().FirstOrDefault(c => name.Length >= 3 && c.Id.StartsWith(name, StringComparison.Ordinal));

    // ---- the command ------------------------------------------------------------------------

    private Result Docker(List<string> args, string user)
    {
        if (args is ["--version" or "-v"]) return new Result("Docker version 28.2.2, build e6534b4\n");
        if (args.Count == 0 || args[0] is "help" or "--help")
            return new Result("Usage:  docker [OPTIONS] COMMAND\n\nThe simulated server has: run, ps, images, pull, logs, inspect, exec, port, start, stop, restart, rm and rmi.\n");
        var (command, rest) = (args[0], args.Skip(1).ToList());
        if (command == "container" && rest.Count > 0) (command, rest) = (rest[0] == "ls" ? "ps" : rest[0], rest[1..]);
        if (command == "image" && rest is ["ls", ..]) (command, rest) = ("images", rest[1..]);
        if (command is "build" or "compose" or "network" or "volume" or "commit" or "push" or "login" or "tag" or "save" or "load" or "cp" or "stats" or "top" or "system" or "info" or "swarm" or "buildx" or "attach" or "kill" or "pause" or "rename" or "update" or "wait" or "diff" or "export" or "import" or "history" or "search" or "events" or "create")
            return Fail($"docker: the simulated server does not have docker {command}");
        if (command is not ("run" or "ps" or "images" or "pull" or "logs" or "inspect" or "exec" or "port" or "start" or "stop" or "restart" or "rm" or "rmi"))
            return Fail($"docker: unknown command: docker {command}\n\nRun 'docker --help' for more information");
        if (user != "root" && !machine.GroupsOf(user).Contains("docker"))
            return Fail($"permission denied while trying to connect to the Docker daemon socket at unix:///var/run/docker.sock: Get \"http://%2Fvar%2Frun%2Fdocker.sock/v1.50/{command}\": dial unix /var/run/docker.sock: connect: permission denied");
        return command switch
        {
            "run" => DockerRun(rest),
            "ps" => DockerList(rest),
            "images" => DockerImageList(rest),
            "pull" => DockerPull(rest),
            "rmi" => DockerRemoveImage(rest),
            "logs" => DockerLogs(rest),
            "inspect" => DockerInspect(rest),
            "exec" => DockerExec(rest),
            "port" => DockerPort(rest),
            _ => DockerChange(command, rest),
        };
    }

    private (string Said, Result? Refused) Fetched(DockerImage image)
    {
        var pulled = PulledImages();
        if (pulled.Contains(Ref(image))) return ("", null);
        pulled.Add(Ref(image));
        SavePulled(pulled);
        return ($"Unable to find image '{image.Name}:{image.Tag}' locally\n{image.Tag}: Pulling from library/{image.Name}\nDigest: sha256:{image.Id}\nStatus: Downloaded newer image for {image.Name}:{image.Tag}\n", null);
    }

    private static string NoSuchImage(string name) =>
        $"pull access denied for {name.Split(':')[0]}, repository does not exist or may require 'docker login'\n(The simulated server has nginx, nginx:alpine, alpine and hello-world.)";

    private Result DockerPull(List<string> args)
    {
        if (args is not [var name]) return Fail("docker: 'docker pull' requires 1 argument");
        if (FindImage(name) is not { } image) return DockerError(NoSuchImage(name));
        var had = PulledImages().Contains(Ref(image));
        Fetched(image);
        return new Result($"{image.Tag}: Pulling from library/{image.Name}\nDigest: sha256:{image.Id}\n"
            + $"Status: {(had ? "Image is up to date" : "Downloaded newer image")} for {image.Name}:{image.Tag}\ndocker.io/library/{image.Name}:{image.Tag}\n");
    }

    private Result DockerRun(List<string> args)
    {
        var c = new Container();
        var detach = false;
        var remove = false;
        var at = 0;
        for (; at < args.Count && args[at].StartsWith('-'); at++)
        {
            var option = args[at];
            string? value = null;
            if (option.StartsWith("--", StringComparison.Ordinal) && option.IndexOf('=') is var equals and > 0) (option, value) = (option[..equals], option[(equals + 1)..]);
            if (option is "-d" or "--detach") { detach = true; continue; }
            if (option == "--rm") { remove = true; continue; }
            if (option is "-i" or "-t" or "-it" or "-ti") return new Result("", 1, "The simulated server has no shell inside a container. Use docker exec NAME with env, cat or ls.\n");
            if (option is not ("-p" or "--publish" or "-e" or "--env" or "-v" or "--volume" or "--mount" or "--name"))
                return new Result("", 125, $"docker: the simulated server only has docker run with -d, --name, -p, -e, -v, --mount and --rm, not {option}\n");
            if (value is null)
            {
                if (at + 1 >= args.Count) return new Result("", 125, $"flag needs an argument: '{option.TrimStart('-')}' in {option}\n\nUsage:  docker run [OPTIONS] IMAGE [COMMAND] [ARG...]\n\nRun 'docker run --help' for more information\n");
                value = args[++at];
            }
            if (option == "--name") c.Name = value;
            else if (option == "--mount")
            {
                var (bind, refused) = BindMount(value);
                if (refused is not null) return refused;
                c.Volumes.Add(bind);
            }
            else if (option is "-e" or "--env")
            {
                if (value.Contains('=')) c.Env.Add(value);
            }
            else if (option is "-p" or "--publish")
            {
                var parts = value.Split('/')[0].Split(':');
                if (value.EndsWith("/udp", StringComparison.Ordinal) || parts.Length != 2 || !int.TryParse(parts[0], out var outside) || !int.TryParse(parts[1], out var inside)
                    || outside is < 1 or > 65535 || inside is < 1 or > 65535)
                    return new Result("", 125, $"docker: the simulated server takes -p HOSTPORT:CONTAINERPORT, not {value}\n");
                c.Ports.Add($"{outside}:{inside}");
            }
            else
            {
                var parts = value.Split(':');
                if (parts.Length is < 2 or > 3 || !parts[1].StartsWith('/') || (parts.Length == 3 && parts[2] is not ("ro" or "rw")))
                    return RunError($"invalid volume specification: '{value}'");
                if (!parts[0].StartsWith('/')) return new Result("", 125, $"docker: the simulated server only shares folders given by their full path, such as -v /srv/site:{parts[1]}\n");
                c.Volumes.Add(value);
            }
        }
        if (at >= args.Count) return new Result("", 1, "docker: 'docker run' requires at least 1 argument\n\nUsage:  docker run [OPTIONS] IMAGE [COMMAND] [ARG...]\n\nSee 'docker run --help' for more information\n");
        if (FindImage(args[at]) is not { } image) return new Result("", 125, $"Unable to find image '{(args[at].Contains(':') ? args[at] : args[at] + ":latest")}' locally\ndocker: Error response from daemon: {NoSuchImage(args[at])}\n\nRun 'docker run --help' for more information\n");
        var given = args.Skip(at + 1).ToList();
        c.Command = given.Count == 0 ? [.. image.Command] : image.Port is null ? given : [image.Command[0], .. given];
        var program = given.Count == 0 ? "" : given[0];
        if (program.Length > 0 && program is not ("sleep" or "echo" or "env" or "cat" or "hostname" or "ls" or "true" or "false" or "nginx"))
            return new Result("", 125, $"docker: the simulated server runs only sleep, echo, env, cat, ls, hostname, true and false in a container, not {program}\n");
        var web = image.Port is not null && (given.Count == 0 || program == "nginx");
        var stays = web || program == "sleep";
        if (stays && !detach) return new Result("", 1, "The simulated server cannot keep a container in the foreground. Add -d to run it in the background.\n");
        if (c.Name.Length > 0 && (c.Name.Length < 2 || !ContainerName().IsMatch(c.Name)))
            return RunError($"Error response from daemon: Invalid container name ({c.Name}), only [a-zA-Z0-9][a-zA-Z0-9_.-] are allowed");
        if (Containers().FirstOrDefault(o => o.Name == c.Name) is { } taken)
            return RunError($"Error response from daemon: Conflict. The container name \"/{c.Name}\" is already in use by container \"{taken.Id}\". You have to remove (or rename) that container to be able to reuse that name.");
        var (said, _) = Fetched(image);
        c.Id = SimMachine.Sha256($"{machine.Now.Ticks} {Containers().Count} {c.Name} {machine.Journal.Count} {string.Join(' ', args)}");
        if (c.Name.Length == 0) c.Name = RandomName(c.Id);
        c.Image = Ref(image);
        c.Env.AddRange(image.Env.Where(e => !c.Env.Any(mine => mine.Split('=')[0] == e.Split('=')[0])));
        c.Created = machine.Now;
        // A folder to share that is not there yet is made, owned by root.
        foreach (var source in c.Volumes.Select(v => v.Split(':')[0]).Where(s => !machine.Files.ContainsKey(s.TrimEnd('/'))))
            machine.Put(source.TrimEnd('/') + "/.keep", "");
        SaveContainer(c);
        if (StartContainer(c) is { } failed)
            return new Result(c.Id + "\n", 125, $"{said}docker: Error response from daemon: {failed}\n\nRun 'docker run --help' for more information\n");
        if (detach && stays) return new Result(c.Id + "\n", 0, said);
        var output = ContainerLog(c);
        var code = c.Exit;
        if (remove) RemoveContainer(c);
        return new Result(detach ? c.Id + "\n" : output, detach ? 0 : code, said);
    }

    // --mount type=bind,src=/path,dst=/path[,readonly] as the "-v" form kept with a container. Unlike -v, it does not
    // make a folder that is missing.
    private (string Bind, Result? Refused) BindMount(string value)
    {
        string type = "volume", source = "", target = "";
        var readOnly = false;
        foreach (var field in value.Split(','))
        {
            var at = field.IndexOf('=');
            var (key, given) = at < 0 ? (field.ToLowerInvariant(), null) : (field[..at].ToLowerInvariant(), field[(at + 1)..]);
            if (key is "readonly" or "ro") readOnly = given is null or "true" or "1";
            else if (key == "type" && given is not null) type = given.ToLowerInvariant();
            else if (key is "src" or "source" && given is not null) source = given;
            else if (key is "dst" or "destination" or "target" && given is not null) target = given;
            else return ("", new Result("", 125, $"invalid argument \"{value}\" for \"--mount\" flag: unknown option '{key}' in '{field}'\n\n"
                + "Usage:  docker run [OPTIONS] IMAGE [COMMAND] [ARG...]\n\nRun 'docker run --help' for more information\n"));
        }
        Result Invalid(string why) => RunError($"Error response from daemon: invalid mount config for type \"{type}\": {why}");
        if (target.Length == 0) return ("", Invalid("field Target must not be empty"));
        if (type is not ("bind" or "volume" or "tmpfs")) return ("", Invalid("mount type unknown"));
        if (type != "bind") return ("", RunError($"the simulated server only has --mount type=bind, not type={type}"));
        if (source.Length == 0) return ("", Invalid("field Source must not be empty"));
        if (!target.StartsWith('/')) return ("", Invalid($"invalid mount path: '{target}' mount path must be absolute"));
        if (!source.StartsWith('/')) return ("", Invalid($"invalid mount path: '{source}' mount path must be absolute"));
        if (!machine.Files.ContainsKey(Follow(source.Length > 1 ? source.TrimEnd('/') : source))) return ("", Invalid($"bind source path does not exist: {source}"));
        return ($"{source}:{target}{(readOnly ? ":ro" : "")}", null);
    }

    private static string RandomName(string id)
    {
        string[] first = ["bold", "clever", "eager", "focused", "gifted", "happy", "keen", "modest", "quirky", "serene", "vigilant", "zealous"];
        string[] last = ["babbage", "curie", "darwin", "euler", "franklin", "hopper", "lamport", "lovelace", "noether", "ritchie", "shannon", "turing"];
        return first[Convert.ToInt32(id[..2], 16) % first.Length] + "_" + last[Convert.ToInt32(id[2..4], 16) % last.Length];
    }

    /// <summary>Starts a container, or says why the host cannot give it what it asks for.</summary>
    private string? StartContainer(Container c)
    {
        var listening = Sockets().Where(s => s.Program != "docker-proxy").Select(s => s.Port).ToHashSet();
        foreach (var port in c.Ports.Select(p => int.Parse(p.Split(':')[0], CultureInfo.InvariantCulture)))
        {
            var held = Containers().Any(o => o.Id != c.Id && o.Status == "running" && o.Ports.Any(p => p.StartsWith($"{port}:", StringComparison.Ordinal)));
            if (held || listening.Contains(port))
                return $"failed to set up container networking: driver failed programming external connectivity on endpoint {c.Name}: "
                    + (held ? $"Bind for 0.0.0.0:{port} failed: port is already allocated" : $"failed to bind host port for 0.0.0.0:{port}: address already in use");
        }
        (c.Status, c.Exit, c.Started) = ("running", 0, machine.Now);
        var program = c.Command[0];
        if (program == "sleep")
        {
            if (c.Command is not [_, var time] || !int.TryParse(time, out _) && time != "infinity") End(1, "sleep: invalid number\n");
        }
        else if (program == "/docker-entrypoint.sh" && c.Command is [_, "nginx", ..])
        {
            var stamp = machine.Now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
            AddToLog(c, "/docker-entrypoint.sh: /docker-entrypoint.d/ is not empty, will attempt to perform configuration\n"
                + "/docker-entrypoint.sh: Configuration complete; ready for start up\n"
                + $"{stamp} [notice] 1#1: nginx/1.31.11\n{stamp} [notice] 1#1: start worker processes\n");
        }
        else if (program == "/hello") End(0, HelloWorld);
        else
        {
            var (output, code) = InContainer(c, c.Command);
            End(code, output);
        }
        SaveContainer(c);
        return null;

        void End(int code, string output)
        {
            (c.Status, c.Exit, c.Finished) = ("exited", code, machine.Now);
            if (output.Length > 0) AddToLog(c, output);
        }
    }

    // ---- what a container holds -------------------------------------------------------------

    /// <summary>A file as the container sees it: a shared folder of the host first, then what the image brought.</summary>
    private string? ContainerFile(Container c, string path)
    {
        foreach (var volume in c.Volumes)
        {
            var parts = volume.Split(':');
            var inside = parts[1].TrimEnd('/');
            if (path != inside && !path.StartsWith(inside + "/", StringComparison.Ordinal)) continue;
            var outside = Resolve(parts[0].TrimEnd('/') + path[inside.Length..], followLast: true);
            return machine.Files.TryGetValue(outside, out var file) && !file.IsDirectory ? file.Content : null;
        }
        var web = FindImage(c.Image)?.Port is not null;
        return path switch
        {
            "/etc/os-release" => "NAME=\"Alpine Linux\"\nID=alpine\nVERSION_ID=3.24.4\nPRETTY_NAME=\"Alpine Linux v3.24\"\n",
            "/etc/hostname" => c.Short + "\n",
            "/usr/share/nginx/html/index.html" when web => NginxWelcome,
            _ => null,
        };
    }

    private (string Output, int Code) InContainer(Container c, List<string> command)
    {
        var rest = command.Skip(1).ToList();
        switch (command[0])
        {
            case "echo": return (string.Join(' ', rest) + "\n", 0);
            case "hostname": return (c.Short + "\n", 0);
            case "whoami": return ("root\n", 0);
            case "true": return ("", 0);
            case "false": return ("", 1);
            case "env" or "printenv":
                List<string> env = [.. c.Env, "HOSTNAME=" + c.Short, "HOME=/root"];
                if (rest is [var name]) return env.FirstOrDefault(e => e.Split('=')[0] == name) is { } found ? (found[(name.Length + 1)..] + "\n", 0) : ("", 1);
                return (string.Concat(env.Select(e => e + "\n")), 0);
            case "cat":
                var text = new StringBuilder();
                foreach (var path in rest)
                {
                    if (ContainerFile(c, path) is not { } content) return ($"{text}cat: can't open '{path}': No such file or directory\n", 1);
                    text.Append(content);
                }
                return (text.ToString(), 0);
            case "ls":
                var folder = (rest.LastOrDefault(a => !a.StartsWith('-')) ?? "/").TrimEnd('/');
                var shared = c.Volumes.Select(v => v.Split(':')).FirstOrDefault(v => v[1].TrimEnd('/') == folder);
                if (shared is not null)
                {
                    var prefix = shared[0].TrimEnd('/') + "/";
                    return (string.Concat(machine.Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(k => k[prefix.Length..].Split('/')[0]).Where(n => !n.StartsWith('.')).Distinct().Order(StringComparer.Ordinal).Select(n => n + "\n")), 0);
                }
                if (folder == "/usr/share/nginx/html" && FindImage(c.Image)?.Port is not null) return ("50x.html\nindex.html\n", 0);
                return ($"ls: the simulated container only lists its shared folders, not {(folder.Length == 0 ? "/" : folder)}\n", 1);
            default: return ($"The simulated container has echo, env, cat, ls, hostname and whoami, not {command[0]}.\n", 127);
        }
    }

    /// <summary>What a container published on this port answers, or null when none holds the port.</summary>
    private (int Status, string Body)? DockerFetch(string host, int port, string path, string method)
    {
        if (machine.Resolve(host) is not { } address || (!address.StartsWith("127.", StringComparison.Ordinal) && address != OwnAddress)) return null;
        foreach (var c in Containers().Where(c => c.Status == "running"))
        {
            var inside = c.Ports.Where(p => p.StartsWith($"{port}:", StringComparison.Ordinal)).Select(p => p.Split(':')[1]).FirstOrDefault();
            if (inside is null) continue;
            // Published, but nothing inside listens there: the connection is closed without an answer.
            if (inside != "80" || c.Command is not [_, "nginx", ..]) return (0, "");
            var file = "/usr/share/nginx/html" + path + (path.EndsWith('/') ? "index.html" : "");
            var body = ContainerFile(c, file);
            var status = body is not null ? 200 : path.EndsWith('/') ? 403 : 404;
            body ??= $"<html>\n<head><title>{(status == 403 ? "403 Forbidden" : "404 Not Found")}</title></head>\n<body>\n<center><h1>{(status == 403 ? "403 Forbidden" : "404 Not Found")}</h1></center>\n<hr><center>nginx/1.31.11</center>\n</body>\n</html>\n";
            var when = machine.Now;
            if (status != 200)
                AddToLog(c, $"{when.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture)} [error] 20#20: *1 " + (status == 403 ? $"directory index of \"{file[..^10]}\" is forbidden" : $"open() \"{file}\" failed (2: No such file or directory)")
                    + $", client: 172.17.0.1, server: localhost, request: \"{method} {path} HTTP/1.1\", host: \"{host}:{port}\"\n");
            AddToLog(c, $"172.17.0.1 - - [{when.ToString("dd/MMM/yyyy:HH:mm:ss", CultureInfo.InvariantCulture)} +0000] \"{method} {path} HTTP/1.1\" {status} {(method == "HEAD" ? 0 : Encoding.UTF8.GetByteCount(body))} \"-\" \"curl/8.5.0\" \"-\"\n");
            return (status, body);
        }
        return null;
    }

    // ---- looking ----------------------------------------------------------------------------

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

    private static string PortList(Container c)
    {
        var published = c.Ports.Select(p => $"0.0.0.0:{p.Split(':')[0]}->{p.Split(':')[1]}/tcp").ToList();
        if (FindImage(c.Image)?.Port is { } own && !c.Ports.Any(p => p.EndsWith($":{own}", StringComparison.Ordinal))) published.Add($"{own}/tcp");
        return string.Join(", ", published);
    }

    private Result DockerList(List<string> args)
    {
        var all = args.Remove("-a") | args.Remove("--all");
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        if (args.Remove("-aq") | args.Remove("-qa")) all = quiet = true;
        string? format = null;
        List<(string Key, string Value)> filters = [];
        for (var i = 0; i < args.Count; i++)
        {
            var (name, value) = args[i].Split('=', 2) is [var left, var right] && left.StartsWith("--", StringComparison.Ordinal) ? (left, right)
                : (args[i], i + 1 < args.Count ? args[++i] : null);
            if (name == "--format" && value is not null) format = value;
            else if (name is "-f" or "--filter" or "-af" or "-qf" or "-aqf" && value?.Split('=', 2) is ["name" or "status", var wanted] pair)
            {
                (all, quiet) = (all || name.Contains('a') && name[1] != '-', quiet || name.Contains('q'));
                filters.Add((value.Split('=')[0], wanted));
            }
            else return Fail($"docker: the simulated server only has docker ps with -a, -q, --format and -f name= or status=, not {name}", 125);
        }
        // As docker does, asking for a status looks at stopped containers too, and a name is a pattern found anywhere.
        all |= filters.Exists(f => f.Key == "status");
        var shown = Containers().Where(c => (all || c.Status == "running") && filters.GroupBy(f => f.Key).All(g => g.Any(f => f.Key == "status"
            ? c.Status == f.Value
            : Regex.IsMatch(c.Name, f.Value.Replace("^/", "^"), RegexOptions.None, TimeSpan.FromMilliseconds(100))))).ToList();
        if (format is not null)
        {
            var lines = new StringBuilder();
            foreach (var c in shown)
            {
                var line = TemplateField().Replace(format, match => match.Groups[1].Value switch
                {
                    ".ID" => c.Short,
                    ".Image" => c.Image,
                    ".Names" => c.Name,
                    ".State" => c.Status,
                    ".Status" => c.Status == "running" ? "Up " + Ago(c.Started) : c.Status == "created" ? "Created" : $"Exited ({c.Exit}) {Ago(c.Finished)} ago",
                    ".Ports" => c.Status == "running" ? PortList(c) : "",
                    _ => match.Value,
                });
                if (line.Contains("{{", StringComparison.Ordinal)) return Fail("docker: the simulated server fills in {{.ID}}, {{.Image}}, {{.Names}}, {{.State}}, {{.Status}} and {{.Ports}}", 125);
                lines.Append(line.Replace("\\t", "\t")).Append('\n');
            }
            return new Result(lines.ToString());
        }
        if (quiet) return new Result(string.Concat(shown.Select(c => c.Short + "\n")));
        List<string[]> rows = [["CONTAINER ID", "IMAGE", "COMMAND", "CREATED", "STATUS", "PORTS", "NAMES"]];
        foreach (var c in shown)
        {
            var command = string.Join(' ', c.Command);
            if (command.Length > 20) command = command[..19] + "…";
            var status = c.Status == "running" ? "Up " + Ago(c.Started) : c.Status == "created" ? "Created" : $"Exited ({c.Exit}) {Ago(c.Finished)} ago";
            rows.Add([c.Short, c.Image, $"\"{command}\"", Ago(c.Created) + " ago", status, c.Status == "running" ? PortList(c) : "", c.Name]);
        }
        return new Result(Table(rows));
    }

    private Result DockerImageList(List<string> args)
    {
        var quiet = args.Remove("-q") | args.Remove("--quiet");
        if (args.Count > 0) return Fail($"docker: the simulated server only has docker images with -q, not {args[0]}", 125);
        var images = PulledImages().Select(FindImage).OfType<DockerImage>().ToList();
        if (quiet) return new Result(string.Concat(images.Select(i => i.Id[..12] + "\n")));
        List<string[]> rows = [["REPOSITORY", "TAG", "IMAGE ID", "CREATED", "SIZE"]];
        rows.AddRange(images.Select(i => new[] { i.Name, i.Tag, i.Id[..12], "3 weeks ago", i.Size }));
        return new Result(Table(rows));
    }

    private Result DockerRemoveImage(List<string> args)
    {
        var force = args.Remove("-f") | args.Remove("--force");
        if (args is not [var name]) return Fail("docker: 'docker rmi' requires at least 1 argument");
        var pulled = PulledImages();
        var image = FindImage(name) ?? DockerImages.FirstOrDefault(i => name.Length >= 3 && i.Id.StartsWith(name, StringComparison.Ordinal));
        if (image is null || !pulled.Contains(Ref(image))) return DockerError($"No such image: {(name.Contains(':') ? name : name + ":latest")}");
        if (!force && Containers().FirstOrDefault(c => c.Image == Ref(image)) is { } user)
            return DockerError($"conflict: unable to delete {name} (must be forced) - container {user.Short} is using its referenced image {image.Id[..12]}");
        pulled.Remove(Ref(image));
        SavePulled(pulled);
        return new Result($"Untagged: {image.Name}:{image.Tag}\nDeleted: sha256:{image.Id}\n");
    }

    private Result DockerLogs(List<string> args)
    {
        var tail = int.MaxValue;
        var at = args.FindIndex(a => a is "--tail" or "-n");
        if (at >= 0 && at + 1 < args.Count && int.TryParse(args[at + 1], out var n)) { tail = n; args.RemoveRange(at, 2); }
        if (args.Count != 1 || args[0].StartsWith('-')) return Fail("docker: the simulated server only has docker logs [--tail N] CONTAINER", 125);
        if (FindContainer(args[0]) is not { } c) return DockerError($"No such container: {args[0]}");
        return new Result(string.Concat(SimGitDiff.Lines(ContainerLog(c)).TakeLast(tail)));
    }

    private Result DockerPort(List<string> args)
    {
        if (args is not [var name]) return Fail("docker: 'docker port' requires at least 1 argument");
        if (FindContainer(name) is not { } c) return DockerError($"No such container: {name}");
        return new Result(c.Status != "running" ? "" : string.Concat(c.Ports.Select(p => $"{p.Split(':')[1]}/tcp -> 0.0.0.0:{p.Split(':')[0]}\n")));
    }

    private Result DockerExec(List<string> args)
    {
        if (args.Count > 0 && args[0].StartsWith('-')) return Fail("The simulated server has no shell inside a container. Use docker exec NAME with env, cat or ls.");
        if (args.Count < 2) return Fail("docker: 'docker exec' requires at least 2 arguments");
        if (FindContainer(args[0]) is not { } c) return DockerError($"No such container: {args[0]}");
        if (c.Status != "running") return DockerError($"container {c.Id} is not running");
        var (output, code) = InContainer(c, args[1..]);
        return new Result(output, code);
    }

    private void RemoveContainer(Container c)
    {
        var prefix = $"{DockerFolder}containers/{c.Id}";
        foreach (var path in machine.Files.Keys.Where(k => k == prefix || k.StartsWith(prefix + "/", StringComparison.Ordinal)).ToList()) machine.Files.Remove(path);
    }

    private Result DockerChange(string command, List<string> args)
    {
        var force = command == "rm" && (args.Remove("-f") | args.Remove("--force"));
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"docker: the simulated server does not have docker {command} {option}", 125);
        if (args.Count == 0) return Fail($"docker: 'docker {command}' requires at least 1 argument\n\nUsage:  docker {command} [OPTIONS] CONTAINER [CONTAINER...]\n\nSee 'docker {command} --help' for more information");
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var name in args)
        {
            if (FindContainer(name) is not { } c)
            {
                errors.Append($"Error response from daemon: No such container: {name}\n");
                continue;
            }
            if (command == "rm")
            {
                if (c.Status == "running" && !force)
                {
                    errors.Append($"Error response from daemon: cannot remove container \"{name}\": container is running: stop the container before removing or force remove\n");
                    continue;
                }
                RemoveContainer(c);
            }
            else
            {
                if (command is "stop" or "restart" && c.Status == "running")
                {
                    // nginx closes down when asked; sleep ignores the request and is killed.
                    (c.Status, c.Exit, c.Finished) = ("exited", c.Command[0] == "sleep" ? 137 : 0, machine.Now);
                    SaveContainer(c);
                }
                if (command is "start" or "restart" && c.Status != "running" && StartContainer(c) is { } failed)
                {
                    errors.Append($"Error response from daemon: {failed}\nError: failed to start containers: {name}\n");
                    continue;
                }
            }
            output.Append(name).Append('\n');
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    // ---- inspect ----------------------------------------------------------------------------

    private JsonObject Inspected(Container c)
    {
        static string Time(DateTime at) => at == default ? "0001-01-01T00:00:00Z" : at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        static JsonArray List(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)JsonValue.Create(v)!)]);
        JsonObject Ports(Func<string, JsonObject> host)
        {
            var ports = new JsonObject();
            foreach (var group in c.Ports.GroupBy(p => p.Split(':')[1]))
                ports[group.Key + "/tcp"] = new JsonArray([.. group.Select(p => (JsonNode)host(p.Split(':')[0]))]);
            return ports;
        }
        return new JsonObject
        {
            ["Id"] = c.Id,
            ["Created"] = Time(c.Created),
            ["Path"] = c.Command[0],
            ["Args"] = List(c.Command.Skip(1)),
            ["State"] = new JsonObject
            {
                ["Status"] = c.Status, ["Running"] = c.Status == "running", ["ExitCode"] = c.Exit,
                ["StartedAt"] = Time(c.Started), ["FinishedAt"] = Time(c.Finished),
            },
            ["Image"] = "sha256:" + FindImage(c.Image)!.Id,
            ["Name"] = "/" + c.Name,
            ["HostConfig"] = new JsonObject
            {
                ["Binds"] = List(c.Volumes),
                ["PortBindings"] = Ports(port => new JsonObject { ["HostIp"] = "", ["HostPort"] = port }),
            },
            ["Mounts"] = new JsonArray([.. c.Volumes.Select(v => v.Split(':')).Select(v => (JsonNode)new JsonObject
            {
                ["Type"] = "bind", ["Source"] = v[0], ["Destination"] = v[1], ["RW"] = v.Length < 3 || v[2] != "ro",
            })]),
            ["Config"] = new JsonObject
            {
                ["Hostname"] = c.Short, ["Env"] = List(c.Env), ["Cmd"] = List(c.Command.Skip(FindImage(c.Image)!.Port is null ? 0 : 1)), ["Image"] = c.Image,
            },
            ["NetworkSettings"] = new JsonObject
            {
                ["Ports"] = c.Status == "running" ? Ports(port => new JsonObject { ["HostIp"] = "0.0.0.0", ["HostPort"] = port }) : new JsonObject(),
                ["IPAddress"] = c.Status == "running" ? "172.17.0." + (2 + Containers().Count(o => o.Status == "running" && o.Created < c.Created)) : "",
            },
        };
    }

    private static string Json(JsonNode node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, IndentSize = 4, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            node.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private Result DockerInspect(List<string> args)
    {
        string? format = null;
        var at = args.FindIndex(a => a is "-f" or "--format");
        if (at >= 0 && at + 1 < args.Count) { format = args[at + 1]; args.RemoveRange(at, 2); }
        if (args.Count == 0 || args.Any(a => a.StartsWith('-'))) return Fail("docker: the simulated server only has docker inspect [-f TEMPLATE] CONTAINER", 125);
        var found = new List<JsonObject>();
        var errors = new StringBuilder();
        foreach (var name in args)
            if (FindContainer(name) is { } c) found.Add(Inspected(c));
            else errors.Append($"error: no such object: {name}\n");
        if (format is null)
            return new Result(Json(new JsonArray([.. found.Cast<JsonNode>()])) + "\n", errors.Length > 0 ? 1 : 0, errors.ToString());
        var output = new StringBuilder();
        foreach (var item in found)
        {
            string? missing = null;
            var line = TemplateField().Replace(format, match =>
            {
                JsonNode? node = item;
                foreach (var key in match.Groups[1].Value.Split('.', StringSplitOptions.RemoveEmptyEntries))
                    if (node is JsonObject map && map.TryGetPropertyValue(key, out var next)) node = next;
                    else { missing ??= key; return ""; }
                return node is JsonValue value ? value.ToString() is "True" or "False" ? value.ToString().ToLowerInvariant() : value.ToString() : node is null ? "" : Json(node);
            });
            if (missing is not null) return Fail($"template parsing error: template: :1: executing \"\" at <.{missing}>: map has no entry for key \"{missing}\"");
            if (line.Contains("{{", StringComparison.Ordinal)) return Fail("docker: the simulated server only fills in fields such as {{.State.Status}}");
            output.Append(line).Append('\n');
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]+\z")]
    private static partial Regex ContainerName();

    [GeneratedRegex(@"\{\{\s*((?:\.\w+)+)\s*\}\}")]
    private static partial Regex TemplateField();
}
