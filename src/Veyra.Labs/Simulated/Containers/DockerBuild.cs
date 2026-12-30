using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>docker build: reads a Dockerfile, runs its steps and keeps each one, so that an unchanged step is not run again.</summary>
public sealed partial class SimCommands
{
    private sealed record BuildStep(string Word, string Text, int Line, int Last);

    /// <summary>What a build is asked for.</summary>
    private sealed record BuildOrder(string Context, string File, List<string> Names, Dictionary<string, string> Arguments, string Target, bool Fresh)
    {
        /// <summary>From --label.</summary>
        public List<string> Labels { get; init; } = [];
    }

    private static readonly string[] BuildWords = ["ADD", "ARG", "CMD", "COPY", "ENTRYPOINT", "ENV", "EXPOSE", "FROM", "HEALTHCHECK", "LABEL", "MAINTAINER", "ONBUILD", "RUN", "SHELL", "STOPSIGNAL", "USER", "VOLUME", "WORKDIR"];

    // Stops a build: what buildkit says, and the lines of the Dockerfile it says it about.
    private sealed class BuildStop(string message) : Exception(message)
    {
        public BuildStep? Step { get; init; }
        public string Output { get; init; } = "";
        public string Heading { get; init; } = "";
    }

    private Result DockerBuild(List<string> args, string user)
    {
        var (names, arguments, file, target, context) = (new List<string>(), new Dictionary<string, string>(StringComparer.Ordinal), "", "", (string?)null);
        var labels = new List<string>();
        bool fresh = false, quiet = false, plain = false;
        for (var i = 0; i < args.Count; i++)
        {
            var (option, value) = args[i].StartsWith("--", StringComparison.Ordinal) && args[i].Split('=', 2) is [var left, var right] ? (left, right) : (args[i], null);
            if (!option.StartsWith('-') || option == "-") { if (context is not null) return DockerUsage("buildx build", "1 argument"); context = option; continue; }
            if (option == "--no-cache") { fresh = true; continue; }
            if (option is "-q" or "--quiet") { quiet = true; continue; }
            if (option is "--pull" or "--rm" or "--load" or "--force-rm") continue;
            if (option is not ("-t" or "--tag" or "-f" or "--file" or "--build-arg" or "--target" or "--progress" or "--network" or "--platform" or "--label"))
                return Fail($"unknown {(option.StartsWith("--", StringComparison.Ordinal) ? $"flag: {option}" : $"shorthand flag: '{option[1]}' in {option}")}\n\nUsage:  docker buildx build [OPTIONS] PATH | URL | -\n\nRun 'docker buildx build --help' for more information", 125);
            if ((value ?? (i + 1 < args.Count ? args[++i] : null)) is not { } given) return Fail($"flag needs an argument: {option}", 125);
            if (option is "-t" or "--tag")
            {
                if (!ImageNameText().IsMatch(given)) return Fail($"ERROR: failed to build: invalid tag \"{given}\": {(given.Any(char.IsAsciiLetterUpper) ? "repository name must be lowercase" : "invalid reference format")}");
                names.Add(PlainName(given));
            }
            else if (option is "-f" or "--file") file = given;
            else if (option == "--label") labels.Add(given);
            else if (option == "--target") target = given;
            else if (option == "--progress") plain = given == "plain";
            else if (option == "--build-arg") arguments[given.Split('=')[0]] = given.Contains('=') ? given[(given.IndexOf('=') + 1)..] : Setting(given) ?? "";
        }
        if (context is null) return Fail("ERROR: docker: 'docker buildx build' requires 1 argument\n\nUsage:  docker buildx build [OPTIONS] PATH | URL | -\n\nRun 'docker buildx build --help' for more information");
        if (context == "-") return Fail("docker: the simulated server builds from a folder: docker build -t NAME .");
        var folder = Follow(Full(context));
        if (!machine.Files.TryGetValue(folder, out var place) || !place.IsDirectory) return Fail($"ERROR: unable to prepare context: path \"{context}\" not found");
        var (image, said, failed) = Build(new(folder, file.Length > 0 ? Full(file) : folder.TrimEnd('/') + "/Dockerfile", names, arguments, target, fresh) { Labels = labels }, user, Interactive && !plain);
        if (image is null) return new Result("", 1, said + failed);
        return quiet ? new Result($"sha256:{image.Id}\n") : new Result("", 0, said);
    }

    /// <summary>Builds an image. What it says goes to the error stream, as with real Docker, so a script can tell it apart.</summary>
    private (ContainerImage? Image, string Said, string Failed) Build(BuildOrder order, string user, bool terminal)
    {
        var name = NameOf(order.File);
        var log = new BuildLog(terminal);
        try
        {
            var (text, unread) = Read(order.File, user);
            if (text is null) throw new BuildStop($"failed to read dockerfile: open {name}: {unread!.ToLowerInvariant()}");
            log.Add($"[internal] load build definition from {name}", [$"transferring dockerfile: {Encoding.UTF8.GetByteCount(text) + 31}B done"]);
            var image = RunBuild(order, text, user, log);
            foreach (var each in order.Names) KeepImage(image, each);
            if (order.Names.Count == 0 && !machine.Files.ContainsKey(ImageFolder + image.Id)) machine.Put(ImageFolder + image.Id, image.Write(), "root", "root", "600");
            log.Add("exporting to image", ["exporting layers done", $"writing image sha256:{image.Id} done", .. order.Names.Select(n => $"naming to docker.io/library/{n} done")]);
            return (image, log.Finished(), "");
        }
        catch (BuildStop stop)
        {
            var failed = new StringBuilder();
            if (stop.Heading.Length > 0) failed.Append($"------\n > {stop.Heading}:\n{string.Concat(Lines(stop.Output).TakeLast(12).Select(l => $"0.300 {l}\n"))}------\n");
            if (stop.Step is { } step)
            {
                var lines = (machine.Files.GetValueOrDefault(Follow(order.File))?.Content ?? "").Split('\n');
                failed.Append($"{name}:{step.Line}\n--------------------\n");
                for (var n = Math.Max(1, step.Line - 2); n <= Math.Min(lines.Length, step.Last + 2); n++)
                    if (n < lines.Length || lines[n - 1].Length > 0) failed.Append($"{n,4} | {(n >= step.Line && n <= step.Last ? ">>>" : "   ")} {lines[n - 1].TrimEnd('\r')}".TrimEnd() + "\n");
                failed.Append("--------------------\n");
            }
            return (null, log.Broken(), $"{failed}ERROR: failed to build: failed to solve: {stop.Message}\n");
        }
    }

    // ---- reading the Dockerfile --------------------------------------------------------------

    private static List<BuildStep> ReadDockerfile(string text)
    {
        var steps = new List<BuildStep>();
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r', ' ', '\t')).ToArray();
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length == 0 || lines[i].TrimStart().StartsWith('#')) continue;
            var first = i;
            var whole = new StringBuilder(lines[i].Trim());
            // A backslash at the end takes the next line along. Comments and empty lines in between are left out.
            while (whole.Length > 0 && whole[^1] == '\\')
            {
                whole.Length--;
                if (++i >= lines.Length) break;
                if (lines[i].Trim().Length == 0 || lines[i].TrimStart().StartsWith('#')) { whole.Append('\\'); continue; }
                whole.Append(lines[i].Trim());
            }
            var line = whole.ToString().Trim();
            var cut = line.IndexOfAny([' ', '\t']);
            var word = (cut < 0 ? line : line[..cut]).ToUpperInvariant();
            var step = new BuildStep(word, cut < 0 ? "" : line[cut..].Trim(), first + 1, Math.Min(i, lines.Length - 1) + 1);
            if (!BuildWords.Contains(word))
            {
                var near = BuildWords.Where(w => Distance(w, word) <= 2).MinBy(w => Distance(w, word));
                throw new BuildStop($"dockerfile parse error on line {first + 1}: unknown instruction: {(cut < 0 ? line : line[..cut])}{(near is null ? "" : $" (did you mean {near}?)")}") { Step = step };
            }
            if (step.Text.Length == 0) throw new BuildStop($"dockerfile parse error on line {first + 1}: {word} requires {(word is "COPY" or "ADD" ? "at least two arguments" : word is "RUN" or "CMD" or "ENTRYPOINT" or "ENV" or "LABEL" or "EXPOSE" or "VOLUME" ? "at least one argument" : "exactly one argument")}") { Step = step };
            if (step.Text.Contains("<<", StringComparison.Ordinal) && word is "RUN" or "COPY" && HereText().IsMatch(step.Text)) throw new BuildStop("the simulated server does not have here-documents (<<) in a Dockerfile") { Step = step };
            steps.Add(step);
        }
        if (steps.Count == 0) throw new BuildStop("the Dockerfile cannot be empty");
        if (steps.Find(s => s.Word is not ("FROM" or "ARG")) is { } early && !steps.TakeWhile(s => s != early).Any(s => s.Word == "FROM")) throw new BuildStop($"dockerfile parse error on line {early.Line}: no build stage in current context") { Step = early };
        if (!steps.Exists(s => s.Word == "FROM")) throw new BuildStop("no build stage in current context");
        return steps;

        static int Distance(string a, string b)
        {
            var row = Enumerable.Range(0, b.Length + 1).ToArray();
            for (var i = 1; i <= a.Length; i++)
            {
                var (before, _) = (row[0], row[0] = i);
                for (var j = 1; j <= b.Length; j++) (before, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, before + (a[i - 1] == b[j - 1] ? 0 : 1)));
            }
            return row[b.Length];
        }
    }

    /// <summary>["a", "b"] as its words, or null when the text is not written that way.</summary>
    private static List<string>? JsonWords(string text)
    {
        if (!text.StartsWith('[')) return null;
        try
        {
            using var read = System.Text.Json.JsonDocument.Parse(text);
            return read.RootElement.EnumerateArray().All(e => e.ValueKind == System.Text.Json.JsonValueKind.String) ? [.. read.RootElement.EnumerateArray().Select(e => e.GetString()!)] : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    // Words parted at spaces, with quotes kept together and taken off.
    private static List<string> BuildParts(string text)
    {
        var parts = new List<string>();
        var word = new StringBuilder();
        var (quote, any) = ('\0', false);
        for (var i = 0; i < text.Length; i++)
        {
            var letter = text[i];
            if (quote != '\0') { if (letter == quote) quote = '\0'; else word.Append(letter); }
            else if (letter is '"' or '\'') (quote, any) = (letter, true);
            else if (letter == '\\' && i + 1 < text.Length) word.Append(text[++i]);
            else if (letter is ' ' or '\t') { if (word.Length > 0 || any) parts.Add(word.ToString()); word.Clear(); any = false; }
            else word.Append(letter);
        }
        if (word.Length > 0 || any) parts.Add(word.ToString());
        return parts;
    }

    // $NAME, ${NAME} and ${NAME:-other}, from ENV and ARG.
    private static string BuildFilled(string text, Func<string, string?> value) => BuildVariable().Replace(text, m =>
    {
        if (m.Value[0] == '\\') return m.Value[1..];
        var given = value(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        return m.Groups[3].Value switch { ":-" => string.IsNullOrEmpty(given) ? m.Groups[4].Value : given, ":+" => string.IsNullOrEmpty(given) ? "" : m.Groups[4].Value, _ => given ?? "" };
    });

    // ---- running the steps -------------------------------------------------------------------

    private ContainerImage RunBuild(BuildOrder order, string text, string user, BuildLog log)
    {
        var steps = ReadDockerfile(text);
        var ignored = IgnoreRules(order, user);
        var outer = new Dictionary<string, string>(StringComparer.Ordinal);
        var stages = new List<(string Name, ContainerImage Image)>();
        var starts = steps.Index().Where(s => s.Item.Word == "FROM").Select(s => s.Index).ToList();
        foreach (var early in steps.Take(starts[0]).Where(s => s.Word == "ARG"))
        {
            var pair = early.Text.Split('=', 2);
            outer[pair[0]] = order.Arguments.GetValueOrDefault(pair[0]) ?? (pair.Length > 1 ? pair[1].Trim('"', '\'') : "");
        }
        // Only the stages the wanted one stands on are built.
        var plans = starts.Select((at, n) => (From: steps[at], Steps: steps.GetRange(at + 1, (n + 1 < starts.Count ? starts[n + 1] : steps.Count) - at - 1))).ToList();
        var titles = plans.Select(p => BuildParts(p.From.Text) is var w && w.FindIndex(x => x.Equals("AS", StringComparison.OrdinalIgnoreCase)) is >= 0 and var a && a + 1 < w.Count ? w[a + 1].ToLowerInvariant() : "").ToList();
        var last = order.Target.Length == 0 ? plans.Count - 1 : titles.IndexOf(order.Target.ToLowerInvariant());
        if (last < 0) throw new BuildStop($"target stage \"{order.Target}\" could not be found");
        var needed = new HashSet<int>();
        Need(last);
        foreach (var n in needed.Order())
        {
            var words = BuildParts(BuildFilled(plans[n].From.Text, k => outer.GetValueOrDefault(k)));
            words.RemoveAll(w => w.StartsWith("--platform", StringComparison.Ordinal));
            if (words.Count is not (1 or 3)) throw new BuildStop($"dockerfile parse error on line {plans[n].From.Line}: FROM requires either one or three arguments") { Step = plans[n].From };
            var label = titles[n].Length > 0 && last > 0 ? titles[n] + " " : last > 0 ? $"stage-{n} " : "";
            var count = plans[n].Steps.Count(s => s.Word is "RUN" or "COPY" or "ADD" or "WORKDIR") + 1;
            ContainerImage image;
            if (stages.FindIndex(s => s.Name == words[0].ToLowerInvariant()) is >= 0 and var before) image = stages[before].Image.Copy();
            else
            {
                if (words[0] == "scratch") throw new BuildStop("the simulated server cannot build from scratch. Start from a ready image") { Step = plans[n].From };
                // An image of one's own may be built on, too.
                var found = FindImage(words[0]) ?? ReadyImages.Find(words[0]);
                log.Add($"[internal] load metadata for docker.io/library/{PlainName(words[0])}", []);
                if (found is null)
                {
                    var plain = PlainName(words[0]);
                    throw new BuildStop($"{words[0]}: failed to resolve source metadata for docker.io/library/{plain}: " + (ReadyImages.All.Any(i => i.Repository == plain.Split(':')[0]) ? $"docker.io/library/{plain}: not found"
                        : "pull access denied, repository does not exist or may require authorization: server message: insufficient_scope: authorization failed") + $"\n(The simulated registry has {ReadyImages.Names}.)") { Step = plans[n].From };
                }
                image = found.Copy();
                if (image.Base.Length == 0) image.Base = image.Id;
                log.Add($"[{label}1/{count}] FROM docker.io/library/{PlainName(words[0])}@sha256:{image.Id}", [], cached: true);
            }
            stages.Add((titles[n], RunStage(order, plans[n].Steps, image, outer, stages, titles, ignored, user, log, label, count)));
        }
        var made = stages[^1].Image;
        if (order.Labels.Count == 0) return made;
        foreach (var label in order.Labels) Label(made.Labels, label);
        Name(made);
        return made;

        void Need(int stage)
        {
            if (!needed.Add(stage)) return;
            var from = BuildParts(BuildFilled(plans[stage].From.Text, k => outer.GetValueOrDefault(k))).Find(w => !w.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "";
            if (titles.IndexOf(from) is >= 0 and var under && under < stage) Need(under);
            foreach (var copy in plans[stage].Steps.Where(s => s.Word == "COPY").Select(s => BuildParts(s.Text).Find(w => w.StartsWith("--from=", StringComparison.Ordinal))?[7..].ToLowerInvariant()).OfType<string>())
                if ((titles.IndexOf(copy) is >= 0 and var other ? other : int.TryParse(copy, out var number) ? number : -1) is >= 0 and var other2 && other2 < stage) Need(other2);
        }
    }

    // An image is named after all it holds: the same content gives the same id.
    private static void Name(ContainerImage image)
    {
        image.Id = "";
        image.Id = SimMachine.Sha256(string.Join('\n', image.Write().Split('\n').Where(l => !l.StartsWith("created=", StringComparison.Ordinal) && !l.StartsWith("repository=", StringComparison.Ordinal) && !l.StartsWith("tag=", StringComparison.Ordinal))));
    }

    // A label that is there already gets the new value.
    private static void Label(List<string> labels, string given)
    {
        var name = given.Split('=')[0];
        labels.RemoveAll(l => l.Split('=')[0] == name);
        labels.Add(given.Contains('=') ? given : given + "=");
    }

    private ContainerImage RunStage(BuildOrder order, List<BuildStep> steps, ContainerImage image, Dictionary<string, string> outer, List<(string Name, ContainerImage Image)> stages, List<string> titles,
        List<(bool Keep, Regex Rule)> ignored, string user, BuildLog log, string label, int count)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        var number = 1;
        string? Value(string name) => image.Setting(name) ?? settings.GetValueOrDefault(name);
        foreach (var step in steps)
        {
            BuildStop Bad(string why) => new($"dockerfile parse error on line {step.Line}: {why}") { Step = step };
            var text = step.Word is "RUN" or "CMD" or "ENTRYPOINT" or "HEALTHCHECK" ? step.Text : BuildFilled(step.Text, Value);
            switch (step.Word)
            {
                case "ARG":
                    foreach (var pair in BuildParts(text).Select(w => w.Split('=', 2)))
                        settings[pair[0]] = order.Arguments.GetValueOrDefault(pair[0]) ?? (pair.Length > 1 ? pair[1] : outer.GetValueOrDefault(pair[0]) ?? "");
                    break;
                case "ENV":
                    var words = BuildParts(text);
                    // "ENV NAME value" is the older way to write it.
                    if (!words[0].Contains('=')) words = words.Count > 1 ? [$"{words[0]}={text[words[0].Length..].Trim()}"] : throw Bad("ENV must have two arguments");
                    foreach (var word in words)
                    {
                        if (!word.Contains('=')) throw Bad($"Syntax error - can't find = in \"{word}\". Must be of the form: name=value");
                        image.Env.RemoveAll(e => e.StartsWith(word[..(word.IndexOf('=') + 1)], StringComparison.Ordinal));
                        image.Env.Add(word);
                    }
                    Note(step.Word + " " + text);
                    break;
                case "LABEL":
                    foreach (var each in BuildParts(text))
                        if (each.Contains('=')) Label(image.Labels, each);
                        else throw Bad($"Syntax error - can't find = in \"{each}\". Must be of the form: name=value");
                    Note(step.Word + " " + text);
                    break;
                case "MAINTAINER" or "STOPSIGNAL": Note(step.Word + " " + text); break;
                case "SHELL" or "ONBUILD": throw new BuildStop($"the simulated server does not have {step.Word} in a Dockerfile") { Step = step };
                case "EXPOSE":
                    foreach (var port in BuildParts(text).Select(p => p.Split('/')[0]))
                        if (!int.TryParse(port, out _)) throw new BuildStop($"invalid containerPort: {port}") { Step = step };
                        else if (!image.Exposed.Contains(port)) image.Exposed.Add(port);
                    Note(step.Word + " " + text);
                    break;
                case "USER": image.User = BuildParts(text)[0]; Note("USER " + text); break;
                case "VOLUME": image.Volumes.AddRange((JsonWords(text) ?? BuildParts(text)).Where(v => !image.Volumes.Contains(v))); Note("VOLUME " + text); break;
                case "CMD": image.Command = JsonWords(text) ?? ["/bin/sh", "-c", text]; Note($"CMD {text}"); break;
                case "ENTRYPOINT":
                    (image.Entrypoint, image.Command) = (JsonWords(text) ?? ["/bin/sh", "-c", text], []);
                    Note($"ENTRYPOINT {text}");
                    break;
                case "HEALTHCHECK": image.Health = ReadHealth(text, Bad); Note("HEALTHCHECK " + text); break;
                case "WORKDIR":
                    var folder = text.Trim('"').StartsWith('/') ? text.Trim('"') : $"{image.WorkDir.TrimEnd('/')}/{text.Trim('"')}";
                    image.WorkDir = folder.Length > 1 ? folder.TrimEnd('/') : folder;
                    Layered(step, "WORKDIR " + text, "", (box, _) => box.Shell("/", image.Env).Execute(["mkdir", "-p", image.WorkDir], "", "root"));
                    break;
                case "COPY" or "ADD": CopyStep(step, text); break;
                case "RUN":
                    var line = step.Text;
                    while (line.StartsWith("--", StringComparison.Ordinal))
                    {
                        var option = line.Split(' ')[0];
                        if (!option.StartsWith("--mount=type=cache", StringComparison.Ordinal) && option is not ("--network=default" or "--network=host")) throw new BuildStop($"the simulated server does not have RUN {option.Split('=')[0]} of this kind") { Step = step };
                        line = line[option.Length..].TrimStart();
                    }
                    List<string> env = [.. image.Env, .. settings.Where(s => image.Setting(s.Key) is null).Select(s => $"{s.Key}={s.Value}")];
                    Layered(step, "RUN " + line, string.Join('\n', env), (box, heading) =>
                    {
                        var who = RunsAs(box.Inside, image.User);
                        if (!box.Inside.HasUser(who)) throw new BuildStop($"process \"/bin/sh -c {line}\" did not complete successfully: unable to find user {who}: no matching entries in passwd file") { Step = step, Heading = heading };
                        var command = JsonWords(line) ?? ["/bin/sh", "-c", line];
                        var ran = box.Shell(image.WorkDir, [.. env, "HOME=" + box.Inside.HomeOf(who)]).Execute(command, "", who);
                        if (ran.Code != 0) throw new BuildStop($"process \"{string.Join(' ', command)}\" did not complete successfully: exit code: {ran.Code}") { Step = step, Heading = heading, Output = ran.Mixed ?? ran.Output + ran.Error };
                        return ran;
                    });
                    break;
            }
        }
        image.Created = machine.Now;
        image.Size = Bytes(Bytes(ReadyImages.All.FirstOrDefault(i => i.Id == image.Base)?.Size ?? image.Size) + image.Layers.Sum(LayerSize));
        Name(image);
        return image;

        void Note(string what) => image.Steps.Add("\u001f" + what);

        // Runs a step that changes files, or takes what it did the last time when nothing it depends on has changed.
        void Layered(BuildStep step, string what, string dependsOn, Func<OpenBox, string, Result> run)
        {
            var heading = $"[{label}{++number}/{count}] {what}";
            var layer = SimMachine.Sha256($"{image.Base}\n{image.Layers.LastOrDefault()}\n{image.WorkDir}\n{image.User}\n{what}\n{dependsOn}");
            var done = machine.Files.ContainsKey(AccountsOf(layer));
            if (order.Fresh && done && step.Word == "RUN") { RemoveTree(machine, LayerFolder + layer); done = false; }
            if (done) log.Add(heading, [], cached: true);
            else
            {
                log.Now = heading;
                var box = Open(image, layer);
                var ran = run(box, heading);
                box.Keep();
                log.Add(heading, step.Word == "RUN" ? Lines(ran.Mixed ?? ran.Output + ran.Error) : []);
            }
            image.Layers.Add(layer);
            image.Steps.Add(layer + "\u001f" + what);
        }

        void CopyStep(BuildStep step, string text)
        {
            string? from = null, owner = null, mode = null;
            var words = JsonWords(text) ?? BuildParts(text);
            while (words.Count > 0 && words[0].StartsWith("--", StringComparison.Ordinal))
            {
                var (option, value) = (words[0].Split('=')[0], words[0][(words[0].IndexOf('=') + 1)..]);
                if (option == "--from" && step.Word == "COPY") from = value;
                else if (option == "--chown") owner = value;
                else if (option == "--chmod") mode = value;
                else if (option is not ("--link" or "--parents")) throw new BuildStop($"dockerfile parse error on line {step.Line}: unknown flag: {option}") { Step = step };
                words.RemoveAt(0);
            }
            if (words.Count < 2) throw new BuildStop($"dockerfile parse error on line {step.Line}: {step.Word} requires at least two arguments, but only one was provided. Destination could not be determined") { Step = step };
            if (step.Word == "ADD" && words[..^1].Exists(w => w.Contains("://", StringComparison.Ordinal) || w.EndsWith(".tar.gz", StringComparison.Ordinal) || w.EndsWith(".tar", StringComparison.Ordinal) || w.EndsWith(".tgz", StringComparison.Ordinal)))
                throw new BuildStop("the simulated server has ADD for files and folders only, as COPY does it") { Step = step };
            // The files come from the folder of the build, or from another image or stage.
            Dictionary<string, SimFile> source;
            var root = order.Context.TrimEnd('/');
            if (from is null)
                source = machine.Files.Where(f => ContainerInside.Under(f.Key, order.Context) && f.Key.Length > root.Length && !IsIgnored(ignored, f.Key[(root.Length + 1)..])).ToDictionary(f => f.Key[root.Length..], f => f.Value, StringComparer.Ordinal);
            else
            {
                var at = titles.IndexOf(from.ToLowerInvariant()) is >= 0 and var named ? named : int.TryParse(from, out var n) && n < stages.Count ? n : -1;
                var other = at >= 0 && at < stages.Count ? stages[at].Image : FindImage(from) ?? ReadyImages.Find(from) ?? throw new BuildStop($"failed to resolve source metadata for docker.io/library/{PlainName(from)}: pull access denied, repository does not exist or may require authorization") { Step = step };
                source = Open(other, "").Machine.Files;
            }
            var picked = new List<(string From, string To)>();
            var target = words[^1];
            var into = target.EndsWith('/') || target is "." or "./" || words.Count > 2;
            var destination = target.StartsWith('/') ? target : $"{image.WorkDir.TrimEnd('/')}/{target}";
            destination = new SimCommands(new SimMachine(machine.Clock) { Inside = new() { Image = image } }) { Cwd = "/" }.Full(destination);
            var what = $"{step.Word} {step.Text}";
            foreach (var word in words[..^1])
            {
                var plain = "/" + string.Join('/', word.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."));
                if (word.Split('/').Contains("..") && from is null) plain = "/" + string.Join('/', word.Split('/').Where(p => p is not (".." or "." or "")));
                var pattern = new Regex("\\A" + Regex.Escape(plain).Replace("\\*", "[^/]*").Replace("\\?", "[^/]") + "\\z", RegexOptions.None, SimMachine.LongestMatch);
                var found = plain == "/" ? ["/"] : source.Keys.Where(k => pattern.IsMatch(k)).Order(StringComparer.Ordinal).ToList();
                if (found.Count == 0)
                {
                    log.Broke = $"[{label}{number + 1}/{count}] {what}";
                    throw new BuildStop($"failed to compute cache key: failed to calculate checksum of ref {SimMachine.Sha256(what)[..25]}::{SimMachine.Sha256(plain)[..25]}: \"{plain}\": not found") { Step = step, Heading = $"[{label}{number + 1}/{count}] {what}" };
                }
                foreach (var one in found)
                    // A folder is copied by what is in it, a file by its name.
                    if (one == "/" || source[one].IsDirectory) picked.AddRange(source.Keys.Where(k => k != one && ContainerInside.Under(k, one)).Select(k => (k, destination.TrimEnd('/') + k[one.TrimEnd('/').Length..])));
                    else picked.Add((one, into || found.Count > 1 ? $"{destination.TrimEnd('/')}/{NameOf(one)}" : destination));
            }
            var content = string.Join('\n', picked.OrderBy(p => p.To, StringComparer.Ordinal).Select(p => $"{p.To} {source[p.From].Mode} {source[p.From].IsDirectory} {source[p.From].Content}"));
            Layered(step, what, content, (box, heading) =>
            {
                var (person, group) = ("root", "root");
                if (owner is not null)
                {
                    var parts = owner.Split(':', 2);
                    (person, group) = (box.Inside.UserNamed(parts[0]), parts.Length > 1 ? box.Inside.GroupNamed(parts[1]) : box.Inside.FirstGroup(box.Inside.UserNamed(parts[0])));
                    if (!box.Inside.HasUser(person)) throw new BuildStop($"unable to convert uid/gid chown string to host mapping: can't find uid for user {parts[0]}: no such user: {parts[0]}") { Step = step, Heading = heading };
                    if (!box.Inside.HasGroup(group)) throw new BuildStop($"unable to convert uid/gid chown string to host mapping: can't find gid for group {group}: no such group: {group}") { Step = step, Heading = heading };
                }
                if (into || picked.Exists(p => p.To != destination)) Folder(destination);
                foreach (var (at, to) in picked.OrderBy(p => p.To.Length))
                {
                    var file = source[at];
                    // An existing file with a name in the way of a folder, or a folder that is wanted as a file.
                    var place = box.Machine.Files.TryGetValue(to, out var there) && there.IsDirectory && !file.IsDirectory ? $"{to}/{NameOf(at)}" : to;
                    if (file.IsDirectory) { Folder(place); continue; }
                    Folder(Parent(place));
                    var copy = box.Machine.Files[place] = CopyOf(file);
                    (copy.Owner, copy.Group) = from is null || owner is not null ? (person, group) : ("root", "root");
                    if (mode is not null && Convert.ToInt32(mode, 8) is var bits) copy.Mode = bits;
                }
                return new Result("");

                void Folder(string path)
                {
                    if (box.Machine.Files.ContainsKey(path)) return;
                    Folder(Parent(path));
                    box.Machine.Files[path] = new SimFile { IsDirectory = true, Mode = SimMachine.Octal("755"), Owner = ContainerInside.Under(path, destination) ? person : "root", Group = ContainerInside.Under(path, destination) ? group : "root", Modified = machine.Now };
                }
            });
        }
    }

    private static ContainerHealth? ReadHealth(string text, Func<string, Exception> bad)
    {
        var retries = 3;
        while (text.StartsWith("--", StringComparison.Ordinal))
        {
            var option = text.Split(' ')[0].Split('=');
            if (option[0] is not ("--interval" or "--timeout" or "--start-period" or "--start-interval" or "--retries")) throw bad($"unknown flag: {option[0]}");
            if (option[0] == "--retries") retries = int.TryParse(option.ElementAtOrDefault(1), out var many) ? many : 3;
            text = text[text.Split(' ')[0].Length..].Trim();
        }
        if (text == "NONE") return null;
        if (!text.StartsWith("CMD", StringComparison.Ordinal)) throw bad($"Unknown type \"{text.Split(' ')[0]}\" in HEALTHCHECK (try CMD)");
        text = text[3..].Trim();
        return JsonWords(text) is { } words ? new(["CMD", .. words], retries) : new(["CMD-SHELL", text], retries);
    }

    // ---- .dockerignore -----------------------------------------------------------------------

    private List<(bool Keep, Regex Rule)> IgnoreRules(BuildOrder order, string user)
    {
        var rules = new List<(bool, Regex)>();
        foreach (var line in (Read(order.Context.TrimEnd('/') + "/.dockerignore", user).Content ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var keep = line[0] == '!';
            var rule = (keep ? line[1..] : line).Trim('/').Replace("./", "");
            rules.Add((keep, new Regex("\\A" + Regex.Escape(rule).Replace("\\*\\*/", "(.*/)?").Replace("\\*\\*", ".*").Replace("\\*", "[^/]*").Replace("\\?", "[^/]") + "(/.*)?\\z", RegexOptions.None, SimMachine.LongestMatch)));
        }
        return rules;
    }

    // The last rule that fits decides.
    private static bool IsIgnored(List<(bool Keep, Regex Rule)> rules, string path) => rules.LastOrDefault(r => r.Rule.IsMatch(path)) is { Rule: not null, Keep: false };

    // ---- what is printed ---------------------------------------------------------------------

    /// <summary>The progress of a build, as a terminal shows it at the end, or line by line for a script.</summary>
    private sealed class BuildLog(bool terminal)
    {
        private readonly StringBuilder _text = new();
        private int _count;
        /// <summary>The step that is running.</summary>
        public string? Now { get; set; }
        /// <summary>The step that could not even start.</summary>
        public string? Broke { get; set; }

        public void Add(string heading, List<string> lines, bool cached = false)
        {
            _count++;
            Now = null;
            if (terminal)
            {
                _text.Append($" => {(cached ? "CACHED " : "")}{(heading.Length > 96 ? heading[..95] + "…" : heading)}\n");
                return;
            }
            _text.Append($"#{_count} {heading}\n");
            foreach (var line in lines) _text.Append($"#{_count} {(heading.StartsWith('[') && !heading.StartsWith("[internal]", StringComparison.Ordinal) ? "0.300 " : "")}{line}\n");
            _text.Append(cached ? $"#{_count} CACHED\n\n" : $"#{_count} DONE 0.0s\n\n");
        }

        public string Finished() => terminal ? $"[+] Building 0.4s ({_count}/{_count}) FINISHED{"docker:default",60}\n{_text}" : _text.ToString();

        public string Broken()
        {
            var (now, count) = (Now ?? Broke, _count + 1);
            if (terminal) return $"[+] Building 0.4s ({_count}/{count}) FINISHED{"docker:default",60}\n{_text}{(now is null ? "" : $" => ERROR {now}\n")}";
            return _text + (now is null ? "" : $"#{count} {now}\n#{count} ERROR\n");
        }
    }

    [GeneratedRegex(@"\\\$|\$(?:\{(\w+)(?:(?<3>:-|:\+)(?<4>[^}]*))?\}|(?<2>[A-Za-z_]\w*))")]
    private static partial Regex BuildVariable();

    [GeneratedRegex(@"<<-?['""]?[A-Za-z_]+")]
    private static partial Regex HereText();

    [GeneratedRegex(@"\A[a-z0-9]+([._/-]+[a-z0-9]+)*(:[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?\z")]
    private static partial Regex ImageNameText();
}
