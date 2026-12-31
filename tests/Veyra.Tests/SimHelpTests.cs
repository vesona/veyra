using System;
using System.Linq;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

public sealed class SimHelpTests
{
    private static string Run(string command, bool terminal = false) =>
        new SimCommands(new SimMachine()) { Interactive = terminal }.Run(command).Output;

    [Fact]
    public void Every_command_is_listed_in_a_group_and_says_what_it_does()
    {
        string overview = Run("help");
        overview.Should().NotContain("Other");
        string[] words = overview.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string name in SimCommands.AllNames)
        {
            words.Should().Contain(name);
            Run($"help {name}").Should().StartWith($"{name}: ");
        }
    }

    /// <summary>Help must not offer what the server then does not know: Ubuntu has no nmcli, and Rocky Linux no apt.</summary>
    [Theory]
    [InlineData(false, "nmcli", "apt")]
    [InlineData(false, "parted", "ufw")]
    [InlineData(true, "apt", "nmcli")]
    [InlineData(true, "deluser", "parted")]
    public void Help_lists_what_this_server_has(bool practiceServer, string lacks, string has)
    {
        SimMachine machine = new();
        if (practiceServer)
        {
            machine.Apply(new StepSpec { Op = "rhcsa_server" });
        }

        SimCommands shell = new(machine) { Interactive = false };
        string[] words = shell.Run("help").Output.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);

        words.Should().Contain(has).And.NotContain(lacks);
        words.Where(w => w.Length > 20).Should().BeEmpty("a long name must not run into the next");
        shell.Run($"help {has}").Output.Should().StartWith($"{has}: ");
        shell.Run($"help {lacks}").Error.Should().Contain("no help topics match");
        shell.Run($"type {has}").Code.Should().Be(0);
        shell.Run($"type {lacks}").Code.Should().Be(1);
        shell.Run(lacks).Code.Should().Be(127);
    }

    /// <summary>Beside a lesson the terminal is narrow, and the app's own text must not break inside a word.</summary>
    [Theory]
    [InlineData(38)]
    [InlineData(71)]
    public void Help_and_the_greeting_fit_a_narrow_terminal(int columns)
    {
        System.Text.StringBuilder said = new();
        using SimTerminal terminal = new(new SimMachine(), columns, 30, text => said.Append(text), () => { });
        foreach (string command in new[] { "help\r", "help network\r", "help ss\r" })
        {
            terminal.Write(command);
        }

        string seen = System.Text.RegularExpressions.Regex.Replace(said.ToString(), "\x1b\\[[0-9;?]*[A-Za-z]", "");
        seen.Split('\n').Select(line => line.TrimEnd('\r').Length).Max().Should().BeLessThanOrEqualTo(columns);
        seen.Should().Contain("listening ports");
    }

    [Fact]
    public void Groups_line_up_and_fit_an_ordinary_terminal()
    {
        foreach (string line in Run("help").Split('\n'))
        {
            line.Length.Should().BeLessThanOrEqualTo(90);
            line.Should().Be(line.TrimEnd());
        }
        Run("help network").Should().StartWith("Network\n").And.Contain("ss           listening ports");
        new SimCommands(new SimMachine()).Run("help nothing").Error.Should().Contain("no help topics match");
    }

    [Fact]
    public void Colour_is_only_for_the_screen()
    {
        Run("help", terminal: true).Should().Contain("\x1b[");
        Run("help", terminal: false).Should().NotContain("\x1b[");
        Run("help | grep Network", terminal: true).Should().NotContain("\x1b[");
    }
}
