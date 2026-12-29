using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>What a running awk program asks of the server it stands on.</summary>
internal sealed class AwkWorld
{
    /// <summary>A file's text, or the reason it cannot be read.</summary>
    public required Func<string, (string? Text, string? Problem)> ReadFile { get; init; }
    /// <summary>Writes a file, over what it holds or behind it, and gives the reason when it cannot.</summary>
    public required Func<string, string, bool, string?> WriteFile { get; init; }
    /// <summary>Runs a command line with the text as its input.</summary>
    public required Func<string, string, SimCommands.Result> Shell { get; init; }
    /// <summary>A moment in seconds written by a strftime format, in UTC when asked.</summary>
    public required Func<string, long, bool, string> Time { get; init; }
    public required long Now { get; init; }
    public required TimeSpan Zone { get; init; }
    public required string Input { get; init; }
    public required IEnumerable<(string Name, string Value)> Environment { get; init; }
}

/// <summary>Runs an awk program that has been read: rules over the records, statements and output.</summary>
internal sealed partial class AwkRunner
{
    private const int MostSteps = 2_000_000, MostOutput = 1_000_000, MostFields = 100_000;

    private enum Flow { On, Break, Continue, Next, NextFile, Exit, Return }

    // "next" and "exit" inside a function have to leave the expression that called it as well.
    private sealed class Leave(Flow flow) : Exception
    {
        public Flow Flow { get; } = flow;
    }

    // Where print sends its text: a file or a command.
    private sealed class Sink(string how)
    {
        public string How { get; } = how;
        public StringBuilder Text { get; } = new();
    }

    private readonly AwkProgram _program;
    private readonly AwkWorld _world;
    private readonly bool _gawk;
    private readonly Dictionary<string, AwkCell> _globals = new(StringComparer.Ordinal);
    private Dictionary<string, AwkCell>? _locals;
    private readonly HashSet<AwkRule> _open = [];
    private readonly Dictionary<string, Sink> _sinks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AwkReader> _readers = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    private AwkReader? _main;
    private int _argument, _steps, _line, _exitCode;
    private bool _anyFile, _finished;
    private AwkValue _returned;

    public StringBuilder Output { get; } = new();
    public StringBuilder Errors { get; } = new();

    public AwkRunner(AwkProgram program, AwkWorld world, bool gawk, List<string> operands)
    {
        (_program, _world, _gawk) = (program, world, gawk);
        foreach (var (name, value) in new[] { ("FS", " "), ("OFS", " "), ("ORS", "\n"), ("RS", "\n"), ("SUBSEP", "\u001c"), ("CONVFMT", "%.6g"), ("OFMT", "%.6g"), ("FILENAME", ""), ("RT", "") })
            Global(name).Value = AwkValue.Of(value);
        foreach (var name in new[] { "NR", "FNR", "NF", "RSTART" }) Global(name).Value = AwkValue.Of(0);
        Global("RLENGTH").Value = AwkValue.Of(-1);
        Global("ARGC").Value = AwkValue.Of(operands.Count + 1);
        var arguments = Array(Global("ARGV"), "ARGV");
        arguments["0"] = AwkValue.Input("awk");
        for (var i = 0; i < operands.Count; i++) arguments[$"{i + 1}"] = AwkValue.Input(operands[i]);
        var environment = Array(Global("ENVIRON"), "ENVIRON");
        foreach (var (name, value) in world.Environment) environment[name] = AwkValue.Input(value);
    }

    /// <summary>Gives a name its value before the program runs, as "-v" and "-F" do.</summary>
    public void Set(string name, string value) => Assign(name, AwkValue.Input(AwkProgram.Unescape(value)));

    public int Run()
    {
        try
        {
            if (Rules("BEGIN") != Flow.Exit && _program.Rules.Exists(r => r.When != "BEGIN")) Records();
            Rules("END");
        }
        finally { CloseAll(); }
        return _exitCode;
    }

    private Flow Rules(string when)
    {
        foreach (var rule in _program.Rules)
            if (rule.When == when && Guard(() => Do(rule.Action!)) is var flow and not (Flow.On or Flow.Next)) return flow;
        return Flow.On;
    }

    private static Flow Guard(Func<Flow> run)
    {
        try { return run(); }
        catch (Leave leave) { return leave.Flow; }
    }

    private void Records()
    {
        while (NextRecord() is { } record)
        {
            Take(record);
            var flow = Guard(Main);
            if (flow == Flow.Exit) return;
            if (flow == Flow.NextFile) { _main = null; Rules("ENDFILE"); }
        }
    }

    private Flow Main()
    {
        foreach (var rule in _program.Rules)
        {
            if (rule.When.Length > 0 || !Applies(rule)) continue;
            if (rule.Action is null) { Write(Text(Field(0)) + Variable("ORS")); continue; }
            if (Do(rule.Action) is var flow and not Flow.On) return flow;
        }
        return Flow.On;
    }

    private bool Applies(AwkRule rule)
    {
        if (rule.Test is null) return true;
        if (rule.Until is null) return Truth(rule.Test);
        if (!_open.Contains(rule))
        {
            if (!Truth(rule.Test)) return false;
            _open.Add(rule);
        }
        if (Truth(rule.Until)) _open.Remove(rule);
        return true;
    }

    // ---- the input ------------------------------------------------------------------------------

    private void Take(string record)
    {
        SetRecord(record);
        Assign("NR", AwkValue.Of(Number("NR") + 1));
        Assign("FNR", AwkValue.Of(Number("FNR") + 1));
    }

    // The next record of the files the command line names, opening each when its turn comes.
    private string? NextRecord()
    {
        while (!_finished)
        {
            if (_main is null && !NextFile()) { _finished = true; break; }
            if (Read(_main!) is { } record) return record;
            _main = null;
            Rules("ENDFILE");
        }
        return null;
    }

    private string? Read(AwkReader reader)
    {
        var separator = Variable("RS");
        if (reader.Next(separator, Pattern) is not { } next) return null;
        if (_gawk) Global("RT").Value = AwkValue.Of(next.Ended);
        return next.Record;
    }

    private bool NextFile()
    {
        var arguments = Array(Global("ARGV"), "ARGV");
        while (++_argument < Number("ARGC"))
        {
            if (!arguments.TryGetValue($"{_argument}", out var value) || Text(value) is not { Length: > 0 } name) continue;
            // "name=value" among the files sets a variable when its turn comes.
            if (name.IndexOf('=') is var equals and > 0 && IsName(name[..equals])) { Set(name[..equals], name[(equals + 1)..]); continue; }
            _anyFile = true;
            if (Open(name)) return true;
        }
        if (_anyFile) return false;
        _anyFile = true;
        return Open("-");
    }

    private bool Open(string name)
    {
        var (text, problem) = name is "-" or "/dev/stdin" ? (_world.Input, null) : _world.ReadFile(name);
        if (problem == "Is a directory" && _gawk)
        {
            Errors.Append($"{_program.At(1)} warning: command line argument `{name}' is a directory: skipped\n");
            return false;
        }
        if (problem is not null) throw new AwkFault(_gawk ? $"awk: fatal: cannot open file `{name}' for reading: {problem}" : $"awk: cannot open \"{name}\" ({problem})");
        _main = new AwkReader(text!);
        Assign("FILENAME", AwkValue.Input(name == "-" && !_gawk ? "" : name));
        Assign("FNR", AwkValue.Of(0));
        Rules("BEGINFILE");
        return true;
    }

    public static bool IsName(string text) => text.Length > 0 && !char.IsAsciiDigit(text[0]) && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>getline in its four forms. It gives 1 for a record, 0 at the end and -1 when there is nothing to read.</summary>
    private AwkValue GetLine(AwkNode node)
    {
        var place = node.Parts.Length > (node.Text.Length > 0 ? 1 : 0) ? node.Parts[^1] : null;
        if (node.Text.Length == 0)
        {
            if (NextRecord() is not { } line) return AwkValue.Of(0);
            if (place is null) { Take(line); return AwkValue.Of(1); }
            Assign("NR", AwkValue.Of(Number("NR") + 1));
            Assign("FNR", AwkValue.Of(Number("FNR") + 1));
            Store(place, AwkValue.Input(line));
            return AwkValue.Of(1);
        }
        var name = Text(Eval(node.Parts[0]));
        var key = node.Text + name;
        if (!_readers.TryGetValue(key, out var reader))
        {
            // What was printed so far has to be there before anything else looks at it.
            Flush();
            if (node.Text == "|")
            {
                var ran = _world.Shell(name, "");
                Errors.Append(ran.Error);
                reader = new AwkReader(ran.Output) { Code = ran.Code };
            }
            else
            {
                var (text, problem) = name is "-" or "/dev/stdin" ? (_world.Input, null) : _world.ReadFile(name);
                if (problem is not null) return AwkValue.Of(-1);
                reader = new AwkReader(text!);
            }
            _readers[key] = reader;
        }
        if (Read(reader) is not { } record) return AwkValue.Of(0);
        if (node.Text == "|") Assign("NR", AwkValue.Of(Number("NR") + 1));
        if (place is null) SetRecord(record);
        else Store(place, AwkValue.Input(record));
        return AwkValue.Of(1);
    }

    // ---- the output -----------------------------------------------------------------------------

    private void Write(string text)
    {
        Output.Append(text);
        if (Output.Length > MostOutput) throw new AwkFault("awk: the simulated server stops output this long");
    }

    private void Send(string how, string name, string text)
    {
        if (name.Length == 0) throw Fatal($"expression for `{how}' redirection has null string value", "cannot open \"\" for output (No such file or directory)");
        if (how != "|" && name is "/dev/stdout" or "-" && (name != "-" || !_gawk)) { Write(text); return; }
        if (how != "|" && name == "/dev/stderr") { Errors.Append(text); return; }
        if (!_sinks.TryGetValue(name, out var sink))
        {
            if (how != "|" && _world.WriteFile(name, "", how == ">>") is { } problem)
                throw Fatal($"cannot redirect to `{name}': {problem}", $"cannot open \"{name}\" for output ({problem})");
            _sinks[name] = sink = new Sink(how);
            _order.Add(name);
        }
        sink.Text.Append(text);
        if (sink.Text.Length > MostOutput) throw new AwkFault("awk: the simulated server stops output this long");
    }

    // Puts what print sent to files where the rest of the server can see it.
    private void Flush()
    {
        foreach (var (name, sink) in _sinks)
        {
            if (sink.How == "|" || sink.Text.Length == 0) continue;
            _world.WriteFile(name, sink.Text.ToString(), true);
            sink.Text.Clear();
        }
    }

    private int Close(string name)
    {
        var code = -1;
        if (_readers.Remove("|" + name, out var command)) code = command.Code;
        if (_readers.Remove("<" + name)) code = 0;
        if (!_sinks.TryGetValue(name, out var sink)) return code;
        Flush();
        _sinks.Remove(name);
        _order.Remove(name);
        return sink.How == "|" ? Shell(name, sink.Text.ToString()) : 0;
    }

    private void CloseAll()
    {
        foreach (var name in _order.ToList()) Close(name);
    }

    private int Shell(string command, string input)
    {
        Flush();
        var ran = _world.Shell(command, input);
        Write(ran.Output);
        Errors.Append(ran.Error);
        return ran.Code;
    }

    private AwkFault Fatal(string gawk, string mawk)
    {
        if (!_gawk) return new AwkFault("awk: " + mawk);
        var where = Number("FNR") > 0 ? $"(FILENAME={Variable("FILENAME")} FNR={Variable("FNR")}) " : "";
        return new AwkFault($"{_program.At(_line)} {where}fatal: {gawk}");
    }

    // ---- statements -----------------------------------------------------------------------------

    private void Step(AwkNode node)
    {
        _line = node.Line;
        if (++_steps > MostSteps) throw new AwkFault("awk: the simulated server stops a program that runs this long");
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw new AwkFault("awk: the simulated server stops a program that calls itself this deep");
    }

    private Flow Do(AwkNode node)
    {
        Step(node);
        var parts = node.Parts;
        switch (node.Kind)
        {
            case "block":
                foreach (var part in parts)
                    if (Do(part) is var flow and not Flow.On) return flow;
                return Flow.On;
            case "print" or "printf":
                Write(Printed(node));
                return Flow.On;
            case "to":
                var text = Printed(parts[0]);
                Send(node.Text, Text(Eval(parts[1])), text);
                return Flow.On;
            case "if":
                return Truth(parts[0]) ? Do(parts[1]) : parts.Length > 2 ? Do(parts[2]) : Flow.On;
            case "while":
                while (Truth(parts[0]))
                    if (Around(parts[1], out var left)) return left;
                return Flow.On;
            case "do":
                do
                    if (Around(parts[0], out var left)) return left;
                while (Truth(parts[1]));
                return Flow.On;
            case "loop":
                for (Do(parts[0]); Truth(parts[1]); Do(parts[2]))
                    if (Around(parts[3], out var left)) return left;
                return Flow.On;
            case "for":
                foreach (var key in Keys(Array(parts[0])))
                {
                    Assign(node.Text, AwkValue.Of(key));
                    if (Around(parts[1], out var left)) return left;
                }
                return Flow.On;
            case "switch": return Choose(node);
            case "break": return Flow.Break;
            case "continue": return Flow.Continue;
            case "next": return Flow.Next;
            case "nextfile": return Flow.NextFile;
            case "exit":
                if (parts.Length > 0) _exitCode = (int)(long)Math.Clamp(Eval(parts[0]).ToNumber(), -1e15, 1e15) & 0xFF;
                return Flow.Exit;
            case "return":
                _returned = parts.Length > 0 ? Eval(parts[0]) : default;
                return Flow.Return;
            case "delete":
                var array = Array(Cell(node.Text), node.Text);
                if (parts.Length == 0) array.Clear();
                else array.Remove(Key(parts[0]));
                return Flow.On;
            default:
                Eval(node);
                return Flow.On;
        }
    }

    // One round of a loop. True when the loop is over, with what comes after it.
    private bool Around(AwkNode body, out Flow left)
    {
        var flow = Do(body);
        left = flow == Flow.Break ? Flow.On : flow;
        return flow is not (Flow.On or Flow.Continue);
    }

    private Flow Choose(AwkNode node)
    {
        var value = Eval(node.Parts[0]);
        var arms = node.Parts[1..];
        var start = System.Array.FindIndex(arms, a => a.Kind == "case" && (a.Parts[1].Kind == "regex" ? Pattern(a.Parts[1].Text).IsMatch(Text(value)) : Same(value, Eval(a.Parts[1]))));
        if (start < 0) start = System.Array.FindIndex(arms, a => a.Kind == "default");
        // Without "break" the arms below run too.
        for (var i = start; i >= 0 && i < arms.Length; i++)
            if (Do(arms[i].Parts[0]) is var flow and not Flow.On) return flow == Flow.Break ? Flow.On : flow;
        return Flow.On;

        // A number and a text are never the same here, unlike with "==".
        bool Same(AwkValue left, AwkValue right) => left.LooksNumeric == right.IsNumber && (right.IsNumber ? left.ToNumber() == right.ToNumber() : Text(left) == Text(right));
    }

    private string Printed(AwkNode node)
    {
        if (node.Kind == "print")
            return (node.Parts.Length == 0 ? Text(Field(0)) : string.Join(Variable("OFS"), node.Parts.Select(p => Eval(p).ToText(Variable("OFMT"), _gawk)))) + Variable("ORS");
        if (node.Parts.Length == 0) throw Fatal("printf: no arguments", "line 1: no arguments in call to printf");
        var values = node.Parts.Select(Eval).ToList();
        return Formatted(Text(values[0]), values.GetRange(1, values.Count - 1));
    }

    private string Formatted(string format, List<AwkValue> values)
    {
        try { return Format(format, values, Variable("CONVFMT"), _gawk); }
        catch (AwkMissing missing)
        {
            if (!_gawk) Write(missing.Before);
            throw Fatal($"not enough arguments to satisfy format string\n\t`{format}'\n\t{new string(' ', missing.At + 1)}^ ran out for this one",
                $"run time error: not enough arguments passed to printf(\"{format}\")\n\tFILENAME=\"{Variable("FILENAME")}\" FNR={Variable("FNR")} NR={Variable("NR")}");
        }
    }

    // gawk's order is its own for every array. Here an array gives its keys in the order they were made, or as
    // PROCINFO["sorted_in"] asks.
    private List<string> Keys(Dictionary<string, AwkValue> array)
    {
        var how = _gawk && _globals.TryGetValue("PROCINFO", out var info) && info.Array?.TryGetValue("sorted_in", out var asked) == true ? Text(asked) : "";
        var pairs = array.ToList();
        Comparison<KeyValuePair<string, AwkValue>>? order = how switch
        {
            _ when how.StartsWith("@ind_num", StringComparison.Ordinal) => (a, b) => AwkValue.Input(a.Key).ToNumber().CompareTo(AwkValue.Input(b.Key).ToNumber()) is var n and not 0 ? n : string.CompareOrdinal(a.Key, b.Key),
            _ when how.StartsWith("@ind_str", StringComparison.Ordinal) => (a, b) => string.CompareOrdinal(a.Key, b.Key),
            _ when how.StartsWith("@val_num", StringComparison.Ordinal) => (a, b) => a.Value.ToNumber().CompareTo(b.Value.ToNumber()) is var n and not 0 ? n : string.CompareOrdinal(a.Key, b.Key),
            _ when how.StartsWith("@val_str", StringComparison.Ordinal) => (a, b) => string.CompareOrdinal(Text(a.Value), Text(b.Value)) is var n and not 0 ? n : string.CompareOrdinal(a.Key, b.Key),
            _ when how.StartsWith("@val_type", StringComparison.Ordinal) => (a, b) => Order(a.Value, b.Value) is var n and not 0 ? n : string.CompareOrdinal(a.Key, b.Key),
            _ => null,
        };
        if (order is not null) pairs.Sort(how.EndsWith("_desc", StringComparison.Ordinal) ? (a, b) => order(b, a) : order);
        return pairs.ConvertAll(p => p.Key);
    }

    // Numbers come before text, as asort puts them.
    private int Order(AwkValue left, AwkValue right) =>
        left.LooksNumeric != right.LooksNumeric ? left.LooksNumeric ? -1 : 1
        : left.LooksNumeric ? left.ToNumber().CompareTo(right.ToNumber()) : string.CompareOrdinal(Text(left), Text(right));
}
