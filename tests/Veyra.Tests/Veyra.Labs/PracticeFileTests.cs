using System.IO;
using System.Threading.Tasks;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class PracticeFileTests
{
    private static StepSpec File(string path, string text) =>
        new() { Op = "install_home_file", Args = { ["path"] = path, ["text"] = text } };

    private static async Task<bool> Holds(SimulatedLab lab, string type, string path, string line = "")
    {
        CheckProbe probe = CheckCatalog.Probe(new ConditionSpec { Type = type, Args = { ["path"] = path, ["line"] = line } });
        string[] output = await lab.RunChecksAsync([probe.Command], TestContext.Current.CancellationToken);
        return probe.Passes(output[0]);
    }

    private static void Type(SimulatedLab lab, string line) => new SimCommands(lab.Machine).Run(line, SimMachine.Learner);

    [Fact]
    public async Task The_checks_follow_what_the_learner_does_with_the_files()
    {
        var lab = new SimulatedLab();
        lab.Machine.Apply(File("desk/notes/list.txt", "first line\nsecond line\n"));

        (await Holds(lab, "home_path_exists", "desk/notes/list.txt")).Should().BeTrue();
        (await Holds(lab, "home_path_gone", "desk/notes/list.txt")).Should().BeFalse();
        (await Holds(lab, "home_file_has_line", "desk/notes/list.txt", "third line")).Should().BeFalse();

        // The folders are the learner's own, so no sudo is needed.
        Type(lab, "echo '  third line ' >> desk/notes/list.txt");
        (await Holds(lab, "home_file_has_line", "desk/notes/list.txt", "third line")).Should().BeTrue();

        Type(lab, "mv desk/notes/list.txt desk/list.txt");
        (await Holds(lab, "home_path_gone", "desk/notes/list.txt")).Should().BeTrue();
        (await Holds(lab, "home_path_exists", "desk/list.txt")).Should().BeTrue();
        (await Holds(lab, "home_file_has_line", "desk/notes/list.txt", "first line")).Should().BeFalse();
    }

    [Fact]
    public async Task A_line_counts_as_gone_only_when_the_file_is_still_there_without_it()
    {
        var lab = new SimulatedLab();
        lab.Machine.Apply(File("desk/list.txt", "first line\nsecond line\n"));
        (await Holds(lab, "home_file_lacks_line", "desk/list.txt", "first line")).Should().BeFalse();

        Type(lab, "sed -i '/first/d' desk/list.txt");
        (await Holds(lab, "home_file_lacks_line", "desk/list.txt", "first line")).Should().BeTrue();

        Type(lab, "rm desk/list.txt");
        (await Holds(lab, "home_file_lacks_line", "desk/list.txt", "first line")).Should().BeFalse();
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData(".bashrc")]
    [InlineData("a b")]
    [InlineData("x;rm")]
    [InlineData("$(id)")]
    public void A_path_that_could_leave_the_home_folder_or_reach_a_shell_is_refused(string path)
    {
        System.Action apply = () => OperationCatalog.Validate(File(path, "text\n"));
        apply.Should().Throw<InvalidDataException>();
        System.Action check = () => CheckCatalog.Probe(new ConditionSpec { Type = "home_path_exists", Args = { ["path"] = path } });
        check.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void The_script_for_a_real_machine_gives_every_new_folder_to_the_learner()
    {
        string script = OperationCatalog.ToScript(File("desk/notes/list.txt", "hello\n"));

        script.Should().Contain("-o veyralab -g veyralab /home/veyralab/desk\n")
            .And.Contain("-o veyralab -g veyralab /home/veyralab/desk/notes\n")
            .And.Contain("chown veyralab:veyralab /home/veyralab/desk/notes/list.txt")
            .And.NotContain("hello");
    }

    [Fact]
    public void Help_is_short_and_says_so()
    {
        var shell = new SimCommands(new SimMachine());
        SimCommands.Result help = shell.Run("ls --help", SimMachine.Learner);

        help.Code.Should().Be(0);
        help.Output.Should().StartWith("Usage: ls [OPTION]... [FILE]...\n").And.Contain("simulated server");
        shell.Run("echo --help", SimMachine.Learner).Output.Should().Be("--help\n");
    }
}
