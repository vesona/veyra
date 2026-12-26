using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

// tar through a pipe, rsync between folders, and masking a unit.
public sealed class SimCopyToolsTests
{
    private const string Tree = "mkdir -p /tmp/a/in/.h; echo one > /tmp/a/f; echo two > /tmp/a/in/g; echo log > /tmp/a/in/x.log; echo dot > /tmp/a/.env; ";

    private static SimCommands.Result Run(string script) => new SimCommands(new SimulatedLab().Machine) { Interactive = false }.RunSource(script);

    private static void Prints(string script, string printed)
    {
        SimCommands.Result result = Run(script);

        result.Error.Should().BeEmpty();
        result.Output.Should().Be(printed);
    }

    [Theory]
    [InlineData("mkdir /tmp/b; tar -C /tmp/a -cf - . | tar -C /tmp/b -xf -")]
    [InlineData("mkdir /tmp/b; cd /tmp/a; tar -czf - . | (cd /tmp/b && tar -xzf -)")]
    [InlineData("mkdir /tmp/b; cd /tmp/a && tar -c . | tar -C /tmp/b -x")]
    [InlineData("rsync -a /tmp/a/ /tmp/b")]
    [InlineData("rsync -av /tmp/a/. /tmp/b/ > /dev/null")]
    public void A_folder_is_copied_whole(string copy) =>
        Prints(Tree + copy + "; cd /tmp/b && find . -type f | sort", "./.env\n./f\n./in/g\n./in/x.log\n");

    [Fact]
    public void Tar_in_a_loop_leaves_the_loops_input_alone() =>
        Prints(Tree + "printf '1\\n2\\n' | while read -r n; do tar -cf /tmp/$n.tar -C /tmp/a f; echo $n; done", "1\n2\n");

    [Fact]
    public void Rsync_without_a_slash_sends_the_folder_itself() =>
        Prints(Tree + "rsync -a /tmp/a /tmp/b; ls /tmp/b", "a\n");

    [Fact]
    public void Rsync_deletes_only_when_asked_and_leaves_what_is_excluded() =>
        Prints(Tree + "mkdir /tmp/b; echo old > /tmp/b/gone; echo keep > /tmp/b/keep.log; rsync -a /tmp/a/ /tmp/b/; ls /tmp/b/gone; "
            + "rsync -a --delete --exclude='*.log' /tmp/a/ /tmp/b/; cd /tmp/b && find . -type f | sort",
            "/tmp/b/gone\n./.env\n./f\n./in/g\n./in/x.log\n./keep.log\n");

    [Fact]
    public void Rsync_says_what_it_would_do_and_does_nothing() =>
        Prints(Tree + "rsync -anv /tmp/a/ /tmp/b/ | grep -c 'DRY RUN'; ls /tmp/b 2>/dev/null || echo none", "1\nnone\n");

    [Fact]
    public void Rsync_refuses_what_it_does_not_have() =>
        Run(Tree + "rsync -a --link-dest=/tmp/a /tmp/a/ /tmp/b/").Error.Should().Contain("does not have --link-dest");

    [Fact]
    public void A_unit_written_in_etc_cannot_be_masked() =>
        Run("printf '[Service]\\nExecStart=/bin/true\\n' > /etc/systemd/system/j.service; systemctl daemon-reload; systemctl mask j")
            .Error.Should().Contain("File '/etc/systemd/system/j.service' already exists");

    [Fact]
    public void A_masked_name_cannot_start_until_it_is_unmasked() =>
        Prints("systemctl mask j 2>/dev/null; systemctl is-enabled j; systemctl start j 2>/dev/null || echo refused; "
            + "systemctl unmask j 2>/dev/null; test -e /etc/systemd/system/j.service || echo gone",
            "masked\nrefused\ngone\n");
}
