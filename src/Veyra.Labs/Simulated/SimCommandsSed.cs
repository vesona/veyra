using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>The sed command: its options and files. The script itself is read and run by <see cref="SedScript"/>.</summary>
public sealed partial class SimCommands
{
    private Result Sed(List<string> args, string stdin, string user)
    {
        bool quiet = false, extended = false, inPlace = false, apart = false, noMore = false, followLinks = false;
        var scripts = new List<string>();
        var files = new List<string>();
        string? backup = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (noMore || a.Length < 2 || a[0] != '-') { files.Add(a); continue; }
            if (a == "--") { noMore = true; continue; }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var (name, value) = a.Split('=', 2) is [var left, var right] ? (left, right) : (a, null);
                switch (name)
                {
                    case "--quiet" or "--silent": quiet = true; continue;
                    case "--regexp-extended": extended = true; continue;
                    case "--separate": apart = true; continue;
                    case "--in-place": (inPlace, backup) = (true, value); continue;
                    case "--follow-symlinks": followLinks = true; continue;
                    case "--posix" or "--unbuffered" or "--sandbox": continue;
                    case "--expression" or "--file":
                        value ??= i + 1 < args.Count ? args[++i] : null;
                        if (value is null) return Fail($"sed: option '{name}' requires an argument\n{SedUsage}");
                        if (name == "--expression") scripts.Add(value);
                        else if (ScriptFile(value) is { } missing) return missing;
                        continue;
                    default: return Fail($"sed: unrecognized option '{a}'\n{SedUsage}");
                }
            }
            // Short options may be written together, as in -ne. What follows -i is the ending of the copy it keeps.
            for (var j = 1; j < a.Length; j++)
            {
                var o = a[j];
                if (o == 'n') quiet = true;
                else if (o is 'E' or 'r') extended = true;
                else if (o == 's') apart = true;
                else if (o == 'u') continue;
                else if (o == 'i')
                {
                    (inPlace, backup) = (true, j + 1 < a.Length ? a[(j + 1)..] : null);
                    break;
                }
                else if (o is 'e' or 'f')
                {
                    var value = j + 1 < a.Length ? a[(j + 1)..] : i + 1 < args.Count ? args[++i] : null;
                    if (value is null) return Fail($"sed: option requires an argument -- '{o}'\n{SedUsage}");
                    if (o == 'e') scripts.Add(value);
                    else if (ScriptFile(value) is { } missing) return missing;
                    break;
                }
                else return Fail($"sed: invalid option -- '{o}'\n{SedUsage}");
            }
        }
        if (scripts.Count == 0)
        {
            if (files.Count == 0) return Fail(SedUsage);
            scripts.Add(files[0]);
            files.RemoveAt(0);
        }

        var script = new SedScript { Quiet = quiet, ReadFile = name => Read(Full(name), user).Content };
        if (script.Parse(scripts, extended) is { } problem) return Fail($"sed: {problem}");

        // Every file "w" names is made even when nothing is written to it.
        foreach (var name in script.Written.Keys)
            if (Write(Full(name), "", user) is { } no) return Fail($"sed: couldn't open file {name}: {no}", 4);

        var errors = new StringBuilder();
        var code = 0;
        var inputs = new List<(string Name, string Content)>();
        if (files.Count == 0) inputs.Add(("-", stdin));
        foreach (var name in files)
        {
            if (name == "-" && !inPlace) { inputs.Add((name, stdin)); continue; }
            var (content, error) = Read(Full(name), user);
            if (error == "Is a directory")
            {
                errors.Append(inPlace ? $"sed: couldn't edit {name}: not a regular file\n" : $"sed: couldn't read {name}: Is a directory\n".Replace("couldn't read", "read error on"));
                code = inPlace ? 4 : 2;
            }
            else if (error is not null) { errors.Append($"sed: can't read {name}: {error}\n"); code = 2; }
            else inputs.Add((name, content!));
        }

        var output = new StringBuilder();
        // Line numbers and $ run on across the files, unless each is edited where it is.
        if (!inPlace && !apart) output.Append(script.Run(inputs.ConvertAll(f => f.Content)));
        else
            foreach (var (name, content) in inputs)
            {
                if (script.Quitting) break;
                var edited = script.Run([content]);
                if (!inPlace) { output.Append(edited); continue; }
                var path = Full(name);
                // sed -i renames a new file over the old one, which a sticky folder such as /tmp allows only the owner.
                if (Stuck(path, user))
                    return Fail(backup is null ? $"sed: cannot rename {(name.LastIndexOf('/') is var slash and >= 0 ? name[..slash] : ".")}/sed{SimMachine.Sha256(path)[..6]}: Operation not permitted"
                        : $"sed: cannot rename {name}: Operation not permitted", 4);
                if (backup is not null && Write(Full(SedBackup(name, backup)), content, user) is { } unkept) return Fail($"sed: cannot rename {name}: {unkept}", 4);
                if (followLinks) path = Follow(path);
                if (RenameOver(path, edited, user) is { } why)
                    return Fail($"sed: couldn't open temporary file {(name.LastIndexOf('/') is var cut and >= 0 ? name[..cut] : ".")}/sed{SimMachine.Sha256(path)[..6]}: {why}", 4);
            }

        foreach (var (name, text) in script.Written)
            if (text.Length > 0 && Write(Full(name), text.ToString(), user) is { } why) return Fail($"sed: couldn't write to {name}: {why}", 4);
        errors.Append(script.Problem);
        return new Result(output.ToString(), script.Problem.Length > 0 ? 1 : script.ExitCode ?? code, errors.ToString());

        Result? ScriptFile(string name)
        {
            var (text, why) = name == "-" ? (stdin, null) : Read(Full(name), user);
            if (why is not null) return Fail($"sed: couldn't open file {name}: {why}");
            scripts.Add(text!.EndsWith('\n') ? text[..^1] : text);
            return null;
        }
    }

    private const string SedUsage = "Usage: sed [OPTION]... {script-only-if-no-other-script} [input-file]...";

    // "-i.bak" adds the ending, and a "*" in it stands for the file's own name.
    private static string SedBackup(string name, string ending)
    {
        if (!ending.Contains('*')) return name + ending;
        var slash = name.LastIndexOf('/') + 1;
        var kept = ending.Replace("*", name[slash..], StringComparison.Ordinal);
        return kept.Contains('/') ? kept : name[..slash] + kept;
    }
}
