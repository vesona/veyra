using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Lines the practice server's own prompt cannot read, such as a here-document, "case", a function or "source", run by
/// the same bash interpreter that runs script files. The folder, variables, functions, aliases and umask they leave
/// behind are handed back to the prompt, as they stay in a real shell.
/// </summary>
public sealed partial class SimCommands
{
    // Printed after a line, with what the shell looks like by then. No learner's output holds this character.
    private const string StateMark = "\u001Eveyra-shell\n";

    // Statements that need the whole shell although the prompt's own reader would not notice.
    private static readonly HashSet<string> ShellOnly = new(StringComparer.Ordinal)
        { "{", ".", "source", "let", "declare", "typeset", "readonly", "local", "mapfile", "readarray", "trap", "getopts", "shopt",
            "set", "shift", "exec", "eval", "time", "wait", "printf", "select" };

    // The definitions of the functions typed or sourced so far, and declarations a plain name and value cannot hold.
    private string _functions = "", _declarations = "";

    // "set" and "shopt" for what the learner changed, and the words "set -- A B" left in $1 and $2.
    private string _options = "", _parameters = "";

    /// <summary>What has been typed at the terminal, which "history" shows.</summary>
    internal IReadOnlyList<string> TypedLines { get; set; } = [];

    private Result HistoryCommand(List<string> args)
    {
        var last = args is [var number] && int.TryParse(number, out var n) && n >= 0 ? n : TypedLines.Count;
        var skip = Math.Max(0, TypedLines.Count - last);
        return new Result(string.Concat(TypedLines.Skip(skip).Select((h, i) => $"{skip + i + 1,5}  {h}\n")));
    }

    private Result? FullShell(string line, string user)
    {
        if (Nesting > 0 || !NeedsFullShell(line)) return null;
        // The umask is the machine's here, not the interpreter's, so a sourced file's umask is read on its own.
        if (Statements(line).FirstOrDefault(s => FirstWord(s) is "." or "source") is { } sourced
            && sourced.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var file, ..]) RhSource([file], user);

        return AtPrompt(line, user);
    }

    /// <summary>Runs lines in the interpreter as the shell at the prompt, and takes over what they leave behind.</summary>
    private Result AtPrompt(string line, string user)
    {
        var before = $"BASH_ARGV0=-bash; {ShellNumbers(user)}cd {ShellQuote(Cwd)}; {ShellEnvironment(user)}{_declarations}{_functions}{_parameters}{_options}\n";
        var after = $"\n{{ __code=$?; __set=$-; __fail=$(set +o | grep \" pipefail\"); set +xefu; }} 2>/dev/null\nprintf '%s' {ShellQuote(StateMark)}; pwd; declare -p; echo {ShellQuote(StateMark.TrimEnd())}; declare -f; "
            + $"echo {ShellQuote(StateMark.TrimEnd())}; echo \"set -- ${{@@Q}}\"; echo {ShellQuote(StateMark.TrimEnd())}; echo $__set; echo \"$__fail\"; shopt -p nullglob dotglob nocaseglob globstar failglob; exit $__code\n";
        var shell = Child(user);
        shell._aliases = _aliases;
        var host = new SimScriptHost(machine, shell, user, "", Spent) { AtTerminal = Interactive };
        var run = host.Run(before + (_lastJob.Length > 0 ? line.Replace("$!", _lastJob, StringComparison.Ordinal) : line) + after);
        _status = run.Code;
        if (shell._masks.TryGetValue(0, out var mask)) _masks[_logins.Count] = mask;

        var output = run.Output;
        var at = output.IndexOf(StateMark, StringComparison.Ordinal);
        if (at >= 0)
        {
            TakeState(output[(at + StateMark.Length)..], user);
            output = output[..at];
        }
        // At a prompt, bash names no line: only a script's messages do.
        var error = LineNamed().Replace(run.Error, "bash: ");
        var mixed = host.InOrder;
        var cut = mixed.IndexOf(StateMark, StringComparison.Ordinal);
        return new Result(output, run.Code, error) { Mixed = run.Error.Length > 0 ? LineNamed().Replace(cut >= 0 ? mixed[..cut] : mixed, "bash: ") : null };
    }

    // The other servers keep the prompt's own reader for what it already does, and its wording for mistakes. Only what
    // it would refuse or not know goes to the whole shell.
    private static readonly HashSet<string> BashWords = new(StringComparer.Ordinal)
        { "let", "declare", "typeset", "readonly", "local", "mapfile", "readarray", "trap", "getopts", "shopt", "set", "shift", "exec", "eval", "wait", "pushd", "popd" };

    private bool NeedsFullShell(string line)
    {
        var bare = Quoted().Replace(line, "''");
        return (_options.Length > 0 && !TakesTheTerminal(line)) || BashInput.HasHereDocument(line) || machine.IsRhcsa && ShellText.BeyondPrompt(line)
            || ChangedParameter().IsMatch(bare) || ArrayAssigned().IsMatch(bare) || PowerInArithmetic().IsMatch(bare) || !machine.IsRhcsa && JoinedCompound().IsMatch(bare)
            || Statements(line).Select(Bare).Any(s => Lacking(s) is not null || (machine.IsRhcsa ? ShellOnly : BashWords).Contains(FirstWord(s)) || s.StartsWith("for ((", StringComparison.Ordinal))
            || (_declarations.Length > 0 && Declared().Matches(_declarations).Any(d => Regex.IsMatch(line, $@"\b{d.Groups["name"].Value}\b", RegexOptions.None, SimMachine.LongestMatch)))
            || (_functions.Length > 0 && FunctionName().Matches(_functions).Any(f => Regex.IsMatch(line, $@"(?<![\w-]){Regex.Escape(f.Groups[1].Value)}(?![\w-])", RegexOptions.None, SimMachine.LongestMatch)));
    }

    [GeneratedRegex(@"\$\(\([^)]*\*\*")]
    private static partial Regex PowerInArithmetic();

    // "names=(one two)" and "names+=(three)".
    [GeneratedRegex(@"(?<![\w$])[A-Za-z_]\w*\+?=\(")]
    private static partial Regex ArrayAssigned();

    // Programs that ask questions or fill the screen only work from the prompt itself.
    private static bool TakesTheTerminal(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).SkipWhile(w => w is "sudo" || w.StartsWith('-') || Assigned(w) is not null).FirstOrDefault()
        is null or "vi" or "vim" or "nano" or "visudo" or "crontab" or "passwd" or "su" or "ssh" or "sftp" or "less" or "more" or "man" or "top" or "fdisk" or "parted" or "exit" or "logout" or "reboot";

    /// <summary>What bash keeps in variables of its own, which the interpreter leaves empty. RANDOM is one number for the whole script.</summary>
    private string ShellNumbers(string user) => $"PPID=1999; UID={Id(user)}; EUID=$UID; SECONDS=0; RANDOM={(machine.Now.Ticks / TimeSpan.TicksPerSecond * 7919 + 12345) % 32768}; ";

    // The command behind "if", "then", "!" and the like.
    private static string Bare(string statement)
    {
        while (FirstWord(statement) is "if" or "elif" or "then" or "do" or "else" or "while" or "until" or "!" && statement.Length > FirstWord(statement).Length)
            statement = statement[FirstWord(statement).Length..].Trim();
        return statement;
    }

    /// <summary>What a shell started from this prompt, or a script, finds set: the login's environment and what was exported.</summary>
    private string ShellEnvironment(string user, bool all = true)
    {
        // bash takes HOSTNAME from the running machine and does not pass it on.
        var text = new StringBuilder($"HOSTNAME={ShellQuote(RunningName())}; ");
        foreach (var (name, value) in Environment(user))
            if (name != "PWD" && (_underSudo || !_variables.ContainsKey(name))) text.Append($"export {name}={ShellQuote(value)}; ");
        if (_underSudo) return text.ToString();
        foreach (var (name, value) in _variables)
            if (_exported.Contains(name) || name == "PATH") text.Append($"export {name}={ShellQuote(value)}; ");
            else if (all) text.Append($"{name}={ShellQuote(value)}; ");
        return text.ToString();
    }

    // The folder, then "declare -p", then the functions, as the interpreter printed them.
    private void TakeState(string state, string user)
    {
        var parts = state.Split(StateMark, 4);
        var lines = parts[0].Split('\n', 2);
        if (lines[0].StartsWith('/') && lines[0] != Cwd) (_previous, Cwd) = (Cwd, lines[0]);
        _functions = parts.Length > 1 && parts[1].Trim().Length > 0 ? parts[1].TrimEnd('\n') + "\n" : "";

        if (parts.Length > 3)
        {
            var given = parts[2].Trim('\n');
            _parameters = given is "set --" or "set -- " or "" ? "" : given + "\n";
            var kept = parts[3].Split('\n');
            var letters = string.Concat(kept[0].Where("efux".Contains));
            // -x comes last, or the lines before the learner's own would be shown too.
            _options = string.Concat(kept.Skip(2).Where(l => l.StartsWith("shopt -s", StringComparison.Ordinal)).Select(l => l + "\n"))
                + (kept[1].StartsWith("set -o", StringComparison.Ordinal) ? "set -o pipefail\n" : "") + (letters.Length > 0 ? $"set -{letters}\n" : "");
        }

        var login = Environment(user).ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var declared = new StringBuilder();
        foreach (Match entry in Declared().Matches(lines.Length > 1 ? lines[1] : ""))
        {
            var (flags, name, value) = (entry.Groups["flags"].Value, entry.Groups["name"].Value, entry.Groups["value"].Value);
            if (ShellsOwn().IsMatch(name)) continue;
            if (flags.Contains('a') || flags.Contains('A') || flags.Contains('r') || flags.Contains('i') || value.StartsWith("$'", StringComparison.Ordinal))
            {
                declared.Append(entry.Value.TrimEnd('\n')).Append('\n');
                if (value.StartsWith('(') || value.StartsWith("$'", StringComparison.Ordinal)) { _variables.Remove(name); continue; }
            }
            var plain = value.Length > 1 ? Escaped().Replace(value[1..^1], "$1") : "";
            if (login.TryGetValue(name, out var original) && original == plain && !_variables.ContainsKey(name)) continue;
            seen.Add(name);
            _variables[name] = plain;
            if (flags.Contains('x')) _exported.Add(name); else _exported.Remove(name);
        }
        _declarations = declared.ToString();
        foreach (var gone in _variables.Keys.Where(n => !seen.Contains(n)).ToList())
        {
            _variables.Remove(gone);
            _exported.Remove(gone);
        }
    }

    private static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    [GeneratedRegex(@"^(?:bash: )?(?:line \d+: )", RegexOptions.Multiline)]
    private static partial Regex LineNamed();

    [GeneratedRegex(@"^([A-Za-z_][\w-]*) \(\)", RegexOptions.Multiline)]
    private static partial Regex FunctionName();

    // "declare -x NAME="value"", where the value may take several lines, or hold a list in ( ).
    [GeneratedRegex(@"^declare -(?<flags>\S+) (?<name>\w+)(?:=(?<value>\((?:""(?:\\.|[^""\\])*""|[^""()])*\)|""(?:\\.|[^""\\])*""|\$'(?:\\.|[^'\\])*'))?\n", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Declared();

    [GeneratedRegex(@"\\([""$`\\])")]
    private static partial Regex Escaped();

    // Names the interpreter sets by itself.
    [GeneratedRegex(@"\A(?:BASH\w*|SHELLOPTS|SHLVL|DIRSTACK|PIPESTATUS|FUNCNAME|LINENO|OLDPWD|PWD|PPID|UID|EUID|GROUPS|IFS|OPTIND|OPTERR|OPTARG|RANDOM|SRANDOM|SECONDS|EPOCH\w*|HOSTNAME|HOSTTYPE|MACHTYPE|OSTYPE|PS4|TERM|_|__code|__set|__fail)\z")]
    private static partial Regex ShellsOwn();
}
