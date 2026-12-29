using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>
/// The simulated Rocky server answers shell programs as a real one does. RealShellCases.txt holds the programs with
/// what a real Rocky Linux 10.3 printed; its first lines explain how to read it.
/// </summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed partial class RealShellTests
{
    private const string Work = "/home/student/w";
    private static readonly string[] _ways = ["script", "typed"];
    private static readonly SimState _fresh = NewServer();
    private static readonly (Dictionary<string, string> Files, List<Program> Programs) _cases = Read();

    private sealed record Program(string Section, string Way, string Text, string Output, string Errors, int Code);

    [Theory]
    [InlineData("language")]
    [InlineData("order")]
    [InlineData("text")]
    [InlineData("tools")]
    [InlineData("more")]
    [InlineData("backup")]
    public void Programs_AnswerAsOnARealServer(string section)
    {
        var programs = _cases.Programs.Where(p => p.Section == section).ToList();
        programs.Should().NotBeEmpty();
        var wrong = programs.AsParallel().AsOrdered().WithDegreeOfParallelism(4).SelectMany(p => _ways.Where(way => p.Way == "" || p.Way == way).Select(way => Difference(p, way))).OfType<string>().ToList();
        wrong.Should().BeEmpty("these programs answer differently on a real server:\n" + string.Join("\n", wrong));
    }

    /// <summary>Programs that never end, or that are far too deep or long, stop by themselves with a message.</summary>
    [Theory]
    [InlineData("f() { f; }; f", "maximum function nesting level")]
    [InlineData("f() { g; }; g() { x=$(f); }; f", "memory budget exhausted")]
    [InlineData("while true; do :; done", "stops a loop this long")]
    [InlineData("echo '. ./s.sh' > s.sh; . ./s.sh", "The script was stopped")]
    [InlineData("awk 'BEGIN { while (1) x = x \"a\" }'", "stops a program that runs this long")]
    [InlineData("sed ':a;s/^/x/;ta' words", "stops a script that runs this long")]
    [InlineData("mkdir -p $(printf 'a/%.0s' {1..5000})", "File name too long")]
    public void Program_ThatWouldNotEnd_StopsByItself(string program, string error)
    {
        (_, string errors, _) = Run(program, "typed");
        errors.Should().Contain(error);
    }

    /// <summary>A pattern that takes a real regular expression engine for ever to say no is answered at once.</summary>
    [Fact]
    public void Pattern_ThatCouldTakeForEver_IsAnswered() =>
        Run("x=$(printf 'a%.0s' {1..5000}); echo $x | grep -E '^(a+)+b$'; echo $?", "typed").Output.Should().Be("1\n");

    /// <summary>The control characters the prompt works with inside do not reach it from what is typed.</summary>
    [Fact]
    public void ControlCharacters_AreNotReadAsVariables() => Run("echo a\u0013b\u0001HOME\u0002 $(printf 'c\\001HOME\\002')", "typed").Output.Should().NotContain("/home");

    /// <summary>"cat > file" takes the lines that are typed until Ctrl+D, and they are not run.</summary>
    [Fact]
    public void CatToAFile_KeepsTheTypedLines()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        StringBuilder screen = new();
        SimTerminal terminal = new(lab.Machine, 80, 24, text => screen.Append(text), () => { });
        foreach (string key in "cat > notes\r  rm -rf $HOME\rsecond\r\u0004cat notes; history | wc -l\r".Select(c => c.ToString()))
        {
            terminal.Write(key);
        }

        lab.Machine.Files["/home/student/notes"].Content.Should().Be("  rm -rf $HOME\nsecond\n");
        screen.ToString().Should().Contain("second\r\n2\r\n");
    }

    /// <summary>What is piped into a command of the server reaches it, also when printf makes it.</summary>
    [Theory]
    [InlineData("printf '5 4 * * * /bin/true\\n' | crontab -; crontab -l", "5 4 * * * /bin/true\n")]
    [InlineData("printf 'n\\n' | rm -i words; ls words", "words\n")]
    [InlineData("rm nosuch words; ls words", "")]
    public void PipedAnswers_ReachTheCommand(string line, string output) => Run(line, "typed").Output.Should().Be(output);

    private static string? Difference(Program program, string way)
    {
        (string output, string errors, int code) = Run(program.Text, way);
        errors = Tidy(errors);
        return output == program.Output && errors == program.Errors && code == program.Code
            ? null
            : $"--- {way}\n{program.Text}\nreal: {program.Output}{program.Errors}[{program.Code}]\nhere: {output}{errors}[{code}]";
    }

    private static (string Output, string Errors, int Code) Run(string program, string way)
    {
        SimMachine machine = new();
        machine.Import(_fresh);
        foreach ((string name, string content) in _cases.Files)
        {
            machine.Put($"{Work}/{name}", content, "student", "student");
        }

        foreach ((string path, SimFile folder) in machine.Files)
        {
            if (folder.IsDirectory && (path == Work || path.StartsWith(Work + "/", StringComparison.Ordinal)))
            {
                folder.Owner = folder.Group = "student";
            }
        }

        SimCommands shell = new(machine) { Interactive = false };
        shell.Run($"cd {Work}");
        if (way == "script")
        {
            machine.Put("/home/student/s.sh", program + "\n", "student", "student");
            SimCommands.Result result = shell.Run("bash /home/student/s.sh");
            return (result.Output, result.Error, result.Code);
        }

        // As in the terminal, lines are joined until the command is whole.
        StringBuilder output = new(), errors = new();
        int code = 0;
        string typed = "";
        foreach (string line in program.Split('\n'))
        {
            typed = typed.Length == 0 ? line : BashInput.Join(typed, line);
            if (BashInput.Unfinished(typed))
            {
                continue;
            }

            (string? expanded, _) = BashInput.Expand(typed.Trim(), []);
            typed = "";
            if (string.IsNullOrEmpty(expanded))
            {
                continue;
            }

            SimCommands.Result result = shell.Run(expanded);
            output.Append(result.Output);
            errors.Append(result.Error);
            code = result.Code;
        }
        return (output.ToString(), errors.ToString(), code);
    }

    // An error without the name of the shell and the line number in front of it.
    private static string Tidy(string errors) =>
        string.Concat(errors.Split('\n').Select(line => Lead().Replace(line, "")).Where(line => line.Length > 0).Select(line => line + "\n"));

    private static SimState NewServer()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        return lab.Machine.Export();
    }

    private static (Dictionary<string, string>, List<Program>) Read()
    {
        using Stream stream = typeof(RealShellTests).Assembly.GetManifestResourceStream("RealShellCases.txt")!;
        using StreamReader reader = new(stream);
        Dictionary<string, string> files = [];
        List<Program> programs = [];
        string section = "";
        foreach (string block in reader.ReadToEnd().ReplaceLineEndings("\n").Split("\n\n"))
        {
            string[] lines = block.TrimEnd('\n').Split('\n');
            string text = Marked(lines, "  ") + Marked(lines, "~ ").TrimEnd('\n');
            if (lines[0].StartsWith("## ", StringComparison.Ordinal))
            {
                section = lines[0][3..];
            }
            else if (lines[0].StartsWith("@ ", StringComparison.Ordinal))
            {
                files[lines[0][2..]] = text;
            }
            else if (Marked(lines, "$ ") is { Length: > 0 } first)
            {
                string program = (first + Marked(lines, "> ")).TrimEnd('\n');
                int code = int.Parse("0" + Marked(lines, "? ").Trim(), CultureInfo.InvariantCulture);
                programs.Add(new(section, Marked(lines, "% ").Trim(), program, text, Marked(lines, "! "), code));
            }
        }

        return (files, programs);
    }

    // The lines that start with a mark, without it.
    private static string Marked(string[] lines, string mark) =>
        string.Concat(lines.Where(line => line.StartsWith(mark, StringComparison.Ordinal)).Select(line => line[mark.Length..] + "\n"));

    [GeneratedRegex(@"^((/home/student/s\.sh|bash|-bash|environment)(: -c)?: )?(line [0-9]+: )?")]
    private static partial Regex Lead();
}
