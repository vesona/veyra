using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>One service of a Compose file, with every default filled in.</summary>
internal sealed class ComposeService
{
    public string Name = "", Image = "", User = "", WorkDir = "", Restart = "no", ContainerName = "", Host = "";
    /// <summary>Set when the image is built from a folder instead of pulled.</summary>
    public string? BuildContext, BuildFile;
    public string BuildTarget = "";
    public Dictionary<string, string> BuildArguments = new(StringComparer.Ordinal);
    public List<string>? Command, Entrypoint;
    public List<string> Env = [], Profiles = [];
    public List<ContainerPort> Ports = [];
    public List<ContainerMount> Mounts = [];
    public List<(string Network, List<string> Aliases)> Networks = [];
    /// <summary>Secrets and configs, by where they lie in the container. They are shared as single files.</summary>
    public List<(string Name, string Target)> Secrets = [];
    public Dictionary<string, string> DependsOn = new(StringComparer.Ordinal);
    public ContainerHealth? Health;
}

/// <summary>What a Compose file says, read and checked the way Compose v5 does it.</summary>
internal sealed partial class ComposeProject
{
    /// <summary>The words Compose prints when a file cannot be used.</summary>
    public sealed class Wrong(string message) : Exception(message);

    public string Name = "", File = "", Folder = "";
    public List<ComposeService> Services = [];
    /// <summary>The name in the file, the name docker knows it by, and whether it must be there already.</summary>
    public Dictionary<string, (string Real, bool External)> Volumes = new(StringComparer.Ordinal), Networks = new(StringComparer.Ordinal);
    /// <summary>The file a secret comes from, or the text of one that comes from a setting.</summary>
    public Dictionary<string, (string? File, string? Text)> Secrets = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = [];

    private readonly Func<string, string?> _value;
    private readonly List<string> _blocks = [];

    private ComposeProject(Func<string, string?> value) => _value = value;

    // ---- the file as text --------------------------------------------------------------------

    /// <param name="value">A setting for ${NAME}: from the shell, or from the file .env.</param>
    /// <param name="read">Reads another file the Compose file names, or says why it cannot.</param>
    public static ComposeProject Read(string text, string file, string folder, string? name, Func<string, string?> value, Func<string, (string? Text, string? Error)> read)
    {
        var project = new ComposeProject(value) { File = file, Folder = folder };
        var (root, problem) = Yaml.Parse(project.Prepared(text));
        if (problem is not null)
            throw new Wrong($"yaml: line {problem.Line}: " + (problem.Message switch
            {
                "inconsistent indentation" or "did not find expected '-' indicator" => "did not find expected key", "tabs are not allowed for indent" => "found character that cannot start any token",
                "aliases are not supported" => "the simulated server does not read anchors (&) and aliases (*)", var same => same,
            }));
        if (root is not Yaml.Mapping map || map.Entries.Count == 0) throw new Wrong(text.Trim().Length == 0 ? "empty compose file" : "top-level object must be a mapping");
        project.Take(map, name, read);
        return project;
    }

    // Lists over several lines are put on one, and "|" and ">" texts are set aside, since the reader takes one line at a time.
    private string Prepared(string text)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (BlockStart().Match(lines[i]) is { Success: true } block)
            {
                var (own, body, last) = (lines[i].Length - lines[i].TrimStart().Length, new List<string>(), i);
                for (var j = i + 1; j < lines.Count && (lines[j].Trim().Length == 0 || lines[j].Length - lines[j].TrimStart().Length > own); j++) { body.Add(lines[j]); lines[j] = ""; last = j; }
                var margin = body.Where(b => b.Trim().Length > 0).Select(b => b.Length - b.TrimStart().Length).DefaultIfEmpty(0).Min();
                var plain = body.Select(b => b.Length > margin ? b[margin..] : "").ToList();
                _blocks.Add((block.Groups[2].Value[0] == '|' ? string.Join('\n', plain) : string.Join(' ', plain)).TrimEnd() + (block.Groups[2].Value.EndsWith('-') ? "" : "\n"));
                lines[i] = $"{block.Groups[1].Value} \u0001{_blocks.Count - 1}";
                i = last;
                continue;
            }
            for (var j = i + 1; j < lines.Count && Open(lines[i]) > 0 && lines[i].TrimStart() is not ['#', ..]; j++) { lines[i] += " " + lines[j].Trim(); lines[j] = ""; }
        }
        return string.Join('\n', lines);

        static int Open(string line)
        {
            var bare = QuotedText().Replace(line, "");
            if (!FlowStart().IsMatch(bare)) return 0;
            return bare.Count(c => c is '[' or '{') - bare.Count(c => c is ']' or '}');
        }
    }

    [GeneratedRegex(@"\A(.*:)\s+([|>][-+]?)\s*\z")]
    private static partial Regex BlockStart();

    [GeneratedRegex("""'[^']*'|"[^"]*"|\$\{[^}]*\}|\s#.*$""")]
    private static partial Regex QuotedText();

    [GeneratedRegex(@"(:\s|-\s|\A\s*)[\[{]")]
    private static partial Regex FlowStart();

    // ---- values ------------------------------------------------------------------------------

    private string Text(Yaml.Node node, string place) => node is Yaml.Scalar scalar ? Filled(scalar.Value.StartsWith('\u0001') ? _blocks[int.Parse(scalar.Value[1..], CultureInfo.InvariantCulture)] : scalar.Value)
        : throw Invalid($"{place} must be a string");

    private Wrong Invalid(string what) => new($"validating {File}: {what}");

    /// <summary>$NAME, ${NAME:-other} and ${NAME:?message}. Two dollar signs stand for one.</summary>
    private string Filled(string text) => Variable().Replace(text, m =>
    {
        if (m.Value == "$$") return "$";
        var name = m.Groups["bare"].Success ? m.Groups["bare"].Value : m.Groups["name"].Value;
        var (given, other, sign) = (_value(name), m.Groups["other"].Value, m.Groups["sign"].Value);
        var empty = sign.StartsWith(':') ? string.IsNullOrEmpty(given) : given is null;
        if (sign.EndsWith('-')) return empty ? Filled(other) : given!;
        if (sign.EndsWith('?')) return empty ? throw new Wrong($"error while interpolating: required variable {name} is missing a value: {other}") : given!;
        if (sign.EndsWith('+')) return empty ? "" : other;
        if (given is null && !Warnings.Contains(name)) Warnings.Add(name);
        return given ?? "";
    });

    [GeneratedRegex(@"\$\$|\$(?<bare>[A-Za-z_]\w*)|\$\{(?<name>[A-Za-z_]\w*)(?:(?<sign>:?[-?+])(?<other>(?:[^{}]|\{[^}]*\})*))?\}")]
    private static partial Regex Variable();

    private List<string> Texts(Yaml.Node node, string place) => node is Yaml.Sequence list ? [.. list.Items.Select((n, i) => Text(n, $"{place}.{i}"))] : throw Invalid($"{place} must be a array");

    /// <summary>"command: python app.py" is cut into words, a list is taken as it is.</summary>
    private List<string> Words(Yaml.Node node, string place) => node is Yaml.Sequence ? Texts(node, place) : [.. ShellWord().Matches(Text(node, place)).Select(m => m.Value.Replace("\"", "").Replace("'", ""))];

    [GeneratedRegex("""(?:"[^"]*"|'[^']*'|[^\s"'])+""")]
    private static partial Regex ShellWord();

    // "NAME: value" or a list of "NAME=value". A name alone takes its value from the shell, or is left out.
    private List<(string Name, string? Value)> Pairs(Yaml.Node node, string place)
    {
        if (node is Yaml.Sequence list)
            return [.. list.Items.Select((n, i) => n is Yaml.Scalar ? Text(n, place).Split('=', 2) : throw new Wrong($"{place}.[{i}]: unexpected type map[string]interface {{}}")).Select(p => (p[0], p.Length > 1 ? p[1] : _value(p[0])))];
        if (node is Yaml.Scalar { Value: "" }) return [];
        if (node is not Yaml.Mapping map) throw Invalid($"{place} must be a mapping");
        return [.. map.Entries.Select(e => (e.Key, e.Value is Yaml.Scalar { Value: "" or "null" or "~" } ? _value(e.Key) : Text(e.Value, $"{place}.{e.Key}")))];
    }

    // ---- the whole file ----------------------------------------------------------------------

    private static bool Empty(Yaml.Node node) => node is Yaml.Scalar { Value: "" or "null" or "~" };

    private void Take(Yaml.Mapping map, string? name, Func<string, (string? Text, string? Error)> read)
    {
        foreach (var entry in map.Entries)
            if (entry.Key is not ("name" or "version" or "services" or "volumes" or "networks" or "secrets" or "configs") && !entry.Key.StartsWith("x-", StringComparison.Ordinal))
                throw entry.Key is "include" or "models" ? new Wrong($"the simulated server does not have {entry.Key} in a Compose file") : Invalid($" additional properties '{entry.Key}' not allowed");
        if (map["version"] is not null) Warnings.Add("\u0001");
        Name = name ?? (map["name"] is { } given ? Text(given, "name") : PlainName(Folder[(Folder.LastIndexOf('/') + 1)..]));
        if (!ProjectName().IsMatch(Name)) throw new Wrong($"invalid project name \"{Name}\": must consist only of lowercase alphanumeric characters, hyphens, and underscores as well as start with a letter or number");
        foreach (var (section, into) in new[] { ("volumes", Volumes), ("networks", Networks) })
        {
            if (map[section] is not { } node || Empty(node)) continue;
            if (node is not Yaml.Mapping all) throw Invalid($"{section} must be a mapping");
            foreach (var each in all.Entries)
            {
                var (real, external) = ($"{Name}_{each.Key}", false);
                if (!Empty(each.Value))
                {
                    if (each.Value is not Yaml.Mapping details) throw Invalid($"{section}.{each.Key} must be a mapping");
                    foreach (var detail in details.Entries)
                        if (detail.Key == "external") external = Text(detail.Value, section) == "true";
                        else if (detail.Key is not ("name" or "driver" or "driver_opts" or "labels" or "internal" or "attachable" or "ipam" or "enable_ipv6")) throw Invalid($"{section}.{each.Key} additional properties '{detail.Key}' not allowed");
                    real = details["name"] is { } called ? Text(called, section) : external ? each.Key : real;
                }
                into[each.Key] = (real, external);
            }
        }
        foreach (var section in (string[])["secrets", "configs"])
        {
            if (map[section] is not { } node || Empty(node)) continue;
            if (node is not Yaml.Mapping all) throw Invalid($"{section} must be a mapping");
            foreach (var each in all.Entries)
            {
                if (each.Value is not Yaml.Mapping details) throw Invalid($"{section}.{each.Key} must be a mapping");
                foreach (var detail in details.Entries)
                    if (detail.Key is not ("file" or "environment" or "content" or "name" or "external" or "labels")) throw Invalid($"{section}.{each.Key} additional properties '{detail.Key}' not allowed");
                if (details["file"] is { } file) Secrets[each.Key] = (Absolute(Text(file, section)), null);
                else if (details["environment"] is { } from) Secrets[each.Key] = (null, _value(Text(from, section)) ?? throw new Wrong($"environment variable \"{Text(from, section)}\" required by secret \"{each.Key}\" is not set"));
                else if (details["content"] is { } text) Secrets[each.Key] = (null, Text(text, section));
                else throw new Wrong(details["external"] is null ? $"secret \"{each.Key}\" must declare either `file` or `environment`: invalid compose project" : "unsupported external secret " + each.Key);
            }
        }
        if (map["services"] is not { } services || Empty(services)) throw new Wrong("no service selected");
        if (services is not Yaml.Mapping named) throw Invalid("services must be a mapping");
        foreach (var each in named.Entries)
            Services.Add(Service(each.Key, each.Value as Yaml.Mapping ?? throw Invalid($"services.{each.Key} must be a mapping"), read));
        Check();
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]*\z")]
    private static partial Regex ProjectName();

    private static string PlainName(string folder) => new([.. folder.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')]);

    private string Absolute(string path) => path.StartsWith('/') ? path : path.StartsWith("~/", StringComparison.Ordinal) ? (_value("HOME") ?? "/root") + path[1..] : Tidy(Folder + "/" + path);

    private static string Tidy(string path)
    {
        var at = new List<string>();
        foreach (var piece in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (piece == "..") { if (at.Count > 0) at.RemoveAt(at.Count - 1); }
            else if (piece != ".") at.Add(piece);
        return "/" + string.Join('/', at);
    }

    // What has no effect that the simulated server could show.
    private static readonly HashSet<string> Idle = new(StringComparer.Ordinal)
    {
        "cap_add", "cap_drop", "cpus", "deploy", "expose", "init", "labels", "logging", "mem_limit", "mem_reservation", "platform", "pull_policy", "security_opt", "shm_size", "stdin_open", "stop_grace_period",
        "stop_signal", "tty", "ulimits", "pids_limit", "annotations",
    };
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "attach", "blkio_config", "build", "cgroup", "cgroup_parent", "command", "configs", "container_name", "credential_spec", "depends_on", "develop", "device_cgroup_rules", "devices", "dns", "dns_opt", "dns_search",
        "domainname", "entrypoint", "env_file", "environment", "extends", "external_links", "extra_hosts", "gpus", "group_add", "healthcheck", "hostname", "image", "ipc", "links", "mac_address", "network_mode",
        "networks", "oom_kill_disable", "oom_score_adj", "pid", "ports", "post_start", "pre_stop", "privileged", "profiles", "provider", "read_only", "restart", "runtime", "scale", "secrets", "storage_opt",
        "sysctls", "tmpfs", "use_api_socket", "user", "userns_mode", "uts", "volumes", "volumes_from", "working_dir",
    };

    private ComposeService Service(string name, Yaml.Mapping map, Func<string, (string? Text, string? Error)> read)
    {
        var place = "services." + name;
        var service = new ComposeService { Name = name };
        var given = new List<(string Name, string? Value)>();
        foreach (var (key, value, _, _) in map.Entries)
        {
            var here = $"{place}.{key}";
            switch (key)
            {
                case "image": service.Image = Text(value, here); break;
                case "build": Build(service, value, here); break;
                case "command": service.Command = Empty(value) ? null : Words(value, here); break;
                case "entrypoint": service.Entrypoint = Words(value, here); break;
                case "user": service.User = Text(value, here); break;
                case "working_dir": service.WorkDir = Text(value, here); break;
                case "hostname": service.Host = Text(value, here); break;
                case "container_name": service.ContainerName = Text(value, here); break;
                case "restart": service.Restart = Text(value, here) is { Length: > 0 } policy ? policy : "no"; break;
                case "profiles": service.Profiles = Texts(value, here); break;
                case "environment": given = Pairs(value, here); break;
                case "env_file":
                    foreach (var file in value is Yaml.Sequence many ? many.Items : [value])
                    {
                        var details = file as Yaml.Mapping;
                        var path = Absolute(Text(details?["path"] ?? file, here));
                        var (text, error) = read(path);
                        if (text is null && details?["required"] is Yaml.Scalar { Value: "false" }) continue;
                        if (text is null) throw new Wrong($"env file {path} not found: stat {path}: {error!.ToLowerInvariant()}");
                        foreach (var (setting, held) in Settings(text)) { service.Env.RemoveAll(e => e.StartsWith(setting + "=", StringComparison.Ordinal)); service.Env.Add($"{setting}={held}"); }
                    }
                    break;
                case "ports":
                    if (value is not Yaml.Sequence ports) throw Invalid($"{here} must be a array");
                    foreach (var port in ports.Items) service.Ports.Add(Port(port, here));
                    break;
                case "volumes":
                    if (value is not Yaml.Sequence volumes) throw Invalid($"{here} must be a array");
                    foreach (var volume in volumes.Items) service.Mounts.Add(Volume(service, volume, here));
                    break;
                case "secrets" or "configs":
                    if (value is not Yaml.Sequence secrets) throw Invalid($"{here} must be a array");
                    foreach (var secret in secrets.Items)
                    {
                        var details = secret as Yaml.Mapping;
                        var source = Text(details?["source"] ?? secret, here);
                        var target = details?["target"] is { } to ? Text(to, here) : source;
                        service.Secrets.Add((source, target.StartsWith('/') ? target : (key == "secrets" ? "/run/secrets/" : "/") + target));
                    }
                    break;
                case "networks":
                    if (value is Yaml.Sequence networks) service.Networks.AddRange(networks.Items.Select(n => (Text(n, here), new List<string>())));
                    else if (value is Yaml.Mapping details)
                        service.Networks.AddRange(details.Entries.Select(e => (e.Key, (e.Value as Yaml.Mapping)?["aliases"] is { } aliases ? Texts(aliases, here) : [])));
                    break;
                case "network_mode": service.Networks.Add((Text(value, here) is "host" or "none" or "bridge" ? "\u0001" + Text(value, here) : throw new Wrong("the simulated server has network_mode host, none and bridge"), [])); break;
                case "depends_on":
                    if (value is Yaml.Sequence list) foreach (var other in list.Items) service.DependsOn[Text(other, here)] = "service_started";
                    else if (value is Yaml.Mapping needs)
                        foreach (var other in needs.Entries)
                        {
                            var wants = (other.Value as Yaml.Mapping)?["condition"] is { } condition ? Text(condition, here) : throw Invalid($"{here}.{other.Key} missing property 'condition'");
                            if (wants is not ("service_started" or "service_healthy" or "service_completed_successfully")) throw Invalid($"{here}.{other.Key}.condition value must be one of 'service_started', 'service_healthy', 'service_completed_successfully'");
                            service.DependsOn[other.Key] = wants;
                        }
                    else throw Invalid($"{here} must be a array");
                    break;
                case "healthcheck": service.Health = Health(value as Yaml.Mapping ?? throw Invalid($"{here} must be a mapping"), here); break;
                default:
                    if (Idle.Contains(key) || key.StartsWith("x-", StringComparison.Ordinal)) break;
                    throw Known.Contains(key) ? new Wrong($"the simulated server does not have {key} in a Compose file ({place})")
                        : Invalid(new[] { "port", "volume", "network", "secret", "env" }.Contains(key) ? $"{here} false schema" : $"{place} additional properties '{key}' not allowed");
            }
        }
        foreach (var (setting, held) in given)
        {
            service.Env.RemoveAll(e => e.StartsWith(setting + "=", StringComparison.Ordinal));
            if (held is not null) service.Env.Add($"{setting}={held}");
        }
        if (service.Networks.Count == 0) service.Networks.Add(("default", []));
        return service;
    }

    /// <summary>The lines of an env file. Quotes around a value are taken off.</summary>
    public static IEnumerable<(string Name, string Value)> Settings(string text) => text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#' && l.Contains('='))
        .Select(l => (l.StartsWith("export ", StringComparison.Ordinal) ? l[7..] : l).Split('=', 2)).Select(p => (p[0].Trim(), p[1].Trim() is ['"' or '\'', .., '"' or '\''] quoted ? quoted[1..^1] : p[1].Split(" #")[0].Trim()));

    private void Build(ComposeService service, Yaml.Node value, string place)
    {
        service.BuildContext = Absolute(value is Yaml.Scalar ? Text(value, place) : ".");
        service.BuildFile = service.BuildContext + "/Dockerfile";
        if (value is not Yaml.Mapping map) return;
        if (map["context"] is { } context) service.BuildContext = Absolute(Text(context, place));
        service.BuildFile = service.BuildContext.TrimEnd('/') + "/" + (map["dockerfile"] is { } file ? Text(file, place) : "Dockerfile");
        if (map["dockerfile"] is { } full && Text(full, place).StartsWith('/')) service.BuildFile = Text(full, place);
        if (map["target"] is { } target) service.BuildTarget = Text(target, place);
        if (map["args"] is { } arguments) foreach (var (name, held) in Pairs(arguments, place + ".args")) service.BuildArguments[name] = held ?? "";
        if (map.Entries.FirstOrDefault(e => e.Key is not ("context" or "dockerfile" or "target" or "args" or "network" or "labels" or "tags" or "platforms" or "pull" or "no_cache" or "shm_size")) is { } odd)
            throw odd.Key is "secrets" or "cache_from" or "cache_to" or "ssh" or "dockerfile_inline" or "additional_contexts" ? new Wrong($"the simulated server does not have {odd.Key} under build") : Invalid($"{place} additional properties '{odd.Key}' not allowed");
    }

    private ContainerPort Port(Yaml.Node node, string place)
    {
        var text = node is Yaml.Mapping map
            ? $"{(map["host_ip"] is { } address ? Text(address, place) + ":" : "")}{(map["published"] is { } published ? Text(published, place) + ":" : "")}{Text(map["target"] ?? throw Invalid($"{place} missing property 'target'"), place)}"
            : Text(node, place);
        return SimCommands.ReadPort(text, out var wrong) ?? throw new Wrong(wrong);
    }

    private ContainerMount Volume(ComposeService service, Yaml.Node node, string place)
    {
        string kind, source, target;
        bool readOnly;
        if (node is Yaml.Mapping map)
        {
            (kind, source, target) = (Text(map["type"] ?? throw Invalid($"{place} missing property 'type'"), place), map["source"] is { } from ? Text(from, place) : "", Text(map["target"] ?? throw Invalid($"{place} missing property 'target'"), place));
            readOnly = map["read_only"] is Yaml.Scalar { Value: "true" };
            if (kind is not ("bind" or "volume")) throw new Wrong($"the simulated server does not have volumes of the type {kind}");
        }
        else
        {
            var parts = Text(node, place).Split(':');
            if (parts.Length > 3 || parts.Any(p => p.Length == 0)) throw new Wrong($"invalid spec: {Text(node, place)}: {(parts.Length > 3 ? "too many colons" : "empty section between colons")}");
            (source, target, readOnly) = (parts.Length > 1 ? parts[0] : "", parts.Length > 1 ? parts[1] : parts[0], parts.Length > 2 && parts[2].Split(',').Contains("ro"));
            kind = source.StartsWith('/') || source.StartsWith('.') || source.StartsWith('~') ? "bind" : "volume";
        }
        if (!target.StartsWith('/')) throw new Wrong($"invalid mount path: '{target}' mount path must be absolute");
        if (kind == "bind") return new("bind", Absolute(source), target, readOnly);
        if (source.Length == 0) return new("volume", "", target, readOnly, Anonymous: true);
        if (!Volumes.TryGetValue(source, out var known)) throw new Wrong($"service \"{service.Name}\" refers to undefined volume {source}: invalid compose project");
        return new("volume", known.Real, target, readOnly);
    }

    private ContainerHealth Health(Yaml.Mapping map, string place)
    {
        if (map.Entries.FirstOrDefault(e => e.Key is not ("test" or "interval" or "timeout" or "retries" or "start_period" or "start_interval" or "disable")) is { } odd) throw Invalid($"{place} additional properties '{odd.Key}' not allowed");
        foreach (var time in map.Entries.Where(e => e.Key is "interval" or "timeout" or "start_period" or "start_interval"))
            if (!Duration().IsMatch(Text(time.Value, place))) throw Invalid($"{place}.{time.Key} '{Text(time.Value, place)}' is not valid duration: time: {(int.TryParse(Text(time.Value, place), out _) ? "missing unit in" : "invalid")} duration \"{Text(time.Value, place)}\"");
        if (map["disable"] is Yaml.Scalar { Value: "true" }) return new(["NONE"], 0);
        var retries = map["retries"] is { } many && int.TryParse(Text(many, place), out var number) ? number : 3;
        if (map["test"] is not { } test) return new([], retries);
        if (test is Yaml.Scalar) return new(["CMD-SHELL", Text(test, place)], retries);
        var words = Texts(test, place + ".test");
        if (words.Count == 0 || words[0] is not ("NONE" or "CMD" or "CMD-SHELL")) throw new Wrong($"{place}.test: first item must be one of [NONE, CMD, CMD-SHELL]");
        return new([.. words], retries);
    }

    [GeneratedRegex(@"\A(\d+(\.\d+)?(us|ms|s|m|h))+\z")]
    private static partial Regex Duration();

    private void Check()
    {
        foreach (var service in Services)
        {
            if (service.Image.Length == 0 && service.BuildContext is null) throw new Wrong($"service \"{service.Name}\" has neither an image nor a build context specified: invalid compose project");
            if (service.Image.Length == 0) service.Image = $"{Name}-{service.Name}";
            foreach (var (network, _) in service.Networks.Where(n => n.Network[0] != '\u0001' && n.Network != "default" && !Networks.ContainsKey(n.Network))) throw new Wrong($"service \"{service.Name}\" refers to undefined network {network}: invalid compose project");
            foreach (var (secret, _) in service.Secrets.Where(s => !Secrets.ContainsKey(s.Name))) throw new Wrong($"service \"{service.Name}\" refers to undefined secret {secret}: invalid compose project");
            foreach (var other in service.DependsOn.Keys.Where(d => !Services.Exists(s => s.Name == d))) throw new Wrong($"service \"{service.Name}\" depends on undefined service \"{other}\": invalid compose project");
        }
        if (Services.Exists(s => s.Networks.Exists(n => n.Network == "default"))) Networks.TryAdd("default", ($"{Name}_default", false));
        var ordered = new List<ComposeService>();
        foreach (var service in Services.OrderBy(s => s.Name, StringComparer.Ordinal)) Visit(service, []);
        Services = ordered;

        // What a service depends on comes before it.
        void Visit(ComposeService service, List<string> above)
        {
            if (ordered.Contains(service)) return;
            if (above.Contains(service.Name)) throw new Wrong($"dependency cycle detected: {string.Join(" -> ", above.Append(service.Name))}: invalid compose project");
            foreach (var other in service.DependsOn.Keys.Order(StringComparer.Ordinal)) Visit(Services.First(s => s.Name == other), [.. above, service.Name]);
            ordered.Add(service);
        }
    }

    /// <summary>The network a service is on, by the name docker knows it by.</summary>
    public string RealNetwork(string name) => name[0] == '\u0001' ? name[1..] : Networks[name].Real;

    // ---- docker compose config ---------------------------------------------------------------

    /// <summary>The file as Compose understood it.</summary>
    public string Written()
    {
        var text = new StringBuilder($"name: {Name}\nservices:\n");
        foreach (var s in Services.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            text.Append($"  {s.Name}:\n");
            if (s.BuildContext is not null) text.Append($"    build:\n      context: {s.BuildContext}\n      dockerfile: {(s.BuildFile!.StartsWith(s.BuildContext, StringComparison.Ordinal) ? s.BuildFile[(s.BuildContext.TrimEnd('/').Length + 1)..] : s.BuildFile)}\n");
            Listed("command", s.Command);
            if (s.ContainerName.Length > 0) text.Append($"    container_name: {s.ContainerName}\n");
            if (s.DependsOn.Count > 0) text.Append("    depends_on:\n" + string.Concat(s.DependsOn.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => $"      {d.Key}:\n        condition: {d.Value}\n        required: true\n")));
            Listed("entrypoint", s.Entrypoint);
            if (s.Env.Count > 0) text.Append("    environment:\n" + string.Concat(s.Env.Select(e => e.Split('=', 2)).OrderBy(e => e[0], StringComparer.Ordinal).Select(e => $"      {e[0]}: {Quoted(e[1])}\n")));
            if (s.Health is { } health)
            {
                text.Append("    healthcheck:\n");
                if (health.Test.Length > 0) text.Append("      test:\n" + string.Concat(health.Test.Select(t => $"        - {Quoted(t)}\n")));
                text.Append($"      retries: {health.Retries}\n");
            }
            if (s.BuildContext is null || s.Image != $"{Name}-{s.Name}") text.Append($"    image: {s.Image}\n");
            text.Append("    networks:\n" + string.Concat(s.Networks.Select(n => $"      {n.Network.Trim('\u0001')}: null\n")));
            if (s.Ports.Count > 0) text.Append("    ports:\n" + string.Concat(s.Ports.Select(p => $"      - mode: ingress\n{(p.Address == "0.0.0.0" ? "" : $"        host_ip: {p.Address}\n")}        target: {p.Inside}\n{(p.Outside == 0 ? "" : $"        published: \"{p.Outside}\"\n")}        protocol: tcp\n")));
            if (s.Restart != "no") text.Append($"    restart: {s.Restart}\n");
            if (s.Secrets.Count > 0) text.Append("    secrets:\n" + string.Concat(s.Secrets.Select(c => $"      - source: {c.Name}\n        target: {c.Target}\n")));
            if (s.User.Length > 0) text.Append($"    user: {Quoted(s.User)}\n");
            if (s.Mounts.Count > 0) text.Append("    volumes:\n" + string.Concat(s.Mounts.Select(m => $"      - type: {m.Kind}\n{(m.Source.Length == 0 ? "" : $"        source: {(m.Kind == "volume" ? Volumes.First(v => v.Value.Real == m.Source).Key : m.Source)}\n")}        target: {m.Target}\n{(m.ReadOnly ? "        read_only: true\n" : "")}")));
            if (s.WorkDir.Length > 0) text.Append($"    working_dir: {s.WorkDir}\n");
        }
        Named("networks", Networks);
        Named("volumes", Volumes);
        if (Secrets.Count > 0) text.Append("secrets:\n" + string.Concat(Secrets.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"  {s.Key}:\n    name: {Name}_{s.Key}\n{(s.Value.File is { } file ? $"    file: {file}\n" : "")}")));
        return text.ToString();

        void Listed(string key, List<string>? words) { if (words is not null) text.Append($"    {key}:\n" + string.Concat(words.Select(w => $"      - {Quoted(w)}\n"))); }
        void Named(string key, Dictionary<string, (string Real, bool External)> all)
        {
            if (all.Count > 0) text.Append($"{key}:\n" + string.Concat(all.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"  {a.Key}:\n    name: {a.Value.Real}\n{(a.Value.External ? "    external: true\n" : "")}")));
        }
        static string Quoted(string value) => value.Length == 0 || double.TryParse(value, CultureInfo.InvariantCulture, out _) || value is "true" or "false" or "null" or "yes" or "no" || value.Contains(": ", StringComparison.Ordinal) || value.Contains('#') ? $"\"{value}\"" : value;
    }
}
