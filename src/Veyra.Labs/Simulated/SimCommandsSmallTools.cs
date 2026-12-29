using System.Security.Cryptography;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>mktemp, realpath, paste and comm: small tools that scripts lean on.</summary>
public sealed partial class SimCommands
{
    private Result MkTemp(List<string> args, string user)
    {
        bool folder = false, quiet = false, inTemp = false;
        var parent = _variables.GetValueOrDefault("TMPDIR") is { Length: > 0 } set ? set : "/tmp";
        var templates = new List<string>();
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-d" or "--directory") folder = true;
            else if (args[i] is "-q" or "--quiet") quiet = true;
            else if (args[i] == "-t") inTemp = true;
            else if (args[i] == "-p" && i + 1 < args.Count) (parent, inTemp) = (args[++i], true);
            else if (args[i].StartsWith("--tmpdir", StringComparison.Ordinal))
                (parent, inTemp) = (args[i].Split('=', 2) is [_, var given] ? given : parent, true);
            else if (args[i].StartsWith('-')) return BadOption("mktemp", args[i].TrimStart('-').FirstOrDefault());
            else templates.Add(args[i]);
        if (templates.Count > 1) return Fail("mktemp: too many templates");

        var template = templates.Count == 1 ? templates[0] : "tmp.XXXXXXXXXX";
        if (templates.Count == 0 || inTemp) template = parent.TrimEnd('/') + "/" + template;
        var end = template.LastIndexOf('X') + 1;
        var start = end;
        while (start > 0 && template[start - 1] == 'X') start--;
        if (end - start < 3) return Fail($"mktemp: too few X's in template ‘{template}’");

        var name = template[..start] + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", end - start) + template[end..];
        var path = Full(name);
        lock (machine.Gate)
        {
            if (Write(path, "", user) is { } why)
                return Fail(quiet ? "" : $"mktemp: failed to create {(folder ? "directory" : "file")} via template ‘{template}’: {why}");
            // Only its owner may look in.
            var made = machine.Files[Follow(path)];
            made.IsDirectory = folder;
            made.Mode = SimMachine.Octal(folder ? "700" : "600");
        }
        return new Result(name + "\n");
    }

    private Result RealPath(List<string> args)
    {
        var mustExist = args.Contains("-e");
        var anything = args.Contains("-m");
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (names.Count == 0) return Missing("realpath", "missing operand");
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var name in names)
        {
            var target = Follow(Full(name));
            // Without -e or -m the last name may be missing, but the folders on the way must be there.
            var found = anything || (mustExist ? machine.Files.ContainsKey(target)
                : machine.Files.TryGetValue(Parent(target), out var above) && above.IsDirectory);
            if (found) output.Append(target).Append('\n');
            else errors.Append($"realpath: {name}: No such file or directory\n");
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result Paste(List<string> args, string stdin, string user)
    {
        var serial = false;
        var delimiters = "\t";
        var files = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length > 1 && a[0] == '-')
            {
                // -s and -d may be written together, as in -sd,.
                var at = 1;
                for (; at < a.Length && a[at] == 's'; at++) serial = true;
                if (at == a.Length) continue;
                if (a[at] != 'd') return BadOption("paste", a[at]);
                var list = at + 1 < a.Length ? a[(at + 1)..] : i + 1 < args.Count ? args[++i] : "";
                if (list.Length > 0) delimiters = list.Replace("\\t", "\t", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal);
            }
            else files.Add(a);
        }
        if (files.Count == 0) files.Add("-");

        // Each "-" takes its turn at the lines of standard input.
        var input = new Queue<string>(Lines(stdin));
        var sources = new List<Queue<string>>();
        foreach (var name in files)
        {
            if (name == "-") { sources.Add(input); continue; }
            var (content, error) = Read(Full(name), user);
            if (error is not null) return Fail($"paste: {name}: {error}");
            sources.Add(new Queue<string>(Lines(content!)));
        }

        var output = new StringBuilder();
        string Joined(IEnumerable<string> parts) =>
            parts.Select((part, n) => n == 0 ? part : delimiters[(n - 1) % delimiters.Length] + part).Aggregate(new StringBuilder(), (all, part) => all.Append(part)).ToString();
        if (serial)
            foreach (var source in sources)
            {
                output.Append(Joined(source.ToList())).Append('\n');
                source.Clear();
            }
        else
            while (sources.Exists(s => s.Count > 0))
                output.Append(Joined(sources.Select(s => s.Count > 0 ? s.Dequeue() : "").ToList())).Append('\n');
        return new Result(output.ToString());
    }

    private Result Comm(List<string> args, string stdin, string user)
    {
        var hidden = args.Where(a => a.Length > 1 && a[0] == '-').SelectMany(a => a[1..]).ToHashSet();
        var files = args.Where(a => !(a.Length > 1 && a[0] == '-')).ToList();
        if (hidden.FirstOrDefault(c => c is not ('1' or '2' or '3')) is var odd && odd != default) return BadOption("comm", odd);
        if (files.Count != 2) return Missing("comm", files.Count < 2 ? "missing operand" : $"extra operand ‘{files[2]}’");
        var sides = new List<List<string>>();
        foreach (var name in files)
        {
            var (content, error) = name == "-" ? (stdin, null) : Read(Full(name), user);
            if (error is not null) return Fail($"comm: {name}: {error}");
            sides.Add(Lines(content!));
        }

        var (left, right) = (sides[0], sides[1]);
        var output = new StringBuilder();
        // A column that is hidden takes no tab from the ones after it.
        void Say(char column, string line)
        {
            if (hidden.Contains(column)) return;
            for (var before = '1'; before < column; before++)
                if (!hidden.Contains(before)) output.Append('\t');
            output.Append(line).Append('\n');
        }
        for (int i = 0, j = 0; i < left.Count || j < right.Count;)
        {
            var order = i >= left.Count ? 1 : j >= right.Count ? -1 : string.CompareOrdinal(left[i], right[j]);
            if (order < 0) Say('1', left[i++]);
            else if (order > 0) Say('2', right[j++]);
            else { Say('3', left[i++]); j++; }
        }
        return new Result(output.ToString());
    }
}
