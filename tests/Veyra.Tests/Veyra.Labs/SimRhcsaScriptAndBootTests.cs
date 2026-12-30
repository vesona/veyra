using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Small things that scripts and boot settings depend on. Compared with Rocky 10.3.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaScriptAndBootTests
{
    private static SimCommands Root()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        return shell;
    }

    private static string Said(SimCommands shell, string line) => shell.Run(line).Output.TrimEnd('\n');

    [Fact]
    public void A_last_line_without_a_line_end_is_skipped_by_a_loop_that_only_asks_read()
    {
        SimCommands shell = Root();
        shell.Run("printf 'one\\n\\ntwo' > /tmp/list");

        Said(shell, "while read -r x; do echo \"<$x>\"; done < /tmp/list").Should().Be("<one>\n<>");
        Said(shell, "while read -r x || [ -n \"$x\" ]; do echo \"<$x>\"; done < /tmp/list").Should().Be("<one>\n<>\n<two>");
    }

    [Fact]
    public void Stat_gives_the_size_of_a_link_or_of_its_file()
    {
        SimCommands shell = Root();
        shell.Run("printf 12345 > /tmp/file; ln -s /tmp/file /tmp/link");

        Said(shell, "stat -c %s /tmp/link").Should().Be("9");
        Said(shell, "stat -Lc '%n %s' /tmp/link").Should().Be("/tmp/link 5");
        Said(shell, "stat -L --format=%s /tmp/link").Should().Be("5");
    }

    [Fact]
    public void Grubby_replaces_every_old_value_of_an_option()
    {
        SimCommands shell = Root();
        shell.Run("grubby --update-kernel=ALL --args='console=tty1 panic=30'");
        shell.Run("grubby --update-kernel=ALL --args=panic=60");

        Said(shell, "grubby --info=DEFAULT | grep args").Should().NotContain("ttyS0").And.NotContain("panic=30").And.EndWith("console=tty1 panic=60\"");
        Said(shell, "cat /etc/kernel/cmdline").Should().EndWith("console=tty1 panic=60");
    }

    [Theory]
    [InlineData("GRUB_TIMEOUT=\\\"9\\\"")]
    [InlineData("GRUB_TIMEOUT='9' # seconds")]
    [InlineData("GRUB_TIMEOUT=9 # seconds")]
    public void The_menu_time_is_read_as_a_shell_reads_it(string line)
    {
        SimCommands shell = Root();
        shell.Run($"echo \"{line}\" >> /etc/default/grub");
        shell.Run("grub2-mkconfig -o /boot/grub2/grub.cfg");

        Said(shell, "grep timeout= /boot/grub2/grub.cfg").Trim().Should().Be("set timeout=9");
    }
}
