using System.Linq;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

public class SimDeepInputTests
{
    private static SimCommands.Result Run(string line) => new SimCommands(new SimMachine()) { Interactive = false }.Run(line);

    // Running out of stack cannot be caught, and would close the whole app.
    [Fact]
    public void A_sum_nested_thousands_deep_is_refused_and_the_shell_goes_on()
    {
        string open = new string('(', 5000);
        string close = new string(')', 5000);
        Run($"echo $(({open}1{close}))").Code.Should().NotBe(0);
        Run($"echo $(({new string('!', 5000)}1))").Code.Should().NotBe(0);
        Run($"echo x | awk '{{ print {new string('!', 100_000)}1 }}'").Code.Should().NotBe(0);
        Run($"echo x | awk '{{ print {new string('$', 100_000)}1 }}'").Code.Should().NotBe(0);
        Run("echo $((((2+3))*4))").Output.Should().Be("20\n");
    }

    // A typed line is short, but a variable can hold thousands of words.
    [Theory]
    [InlineData(false, "$w whoami", "command", "command command whoami")]
    [InlineData(false, "$w whoami", "sudo", "sudo sudo whoami")]
    [InlineData(true, "$w whoami", "nohup", "nohup nohup whoami")]
    [InlineData(true, "$w whoami", "nice", "nice nice whoami")]
    [InlineData(true, "sudo $w", "sudo -iu student", "sudo sudo -iu student sudo -iu student whoami")]
    [InlineData(true, "echo x | sudo $w", "sudo -iu student", "echo x | sudo sudo -iu student sudo -iu student cat")]
    [InlineData(true, "echo x | sudo $w cat", "sudo -iu root", "echo x | sudo sudo -iu root sudo -iu root cat")]
    [InlineData(false, "find . $w -true", "!", "find . ! ! -true")]
    [InlineData(false, "find . $w -true", "(", "find . '(' '(' -true ')' ')'")]
    [InlineData(false, "find . $w", "-true", "find . -true -true")]
    public void Commands_and_tests_inside_one_another_stop_before_the_stack_does(bool practiceServer, string line, string word, string fine)
    {
        SimMachine machine = new();
        if (practiceServer)
        {
            machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        }

        SimCommands shell = new(machine) { Interactive = false };
        shell.Run($"w='{word} {word} {word} {word}'").Code.Should().Be(0);
        for (int i = 0; i < 11; i++)
        {
            shell.Run("w=\"$w $w\"").Code.Should().Be(0);
        }

        shell.Run(line).Code.Should().NotBe(0);
        shell.Run(fine).Code.Should().Be(0);
    }

    // The same for what sed, awk, grep and the shell read as one long piece of text.
    [Theory]
    [InlineData("echo x | sed \"$w\"", "{", "echo x | sed '{ { p } }'")]
    [InlineData("echo x | awk \"BEGIN { print $w 1 }\"", "-", "awk 'BEGIN { print - - 1 }'")]
    [InlineData("echo x | awk \"BEGIN $w\"", "{", "awk 'BEGIN { { print 1 } }'")]
    [InlineData("echo x | awk \"BEGIN { $w }\"", "if(1)", "awk 'BEGIN { if(1) if(1) print 1 }'")]
    [InlineData("echo x | grep -E \"$w\"", "(", "echo x | grep -E '((x))'")]
    [InlineData("[ $w x", "!", "[ ! ! x ]")]
    [InlineData("[ $w x", "(", "[ '(' '(' x ')' ')' ]")]
    [InlineData("echo x | $w echo", "xargs", "echo x | xargs xargs echo")]
    [InlineData("$w nothing-here", "env", "env env whoami")]
    [InlineData("$w nothing-here", "time", "time whoami")]
    [InlineData("expr $w", "length", "expr length length")]
    [InlineData("bash -c \"$w\"", "{", "bash -c 'echo x'")]
    public void Text_nested_thousands_deep_is_refused_and_the_shell_goes_on(string line, string word, string fine)
    {
        foreach (bool practiceServer in new[] { false, true })
        {
            SimMachine machine = new();
            if (practiceServer)
            {
                machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
            }

            SimCommands shell = new(machine) { Interactive = false };
            shell.Run($"w='{word} {word} {word} {word}'").Code.Should().Be(0);
            for (int i = 0; i < 13; i++)
            {
                shell.Run("w=\"$w $w\"").Code.Should().Be(0);
            }

            shell.Run(line).Code.Should().NotBe(0, "{0} (practice server: {1})", line, practiceServer);
            shell.Run("echo still here").Output.Should().Be("still here\n");
            // The other simulated servers lack some of these commands.
            if (practiceServer)
            {
                shell.Run(fine).Code.Should().Be(0, fine);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_service_that_starts_itself_again_comes_to_an_end(bool practiceServer)
    {
        SimMachine machine = new();
        if (practiceServer)
        {
            machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        }

        SimCommands shell = new(machine) { Interactive = false };
        shell.Run("printf '#!/bin/bash\\necho once more\\nsystemctl restart again.service\\n' | sudo tee /usr/local/bin/again.sh; sudo chmod 755 /usr/local/bin/again.sh");
        shell.Run("printf '[Service]\\nType=oneshot\\nExecStart=/usr/local/bin/again.sh\\n' | sudo tee /etc/systemd/system/again.service; sudo systemctl daemon-reload");
        shell.Run("systemctl cat again.service").Output.Should().Contain("ExecStart=/usr/local/bin/again.sh");
        shell.Run("sudo systemctl start again.service");
        shell.Run("echo still here").Output.Should().Be("still here\n");
    }

    [Fact]
    public void Very_deep_folders_do_not_use_up_the_stack_or_the_memory()
    {
        SimCommands shell = new(new SimMachine()) { Interactive = false };
        shell.Run("w=a/a/a/a/a/a/a/a/");
        for (int i = 0; i < 7; i++)
        {
            shell.Run("w=\"$w$w\"").Code.Should().Be(0);
        }

        // 1,024 folders are fine, and 32,768 are not.
        shell.Run("mkdir -p deep/$w").Code.Should().Be(0);
        foreach (string line in new[] { "find deep", "ls -R deep", "du deep", "chmod -R 700 deep", "cp -r deep other", "grep -r x deep", "rm -r other", "rm -r deep" })
        {
            shell.Run(line).Error.Should().NotContain("cannot run this", line);
            shell.Run("echo still here").Output.Should().Be("still here\n");
        }

        for (int i = 0; i < 5; i++)
        {
            shell.Run("w=\"$w$w\"").Code.Should().Be(0);
        }

        shell.Run("mkdir -p $w").Error.Should().Contain("File name too long");
        shell.Run("echo still here").Output.Should().Be("still here\n");
    }

    [Fact]
    public void Braces_side_by_side_do_not_fill_the_memory()
    {
        string words = string.Concat(Enumerable.Repeat("{a,b}", 40));
        Run($"for x in {words}; do echo $x; done").Code.Should().NotBe(0);
    }
}
