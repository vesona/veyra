using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>Shell scripts, and "if", loops and $(( )) at the prompt. A small part of bash, not all of it.</summary>
public sealed partial class SimCommands
{
    private abstract record Node;
    private sealed record Simple(string Text) : Node;
    private sealed record Choice(List<(List<Node> Condition, List<Node> Body)> Arms, List<Node> Otherwise) : Node;
    private sealed record Loop(string Name, string Words, List<Node> Body) : Node;

    private const int MostRounds = 1000, MostDeep = 20, MostCommands = 5000, MostNested = 8;

    // How many shells stand inside one another, and what they have run between them.
    private int Nesting { get; init; }
    private int[] Spent { get; init; } = [0];
    private bool _exiting, _sumFailed;

    /// <summary>Whether the last line run told its shell to end.</summary>
    internal bool Exited => _exiting;

    // A shell started from this one begins in the folder this one stands in,
    private SimCommands Child(string? user = null)
    {
        var child = new SimCommands(machine) { Interactive = false, Nesting = Nesting + 1, Spent = Spent, Cwd = Cwd, _mask = _mask, _softFiles = _softFiles, _hardFiles = _hardFiles };
        if (!machine.IsRhcsa) return child;
        // and with the umask set here.
        var runs = user ?? User;
        child._loginUser = runs;
        child.KeepMask(runs, Umask(runs));
        child.TakeEnvironment(Environment(runs));
        return child;
    }

    // What the shell or script that starts this one had exported.
    private void TakeEnvironment(IEnumerable<(string Name, string Value)> environment)
    {
        var given = environment.Where(v => v.Name is not ("PWD" or "OLDPWD" or "SHLVL" or "_" or "BASH_ARGV0")).ToList();
        SetVariables(given.Select(v => KeyValuePair.Create(v.Name, v.Value)), given.Select(v => v.Name));
    }

    private static readonly string[] Keywords = ["if", "then", "elif", "else", "fi", "for", "while", "until", "do", "done"];

    // What a line or a script has run up so far.
    private sealed class Outcome
    {
        public readonly StringBuilder Output = new(), Errors = new();
        public int Code, Rounds;
        public bool Stop, StopOnError;
    }

    /// <summary>
    /// A shell script: one command to a line or between semicolons, with variables, "if" and "for".
    /// </summary>
    internal Result RunScript(string script, string user)
    {
        var lines = script.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#').ToList();
        if (Nesting > MostNested) return Fail("The simulated server stops scripts that call one another this deep.", 2);
        if (lines.Any(Unrun))
            return Fail("The simulated server cannot run script arguments or ${name:...}. Write the values out in full.", 2);
        var outcome = new Outcome { StopOnError = lines.Any(l => l.StartsWith("set -e", StringComparison.Ordinal)) };
        return Compound([.. lines.SelectMany(Statements)], user, outcome, "sh: syntax error", script: true);
    }

    /// <summary>"bash FILE ...": a script file is run by the interpreter, which knows far more than the prompt does.</summary>
    private Result RunScriptFile(string shell, string file, List<string> arguments, string stdin, string user, string options = "")
    {
        var (body, unread) = Read(Full(file), user);
        if (unread is not null) return Fail($"{shell}: {file}: {unread}", 127);
        if (Nesting > MostNested) return Fail("The simulated server stops scripts that call one another this deep.", 2);
        // Named and given its arguments on the script's own first line, so that line numbers in messages stay right.
        // The practice server's scripts find the whole login environment, with what was exported.
        var environment = machine.IsRhcsa ? ShellEnvironment(user, all: false) : $"export HOME={Quote(HomeOf(user))} USER={Quote(user)}; ";
        var opening = $"BASH_ARGV0={Quote(file)}; {ShellNumbers(user)}{environment}set -- {string.Join(' ', arguments.Select(Quote))}; {options}";
        var host = new SimScriptHost(machine, Child(user), user, stdin, Spent) { Script = (file, body!), Opening = opening };
        var run = host.Run(opening + body);
        return new Result(run.Output, run.Code, Named(run.Error)) { Mixed = run.Error.Length > 0 ? Named(host.InOrder) : null };

        // bash puts the script's name, and the line, before what it says about a mistake.
        string Named(string said)
        {
            if (!machine.IsRhcsa) return said;
            var named = MistakeInLine().Replace(said, $"{file}: line $1: ");
            return MistakeInWriting().Replace(named, mistake =>
            {
                var written = mistake.Groups[2].Value;
                var at = body!.Split('\n').Index().Where(l => l.Item == written).Select(l => l.Index + 1).ToList();
                var start = at.Count == 1 ? $"{file}: line {at[0]}: " : $"{file}: ";
                return $"{start}{mistake.Groups[1].Value}\n{start}`{written}'";
            });
        }

        static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";
    }

    /// <summary>One step of a pipeline: a script file run in a folder, with what the runner tells it.</summary>
    internal Result RunStep(string shell, string file, string options, IEnumerable<KeyValuePair<string, string>> environment, string folder, string user)
    {
        SyncAccountFiles();
        Cwd = folder;
        return RunScriptFile(shell, file, [], "", user, string.Concat(environment.Select(e => $"export {e.Key}={ShellQuote(e.Value)}; ")) + options);
    }

    /// <summary>"bash -c TEXT NAME ARGUMENTS".</summary>
    /// <param name="flags">The letters written together with the c, as in -xc.</param>
    private Result ShellCommand(string shell, string flags, string text, List<string> given, string stdin, string user)
    {
        if (Nesting > MostNested) return Fail("The simulated server stops scripts that call one another this deep.", 2);
        var set = string.Concat(flags.Where("eux".Contains).Select(f => $"set -{f}; "));
        var name = shell[(shell.LastIndexOf('/') + 1)..];
        var opening = $"BASH_ARGV0={ShellQuote(given.Count > 0 ? given[0] : name)}; {ShellNumbers(user)}{ShellEnvironment(user, all: false)}set -- {string.Join(' ', given.Skip(1).Select(ShellQuote))}; {set}";
        var child = Child(user);
        // With i or l, bash reads the startup files before it runs the text.
        if (machine.IsRhcsa && flags.Contains('l')) child.KeepMask(user, machine.LoginUmask(user, Umask(user)));
        else if (machine.IsRhcsa && flags.Contains('i')) child.KeepMask(user, machine.PlainUmask(user, Umask(user)));
        var host = new SimScriptHost(machine, child, user, stdin, Spent) { Script = (name + ": -c", text), Opening = opening };
        var run = host.Run(opening + text);
        return new Result(run.Output, run.Code, run.Error) { Mixed = run.Error.Length > 0 ? host.InOrder : null };
    }

    /// <summary>
    /// Runs a script that is not a file on the server, with the interpreter: how a scripting task is set up and checked.
    /// </summary>
    public Result RunSource(string script, string user = "root")
    {
        lock (machine.Gate)
        {
            SyncAccountFiles();
            var run = new SimScriptHost(machine, Child(), user, "", [0]).Run(script);
            return new Result(run.Output, run.Code, run.Error);
        }
    }

    // "./check.sh": only a script, and only one that may be run.
    private Result? Script(string command, List<string> arguments, string stdin, string user)
    {
        var path = Follow(Full(command));
        if (!machine.Files.TryGetValue(path, out var file) || file.IsDirectory) return null;
        // Even root may run only a file that has a right to be run.
        if (!machine.Allows(file, user, 1) || (file.Mode & 0b001_001_001) == 0 || machine.IsRhcsa && machine.MountedWith(Follow(path), "noexec")) return Fail($"bash: {command}: Permission denied", 126);
        if (file.Content.StartsWith(SimMachine.ProgramStart, StringComparison.Ordinal)) return Execute([file.Content[SimMachine.ProgramStart.Length..], .. arguments], stdin, user);
        // With no "#!" line bash runs the file itself. A first line naming something else is not ours to run.
        var first = file.Content.Split('\n')[0];
        // That program may be missing: a slip in its name, or the end of a line as Windows writes it, which counts as part of the name.
        if (machine.IsRhcsa && first.StartsWith("#!", StringComparison.Ordinal) && first[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var interpreter, ..] && !HasProgram(interpreter))
            return Fail($"bash: {command}: cannot execute: required file not found", 127);
        if (first.StartsWith("#!", StringComparison.Ordinal) && !first.EndsWith("sh", StringComparison.Ordinal)) return null;
        return RunScriptFile("bash", command, arguments, stdin, user);
    }

    /// <summary>One command a running script asks for, in the folder the script stands in.</summary>
    internal Result ScriptCommand(List<string> words, string stdin, string user, string directory, IEnumerable<(string Name, string Value)>? environment = null, bool onTerminal = false)
    {
        Cwd = directory;
        if (environment is not null) TakeEnvironment(environment);
        // Only ls looks: on a terminal it writes columns, and quotes a name with a space.
        _toTerminal = onTerminal && words.Contains("ls");
        try { return Guarded(words, stdin, user); }
        finally { _toTerminal = false; }
    }

    [GeneratedRegex(@"(?m)^line (\d+): ")] private static partial Regex MistakeInLine();
    [GeneratedRegex(@"(?m)^(syntax error near unexpected token `.*')\n`(.*)'$")] private static partial Regex MistakeInWriting();

    private static bool IsCompound(string line) => Statements(line).Any(s => Keywords.Contains(FirstWord(s)));

    private static string FirstWord(string statement)
    {
        var end = statement.IndexOfAny([' ', '\t']);
        return end < 0 ? statement : statement[..end];
    }

    // Single quotes keep a "$1" for awk; anywhere else the shell would have to fill it in.
    private static bool Unrun(string line) => UnrunParameter().IsMatch(Quoted().Replace(line, "''"));

    /// <summary>The part of bash a statement needs that a shell line here does not have, or null.</summary>
    private static string? Lacking(string statement)
    {
        var bare = Quoted().Replace(statement, "''");
        return FirstWord(statement) is "case" or "select" or "function" ? FirstWord(statement)
            : statement.StartsWith("[[", StringComparison.Ordinal) ? "[[ ]]"
            : statement.StartsWith("((", StringComparison.Ordinal) ? "(( ))"
            : statement.StartsWith('(') ? "subshells in ( )"
            : FirstWord(statement) == "{" ? "groups in { }"
            : FunctionStart().IsMatch(bare) ? "functions"
            : HereDocument().IsMatch(bare) ? "here-documents (<<)"
            : bare.Contains("<(", StringComparison.Ordinal) ? "<( )"
            : null;
    }

    private Result Unsupported(string lacking)
    {
        _status = 2;
        return Fail($"The simulated server does not have {lacking} in a shell line. It has for, while, until, if, [ ] and $(( )).", 2);
    }

    /// <summary>Says what a plain line needs that is not here, rather than printing something a real shell would not.</summary>
    private Result? Refused(string line)
    {
        foreach (var statement in Statements(line))
            if ((Lacking(statement) ?? (ChangedParameter().IsMatch(Quoted().Replace(statement, "''")) ? "${name:...}" : null)) is { } lacking)
                return Unsupported(lacking);
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[A-Za-z_]\w*\s*\(\)")]
    private static partial System.Text.RegularExpressions.Regex FunctionStart();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<!<)<<(?!<)")]
    private static partial System.Text.RegularExpressions.Regex HereDocument();

    // ${#name}, ${name:-other} and the like, but not ${name}.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<!\\)\$\{(?!([A-Za-z_]\w*|\?)\})")]
    private static partial System.Text.RegularExpressions.Regex ChangedParameter();

    private Result Compound(List<string> statements, string user, Outcome outcome, string complaint, bool script)
    {
        // What is not here says so, rather than running on and giving a wrong answer.
        foreach (var statement in statements)
        {
            var text = statement;
            while (FirstWord(text) is "if" or "elif" or "then" or "do" or "else" or "!" && text.Length > FirstWord(text).Length)
                text = text[FirstWord(text).Length..].Trim();
            var lacking = Lacking(text) ?? (!script && Unrun(text) ? "${name:...}" : null);
            if (lacking is null && JoinedCompound().IsMatch(Quoted().Replace(statement, "''"))) lacking = "a loop or if after &&, ||, or for and if after |";
            if (lacking is null) continue;
            return Unsupported(lacking);
        }

        // "then echo yes" is the word "then" and a command after it.
        var words = new List<string>();
        foreach (var statement in statements)
        {
            var text = statement;
            while (FirstWord(text) is "then" or "do" or "else" && text.Length > FirstWord(text).Length)
            {
                words.Add(FirstWord(text));
                text = text[FirstWord(text).Length..].Trim();
            }
            if (text.Length > 0) words.Add(text);
        }

        var at = 0;
        string? problem = null;
        var nodes = Parse(words, ref at, [], 0, ref problem);
        if (problem is null && at < words.Count) problem = $"near \"{FirstWord(words[at])}\"";
        if (problem is not null)
        {
            _status = 2;
            return Fail(complaint + (problem.StartsWith(':') ? "" : " ") + problem, 2);
        }
        RunNodes(nodes, user, outcome, script);
        _status = outcome.Code;
        return new Result(outcome.Output.ToString(), outcome.Code, outcome.Errors.ToString());
    }

    private static List<Node> Parse(List<string> words, ref int at, string[] until, int depth, ref string? problem)
    {
        var nodes = new List<Node>();
        if (depth > MostDeep) problem = "too deeply nested";
        while (problem is null && at < words.Count)
        {
            var text = words[at];
            var first = FirstWord(text);
            if (until.Contains(first)) return nodes;
            var piped = "";
            if (PipedLoop().Match(text) is { Success: true } pipe)
            {
                piped = pipe.Groups["feed"].Value.Trim();
                words[at] = text = pipe.Groups["loop"].Value;
                first = FirstWord(text);
            }
            if (first == "if")
            {
                var arms = new List<(List<Node>, List<Node>)>();
                var otherwise = new List<Node>();
                words[at] = text[2..].Trim();
                if (words[at].Length == 0) at++;
                while (problem is null)
                {
                    var condition = Parse(words, ref at, ["then"], depth + 1, ref problem);
                    if (!Take(words, ref at, "then", ref problem)) break;
                    var body = Parse(words, ref at, ["elif", "else", "fi"], depth + 1, ref problem);
                    arms.Add((condition, body));
                    if (at < words.Count && FirstWord(words[at]) == "elif")
                    {
                        words[at] = words[at][4..].Trim();
                        if (words[at].Length == 0) at++;
                        continue;
                    }
                    if (at < words.Count && words[at] == "else")
                    {
                        at++;
                        otherwise = Parse(words, ref at, ["fi"], depth + 1, ref problem);
                    }
                    Take(words, ref at, "fi", ref problem);
                    break;
                }
                nodes.Add(new Choice(arms, otherwise));
            }
            else if (first == "for")
            {
                var head = text.Split((char[])[' ', '\t'], 4, StringSplitOptions.RemoveEmptyEntries);
                if (head.Length < 3 || Assigned(head[1] + "=") is null || head[2] != "in")
                {
                    problem = "near \"for\"";
                    break;
                }
                at++;
                if (!Take(words, ref at, "do", ref problem)) break;
                var body = Parse(words, ref at, ["done"], depth + 1, ref problem);
                Take(words, ref at, "done", ref problem);
                nodes.Add(new Loop(head[1], head.Length > 3 ? head[3] : "", body));
            }
            else if (first is "while" or "until")
            {
                words[at] = text[first.Length..].Trim();
                if (words[at].Length == 0) at++;
                var condition = Parse(words, ref at, ["do"], depth + 1, ref problem);
                if (!Take(words, ref at, "do", ref problem)) break;
                var body = Parse(words, ref at, ["done"], depth + 1, ref problem);
                // "done < file" gives the loop its input.
                var file = "";
                if (problem is null && at < words.Count && words[at].StartsWith("done", StringComparison.Ordinal)
                    && words[at][4..].Trim() is ['<', not '<', .. var named])
                {
                    file = named.ToString().Trim();
                    words[at] = "done";
                }
                Take(words, ref at, "done", ref problem);
                nodes.Add(new Repeat(condition, body, first == "until", file, piped));
            }
            else if (Keywords.Contains(first)) problem = $"near \"{first}\"";
            else
            {
                nodes.Add(new Simple(text));
                at++;
            }
        }
        return nodes;
    }

    // The word that must come next, on its own.
    private static bool Take(List<string> words, ref int at, string word, ref string? problem)
    {
        if (problem is not null) return false;
        if (at < words.Count && words[at] == word)
        {
            at++;
            return true;
        }
        problem = at < words.Count && FirstWord(words[at]) == word ? $"near \"{word}\": the simulated server cannot pipe or redirect after it"
            : at < words.Count ? $"near \"{FirstWord(words[at])}\"" : $": unexpected end of file (missing \"{word}\")";
        return false;
    }

    private void RunNodes(List<Node> nodes, string user, Outcome outcome, bool script, bool condition = false)
    {
        foreach (var node in nodes)
        {
            if (outcome.Stop || _exiting || _jump != Jump.None) return;
            switch (node)
            {
                case Simple simple:
                    if (script && simple.Text.StartsWith("set ", StringComparison.Ordinal)) break;
                    if (++Spent[0] > MostCommands)
                    {
                        outcome.Errors.Append("The simulated server stops a script that runs this many commands.\n");
                        outcome.Code = 1;
                        outcome.Stop = true;
                        return;
                    }
                    var result = Interpret(simple.Text, user);
                    outcome.Output.Append(result.Output);
                    outcome.Errors.Append(result.Error);
                    outcome.Code = result.Code;
                    // "set -e" does not stop for the command an "if" asks about.
                    if (result.Code != 0 && outcome.StopOnError && !condition) outcome.Stop = true;
                    break;
                case Choice choice:
                    var chosen = false;
                    foreach (var (test, body) in choice.Arms)
                    {
                        RunNodes(test, user, outcome, script, condition: true);
                        if (outcome.Code != 0) continue;
                        chosen = true;
                        RunNodes(body, user, outcome, script);
                        break;
                    }
                    if (!chosen)
                    {
                        outcome.Code = 0;
                        RunNodes(choice.Otherwise, user, outcome, script);
                    }
                    break;
                case Loop loop:
                    var earlier = _substitutionErrors.Length;
                    var values = Tokenize(loop.Words).Where(t => !t.Operator).SelectMany(t => Expand(t.Text, user))
                        // Only as many as could be run, or a few braces side by side fill the memory.
                        .Take(MostRounds + 1).ToList();
                    outcome.Errors.Append(_substitutionErrors.ToString(earlier, _substitutionErrors.Length - earlier));
                    _substitutionErrors.Length = earlier;
                    outcome.Code = 0;
                    _loops++;
                    foreach (var value in values)
                    {
                        if (outcome.Stop || _exiting || _jump == Jump.Break) break;
                        _jump = Jump.None;
                        if (++outcome.Rounds > MostRounds || outcome.Output.Length > 200_000)
                        {
                            outcome.Errors.Append(LoopStopped + "\n");
                            outcome.Code = 1;
                            outcome.Stop = true;
                            break;
                        }
                        _variables[loop.Name] = value;
                        RunNodes(loop.Body, user, outcome, script);
                    }
                    _loops--;
                    _jump = Jump.None;
                    break;
                case Repeat repeat:
                    RunRepeat(repeat, user, outcome, script);
                    break;
            }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(&&|\|)\s*(if|for)\s|(&&|\|\|)\s*(while|until)\s")]
    private static partial System.Text.RegularExpressions.Regex JoinedCompound();

    [System.Text.RegularExpressions.GeneratedRegex(@"'[^']*'")]
    private static partial System.Text.RegularExpressions.Regex Quoted();

    [System.Text.RegularExpressions.GeneratedRegex(@"\A(.*)\{([^{}]*,[^{}]*)\}(.*)\z")]
    private static partial System.Text.RegularExpressions.Regex Choices();

    // "{1..5}" in the list of a "for" counts from the one to the other.
    // A line split at its semicolons and line ends, leaving alone the ones inside quotes and $( ).
    private static IEnumerable<string> Statements(string line)
    {
        var from = 0;
        var depth = 0;
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\' && quote != '\'') i++;
            else if (quote != '\0') quote = c == quote ? '\0' : quote;
            else if (c is '"' or '\'' or '`') quote = c;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                var end = line.IndexOf('\n', i);
                yield return line[from..i].Trim();
                if (end < 0) yield break;
                from = end + 1;
                i = end;
            }
            else if (c is ';' or '\n' && depth <= 0)
            {
                var piece = line[from..i].Trim();
                if (piece.Length > 0) yield return piece;
                from = i + 1;
            }
        }
        if (from < line.Length && line[from..].Trim() is { Length: > 0 } last) yield return last;
    }

    /// <summary>The value of the sum inside $(( )): whole numbers, the usual operators and variables.</summary>
    private string Arithmetic(string expression, string user)
    {
        var at = 0;
        // Counted across brackets as well, so no line can run the whole app out of stack.
        var depth = 0;
        string? problem = null;
        string Next(params string[] operators)
        {
            while (at < expression.Length && char.IsWhiteSpace(expression[at])) at++;
            foreach (var op in operators)
                if (string.CompareOrdinal(expression, at, op, 0, op.Length) == 0)
                {
                    at += op.Length;
                    return op;
                }
            return "";
        }
        string[][] levels = [["||"], ["&&"], ["==", "!="], ["<=", ">=", "<", ">"], ["+", "-"], ["*", "/", "%"]];
        long Binary(int level)
        {
            if (level == levels.Length) return Unary();
            var left = Binary(level + 1);
            while (problem is null && Next(levels[level]) is { Length: > 0 } op)
            {
                var right = Binary(level + 1);
                if (op is "/" or "%" && right == 0)
                {
                    problem = "division by 0";
                    break;
                }
                left = op switch
                {
                    "||" => left != 0 || right != 0 ? 1 : 0,
                    "&&" => left != 0 && right != 0 ? 1 : 0,
                    "==" => left == right ? 1 : 0,
                    "!=" => left != right ? 1 : 0,
                    "<=" => left <= right ? 1 : 0,
                    ">=" => left >= right ? 1 : 0,
                    "<" => left < right ? 1 : 0,
                    ">" => left > right ? 1 : 0,
                    "+" => unchecked(left + right),
                    "-" => unchecked(left - right),
                    "*" => unchecked(left * right),
                    "/" => right == -1 ? unchecked(-left) : left / right,
                    _ => right == -1 ? 0 : left % right,
                };
            }
            return left;
        }
        long Unary()
        {
            if (depth > MostDeep) { problem ??= "expression too deeply nested"; return 0; }
            depth++;
            try { return Operand(); }
            finally { depth--; }
        }
        long Operand()
        {
            if (Next("-") != "") return unchecked(-Unary());
            if (Next("!") != "") return Unary() == 0 ? 1 : 0;
            if (Next("+") != "") return Unary();
            if (Next("(") != "")
            {
                var inside = Binary(0);
                if (Next(")") == "") problem ??= "missing `)'";
                return inside;
            }
            if (Next("$") != "" && at < expression.Length && expression[at] == '(')
            {
                // $(( )) inside a sum is a sum in brackets, and $( ) is a command that prints a number.
                if (at + 1 < expression.Length && expression[at + 1] == '(') return Operand();
                var from = at + 1;
                for (var open = 0; at < expression.Length; at++)
                    if (expression[at] == '(') open++;
                    else if (expression[at] == ')' && --open == 0) break;
                if (at == expression.Length) { problem ??= "missing `)'"; return 0; }
                return Number(Capture(expression[from..at++], user).Trim());
            }
            var braced = Next("{") != "";
            var start = at;
            while (at < expression.Length && (char.IsAsciiLetterOrDigit(expression[at]) || expression[at] is '_' or '?')) at++;
            var word = expression[start..at];
            if (braced) Next("}");
            if (word.Length == 0) { problem ??= "syntax error: operand expected"; return 0; }
            if (word.Length > 1 && word[0] == '0') { problem ??= $"{word}: octal and hexadecimal numbers are not supported here"; return 0; }
            return Number(char.IsAsciiDigit(word[0]) ? word : Value(word, user));
        }
        long Number(string text)
        {
            if (text.Length == 0) return 0;
            if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) return number;
            problem ??= $"{text}: syntax error in expression";
            return 0;
        }

        var value = Binary(0);
        if (problem is null && expression.AsSpan(at).Trim().Length > 0) problem = "syntax error in expression";
        if (problem is null) return value.ToString(CultureInfo.InvariantCulture);
        _sumFailed = true;
        _substitutionErrors.Append($"bash: {expression.Trim()}: {problem}\n");
        return "";
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\$[1-9@*]|\$\{(?!([A-Za-z_]\w*|\?)\})")]
    private static partial System.Text.RegularExpressions.Regex UnrunParameter();
}
