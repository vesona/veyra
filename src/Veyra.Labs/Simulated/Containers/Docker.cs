using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// "docker" with images that are pulled or built, and containers made from them. A container is not a real process: it is a
/// record, a set of files, and a few programs whose behaviour was compared with real Docker 29.10.
/// </summary>
public sealed partial class SimCommands
{
    private const string DockerFolder = "/var/lib/docker/";
    private const string HelloWorld = "\nHello from Docker!\nThis message shows that your installation appears to be working correctly.\n\n";

    private static Result DockerError(string message, int code = 1) => new("", code, $"Error response from daemon: {message}\n");

    private static Result RunError(string message) => new("", 125, $"docker: {message}\n\nRun 'docker run --help' for more information\n");

    private static Result DockerUsage(string command, string wants) => Fail($"docker: 'docker {command}' requires {wants}\n\nUsage:  docker {command} [OPTIONS]\n\nSee 'docker {command} --help' for more information");

    // One docker command inside another, as compose uses them, does not end what the first is waiting for.
    private int _dockerDepth;

    private Result Docker(List<string> args, string stdin, string user)
    {
        if (args is ["--version" or "-v"]) return new Result("Docker version 29.10.2, build d47b472\n");
        if (args.Count == 0 || args[0] is "help" or "--help") return new Result(DockerHelp);
        var (command, rest) = (args[0], args.Skip(1).ToList());
        if (command == "container" && rest.Count > 0) (command, rest) = (rest[0] switch { "ls" or "list" => "ps", "prune" => "container-prune", var same => same }, rest[1..]);
        else if (command == "image" && rest.Count > 0) (command, rest) = (rest[0] switch { "ls" or "list" => "images", "rm" => "rmi", "prune" => "image-prune", "inspect" => "inspect", var same => same }, rest[1..]);
        else if (command is "buildx" or "builder" && rest is ["build", ..]) (command, rest) = ("build", rest[1..]);
        if (command is "push" or "login" or "logout" or "commit" or "swarm" or "buildx" or "attach" or "pause" or "unpause" or "update" or "diff" or "export" or "import" or "load" or "search" or "events" or "context" or "service" or "stack" or "stats" or "scout")
            return Fail($"docker: the simulated server does not have docker {command}");
        if (!DockerCommands.Contains(command)) return Fail($"docker: unknown command: docker {command}\n\nRun 'docker --help' for more information");
        if (user != "root" && !machine.GroupsOf(user).Contains("docker"))
            return Fail($"permission denied while trying to connect to the docker API at unix:///var/run/docker.sock");
        _dockerDepth++;
        try
        {
            if (_dockerDepth == 1) Settle();
            return command switch
            {
                "run" or "create" => DockerRun(command, rest, stdin, user),
                "build" => DockerBuild(rest, user),
                "compose" => Compose(rest, stdin, user),
                "ps" => DockerList(rest),
                "images" => DockerImageList(rest),
                "image-prune" => PruneImages(rest),
                "pull" => DockerPull(rest),
                "rmi" => DockerRemoveImage(rest),
                "tag" => DockerTag(rest),
                "save" => DockerSave(rest, user),
                "history" => DockerHistory(rest),
                "logs" => DockerLogs(rest),
                "inspect" => DockerInspect(rest),
                "exec" => DockerExec(rest, stdin),
                "port" => DockerPort(rest),
                "cp" => DockerCopy(rest, user),
                "top" => DockerTop(rest),
                "wait" => DockerWait(rest),
                "rename" => DockerRename(rest),
                "volume" => DockerVolume(rest),
                "network" => DockerNetwork(rest),
                "system" or "builder" or "container-prune" => DockerSystem(command, rest),
                "info" => new Result($"Client:\n Version:    29.10.2\nServer:\n Containers: {Containers().Count}\n  Running: {Containers().Count(c => c.Running)}\n Images: {ImageNames().Count}\n Server Version: 29.10.2\n Docker Root Dir: /var/lib/docker\n"),
                "version" => new Result("Client:\n Version:           29.10.2\nServer:\n Engine:\n  Version:          29.10.2\n"),
                _ => DockerChange(command, rest),
            };
        }
        finally
        {
            // By the time the next command is typed, a new database is ready.
            if (--_dockerDepth == 0) _warmingUp.Clear();
        }
    }

    private static readonly HashSet<string> DockerCommands = new(StringComparer.Ordinal)
    {
        "run", "create", "build", "compose", "ps", "images", "image-prune", "pull", "rmi", "tag", "save", "history", "logs", "inspect", "exec", "port", "cp", "top", "wait", "rename", "volume", "network",
        "system", "builder", "container-prune", "info", "version", "start", "stop", "restart", "kill", "rm",
    };

    private const string DockerHelp = "Usage:  docker [OPTIONS] COMMAND\n\nThe simulated server has:\n  run         Create and run a new container from an image\n  exec        Execute a command in a running container\n  ps          List containers\n"
        + "  build       Build an image from a Dockerfile\n  pull        Download an image\n  images      List images\n  logs        Fetch the logs of a container\n  inspect     Show the details of a container, image, network or volume\n"
        + "  start, stop, restart, kill, rm, rename, wait\n  tag, rmi, history, save, cp, port, top\n  compose     Define and run several containers together\n  network     Manage networks\n  volume      Manage volumes\n  system      Manage Docker\n";

    // ---- run ---------------------------------------------------------------------------------

    // Options that change nothing the simulated server could show, with and without a value.
    private static readonly HashSet<string> IdleFlags = new(StringComparer.Ordinal) { "--init", "--no-healthcheck", "--sig-proxy", "--oom-kill-disable" };
    private static readonly HashSet<string> IdleValues = new(StringComparer.Ordinal)
    {
        "-m", "--memory", "--memory-swap", "--cpus", "--cap-drop", "--cap-add", "--security-opt", "--platform", "--pull", "--log-opt", "--log-driver", "--shm-size", "--stop-timeout",
        "--stop-signal", "--pids-limit", "--ulimit", "--health-interval", "--health-timeout", "--health-start-period", "--health-start-interval", "--add-host", "--tmpfs", "--dns", "--expose", "--cidfile",
    };

    private Result DockerRun(string verb, List<string> args, string stdin, string user)
    {
        var c = new Container();
        bool detach = verb == "create", remove = false, terminal = false, input = false, all = false;
        List<string>? entrypoint = null;
        string? health = null;
        var retries = 3;
        var at = 0;
        for (; at < args.Count && args[at].StartsWith('-') && args[at].Length > 1; at++)
        {
            var option = args[at];
            string? value = null;
            if (option.StartsWith("--", StringComparison.Ordinal) && option.IndexOf('=') is var equals and > 0) (option, value) = (option[..equals], option[(equals + 1)..]);
            else if (!option.StartsWith("--", StringComparison.Ordinal) && option.Length > 2)
            {
                // "-it" and "-dp 80:80" are letters written together, "-p80:80" a letter and its value.
                if ("ditP".Contains(option[1])) args.Insert(at + 1, "-" + option[2..]);
                else value = option[2..].TrimStart('=');
                option = option[..2];
            }
            switch (option)
            {
                case "-d" or "--detach": detach = value != "false"; continue;
                case "--rm": remove = value != "false"; continue;
                case "-i" or "--interactive": input = true; continue;
                case "-t" or "--tty": terminal = true; continue;
                case "-P" or "--publish-all": all = true; continue;
                case "--read-only" or "--privileged": return new Result("", 125, $"docker: the simulated server does not have docker run {option}\n");
            }
            if (IdleFlags.Contains(option)) continue;
            if (!IdleValues.Contains(option) && !RunValues.Contains(option)) return new Result("", 125, $"unknown {(option.StartsWith("--", StringComparison.Ordinal) ? $"flag: {option}" : $"shorthand flag: '{option[1]}' in {option}")}\n\nUsage:  docker run [OPTIONS] IMAGE [COMMAND] [ARG...]\n\nRun 'docker run --help' for more information\n");
            if (value is null)
            {
                if (at + 1 >= args.Count) return new Result("", 125, $"flag needs an argument: {(option.StartsWith("--", StringComparison.Ordinal) ? option : $"'{option[1]}' in {option}")}\n\nUsage:  docker run [OPTIONS] IMAGE [COMMAND] [ARG...]\n\nRun 'docker run --help' for more information\n");
                value = args[++at];
            }
            switch (option)
            {
                case "--name": c.Name = value; break;
                case "-e" or "--env":
                    if (value.Contains('=')) c.Env.Add(value);
                    else if (Setting(value) is { } passed) c.Env.Add($"{value}={passed}");
                    break;
                case "--env-file":
                    var (settings, unread) = Read(Full(value), user);
                    if (settings is null) return new Result("", 125, $"docker: --env-file: open {value}: {unread!.ToLowerInvariant()}\n\nRun 'docker run --help' for more information\n");
                    c.Env.InsertRange(0, settings.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && l[0] != '#' && l.Contains('=')));
                    break;
                case "-l" or "--label": Label(c.Labels, value); break;
                case "-u" or "--user": c.User = value; break;
                case "-w" or "--workdir": c.WorkDir = value; break;
                case "-h" or "--hostname": c.Host = value; break;
                case "--entrypoint": entrypoint = value.Length == 0 ? [] : [value]; break;
                case "--network" or "--net": c.Networks = [value]; break;
                case "--network-alias": c.Aliases.Add(value); break;
                case "--health-cmd": health = value; break;
                case "--health-retries": retries = int.TryParse(value, out var many) ? many : 3; break;
                case "--restart":
                    if (!RestartPolicy().IsMatch(value)) return RunError($"invalid restart policy: unknown policy '{value}'; use one of 'no', 'always', 'on-failure', or 'unless-stopped'");
                    c.Restart = value;
                    break;
                case "--mount":
                    var (bind, refused) = BindMount(value);
                    if (refused is not null) return refused;
                    c.Mounts.Add(bind!);
                    break;
                case "-p" or "--publish":
                    if (ReadPort(value, out var wrong) is not { } port) return RunError(wrong);
                    c.Ports.Add(port);
                    break;
                case "-v" or "--volume":
                    if (ReadVolume(value, Cwd, out wrong) is not { } mount) return RunError(wrong);
                    c.Mounts.Add(mount);
                    break;
            }
        }
        if (at >= args.Count) return new Result("", 1, "docker: 'docker run' requires at least 1 argument\n\nUsage:  docker run [OPTIONS] IMAGE [COMMAND] [ARG...]\n\nSee 'docker run --help' for more information\n");
        var name = args[at];
        var said = "";
        if (FindImage(name) is not { } image)
        {
            said = $"Unable to find image '{Tagged(name)}' locally\n";
            if (ReadyImages.Find(name) is not { } ready) return new Result("", 125, $"{said}docker: Error response from daemon: {NoSuchImage(name)}\n\nRun 'docker run --help' for more information\n");
            said += Pull(ready, name);
            image = FindImage(name)!;
        }
        if (c.Networks.Find(n => !HasNetwork(n)) is { } network) return new Result("", 125, $"{said}docker: Error response from daemon: failed to set up container networking: network {network} not found\n\nRun 'docker run --help' for more information\n");
        if (health is not null) c.Health = new(["CMD-SHELL", health], retries);
        if (all) c.Ports.AddRange(image.Exposed.Select(e => new ContainerPort("0.0.0.0", 0, int.Parse(e, CultureInfo.InvariantCulture))));
        // Written the short way, the image is named the way it was asked for.
        c.Image = name;
        if (CreateContainer(c, image, entrypoint, args.Skip(at + 1).ToList()) is { } trouble) return said.Length > 0 ? new Result("", 125, $"{said}docker: Error response from daemon: {trouble}\n\nRun 'docker run --help' for more information\n") : RunError("Error response from daemon: " + trouble);
        if (verb == "create") return new Result(c.Id + "\n", 0, said) { Mixed = said + c.Id + "\n" };
        if (!detach && input && terminal && TypedHere && c.Command is [var shell] && IsShell(shell) && ImageHas(c, shell))
        {
            (c.Status, c.Started, c.Serves) = ("running", machine.Now, "sleep infinity");
            SaveContainer(c);
            return OpenShell(c, shell, c.User, () => { StopContainer(c); if (remove) RemoveContainer(c, volumes: true); }) with { Error = said };
        }
        if (StartContainer(c) is { } failed)
            return new Result(detach ? c.Id + "\n" : "", c.Exit is 126 or 127 ? c.Exit : 125, $"{said}docker: Error response from daemon: {failed}\n\nRun 'docker run --help' for more information\n");
        if (detach)
        {
            if (remove && !c.Running) RemoveContainer(c, volumes: true);
            // The download is told first and the id last, though the two go to different streams.
            return new Result(c.Id + "\n", 0, said) { Mixed = said + c.Id + "\n" };
        }
        if (c.Running || c.Status == "restarting")
        {
            RemoveContainer(c, volumes: true);
            return new Result("", 1, said + "The simulated server cannot keep a container in the foreground. Add -d to run it in the background.\n");
        }
        var output = ContainerLog(c);
        if (remove) RemoveContainer(c, volumes: true);
        return new Result(output, c.Exit, said);
    }

    private static readonly HashSet<string> RunValues = new(StringComparer.Ordinal)
    {
        "--name", "-e", "--env", "--env-file", "-u", "--user", "-w", "--workdir", "-h", "--hostname", "--entrypoint", "--network", "--net", "--network-alias", "--health-cmd", "--health-retries", "--restart",
        "--mount", "-p", "--publish", "-v", "--volume", "-l", "--label",
    };

    /// <summary>"8080:80", "127.0.0.1:8080:80" or "80", with "/tcp" behind it or not.</summary>
    internal static ContainerPort? ReadPort(string value, out string wrong)
    {
        wrong = $"invalid containerPort: {value}";
        if (value.EndsWith("/udp", StringComparison.Ordinal)) { wrong = "the simulated server publishes TCP ports only"; return null; }
        var parts = value.Split('/')[0].Split(':');
        if (parts.Length > 3) { wrong = $"invalid publish format: {value}"; return null; }
        if (!int.TryParse(parts[^1], out var inside) || inside is < 1 or > 65535) { wrong = $"invalid containerPort: {parts[^1]}"; return null; }
        var outside = 0;
        if (parts.Length > 1 && parts[^2].Length > 0 && (!int.TryParse(parts[^2], out outside) || outside is < 1 or > 65535)) { wrong = $"invalid hostPort: {parts[^2]}"; return null; }
        var address = parts.Length == 3 && parts[0].Length > 0 ? parts[0] : "0.0.0.0";
        if (!System.Net.IPAddress.TryParse(address, out _)) { wrong = $"invalid IP address: {address}"; return null; }
        return new(address, outside, inside);
    }

    /// <summary>"name:/folder", "/folder:/folder:ro", "./folder:/folder" or "/folder" for a volume without a name.</summary>
    private static ContainerMount? ReadVolume(string value, string from, out string wrong)
    {
        wrong = $"invalid volume specification: '{value}'";
        var parts = value.Split(':');
        if (parts.Length == 1) return value.StartsWith('/') ? new("volume", SimMachine.Sha256(value + Guid.NewGuid()), value, ReadOnly: false, Anonymous: true) : null;
        if (parts.Length > 3 || parts[0].Length == 0) return null;
        if (!parts[1].StartsWith('/')) { wrong = $"Error response from daemon: invalid volume specification: '{value}': invalid mount config for type \"{(parts[0].StartsWith('/') ? "bind" : "volume")}\": invalid mount path: '{parts[1]}' mount path must be absolute"; return null; }
        var ways = parts.Length == 3 ? parts[2].Split(',') : [];
        if (ways.FirstOrDefault(w => w is not ("ro" or "rw" or "z" or "Z" or "cached" or "delegated" or "nocopy")) is { } odd) { wrong = $"invalid spec: {value}: unknown option: {odd}"; return null; }
        var source = parts[0];
        if (source.StartsWith('.')) source = Path(from, source);
        return new(source.StartsWith('/') ? "bind" : "volume", source.Length > 1 ? source.TrimEnd('/') : source, parts[1], ways.Contains("ro"));

        static string Path(string folder, string name)
        {
            var at = folder.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            foreach (var piece in name.Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (piece == "..") { if (at.Count > 0) at.RemoveAt(at.Count - 1); }
                else if (piece != ".") at.Add(piece);
            return "/" + string.Join('/', at);
        }
    }

    // --mount type=bind,src=/path,dst=/path[,readonly]. Unlike -v, it does not make a folder that is missing.
    private (ContainerMount? Mount, Result? Refused) BindMount(string value)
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
            else return (null, new Result("", 125, $"invalid argument \"{value}\" for \"--mount\" flag: unknown option '{key}' in '{field}'\n\n"
                + "Usage:  docker run [OPTIONS] IMAGE [COMMAND] [ARG...]\n\nRun 'docker run --help' for more information\n"));
        }
        Result Invalid(string why) => RunError($"Error response from daemon: invalid mount config for type \"{type}\": {why}");
        if (target.Length == 0) return (null, Invalid("field Target must not be empty"));
        if (type is not ("bind" or "volume" or "tmpfs")) return (null, Invalid("mount type unknown"));
        if (type == "tmpfs") return (null, RunError("the simulated server has --mount type=bind and type=volume, not type=tmpfs"));
        if (type == "volume") return (source.Length > 0 ? new("volume", source, target, readOnly) : new("volume", SimMachine.Sha256(value + machine.Now.Ticks), target, readOnly, Anonymous: true), null);
        if (source.Length == 0) return (null, Invalid("field Source must not be empty"));
        if (!target.StartsWith('/')) return (null, Invalid($"invalid mount path: '{target}' mount path must be absolute"));
        if (!source.StartsWith('/')) return (null, Invalid($"invalid mount path: '{source}' mount path must be absolute"));
        if (!machine.Files.ContainsKey(Follow(source.Length > 1 ? source.TrimEnd('/') : source))) return (null, Invalid($"bind source path does not exist: {source}"));
        return (new("bind", source.Length > 1 ? source.TrimEnd('/') : source, target, readOnly), null);
    }

    // ---- a shell inside ----------------------------------------------------------------------

    private bool TypedHere => Interactive && Nesting == 0;

    private static bool IsShell(string command) => command is "sh" or "bash" or "ash" or "/bin/sh" or "/bin/bash" or "/bin/ash";

    private bool ImageHas(Container c, string program) => MissingProgram(Open(c), program, c.WorkDir, "root") is null;

    /// <summary>Lets the learner type at a shell inside a container until they leave it with "exit".</summary>
    private Result OpenShell(Container c, string shell, string user, Action over)
    {
        var folder = c.WorkDir;
        var settings = SettingsOf(c);
        Wait(Prompt(), Line);
        return new Result("");

        string Prompt()
        {
            var name = RunsAs(Open(c).Inside, user);
            var mark = name == "root" ? "#" : "$";
            return ImageOf(c).Alpine ? $"{folder} {mark} " : NameOf(shell) == "bash" ? $"{name}@{(c.Host.Length > 0 ? c.Host : c.Short)}:{folder}{mark} " : mark + " ";
        }

        Result Line(string typed)
        {
            if (FindContainer(c.Id) is not { Running: true } now) { EndWait(); return new Result("", 137); }
            var box = Open(now);
            var inside = box.Shell(folder, settings);
            if (typed.Trim() is "exit" or "logout") { EndWait(); over(); return new Result("exit\n"); }
            var ran = inside.Run(typed, RunsAs(box.Inside, user));
            box.Keep();
            // What was set and where it stands goes on to the next line.
            folder = inside.Cwd;
            settings = [.. inside._exported.Where(inside._variables.ContainsKey).Select(n => $"{n}={inside._variables[n]}")];
            Wait(Prompt(), Line);
            return ran;
        }
    }

    // psql with nothing to read from is a prompt of its own.
    private Result? OpenPsql(Container c, List<string> command, string user, List<string> settings)
    {
        if (command[0] != "psql" || command.Skip(1).Any(a => a is ['-', 'c' or 'f' or 'l' or 'V', ..] or ['-', '-', 'c' or 'f' or 'l' or 'v', ..])) return null;
        // The options are tried on a harmless question first, so that a wrong name is answered as ever.
        var box = Open(c);
        var tried = box.Shell(c.WorkDir, settings).Execute([.. command, "-c", "\\conninfo"], "", RunsAs(box.Inside, user));
        if (tried.Code != 0) return tried;
        var parts = tried.Output.Split('"');
        var (database, role) = (parts[1], parts[3]);
        var typed = "";
        Wait($"{database}=# ", Line);
        return new Result($"psql ({PgVersion(ImageOf(c))})\nType \"help\" for help.\n\n");

        Result Line(string line)
        {
            if (FindContainer(c.Id) is not { Running: true } now || !machine.Files.TryGetValue(ClusterPath(now), out var file)) { EndWait(); return new Result("", 2, "server closed the connection unexpectedly\n"); }
            if (typed.Length == 0 && line.Trim() is "exit" or "quit") { EndWait(); return new Result(""); }
            typed += (typed.Length > 0 ? "\n" : "") + line;
            if (line.Trim().Length == 0 && typed.Trim().Length == 0) { typed = ""; return new Result(""); }
            if (!typed.TrimStart().StartsWith('\\') && !typed.TrimEnd().EndsWith(';')) { Wait($"{database}-# ", Line); return new Result(""); }
            var cluster = PgCluster.Read(file.Content);
            var session = new PgSession(cluster, database, role);
            var (said, over) = session.Typed(typed);
            (typed, database) = ("", session.Database);
            (file.Content, file.Modified) = (cluster.Write(), machine.Now);
            if (over) EndWait(); else Wait($"{database}=# ", Line);
            return new Result(said);
        }
    }

    private Result DockerExec(List<string> args, string stdin)
    {
        var (user, folder) = ("", "");
        bool detach = false, input = false, terminal = false;
        var env = new List<string>();
        while (args.Count > 0 && args[0].StartsWith('-') && args[0].Length > 1)
        {
            var option = args[0];
            args = args[1..];
            if (option is "--interactive" or "--tty" or "--detach") option = "-" + option[2];
            if (!option.StartsWith("--", StringComparison.Ordinal) && option.Skip(1).All("dit".Contains))
            {
                (detach, input, terminal) = (detach || option.Contains('d'), input || option.Contains('i'), terminal || option.Contains('t'));
                continue;
            }
            string value;
            if (option.IndexOf('=') is var equals and > 0) (option, value) = (option[..equals], option[(equals + 1)..]);
            else if (args.Count == 0) return Fail($"flag needs an argument: {option}");
            else (value, args) = (args[0], args[1..]);
            if (option is "-u" or "--user") user = value;
            else if (option is "-w" or "--workdir") folder = value;
            else if (option is "-e" or "--env") env.Add(value);
            else return Fail($"unknown flag: {option}\n\nUsage:  docker exec [OPTIONS] CONTAINER COMMAND [ARG...]\n\nRun 'docker exec --help' for more information", 125);
        }
        if (args.Count < 2) return DockerUsage("exec", "at least 2 arguments");
        if (FindContainer(args[0]) is not { } c) return DockerError($"No such container: {args[0]}");
        return ExecIn(c, args[1..], stdin, input, terminal, user, folder, env);
    }

    private Result ExecIn(Container c, List<string> command, string stdin, bool input, bool terminal, string user, string folder, List<string> env)
    {
        if (c.Status == "restarting") return DockerError($"Container {c.Id} is restarting, wait until the container is running");
        if (!c.Running) return DockerError($"container {c.Id} is not running");
        if (folder.Length == 0) folder = c.WorkDir;
        if (user.Length == 0) user = c.User;
        var box = Open(c);
        var who = RunsAs(box.Inside, user);
        if (!box.Inside.HasUser(who)) return new Result("", 126, $"unable to find user {who}: no matching entries in passwd file\n");
        if (MissingProgram(box, command[0], folder, who, PathOf(c)) is { } missing)
            return new Result("", missing.Contains("permission", StringComparison.Ordinal) ? 126 : 127, $"OCI runtime exec failed: exec failed: unable to start container process: {missing}\n");
        List<string> settings = [.. SettingsOf(c), .. env.Where(e => e.Contains('='))];
        if (input && terminal && TypedHere && stdin.Length == 0)
        {
            if (command.Count == 1 && IsShell(command[0])) return OpenShell(c, command[0], user, () => { });
            if (OpenPsql(c, command, user, settings) is { } prompt) return prompt;
        }
        var ran = box.Shell(folder, settings).Execute(command, input ? stdin : "", who);
        box.Keep();
        return ran;
    }

    // ---- changing ----------------------------------------------------------------------------

    private Result DockerChange(string command, List<string> args)
    {
        var force = command == "rm" && (args.Remove("-f") | args.Remove("--force"));
        var volumes = command == "rm" && (args.Remove("-v") | args.Remove("--volumes"));
        if (command == "rm" && (args.Remove("-fv") | args.Remove("-vf"))) force = volumes = true;
        // How long to wait, or which signal to send, makes no difference here.
        for (var at = args.FindIndex(a => a is "-t" or "--time" or "--timeout" or "-s" or "--signal"); command != "rm" && at >= 0; at = -1) args.RemoveRange(at, Math.Min(2, args.Count - at));
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option) return Fail($"docker: the simulated server does not have docker {command} {option}", 125);
        if (args.Count == 0) return Fail($"docker: 'docker {command}' requires at least 1 argument\n\nUsage:  docker {command} [OPTIONS] CONTAINER [CONTAINER...]\n\nSee 'docker {command} --help' for more information");
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var name in args)
        {
            if (FindContainer(name) is not { } c)
            {
                // "rm -f" is content when there is nothing to remove.
                if (!force) errors.Append($"Error response from daemon: No such container: {name}\n");
                continue;
            }
            if (command == "rm")
            {
                if (c.Status is "running" or "restarting" && !force)
                {
                    errors.Append($"Error response from daemon: cannot remove container \"{name}\": container is {c.Status}: stop the container before removing or force remove\n");
                    continue;
                }
                RemoveContainer(c, volumes || force);
            }
            else if (command == "kill" && !c.Running)
            {
                errors.Append($"Error response from daemon: cannot kill container: {name}: container {c.Id} is not running\n");
                continue;
            }
            else
            {
                if (command is "stop" or "restart" or "kill") StopContainer(c, byHand: true, kill: command == "kill");
                if (command is "start" or "restart" && !c.Running && StartContainer(c) is { } failed)
                {
                    errors.Append($"Error response from daemon: {failed}\nError: failed to start containers: {name}\n");
                    continue;
                }
            }
            output.Append(name).Append('\n');
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result DockerWait(List<string> args)
    {
        if (args is not [var name]) return DockerUsage("wait", "at least 1 argument");
        if (FindContainer(name) is not { } c) return DockerError($"No such container: {name}");
        return c.Running ? Fail("The simulated server cannot wait here: the container goes on running.") : new Result(c.Exit + "\n");
    }

    private Result DockerRename(List<string> args)
    {
        if (args is not [var name, var other]) return DockerUsage("rename", "2 arguments");
        if (FindContainer(name) is not { } c) return DockerError($"No such container: {name}");
        if (Containers().Exists(o => o.Name == other)) return DockerError($"Error when allocating new name: Conflict. The container name \"/{other}\" is already in use by container \"{FindContainer(other)!.Id}\". You have to remove (or rename) that container to be able to reuse that name.");
        c.Name = other;
        SaveContainer(c);
        return new Result("");
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]+\z")]
    private static partial Regex ContainerName();

    [GeneratedRegex(@"\A(no|always|unless-stopped|on-failure(:\d+)?)\z")]
    private static partial Regex RestartPolicy();
}
