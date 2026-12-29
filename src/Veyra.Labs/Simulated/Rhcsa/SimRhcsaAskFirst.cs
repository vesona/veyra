namespace Veyra.Labs.Simulated;

/// <summary>
/// "rm -i", "cp -i" and "mv -i": each file is asked about before it is removed or replaced. On Rocky root's rm, cp and mv
/// are aliases for these. rm also asks an ordinary user about a file they may not write.
/// </summary>
public sealed partial class SimCommands
{
    private Result? AskFirst(string command, List<string> args, string stdin, string user)
    {
        if (_asking) return null;
        var letters = string.Concat(args.Where(a => a.Length > 1 && a[0] == '-' && a[1] != '-').Select(a => a[1..]));
        // The last of -i and -f counts, and so do cp and mv's -n.
        var asks = letters.LastIndexOf('i') is var i && i >= 0 && i > Math.Max(letters.LastIndexOf('f'), letters.LastIndexOf('n'));
        if (letters.Contains('f') && !asks || letters.Contains('t')) return null;
        if (!asks && (command != "rm" || user == "root" || !Interactive || Nesting > 0)) return null;
        // A job or a script has nobody to ask: only what is piped in answers, and nothing means no.
        if (Nesting > 0 && stdin.Length == 0) stdin = "\n";
        var recursive = letters.IndexOfAny(['r', 'R', 'a']) >= 0 || args.Contains("--recursive");
        var options = args.Where(a => a.Length > 1 && a[0] == '-').Select(a => a[1] == '-' ? a : "-" + a[1..].Replace("i", "")).Where(a => a.Length > 1).ToList();
        var names = args.Where(a => a.Length < 2 || a[0] != '-').ToList();
        if (names.Count < (command == "rm" ? 1 : 2)) return null;
        var asking = command == "rm" ? new AskList(RemovalSteps(names, options, recursive, asks, user)) : new AskList(ReplacingSteps(command, names, options, recursive));
        if (command != "rm" && !asking.Any(s => s.Question is not null)) return null;
        return Ask(asking, stdin, user, new Result(""));
    }

    // One thing to do, with the question it needs, or none when nothing would be lost. Told no, "Kept" is what stays.
    private sealed record AskStep(string? Question, List<string> Run, string Kept = "");

    private sealed class AskList(IEnumerable<AskStep> steps) : List<AskStep>(steps)
    {
        public int At { get; set; }
        public List<string> Kept { get; } = [];
    }

    private bool _asking;

    private Result Ask(AskList steps, string stdin, string user, Result so)
    {
        var answers = new Queue<string>(Lines(stdin));
        while (steps.At < steps.Count)
        {
            var step = steps[steps.At++];
            // A folder still holding something that was kept stays without a question, and so does what lies in a kept folder.
            if (steps.Kept.Any(k => k.StartsWith(step.Kept + "/", StringComparison.Ordinal) || step.Kept.StartsWith(k + "/", StringComparison.Ordinal))) continue;
            if (step.Question is not null && stdin.Length == 0)
            {
                Pending = new(step.Question, false, answer => Ask(steps, "", user, Answered(new Result(""), step, answer)));
                return so;
            }
            so = step.Question is null ? Add(so, Carry(step.Run))
                : Answered(so with { Error = so.Error + step.Question }, step, answers.TryDequeue(out var line) ? line : "");
        }
        return so;

        Result Answered(Result before, AskStep step, string answer)
        {
            if (answer.TrimStart().StartsWith("y", StringComparison.OrdinalIgnoreCase)) return step.Run.Count == 0 ? before : Add(before, Carry(step.Run));
            if (step.Kept.Length > 0) steps.Kept.Add(step.Kept);
            return before;
        }

        // What was agreed to is done without asking again.
        Result Carry(List<string> run)
        {
            _asking = true;
            try { return Execute(run, "", user); }
            finally { _asking = false; }
        }

        static Result Add(Result a, Result b) => new(a.Output + b.Output, Math.Max(a.Code, b.Code), a.Error + b.Error);
    }

    // Folders are asked about twice: before going into them, and before they are removed.
    private List<AskStep> RemovalSteps(List<string> names, List<string> options, bool recursive, bool asks, string user)
    {
        var steps = new List<AskStep>();
        foreach (var name in names) Walk(name.TrimEnd('/') is { Length: > 0 } plain && recursive ? plain : name);
        return steps;

        void Walk(string name)
        {
            var path = Full(name);
            List<string> run = ["rm", .. options, name];
            var there = machine.Files.TryGetValue(path, out var file) && Reachable(path, user);
            var folder = there && file!.IsDirectory && file.Link is null;
            var locked = there && file!.Link is null && user != "root" && !machine.Allows(file, user, 2);
            if (!there || folder && !recursive || !asks && !locked && !folder) { steps.Add(new(null, run)); return; }
            var question = asks || locked;
            var lockedText = locked ? "write-protected " : "";
            if (folder)
            {
                var children = Children(path).ToList();
                if (children.Count > 0 && question) steps.Add(new($"rm: descend into {lockedText}directory '{name}'? ", [], path));
                foreach (var child in children) Walk($"{name}/{child[(child.LastIndexOf('/') + 1)..]}");
                steps.Add(new(question ? $"rm: remove {lockedText}directory '{name}'? " : null, run, path));
                return;
            }
            var kind = file!.Link is not null ? "symbolic link" : file.Content.Length == 0 && file.Size == 0 ? "regular empty file" : "regular file";
            steps.Add(new($"rm: remove {lockedText}{kind} '{name}'? ", run, path));
        }
    }

    private List<AskStep> ReplacingSteps(string command, List<string> names, List<string> options, bool recursive)
    {
        var steps = new List<AskStep>();
        var destination = names[^1];
        var folder = machine.Files.GetValueOrDefault(Follow(Full(destination)))?.IsDirectory == true;
        foreach (var name in names.SkipLast(1))
        {
            var target = folder ? $"{destination.TrimEnd('/')}/{name.TrimEnd('/')[(name.TrimEnd('/').LastIndexOf('/') + 1)..]}" : destination;
            List<string> run = [command, .. options, name, destination];
            var source = Follow(Full(name));
            if (command == "cp" && recursive && machine.Files.TryGetValue(source, out var from) && from.IsDirectory)
            {
                // Everything new goes over first; each file that is there already is then a copy of its own.
                var replaced = machine.Files.Keys.Where(k => k.StartsWith(source + "/", StringComparison.Ordinal) && !machine.Files[k].IsDirectory
                    && machine.Files.TryGetValue(Follow(Full(target + k[source.Length..])), out var old) && !old.IsDirectory).Order(SimNameOrder.Instance).ToList();
                if (replaced.Count > 0 && !name.EndsWith("/.", StringComparison.Ordinal))
                {
                    steps.Add(new(null, [command, "-n", .. options, name, destination]));
                    steps.AddRange(replaced.Select(k => new AskStep($"cp: overwrite '{target}{k[source.Length..]}'? ", [command, .. options, name + k[source.Length..], target + k[source.Length..]])));
                    continue;
                }
            }
            var asks = machine.Files.TryGetValue(Full(target), out var file) && !file.IsDirectory && machine.Files.ContainsKey(source);
            steps.Add(new(asks ? $"{command}: overwrite '{target}'? " : null, run));
        }
        return steps;
    }
}
