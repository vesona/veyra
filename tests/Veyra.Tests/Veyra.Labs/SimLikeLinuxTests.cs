using Veyra.Labs.Environments;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Habits of the GNU tools, each as seen on Ubuntu 24.04 with coreutils 9.4 and sed 4.9.</summary>
[Trait("Category", "Labs")]
public sealed class SimLikeLinuxTests
{
    private static SimCommands Shell(params string[] lines)
    {
        SimCommands shell = new(new SimMachine()) { Interactive = true };
        foreach (string line in lines)
        {
            shell.Run(line).Code.Should().Be(0, line);
        }
        return shell;
    }

    [Fact]
    public void SedInPlace_WritesANewFile_SoAHardLinkKeepsTheOldContent()
    {
        SimCommands shell = Shell("cd /tmp", "echo a > f", "ln f g", "chmod 6750 f", "sed -i s/a/b/ f");

        shell.Run("cat f").Output.Should().Be("b\n");
        shell.Run("cat g").Output.Should().Be("a\n");
        shell.Run("stat -c %a f").Output.Should().Be("6750\n");
    }

    [Fact]
    public void SedInPlace_TurnsASymbolicLinkIntoAFile_UnlessToldToFollowIt()
    {
        SimCommands shell = Shell("cd /tmp", "echo a > f", "ln -s f s", "sed -i s/a/b/ s");
        shell.Run("cat f").Output.Should().Be("a\n");
        shell.Run("cat s").Output.Should().Be("b\n");

        shell = Shell("cd /tmp", "echo a > f", "ln -s f s", "sed -i --follow-symlinks s/a/b/ s");
        shell.Run("cat f").Output.Should().Be("b\n");
    }

    [Theory]
    [InlineData("6755", "sudo chown root f", "755")]
    [InlineData("6755", "sudo chgrp root f", "755")]
    [InlineData("6644", "sudo chown root f", "2644")]
    public void ChangingTheOwnerDropsSetUserAndSetGroupId(string mode, string change, string left)
    {
        SimCommands shell = Shell("cd /tmp", "echo a > f", $"sudo chmod {mode} f", change);

        shell.Run("stat -c %a f").Output.Should().Be(left + "\n");
    }

    // In the whole shell too, what is neither piped nor kept goes to the terminal, where ls quotes a name with a space.
    [Theory]
    [InlineData("ls t; (true)", "'a file'\n")]
    [InlineData("ls t | cat; (true)", "a file\n")]
    [InlineData("x=$(ls t); (echo \"$x\")", "a file\n")]
    public void LsQuotesOnlyForTheTerminal(string line, string output)
    {
        SimCommands shell = Shell("cd /tmp", "mkdir t", "touch \"t/a file\"");

        shell.Run(line).Output.Should().Be(output);
    }

    [Fact]
    public void Find_SaysWhenAPatternWasNotQuoted()
    {
        SimCommands shell = Shell("cd /tmp", "touch w1.log w2.log");

        shell.Run("find . -name w*").Error.Should().Be("find: paths must precede expression: `w2.log'\nfind: possible unquoted pattern after predicate `-name'?\n");
        shell.Run("find . -name w1.log nothere").Error.Should().Be("find: paths must precede expression: `nothere'\n");
    }

    [Fact]
    public void ChangingTheOwnerOfAFolderKeepsItsSetGroupId()
    {
        SimCommands shell = Shell("cd /tmp", "mkdir d", "sudo chmod 2775 d", "sudo chown root d");

        shell.Run("stat -c %a d").Output.Should().Be("2775\n");
    }

    [Fact]
    public void Ls_QuotesNamesOnATerminal_AndNotIntoAPipe()
    {
        SimCommands shell = Shell("mkdir /tmp/q", "cd /tmp/q", "touch 'a b' plain \"it's\" 'br[1]' col:on");

        shell.Run("ls -1").Output.Should().Be("'a b'\n'br[1]'\ncol:on\n\"it's\"\nplain\n");
        shell.Run("ls").Output.Should().Contain("'a b'").And.Contain(" plain");
        shell.Run("ls | cat").Output.Should().Be("a b\nbr[1]\ncol:on\nit's\nplain\n");
        shell.Run("ls -N -1").Output.Should().StartWith("a b\n");
    }

    [Theory]
    [InlineData("printf '%+d %05d|' 5 7", "+5 00007|")]
    [InlineData("printf '%05.1f %-4s| %.3s' 3.14159 ab abcdef", "003.1 ab  | abc")]
    [InlineData("echo {1..5..2} {e..a..2}", "1 3 5 e c a\n")]
    public void NumbersAreWrittenAsTheRealToolsWriteThem(string line, string expected)
    {
        Shell().Run(line).Output.Should().Be(expected);
    }

    // Real XFS: an empty folder is 6 bytes, a name adds 8 and its length, and such a folder counts no block.
    [Fact]
    public void Ls_ShowsSmallFolderSizesOnThePracticeServer()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine) { Interactive = false };
        shell.Run("mkdir /home/student/d /home/student/d/empty");
        shell.Run("mkdir /home/student/d/one && touch /home/student/d/one/21-cloudinit.conf");

        shell.Run("stat -c %s /home/student/d/empty /home/student/d/one").Output.Should().StartWith("6\n");
        shell.Run("stat -c %s /home/student/d/one").Output.Should().Be("31\n");
        shell.Run("ls -l /home/student/d").Output.Should().StartWith("total 0\n");
    }

    [Fact]
    public void Ls_SaysWhatItCannotFindFirst()
    {
        SimCommands.Result result = Shell().Run("ls /etc/hosts /nothing");

        result.Mixed.Should().Be("ls: cannot access '/nothing': No such file or directory\n/etc/hosts\n");
    }

    [Fact]
    public void Last_ShowsWhoSignedIn_AndLastbNeedsRoot()
    {
        Shell().Run("last").Output.Should().Contain("still logged in").And.Contain("wtmp begins");
        Shell().Run("lastb").Code.Should().Be(1);
        Shell().Run("sudo lastb").Output.Should().Contain("btmp begins");
    }

    // Exercise checks ask this way, and the interpreter's own test does not look at permissions.
    [Fact]
    public void BashDashC_StillRefusesAFileThatMayNotBeRead()
    {
        SimCommands shell = Shell("sudo mkdir /srv/closed", "sudo chmod 700 /srv/closed", "sudo touch /srv/closed/f");

        shell.Run("bash -c '[ -r /srv/closed/f ]'").Code.Should().Be(1);
    }

    [Fact]
    public void RootsNewFilesOnAShareBelongToNobody()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        lab.Machine.Apply(new StepSpec { Op = "rhcsa_network_export", Args = new() { ["path"] = "/srv/nfs-demo/projects", ["file"] = "plan.txt", ["text"] = "plan" } });
        SimCommands shell = new(lab.Machine) { Interactive = false };
        shell.Run("sudo mkdir -p /mnt/p && sudo mount -t nfs serverb:/srv/nfs-demo/projects /mnt/p").Error.Should().BeEmpty();
        shell.Run("sudo touch /mnt/p/byroot");

        shell.Run("stat -c %U:%G /mnt/p/byroot").Output.Should().Be("nobody:nobody\n");
    }
}
