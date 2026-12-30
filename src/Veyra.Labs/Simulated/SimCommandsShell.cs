using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>What the shell does around a command: redirection, variables and file name patterns.</summary>
public sealed partial class SimCommands
{
    private enum Sink { Out, Error, File }

    private sealed record Stream(Sink Sink, string Path = "", bool Append = false);

    /// <summary>One command of a pipeline, with its redirections applied from left to right.</summary>
    private Result Guarded(List<string> args, string stdin, string user)
    {
        try
        {
            return Execute(args, stdin, user);
        }
#pragma warning disable CA1031 // A fault in one command is that command's error; the rest of the line still runs.
        catch (Exception fault)
#pragma warning restore CA1031
        {
            var name = args.Count > 1 && args[0] == "sudo" ? args[1] : args.Count > 0 ? args[0] : "bash";
            return Fail(Explain(name, fault), 2);
        }
    }

    private Result Stage(List<Token> tokens, string stdin, string user, bool piped = false)
    {
        var args = new List<string>();
        var output = new Stream(Sink.Out);
        var error = new Stream(Sink.Error);
        var opened = new List<(string Path, bool Append)>();
        var assignments = new List<(string Name, string Value)>();
        // What a $( ) on this command complains of is shown with the command's own complaints.
        var earlier = _substitutionErrors.Length;
        var substituted = tokens.Any(t => RunsCommand(t.Text));
        _sumFailed = false;
        var fromFile = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.Operator)
            {
                if (args.Count == 0 && Assigned(token.Text) is { } variable)
                    assignments.Add((variable, Whole(token.Text[(variable.Length + 1)..], user)));
                else args.AddRange(Expand(token.Text, user));
                continue;
            }
            var op = token.Text;
            if (op is ">&1" or "2>&2") continue;
            if (op == ">&2") { output = error; continue; }
            if (op == "2>&1") { error = output; continue; }
            if (op == "<<<") { stdin = Whole(tokens[++i].Text, user) + "\n"; continue; }
            var names = Expand(tokens[++i].Text, user);
            if (names.Count != 1) return Fail($"bash: {Show(tokens[i].Text)}: ambiguous redirect");
            var name = names[0];
            var path = Full(name);
            if (op == "<")
            {
                var (content, why) = path == "/dev/null" ? ("", null) : Read(path, user);
                if (why is not null) return Fail($"bash: {name}: {why}");
                (stdin, fromFile) = (content!, true);
                continue;
            }
            // The redirection belongs to the calling shell, so sudo does not elevate it, and it is opened before the command runs.
            var append = op.EndsWith(">>", StringComparison.Ordinal);
            if (CannotWrite(path, user, append) is { } refused) return Fail($"bash: {name}: {refused}");
            if (_noclobber && !append && path != "/dev/null" && machine.Files.ContainsKey(Follow(path))) return Fail($"bash: {name}: cannot overwrite existing file");
            opened.Add((path, append));
            var target = new Stream(Sink.File, path, append);
            if (op.StartsWith('&')) output = error = target;
            else if (op.StartsWith('2')) error = target;
            else output = target;
        }
        // "\\cp" and "'cp'" mean the program itself, not its alias.
        if (machine.IsRhcsa && !tokens.FirstOrDefault(t => !t.Operator && Assigned(t.Text) is null).Quoted) ExpandAlias(args);
        // Every file named is made, or emptied unless it is appended to, before the command runs.
        foreach (var (path, append) in opened)
            if (path == "/dev/null") continue;
            else if (!append) Write(path, "", user);
            else if (!machine.Files.ContainsKey(Follow(path))) Write(path, "", user, append: true);

        // NAME=value on its own sets a variable; before a command it is only for that command.
        if (args.Count == 0)
            foreach (var (name, value) in assignments)
                if (value.Length <= 100_000) _variables[name] = value;
                else _substitutionErrors.Append("bash: the simulated server stops a value this long\n");

        _ifs = assignments.Where(a => a.Item1 == "IFS").Select(a => a.Item2).LastOrDefault();
        _toTerminal = Interactive && !piped && output.Sink == Sink.Out && _substitutions == 0;
        // As bash, a command whose sum could not be worked out is not run.
        _inputIsFile = fromFile;
        var result = _sumFailed ? new Result("", 1) : args.Count == 0 ? new Result("") : WithVariables(assignments, () => Guarded(args, stdin, user));
        _inputIsFile = false;
        _toTerminal = false;
        if (output.Sink == Sink.File && _substitutions == 0 && Pending is { } asking) Pending = PrintingTo(output.Path, asking, user);
        if (machine.IsRhcsa && args.Count > 0) result = AsLoginShell(args, result);
        if (args.Count == 0 && substituted) result = result with { Code = _status };
        var shown = new StringBuilder();
        var complaints = new StringBuilder();
        var files = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        void Send(Stream to, string text)
        {
            if (to.Sink == Sink.Out) shown.Append(text);
            else if (to.Sink == Sink.Error) complaints.Append(text);
            else
            {
                if (!files.TryGetValue(to.Path, out var file)) files[to.Path] = file = new StringBuilder();
                file.Append(text);
            }
        }
        if (_substitutions == 0 || _substitutionErrors.Length > earlier)
        {
            complaints.Append(_substitutionErrors.ToString(earlier, _substitutionErrors.Length - earlier));
            _substitutionErrors.Length = earlier;
        }
        // "> log 2>&1": both streams in one place, in the order they were printed.
        if (output == error && result.Mixed is { } both) result = result with { Output = both, Error = "", Mixed = null };
        // At the terminal a script's two streams come in the order it printed them, so that a "+" line of set -x leads its output.
        string? inOrder = null;
        if (result.Mixed is { } mixed && Interactive && !piped && _substitutions == 0 && output.Sink == Sink.Out && error.Sink != Sink.File)
        {
            if (error.Sink == Sink.Out) result = result with { Output = mixed, Error = "" };
            else inOrder = complaints + mixed;
        }
        Send(error, result.Error);
        Send(output, result.Output);
        var code = result.Code;
        foreach (var (path, text) in files)
        {
            if (text.Length == 0 || Write(path, text.ToString(), user, append: true) is not { } why) continue;
            complaints.Append($"bash: {path}: {why}\n");
            code = 1;
        }
        return new Result(shown.ToString(), code, complaints.ToString()) { Mixed = inOrder };
    }

    // A command that first asks, such as ssh for a password, prints what comes after the answer to the file it was sent to.
    private Asking PrintingTo(string path, Asking asking, string user) => asking with
    {
        Answer = line =>
        {
            _toTerminal = false;
            var result = asking.Answer(line);
            if (Pending is { } next) Pending = PrintingTo(path, next, user);
            if (path != "/dev/null" && result.Output.Length > 0) Write(path, result.Output, user, append: true);
            return result with { Output = "" };
        },
    };

    private string? CannotWrite(string path, string user, bool append = false)
    {
        if (path == "/dev/null") return null;
        path = Follow(path);
        if (machine.IsRhcsa && machine.MountedWith(path, "ro")) return "Read-only file system";
        if (machine.Files.TryGetValue(path, out var file))
            return file.IsDirectory ? "Is a directory" : !Reachable(path, user) || !machine.Allows(file, user, 2) ? "Permission denied"
                : file.Attributes.Contains('i') || (!append && file.Attributes.Contains('a')) ? "Operation not permitted" : null;
        if (!machine.Files.TryGetValue(Parent(path), out var dir)) return "No such file or directory";
        if (!dir.IsDirectory) return "Not a directory";
        return !Reachable(path, user) || !machine.Allows(dir, user, 2) ? "Permission denied" : null;
    }

    // Runs a command with variables that are only there for it, as "NAME=value command" and env do.
    private Result WithVariables(IReadOnlyList<(string Name, string Value)> given, Func<Result> run)
    {
        if (given.Count == 0) return run();
        var before = given.Select(g => g.Name).Distinct().Select(n => (Name: n, Value: _variables.GetValueOrDefault(n), Exported: _exported.Contains(n))).ToList();
        foreach (var (name, value) in given) { _variables[name] = value; _exported.Add(name); }
        try { return run(); }
        finally
        {
            foreach (var (name, value, exported) in before)
            {
                if (value is null) _variables.Remove(name); else _variables[name] = value;
                if (!exported) _exported.Remove(name);
            }
        }
    }

    private string HomeOf(string user) => machine.Inside is { } box ? box.HomeOf(user) : machine.IsRhcsa ? machine.HomeDirOf(user) : user == "root" ? "/root" : $"/home/{user}";

    /// <summary>The environment of a login shell on the simulated server.</summary>
    private List<(string Name, string Value)> Environment(string user) => machine.IsRhcsa ? PracticeEnvironment(user) :
    [
        .. new[]
        {
            ("SHELL", "/bin/bash"), ("PWD", NamedCwd), ("LOGNAME", user), ("HOME", HomeOf(user)), ("LANG", "C.UTF-8"), ("TERM", "xterm-256color"), ("USER", user),
            ("PATH", "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"),
        }.Where(v => !(_exported.Contains(v.Item1) && _variables.ContainsKey(v.Item1))),
        .. _exported.Where(_variables.ContainsKey).Order(StringComparer.Ordinal).Select(n => (n, _variables[n])),
    ];

    // As above for the practice server, where a variable the learner exported takes the place of the login's own.
    private List<(string Name, string Value)> PracticeEnvironment(string user)
    {
        var home = HomeOf(user);
        var path = JobPath ?? (_underSudo ? SudoPath
            : $"{home}/.local/bin:{home}/bin:" + (user == "root" ? "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin" : "/usr/local/bin:/usr/bin:/usr/local/sbin:/usr/sbin"));
        List<(string Name, string Value)> login =
        [
            ("SHELL", "/bin/bash"), ("PWD", NamedCwd), ("LOGNAME", user), ("HOME", home), ("LANG", "en_US.UTF-8"), ("TERM", "xterm-256color"), ("USER", user), ("PATH", path),
        ];
        if (_underSudo)
            return [.. login.Where(v => _sudoGiven.All(g => g.Name != v.Name)), .. _sudoGiven, ("SUDO_COMMAND", ""), ("SUDO_USER", User), ("SUDO_UID", Id(User).ToString(CultureInfo.InvariantCulture)), ("SUDO_GID", Id(User).ToString(CultureInfo.InvariantCulture))];
        return
        [
            .. login.Select(v => (v.Name, _variables.GetValueOrDefault(v.Name) ?? v.Value)),
            .. _exported.Where(n => _variables.ContainsKey(n) && login.All(v => v.Name != n)).Order(StringComparer.Ordinal).Select(n => (n, _variables[n])),
        ];
    }

    private string Value(string name, string user) => name switch
    {
        "?" => _status.ToString(CultureInfo.InvariantCulture),
        "$" => "2001",
        "!" => _lastJob,
        "0" => "-bash",
        "#" => "0",
        "HOSTNAME" => machine.IsRhcsa ? RunningName() : machine.Name,
        "UID" or "EUID" => Id(user).ToString(CultureInfo.InvariantCulture),
        // As in bash, a variable nobody set is empty.
        _ => _variables.GetValueOrDefault(name) ?? Environment(user).FirstOrDefault(v => v.Name == name).Value ?? "",
    };

    /// <summary>The word as it was typed, for messages.</summary>
    private static string Show(string word) =>
        Regex.Replace(word.Replace(SplitVarMark, VarMark), $"{VarMark}([^{VarEnd}]*){VarEnd}", "$$$1").Replace(StarMark, '*').Replace(AnyMark, '?').Replace(SetMark, '[').Replace(HomeMark, '~');

    /// <summary>Whether a word names files by pattern: an unquoted *, ? or a closed [set].</summary>
    private static bool IsPattern(string word)
    {
        if (word.Contains(StarMark) || word.Contains(AnyMark)) return true;
        var open = word.IndexOf(SetMark);
        return open >= 0 && open + 2 < word.Length && word.IndexOf(']', open + 2) >= 0;
    }

    private static Regex Pattern(string part)
    {
        var expression = new StringBuilder(@"\A");
        for (var i = 0; i < part.Length; i++)
        {
            var c = part[i];
            var close = c == SetMark && i + 2 < part.Length ? part.IndexOf(']', i + 2) : -1;
            if (close > 0)
            {
                var set = part[(i + 1)..close].Replace(SetMark, '[');
                var negated = set[0] is '!' or '^';
                expression.Append(negated ? "[^" : "[").Append(set[(negated ? 1 : 0)..].Replace(@"\", @"\\").Replace("[", @"\[")).Append(']');
                i = close;
            }
            else expression.Append(c == StarMark ? ".*" : c == AnyMark ? "." : Regex.Escape(c == SetMark ? "[" : c.ToString()));
        }
        return new(expression.Append(@"\z").ToString(), RegexOptions.Singleline, SimMachine.LongestMatch);
    }

    // "~" is your own home and "~name" somebody else's. A name nobody has stays as it was typed.
    private string HomeFolder(string word, string user)
    {
        var slash = word.IndexOf('/');
        var name = slash < 0 ? word[1..] : word[1..slash];
        var rest = slash < 0 ? "" : word[slash..];
        if (name.Length == 0) return HomeOf(user) + rest;
        return machine.IsRhcsa && machine.UserExists(name) ? machine.HomeDirOf(name) + rest : "~" + word[1..];
    }

    // A word that stays one word and names no files, as after NAME= and <<<.
    private string Whole(string word, string user)
    {
        var plain = word.Replace(SubMark, QuotedSubMark).Replace(SplitVarMark, VarMark);
        if (plain.Contains(QuotedSubMark)) plain = Substitute(plain, user, split: false);
        return string.Concat(Expand(plain.Replace(StarMark, '*').Replace(AnyMark, '?').Replace(SetMark, '['), user));
    }

    /// <summary>Fills in the variables and ~ of a word, then matches any unquoted * or ? against the files.</summary>
    private List<string> Expand(string word, string user)
    {
        if (word.Contains(SubMark) || word.Contains(QuotedSubMark))
        {
            var filled = Substitute(word, user, split: true);
            // "$(command)" is one word, also when the command printed nothing.
            if (!word.Contains(SubMark) && filled.Length == 0) return [""];
            return [.. filled.Split(FieldBreak, StringSplitOptions.RemoveEmptyEntries).SelectMany(part => Expand(part, user))];
        }

        if (word.Contains(SplitVarMark))
        {
            var filled = Regex.Replace(word, $"{SplitVarMark}([^{VarEnd}]*){VarEnd}",
                m => string.Join(FieldBreak, Unmarked(Value(m.Groups[1].Value, user))
                    .Replace('*', StarMark).Replace('?', AnyMark).Replace('[', SetMark).Split((char[])[' ', '\t', '\n'])));
            return [.. filled.Split(FieldBreak, StringSplitOptions.RemoveEmptyEntries).SelectMany(part => Expand(part, user))];
        }

        word = Regex.Replace(word, $"{VarMark}([^{VarEnd}]*){VarEnd}", m => Unmarked(Value(m.Groups[1].Value, user)));
        if (word.StartsWith(HomeMark)) word = HomeFolder(word, user);
        if (!IsPattern(word)) return [word.Replace(SetMark, '[')];
        var found = new List<string> { word.StartsWith('/') ? "/" : "" };
        foreach (var part in word.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = new List<string>();
            foreach (var prefix in found)
            {
                var joined = prefix.Length == 0 || prefix.EndsWith('/') ? prefix : prefix + "/";
                if (!IsPattern(part)) { next.Add(joined + part.Replace(SetMark, '[')); continue; }
                var folder = Follow(Full(prefix.Length == 0 ? "." : prefix));
                // A folder the shell may not read matches nothing.
                if (!machine.Files.TryGetValue(folder, out var dir) || !dir.IsDirectory || !machine.Allows(dir, user, 4) || !Reachable(folder, user)) continue;
                var pattern = Pattern(part);
                // Hidden names only match a pattern that starts with a dot.
                next.AddRange(Children(folder).Select(p => p[(p.LastIndexOf('/') + 1)..])
                    .Where(n => (part.StartsWith('.') || !n.StartsWith('.')) && pattern.IsMatch(n)).Select(n => joined + n));
            }
            found = next;
        }
        found = word.EndsWith('/')
            ? found.Where(f => machine.Files.TryGetValue(Follow(Full(f)), out var d) && d.IsDirectory).Select(f => f + "/").ToList()
            : found.Where(f => machine.Files.ContainsKey(Full(f))).ToList();
        // With no match, bash hands the pattern on as it was typed.
        return found.Count == 0 ? [word.Replace(StarMark, '*').Replace(AnyMark, '?').Replace(SetMark, '[')] : found;
    }
}
