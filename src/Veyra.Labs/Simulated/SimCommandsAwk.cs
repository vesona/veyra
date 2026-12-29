using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>The awk command: its options and files. The program itself is read by <see cref="AwkProgram"/> and run by <see cref="AwkRunner"/>.</summary>
public sealed partial class SimCommands
{
    private const string AwkUsage = "Usage: awk [POSIX or GNU style options] -f progfile [--] file ...\nUsage: awk [POSIX or GNU style options] [--] 'program' file ...";
    private const string MawkUsage = "Usage: mawk [Options] [Program] [file ...]";

    private Result Awk(List<string> args, string stdin, string user)
    {
        // Rocky's awk is gawk and Ubuntu's is mawk.
        var gawk = machine.IsRhcsa;
        var sets = new List<(string Name, string Value)>();
        var sources = new List<string>();
        var name = "cmd. line";
        var i = 0;
        for (; i < args.Count && args[i].Length > 1 && args[i][0] == '-'; i++)
        {
            var option = args[i];
            if (option == "--") { i++; break; }
            // The value of an option stands in the same word or in the next.
            string? Value(string letter, string word) =>
                option.StartsWith(word + "=", StringComparison.Ordinal) ? option[(word.Length + 1)..]
                : option.StartsWith(letter, StringComparison.Ordinal) && option.Length > 2 ? option[2..]
                : ++i < args.Count ? args[i] : null;
            bool Is(string letter, string word) => option.StartsWith(letter, StringComparison.Ordinal) && !option.StartsWith("--", StringComparison.Ordinal) || option.StartsWith(word, StringComparison.Ordinal);

            if (Is("-F", "--field-separator"))
            {
                if (Value("-F", "--field-separator") is not { } separator) return Fail($"awk: option requires an argument -- F\n{AwkUsage}", gawk ? 1 : 2);
                // "-Ft" is a tab, as it has always been.
                sets.Add(("FS", separator == "t" ? "\t" : separator));
            }
            else if (Is("-v", "--assign"))
            {
                if (Value("-v", "--assign") is not { } assignment) return Fail($"awk: option requires an argument -- v\n{AwkUsage}", gawk ? 1 : 2);
                var equals = assignment.IndexOf('=');
                if (equals < 0) return Fail(gawk ? $"awk: `{assignment}' argument to `-v' not in `var=value' form\n\n{AwkUsage}" : $"awk: improper assignment: -v {assignment}", gawk ? 1 : 2);
                if (!AwkRunner.IsName(assignment[..equals])) return Fail(gawk ? $"awk: fatal: `{assignment[..equals]}' is not a legal variable name" : $"awk: improper assignment: -v {assignment}", 2);
                sets.Add((assignment[..equals], assignment[(equals + 1)..]));
            }
            else if (Is("-f", "--file"))
            {
                if (Value("-f", "--file") is not { } file) return Fail($"awk: option requires an argument -- f\n{AwkUsage}", gawk ? 1 : 2);
                var (text, problem) = file == "-" ? (stdin, null) : Read(Full(file), user);
                if (problem is not null) return Fail(gawk ? $"awk: fatal: cannot open source file `{file}' for reading: {problem}" : $"awk: cannot open \"{file}\" ({problem})", 2);
                sources.Add(text!);
                name = file;
            }
            else if (option is "-V" or "--version" && gawk) return new Result("GNU Awk 5.3.0, API 4.0, PMA Avon 8-g1, (GNU MPFR 4.2.1, GNU MP 6.3.0)\n");
            else if (option.StartsWith("-W", StringComparison.Ordinal) || !gawk) return Fail($"awk: not an option: {option}", 2);
            else if (option is not ("-r" or "--re-interval" or "-O" or "-s" or "--posix" or "-P" or "-t" or "--lint")) return Fail(AwkUsage, 1);
        }
        if (sources.Count == 0)
        {
            if (i >= args.Count) return Fail(gawk ? AwkUsage : MawkUsage, gawk ? 1 : 2);
            sources.Add(args[i++]);
        }

        var program = new AwkProgram(gawk, string.Join('\n', sources), name);
        AwkRunner? runner = null;
        try
        {
            program.Read();
            if (program.Rules.Count == 0) return new Result("");
            runner = new AwkRunner(program, AwkSurroundings(stdin, user), gawk, args[i..]);
            foreach (var (variable, value) in sets) runner.Set(variable, value);
            var code = runner.Run();
            return new Result(runner.Output.ToString(), code, Warned() + runner.Errors);
        }
        // What was printed before the fault stays printed.
        catch (AwkFault fault) { return new Result(runner?.Output.ToString() ?? "", fault.Code, $"{Warned()}{runner?.Errors}{fault.Message}\n"); }

        string Warned() => string.Concat(program.Warnings.Distinct().Select(w => w + "\n"));
    }

    private AwkWorld AwkSurroundings(string stdin, string user) => new()
    {
        ReadFile = name => Read(Full(name), user),
        WriteFile = (name, text, append) => Write(Full(name), text, user, append),
        Shell = (line, input) => ShellLine(line, input, user),
        Time = (format, seconds, utc) => TimeText(format, DateTimeOffset.FromUnixTimeSeconds(seconds), utc),
        Now = machine.Clock.GetUtcNow().ToUnixTimeSeconds(),
        Zone = machine.Clock.LocalTimeZone.GetUtcOffset(machine.Clock.GetUtcNow()),
        Input = stdin,
        Environment = Environment(user),
    };

    /// <summary>A line another program hands to sh, as awk's system() and find's -exec sh do.</summary>
    private Result ShellLine(string line, string input, string user)
    {
        if (Nesting > MostNested) return Fail("The simulated server stops scripts that call one another this deep.", 2);
        var environment = machine.IsRhcsa ? ShellEnvironment(user, all: false) : "";
        var ran = new SimScriptHost(machine, Child(user), user, input, Spent).Run(environment + line);
        return new Result(ran.Output, ran.Code, ran.Error.Replace("bash: ", "sh: line 1: ", StringComparison.Ordinal));
    }
}
