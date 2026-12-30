using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>docker compose: brings the services of a Compose file up in the right order, and takes them down again.</summary>
public sealed partial class SimCommands
{
    private static readonly string[] ComposeFiles = ["compose.yaml", "compose.yml", "docker-compose.yml", "docker-compose.yaml"];

    private const string ComposeHelp = "Usage:  docker compose [OPTIONS] COMMAND\n\nDefine and run multi-container applications with Docker\n\nThe simulated server has:\n  up          Create and start containers\n  down        Stop and remove containers, networks\n"
        + "  ps          List containers\n  logs        View output from containers\n  exec        Execute a command in a running container\n  run         Run a one-off command on a service\n  build       Build or rebuild services\n  config      Parse, resolve and render compose file in canonical format\n"
        + "  start, stop, restart, kill, rm, create\n  pull, images, ls, port, version\n\nOptions:\n  -f, --file           Compose configuration files\n  -p, --project-name   Project name\n      --env-file       Specify an alternate environment file\n";

    private sealed class ComposeStop(string message, int code = 1) : Exception(message) { public int Code { get; } = code; }

    /// <summary>What happens to each image, network and container: every step for a script, the last one for a terminal.</summary>
    private sealed class ComposeLog(bool terminal, string title)
    {
        private readonly List<(string What, string State)> _all = [];
        public void Say(string what, string state)
        {
            if (terminal) _all.RemoveAll(a => a.What == what);
            _all.Add((what, state));
        }

        public override string ToString()
        {
            if (!terminal) return string.Concat(_all.Select(a => $" {a.What} {a.State} \n"));
            if (_all.Count == 0) return "";
            var wide = _all.Max(a => a.What.Length);
            var bad = _all.Count(a => a.State.StartsWith("Error", StringComparison.Ordinal) || a.State.StartsWith("not started", StringComparison.Ordinal));
            return $"[+] {title} {_all.Count - bad}/{_all.Count}\n" + string.Concat(_all.Select(a => $" {(a.State.StartsWith("Error", StringComparison.Ordinal) || a.State.StartsWith("not started", StringComparison.Ordinal) ? "✘" : "✔")} {a.What.PadRight(wide)}  {a.State}\n"));
        }
    }

    private Result Compose(List<string> args, string stdin, string user)
    {
        string? file = null, name = null, settings = null, folder = null;
        var profiles = new List<string>();
        while (args.Count > 0 && args[0].StartsWith('-'))
        {
            var (option, value) = args[0].StartsWith("--", StringComparison.Ordinal) && args[0].Split('=', 2) is [var left, var right] ? (left, right) : (args[0], null);
            args = args[1..];
            if (option is "--help" or "-h") return new Result(ComposeHelp);
            if (option is "--version" or "-v") return new Result("Docker Compose version v5.8.1\n");
            if (option is not ("-f" or "--file" or "-p" or "--project-name" or "--env-file" or "--project-directory" or "--profile" or "--progress" or "--ansi")) return Fail($"unknown {(option.StartsWith("--", StringComparison.Ordinal) ? $"flag: {option}" : $"shorthand flag: '{option[1]}' in {option}")}\n\nUsage:  docker compose [OPTIONS] COMMAND", 16);
            if (value is null) { if (args.Count == 0) return Fail($"flag needs an argument: {option}", 16); (value, args) = (args[0], args[1..]); }
            if (option is "-f" or "--file") { if (file is not null) return Fail("The simulated server reads one Compose file at a time."); file = value; }
            else if (option is "-p" or "--project-name") name = value;
            else if (option == "--env-file") settings = value;
            else if (option == "--project-directory") folder = value;
            else if (option == "--profile") profiles.Add(value);
        }
        if (args.Count == 0) return new Result(ComposeHelp);
        var (command, rest) = (args[0], args[1..]);
        if (command == "version") return new Result("Docker Compose version v5.8.1\n");
        if (command == "ls") return ComposeProjects(rest);
        if (command is not ("up" or "down" or "ps" or "logs" or "exec" or "run" or "build" or "config" or "start" or "stop" or "restart" or "kill" or "rm" or "create" or "pull" or "images" or "port" or "top"))
            return Fail(command is "watch" or "attach" or "cp" or "events" or "pause" or "unpause" or "push" or "scale" or "stats" or "wait" or "publish" or "convert" or "volumes" or "export" or "commit" ? $"The simulated server does not have docker compose {command}." : $"unknown docker command: \"compose {command}\"");
        var warnings = "";
        try
        {
            var project = OpenProject(file, name, settings, folder, user);
            warnings = string.Concat(project.Warnings.Select(w => w == "\u0001" ? $"level=warning msg=\"{project.File}: the attribute `version` is obsolete, it will be ignored, please remove it to avoid potential confusion\"\n"
                : $"level=warning msg=\"The \\\"{w}\\\" variable is not set. Defaulting to a blank string.\"\n"));
            var ran = ComposeCommand(project, command, rest, profiles, stdin, user);
            return ran with { Error = warnings + ran.Error, Mixed = ran.Mixed is null ? null : warnings + ran.Mixed };
        }
        catch (ComposeProject.Wrong wrong) { return new Result("", 1, warnings + wrong.Message + "\n"); }
        catch (ComposeStop stop) { return new Result("", stop.Code, warnings + stop.Message + "\n"); }
    }

    private ComposeProject OpenProject(string? file, string? name, string? settings, string? folder, string user)
    {
        string path;
        if (file is not null) path = Full(file);
        else
        {
            // Compose looks in the folders above, too.
            var at = Cwd;
            while (at != "/" && !ComposeFiles.Any(f => machine.Files.ContainsKey(at.TrimEnd('/') + "/" + f))) at = Parent(at);
            path = ComposeFiles.Select(f => at.TrimEnd('/') + "/" + f).FirstOrDefault(machine.Files.ContainsKey) ?? throw new ComposeStop("no configuration file provided: not found");
        }
        var (text, unread) = Read(path, user);
        if (text is null) throw new ComposeStop(unread == "No such file or directory" ? $"compose file \"{path}\" is invalid: open {path}: no such file or directory" : $"open {path}: {unread!.ToLowerInvariant()}");
        var place = folder is null ? Parent(path) : Full(folder);
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        var from = settings is null ? place.TrimEnd('/') + "/.env" : Full(settings);
        var (held, missing) = Read(from, user);
        if (held is null && settings is not null) throw new ComposeStop($"couldn't find env file: {from}");
        if (held is null && missing == "Permission denied") throw new ComposeStop($"open {from}: permission denied");
        foreach (var (key, value) in ComposeProject.Settings(held ?? "")) given[key] = value;
        // A variable of the shell wins over the file. sudo does not pass them on.
        string? Value(string key) => (user == User ? Setting(key) : null) ?? given.GetValueOrDefault(key) ?? (key == "HOME" ? HomeOf(user) : null);
        return ComposeProject.Read(text, path, place, name ?? Value("COMPOSE_PROJECT_NAME"), Value, p => Read(p, user));
    }

    private List<Container> ContainersOf(ComposeProject project, string? service = null) => [.. Containers().Where(c => c.Project == project.Name && !c.OneOff && (service is null || c.Service == service)).OrderBy(c => c.Name, StringComparer.Ordinal)];

    private Result ComposeCommand(ComposeProject project, string command, List<string> args, List<string> profiles, string stdin, string user)
    {
        if (command is "exec" or "run") return command == "exec" ? ComposeExec(project, args, stdin) : ComposeRun(project, args, stdin, user);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>();
        string? tail = null, format = null;
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i];
            if (command == "logs" && word.StartsWith("--tail", StringComparison.Ordinal) || command == "logs" && word == "-n") tail = word.Contains('=') ? word[(word.IndexOf('=') + 1)..] : i + 1 < args.Count ? args[++i] : null;
            else if (word.StartsWith("--format", StringComparison.Ordinal)) format = word.Contains('=') ? word[(word.IndexOf('=') + 1)..] : i + 1 < args.Count ? args[++i] : null;
            else if (word is "-t" or "--timeout" or "--wait-timeout" or "--pull" or "-s" or "--signal" && !(command == "logs")) i++;
            else if (word == "--scale" || word.StartsWith("--scale=", StringComparison.Ordinal)) return Fail("The simulated server runs one container of each service.");
            else if (word.StartsWith("--", StringComparison.Ordinal)) flags.Add(word);
            // Letters written together, as in -dV or -fv.
            else if (word.StartsWith('-') && word.Length > 1) foreach (var letter in word[1..]) flags.Add("-" + letter);
            else names.Add(word);
        }
        var allowed = command switch
        {
            "up" => "-d --detach --build --wait --force-recreate --remove-orphans --no-deps --no-recreate --no-build --quiet-pull -V --renew-anon-volumes -y --yes --no-start", "down" => "-v --volumes --remove-orphans --rmi", "ps" => "-a --all -q --quiet --services",
            "logs" => "--no-color --no-log-prefix -t -f --follow", "build" => "--no-cache -q --quiet --pull", "config" => "-q --quiet --services --volumes --images", "rm" => "-f --force -s --stop -v --volumes", "create" => "--build --force-recreate", "images" => "-q --quiet", _ => "",
        };
        if (flags.FirstOrDefault(f => !allowed.Split(' ').Contains(f)) is { } unknown) return Fail($"unknown {(unknown.StartsWith("--", StringComparison.Ordinal) ? $"flag: {unknown}" : $"shorthand flag: '{unknown[1]}' in {unknown}")}\n\nUsage:  docker compose {command} [OPTIONS] [SERVICE...]", 16);
        if (names.Find(n => !project.Services.Exists(s => s.Name == n)) is { } nobody) return Fail($"no such service: {nobody}");
        // A service with a profile only takes part when it is asked for.
        var active = project.Services.Where(s => s.Profiles.Count == 0 || s.Profiles.Exists(profiles.Contains) || names.Contains(s.Name)).ToList();
        var chosen = names.Count == 0 ? active : active.Where(s => names.Contains(s.Name)).ToList();
        var log = new ComposeLog(Interactive, command);
        switch (command)
        {
            case "config":
                if (flags.Contains("-q") || flags.Contains("--quiet")) return new Result("");
                if (flags.Contains("--services")) return new Result(string.Concat(active.Select(s => s.Name + "\n")));
                if (flags.Contains("--volumes")) return new Result(string.Concat(project.Volumes.Keys.Select(v => v + "\n")));
                if (flags.Contains("--images")) return new Result(string.Concat(active.Select(s => s.Image + "\n")));
                return new Result(project.Written());
            case "ps":
                var shown = ContainersOf(project).Where(c => (c.Running || c.Status == "restarting" || flags.Contains("-a") || flags.Contains("--all")) && (names.Count == 0 || names.Contains(c.Service))).ToList();
                if (flags.Contains("-q") || flags.Contains("--quiet")) return new Result(string.Concat(shown.Select(c => c.Id + "\n")));
                if (flags.Contains("--services")) return new Result(string.Concat(shown.Select(c => c.Service + "\n")));
                if (format is not null && format != "table") return format == "json" ? Fail("The simulated server has --format with fields, as in '{{.Name}} {{.Status}}'.") : Formatted(format, shown);
                List<string[]> rows = [["NAME", "IMAGE", "COMMAND", "SERVICE", "CREATED", "STATUS", "PORTS"], .. shown.Select(c => new[] { c.Name, c.Image, CommandOf(c), c.Service, Ago(c.Created) + " ago", StatusOf(c), PortList(c) })];
                return new Result(Table(rows));
            case "logs":
                if (flags.Contains("-f") || flags.Contains("--follow")) return Fail("The simulated server shows the logs as they are now. Leave out -f, and run docker compose logs again to see what is new.");
                var said = new StringBuilder();
                var logs = ContainersOf(project).Where(c => names.Count == 0 || names.Contains(c.Service)).ToList();
                foreach (var c in logs)
                {
                    var called = c.Name.StartsWith(project.Name + "-", StringComparison.Ordinal) ? c.Name[(project.Name.Length + 1)..] : c.Name;
                    var start = flags.Contains("--no-log-prefix") ? "" : called.PadRight(logs.Max(l => l.Name.StartsWith(project.Name + "-", StringComparison.Ordinal) ? l.Name.Length - project.Name.Length - 1 : l.Name.Length)) + "  | ";
                    foreach (var line in Lines(ContainerLog(c)).TakeLast(int.TryParse(tail, out var many) ? many : int.MaxValue)) said.Append(start).Append(line).Append('\n');
                }
                return new Result(said.ToString());
            case "images":
                return new Result(Table([["CONTAINER", "REPOSITORY", "TAG", "PLATFORM", "IMAGE ID", "SIZE", "CREATED"], .. ContainersOf(project).Select(c => (c, i: ImageOf(c))).Select(p => new[] { p.c.Name, PlainName(p.c.Image)[..PlainName(p.c.Image).LastIndexOf(':')], PlainName(p.c.Image)[(PlainName(p.c.Image).LastIndexOf(':') + 1)..], "linux/amd64", p.i.Id[..12], p.i.Size, Made(p.i) })]));
            case "port":
                return names is [var one] && ContainersOf(project, one).FirstOrDefault() is { } holder ? DockerPort([holder.Name]) : DockerUsage("compose port", "2 arguments");
            case "top": return new Result(string.Concat(ContainersOf(project).Where(c => c.Running).Select(c => $"{c.Name}\n{DockerTop([c.Name]).Output}\n")));
            case "pull":
                foreach (var service in chosen.Where(s => s.BuildContext is null)) FetchImage(service, log, always: true);
                return new Result("", 0, log.ToString());
            case "build":
                var built = new StringBuilder();
                foreach (var service in chosen.Where(s => s.BuildContext is not null)) built.Append(BuildService(service, user, log, flags.Contains("--no-cache")));
                return new Result("", 0, flags.Contains("-q") || flags.Contains("--quiet") ? "" : built.ToString() + log);
            case "up" or "create": return ComposeUp(project, chosen, active, flags, names.Count > 0, command == "create", user, log);
            case "down": return ComposeDown(project, args, flags, log);
        }
        foreach (var c in (command == "start" ? project.Services : project.Services.AsEnumerable().Reverse()).Where(s => names.Count == 0 || names.Contains(s.Name)).SelectMany(s => ContainersOf(project, s.Name)).ToList())
        {
            var what = "Container " + c.Name;
            if (command == "rm")
            {
                if (c.Running && !flags.Contains("-s") && !flags.Contains("--stop")) continue;
                if (!flags.Contains("-f") && !flags.Contains("--force")) return Fail("The simulated server does not ask first. Add -f to remove the stopped containers.");
                log.Say(what, "Removing");
                RemoveContainer(c, flags.Contains("-v") || flags.Contains("--volumes"));
                log.Say(what, "Removed");
                continue;
            }
            if (command == "kill") { if (c.Running) { log.Say(what, "Killing"); StopContainer(c, kill: true); log.Say(what, "Killed"); } continue; }
            if (command == "restart") log.Say(what, "Restarting");
            if (command is "stop" or "restart")
            {
                if (command == "stop") log.Say(what, "Stopping");
                StopContainer(c);
                if (command == "stop") log.Say(what, "Stopped");
            }
            if (command is "start") { if (c.Running) continue; log.Say(what, "Starting"); if (StartContainer(c) is { } failed) return new Result("", 1, $"{log}Error response from daemon: {failed}\n"); log.Say(what, "Started"); }
        }
        // A restart brings what others depend on up first.
        if (command == "restart")
            foreach (var c in project.Services.Where(s => names.Count == 0 || names.Contains(s.Name)).SelectMany(s => ContainersOf(project, s.Name)).ToList())
            {
                if (StartContainer(c) is { } failed) return new Result("", 1, $"{log}Error response from daemon: {failed}\n");
                log.Say("Container " + c.Name, "Started");
            }
        return new Result("", 0, log.ToString());
    }

    private Result ComposeProjects(List<string> args)
    {
        var all = args.Contains("-a") || args.Contains("--all");
        List<string[]> rows = [["NAME", "STATUS", "CONFIG FILES"]];
        foreach (var project in Containers().Where(c => c.Project.Length > 0 && (all || c.Running)).GroupBy(c => c.Project).OrderBy(g => g.Key, StringComparer.Ordinal))
            rows.Add([project.Key, string.Join(", ", project.GroupBy(c => c.Status).Select(s => $"{s.Key}({s.Count()})")), project.First().ProjectFile]);
        return new Result(Table(rows));
    }

    // ---- images ------------------------------------------------------------------------------

    private void FetchImage(ComposeService service, ComposeLog log, bool always = false)
    {
        if (!always && FindImage(service.Image) is not null) return;
        log.Say("Image " + service.Image, "Pulling");
        if (ReadyImages.Find(service.Image) is not { } ready)
        {
            log.Say("Image " + service.Image, "Error " + NoSuchImage(service.Image).Split('\n')[0]);
            throw new ComposeStop($"{log}Error response from daemon: {NoSuchImage(service.Image)}");
        }
        Pull(ready, service.Image);
        log.Say("Image " + service.Image, "Pulled");
    }

    private string BuildService(ComposeService service, string user, ComposeLog log, bool fresh)
    {
        if (!machine.Files.TryGetValue(Follow(service.BuildContext!), out var folder) || !folder.IsDirectory) throw new ComposeStop($"unable to prepare context: path \"{service.BuildContext}\" not found");
        log.Say("Image " + service.Image, "Building");
        var (image, said, failed) = Build(new(Follow(service.BuildContext!), service.BuildFile!, [PlainName(service.Image)], service.BuildArguments, service.BuildTarget, fresh), user, Interactive);
        if (image is null) throw new ComposeStop((said + failed).Replace("ERROR: failed to build: failed to solve: ", $"target {service.Name}: failed to solve: ").TrimEnd('\n'));
        log.Say("Image " + service.Image, "Built");
        return said;
    }

    // ---- up and down -------------------------------------------------------------------------

    private Result ComposeUp(ComposeProject project, List<ComposeService> chosen, List<ComposeService> active, HashSet<string> flags, bool named, bool createOnly, string user, ComposeLog log)
    {
        if (!createOnly && !flags.Contains("-d") && !flags.Contains("--detach") && !flags.Contains("--wait") && !flags.Contains("--no-start"))
            return Fail("The simulated server cannot keep docker compose up in the foreground. Add -d to run it in the background, and read the logs with docker compose logs.");
        // What the wanted services depend on comes up with them.
        var wanted = new List<ComposeService>();
        void Want(ComposeService service)
        {
            if (wanted.Contains(service)) return;
            if (!flags.Contains("--no-deps")) foreach (var other in service.DependsOn.Keys) Want(project.Services.First(s => s.Name == other));
            wanted.Add(service);
        }
        foreach (var service in named ? chosen : active) Want(service);
        var built = new StringBuilder();
        foreach (var service in wanted)
            if (service.BuildContext is null) FetchImage(service, log);
            else if (flags.Contains("--build") || FindImage(service.Image) is null) built.Append(BuildService(service, user, log, fresh: false));
        foreach (var network in wanted.SelectMany(s => s.Networks.Select(n => n.Network)).Where(n => n[0] != '\u0001').Distinct())
        {
            var (real, external) = project.Networks[network];
            if (HasNetwork(real)) continue;
            if (external) throw new ComposeStop($"{built}{log}network {real} declared as external, but could not be found");
            log.Say("Network " + real, "Creating");
            MakeNetwork(real, project.Name);
            log.Say("Network " + real, "Created");
        }
        foreach (var (real, external) in project.Volumes.Values.Where(v => wanted.Exists(s => s.Mounts.Exists(m => m.Source == v.Real))))
        {
            if (HasVolume(real)) continue;
            if (external) throw new ComposeStop($"{built}{log}external volume \"{real}\" not found");
            log.Say("Volume " + real, "Creating");
            MakeVolume(real, project.Name);
            log.Say("Volume " + real, "Created");
        }
        var ready = new List<(ComposeService Service, Container Container, bool Start)>();
        foreach (var service in wanted)
        {
            var name = service.ContainerName.Length > 0 ? service.ContainerName : $"{project.Name}-{service.Name}-1";
            var what = "Container " + name;
            var image = FindImage(service.Image)!;
            var settings = SettingsText(project, service);
            var old = ContainersOf(project, service.Name).FirstOrDefault();
            if (old is not null && old.Settings == settings && old.ImageId == image.Id && old.Name == name && !flags.Contains("--force-recreate"))
            {
                if (old.Running) log.Say(what, "Running");
                ready.Add((service, old, !old.Running));
                continue;
            }
            if (old is not null)
            {
                log.Say(what, "Recreate");
                RemoveContainer(old, volumes: false);
            }
            else log.Say(what, "Creating");
            var made = ContainerFor(project, service, name, settings);
            // Volumes without a name move over to the container that takes the old one's place.
            foreach (var kept in old?.Mounts.Where(m => m.Anonymous) ?? [])
                if (image.Volumes.Contains(kept.Target) && !made.Mounts.Exists(m => TargetOf(m) == TargetOf(kept)) || made.Mounts.RemoveAll(m => m.Anonymous && m.Target == kept.Target) > 0) made.Mounts.Add(kept);
            var refused = MissingSource(made) ?? CreateContainer(made, image, service.Entrypoint, service.Command ?? []);
            if (refused is null && !RestartPolicy().IsMatch(service.Restart)) refused = $"invalid restart policy: unknown policy '{service.Restart}'; use one of 'no', 'always', 'on-failure', or 'unless-stopped'";
            if (refused is not null)
            {
                if (made.Id.Length > 0) RemoveContainer(made, volumes: true);
                log.Say(what, "Error response from daemon: " + refused);
                throw new ComposeStop($"{built}{log}Error response from daemon: {refused}");
            }
            PutSecrets(project, service, made);
            log.Say(what, old is null ? "Created" : "Recreated");
            ready.Add((service, made, true));
        }
        if (createOnly || flags.Contains("--no-start")) return new Result("", 0, built.ToString() + log);
        foreach (var (service, c, start) in ready)
        {
            if (!start) continue;
            foreach (var (other, condition) in service.DependsOn.Where(d => ready.Exists(r => r.Service.Name == d.Key)))
                WaitFor(ready.First(r => r.Service.Name == other).Container, other, condition, c);
            log.Say("Container " + c.Name, "Starting");
            if (StartContainer(c) is { } failed)
            {
                log.Say("Container " + c.Name, "Error response from daemon: " + failed);
                throw new ComposeStop($"{built}{log}Error response from daemon: {failed}");
            }
            log.Say("Container " + c.Name, "Started");
        }
        if (flags.Contains("--wait"))
            foreach (var (_, made, _) in ready)
            {
                var c = FindContainer(made.Id)!;
                log.Say("Container " + c.Name, "Waiting");
                _warmingUp.Remove(c.Id);
                if (!c.Running) throw new ComposeStop($"{built}{log}container {c.Name} exited ({c.Exit})");
                if (HealthOf(c) == "unhealthy") throw new ComposeStop($"{built}{log}container {c.Name} is unhealthy");
                log.Say("Container " + c.Name, "Healthy");
            }
        return new Result("", 0, built.ToString() + log);

        void WaitFor(Container made, string service, string condition, Container next)
        {
            if (condition == "service_started") return;
            var c = FindContainer(made.Id)!;
            log.Say("Container " + c.Name, "Waiting");
            string? wrong = null;
            if (condition == "service_healthy")
            {
                // Waiting gives a new database the time it needs.
                _warmingUp.Remove(c.Id);
                if (!c.Running) wrong = $"container {c.Name} exited ({c.Exit})";
                else if (HealthOf(c) is "") wrong = $"container {c.Name} has no healthcheck configured";
                else if (HealthOf(c) == "unhealthy") wrong = $"container {c.Name} is unhealthy";
            }
            else if (c.Running) wrong = $"the simulated server cannot wait for {c.Name} to end, because it goes on running";
            else if (c.Exit != 0) wrong = $"service \"{service}\" didn't complete successfully: exit {c.Exit}";
            if (wrong is null) { log.Say("Container " + c.Name, condition == "service_healthy" ? "Healthy" : "Exited"); return; }
            log.Say("Container " + c.Name, $"Error dependency {service} failed to start");
            log.Say("Container " + next.Name, $"not started: condition \"{condition}\" of service \"{service}\" not met");
            throw new ComposeStop($"{built}{log}dependency failed to start: {wrong}");
        }
    }

    private Container ContainerFor(ComposeProject project, ComposeService service, string name, string settings) => new()
    {
        Name = name, Image = service.Image, User = service.User, WorkDir = service.WorkDir, Restart = service.Restart, Host = service.Host, Project = project.Name, ProjectFile = project.File, Service = service.Name, Settings = settings,
        Env = [.. service.Env], Ports = [.. service.Ports], Health = service.Health is { Test.Length: > 0 } ? service.Health : null, Aliases = [service.Name, .. service.Networks.SelectMany(n => n.Aliases)],
        Networks = [.. service.Networks.Select(n => project.RealNetwork(n.Network))],
        Mounts = [.. service.Mounts.Select(m => m.Anonymous ? m with { Source = SimMachine.Sha256($"{machine.Now.Ticks}{name}{m.Target}") } : m), .. service.Secrets.Where(s => project.Secrets[s.Name].File is not null).Select(s => new ContainerMount("bind", project.Secrets[s.Name].File!, s.Target, ReadOnly: true))],
    };

    // Everything that makes a new container necessary when it changes.
    private static string SettingsText(ComposeProject project, ComposeService s) => SimMachine.Sha256(string.Join('\u001f',
        [s.Image, s.User, s.WorkDir, s.Restart, s.Host, s.ContainerName, .. s.Command ?? ["-"], .. s.Entrypoint ?? ["-"], .. s.Env, .. s.Ports.Select(p => p.ToString()), .. s.Mounts.Select(m => m.Write()), .. s.Health?.Test ?? [],
            .. s.Networks.Select(n => project.RealNetwork(n.Network) + string.Join(',', n.Aliases)), .. s.Secrets.Select(c => $"{c.Name}{c.Target}{project.Secrets[c.Name].File}{project.Secrets[c.Name].Text}")]));

    // A secret's file must be there. Other folders to share are made when they are missing.
    private string? MissingSource(Container c) => c.Mounts.Where(m => m.Kind == "bind" && m.ReadOnly && !machine.Files.ContainsKey(Follow(m.Source))).Select(m => $"invalid mount config for type \"bind\": bind source path does not exist: {m.Source}").FirstOrDefault();

    // A secret that is text, not a file, is written into the container.
    private void PutSecrets(ComposeProject project, ComposeService service, Container c)
    {
        foreach (var (name, target) in service.Secrets)
            if (project.Secrets[name].Text is { } text) machine.Put(DiffOf(c.Id) + target, text, mode: "444");
    }

    private Result ComposeDown(ComposeProject project, List<string> args, HashSet<string> flags, ComposeLog log)
    {
        var order = project.Services.Select(s => s.Name).Reverse().ToList();
        foreach (var c in Containers().Where(c => c.Project == project.Name).OrderBy(c => order.IndexOf(c.Service)).ToList())
        {
            var what = "Container " + c.Name;
            log.Say(what, "Stopping");
            StopContainer(c);
            log.Say(what, "Stopped");
            log.Say(what, "Removing");
            RemoveContainer(c, volumes: true);
            log.Say(what, "Removed");
        }
        if (flags.Contains("-v") || flags.Contains("--volumes"))
            foreach (var (real, external) in project.Volumes.Values.Where(v => !v.External && HasVolume(v.Real)))
            {
                log.Say("Volume " + real, "Removing");
                if (Containers().Find(c => c.Mounts.Exists(m => m.Source == real)) is { } user) { log.Say("Volume " + real, "Resource is still in use"); continue; }
                RemoveTree(machine, VolumeFolder + real);
                log.Say("Volume " + real, "Removed");
            }
        foreach (var (real, external) in project.Networks.Values.Where(n => !n.External && HasNetwork(n.Real)))
        {
            log.Say("Network " + real, "Removing");
            if (Containers().Exists(c => c.Running && c.Networks.Contains(real))) { log.Say("Network " + real, "Resource is still in use"); continue; }
            machine.Files.Remove(NetworkFolder + real);
            log.Say("Network " + real, "Removed");
        }
        if (args.Contains("all") || args.Contains("--rmi=all") || args.Contains("local") || args.Contains("--rmi=local"))
            foreach (var service in project.Services.Where(s => FindImage(s.Image) is not null && (s.BuildContext is not null || args.Contains("all") || args.Contains("--rmi=all"))))
            {
                DockerRemoveImage(["-f", service.Image]);
                log.Say("Image " + service.Image, "Removed");
            }
        return new Result("", 0, log.ToString());
    }

    // ---- exec and run ------------------------------------------------------------------------

    private Result ComposeExec(ComposeProject project, List<string> args, string stdin)
    {
        var (user, folder, plain) = ("", "", false);
        var env = new List<string>();
        while (args.Count > 0 && args[0].StartsWith('-'))
        {
            var (option, value) = args[0].StartsWith("--", StringComparison.Ordinal) && args[0].Split('=', 2) is [var left, var right] ? (left, right) : (args[0], null);
            args = args[1..];
            if (option is "-T" or "--no-tty" or "--no-TTY" or "-i" or "-t" or "-it" or "-ti" or "--interactive" or "-d" or "--detach") { plain |= option.Contains('T') || option.StartsWith("--no", StringComparison.Ordinal); continue; }
            if (value is null) { if (args.Count == 0) return Fail($"flag needs an argument: {option}", 16); (value, args) = (args[0], args[1..]); }
            if (option is "-u" or "--user") user = value;
            else if (option is "-w" or "--workdir") folder = value;
            else if (option is "-e" or "--env") env.Add(value);
            else if (option != "--index") return Fail($"unknown flag: {option}\n\nUsage:  docker compose exec [OPTIONS] SERVICE COMMAND [ARGS...]", 16);
        }
        if (args.Count < 2) return Fail("requires at least 2 arg(s), only received " + args.Count);
        if (ContainersOf(project, args[0]).Find(c => c.Running) is not { } c) return Fail($"service \"{args[0]}\" is not running");
        return ExecIn(c, args[1..], stdin, input: true, terminal: !plain, user, folder, env);
    }

    private Result ComposeRun(ComposeProject project, List<string> args, string stdin, string user)
    {
        var (remove, who, folder, deps) = (false, "", "", true);
        var env = new List<string>();
        var mounts = new List<ContainerMount>();
        List<string>? entrypoint = null;
        while (args.Count > 0 && args[0].StartsWith('-'))
        {
            var (option, value) = args[0].StartsWith("--", StringComparison.Ordinal) && args[0].Split('=', 2) is [var left, var right] ? (left, right) : (args[0], null);
            args = args[1..];
            if (option is "--rm") { remove = true; continue; }
            if (option == "--no-deps") { deps = false; continue; }
            if (option is "-T" or "--no-tty" or "--no-TTY" or "-i" or "-it" or "--build" or "--quiet-pull" or "-q" or "--quiet") continue;
            if (value is null) { if (args.Count == 0) return Fail($"flag needs an argument: {option}", 16); (value, args) = (args[0], args[1..]); }
            if (option is "-u" or "--user") who = value;
            else if (option is "-w" or "--workdir") folder = value;
            else if (option is "-e" or "--env") env.Add(value);
            else if (option == "--entrypoint") entrypoint = [value];
            else if (option is "-v" or "--volume")
            {
                if (ReadVolume(value, Cwd, out var wrong) is not { } mount) return Fail(wrong);
                mounts.Add(mount.Kind == "volume" && project.Volumes.TryGetValue(mount.Source, out var known) ? mount with { Source = known.Real } : mount);
            }
            else return Fail($"the simulated server does not have docker compose run {option}", 16);
        }
        if (args.Count == 0) return Fail("requires at least 1 arg(s), only received 0");
        if (project.Services.Find(s => s.Name == args[0]) is not { } service) return Fail($"no such service: {args[0]}");
        var log = new ComposeLog(Interactive, "run");
        if (deps && service.DependsOn.Count > 0)
        {
            var up = ComposeUp(project, [.. project.Services.Where(s => service.DependsOn.ContainsKey(s.Name))], project.Services, ["-d"], named: true, createOnly: false, user, log);
            if (up.Code != 0) return up;
        }
        if (service.BuildContext is null) FetchImage(service, log);
        else if (FindImage(service.Image) is null) BuildService(service, user, log, fresh: false);
        foreach (var network in service.Networks.Select(n => n.Network).Where(n => n[0] != '\u0001' && !HasNetwork(project.Networks[n].Real))) MakeNetwork(project.Networks[network].Real, project.Name);
        var c = ContainerFor(project, service, $"{project.Name}-{service.Name}-run-{SimMachine.Sha256($"{machine.Now.Ticks}")[..12]}", "");
        (c.OneOff, c.Restart, c.Aliases) = (true, "no", []);
        c.Ports.Clear();
        if (who.Length > 0) c.User = who;
        if (folder.Length > 0) c.WorkDir = folder;
        c.Env.RemoveAll(e => env.Exists(n => n.Split('=')[0] == e.Split('=')[0]));
        c.Env.AddRange(env);
        c.Mounts.AddRange(mounts);
        log.Say("Container " + c.Name, "Creating");
        if ((MissingSource(c) ?? CreateContainer(c, FindImage(service.Image)!, entrypoint ?? service.Entrypoint, args.Count > 1 ? args[1..] : service.Command ?? [])) is { } refused) return new Result("", 1, $"{log}Error response from daemon: {refused}\n");
        PutSecrets(project, service, c);
        log.Say("Container " + c.Name, "Created");
        // What is piped in goes to the program.
        if (stdin.Length > 0 && args.Count > 1)
        {
            (c.Status, c.Started, c.Serves) = ("running", machine.Now, "sleep infinity");
            SaveContainer(c);
            var fed = ExecIn(c, args[1..], stdin, input: true, terminal: false, c.User, "", []);
            RemoveContainer(c, volumes: true);
            return fed with { Error = log + fed.Error };
        }
        if (StartContainer(c) is { } failed) { RemoveContainer(c, volumes: true); return new Result("", c.Exit is 126 or 127 ? c.Exit : 1, $"{log}Error response from daemon: {failed}\n"); }
        var (output, code, stays) = (ContainerLog(c), c.Exit, c.Running);
        if (remove || stays) RemoveContainer(c, volumes: true);
        return stays ? Fail("The simulated server cannot keep docker compose run in the foreground. Use docker compose up -d.") : new Result(output, code, log.ToString());
    }
}
