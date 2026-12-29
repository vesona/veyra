namespace Veyra.Labs.Simulated;

/// <summary>"rm -i", "cp -i" and "mv -i": each file is asked about before it is removed or replaced.</summary>
public sealed partial class SimCommands
{
    // Not for whole folders, which keep the general behaviour.
    private Result? AskFirst(string command, List<string> args, string stdin, string user)
    {
        var letters = string.Concat(args.Where(a => a.Length > 1 && a[0] == '-' && a[1] != '-').Select(a => a[1..]));
        if (!letters.Contains('i') || letters.IndexOfAny(['f', 'r', 'R', 'a', 't', 'n']) >= 0) return null;
        // A job or a script has nobody to ask: only what is piped in answers, and nothing means no.
        if (Nesting > 0 && stdin.Length == 0) stdin = "\n";
        var options = args.Where(a => a.Length > 1 && a[0] == '-').Select(a => a[1] == '-' ? a : "-" + a[1..].Replace("i", ""))
            .Where(a => a.Length > 1).ToList();
        var names = args.Where(a => a.Length < 2 || a[0] != '-').ToList();
        if (names.Count < (command == "rm" ? 1 : 2)) return null;

        // Each file with the question it needs, or none when nothing would be lost.
        var steps = new List<(string? Question, List<string> Run)>();
        var destination = command == "rm" ? null : names[^1];
        foreach (var name in command == "rm" ? names : names.SkipLast(1))
        {
            var target = name;
            if (destination is not null)
            {
                var folder = machine.Files.GetValueOrDefault(Follow(Full(destination)))?.IsDirectory == true;
                target = folder ? $"{destination.TrimEnd('/')}/{name[(name.LastIndexOf('/') + 1)..]}" : destination;
            }
            var asks = machine.Files.TryGetValue(Full(target), out var file) && !file.IsDirectory;
            var question = !asks ? null : command != "rm" ? $"{command}: overwrite '{target}'? "
                : $"rm: remove {(file!.Link is not null ? "symbolic link" : file.Content.Length == 0 && file.Size == 0 ? "regular empty file" : "regular file")} '{name}'? ";
            List<string> run = destination is null ? [command, .. options, name] : [command, .. options, name, destination];
            steps.Add((question, run));
        }
        var answers = new Queue<string>(Lines(stdin));
        return Next(0, new Result(""));

        Result Next(int at, Result so)
        {
            for (; at < steps.Count; at++)
            {
                var (question, run) = steps[at];
                if (question is not null && stdin.Length == 0)
                {
                    var current = at;
                    Pending = new(question, false, answer => Next(current + 1, Answered(so with { Output = "", Error = "" }, steps[current].Run, answer)));
                    return so;
                }
                so = question is null ? Add(so, Execute(run, "", user))
                    : Answered(so with { Error = so.Error + question }, run, answers.TryDequeue(out var line) ? line : "");
            }
            return so;
        }

        Result Answered(Result so, List<string> run, string answer) =>
            answer.TrimStart().StartsWith("y", StringComparison.OrdinalIgnoreCase) ? Add(so, Execute(run, "", user)) : so;

        static Result Add(Result a, Result b) => new(a.Output + b.Output, Math.Max(a.Code, b.Code), a.Error + b.Error);
    }
}
