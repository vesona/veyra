using System;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>git on the simulated server. Outputs and commit ids were compared with git 2.43 on Ubuntu 24.04.</summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimGitTests
{
    private sealed class Clock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => new(2026, 3, 2, 10, 0, 0, TimeSpan.Zero);
    }

    private static SimCommands Shell(params string[] lines)
    {
        SimCommands shell = new(new SimMachine(new Clock())) { Interactive = false };
        foreach (string line in lines)
        {
            shell.Run(line);
        }

        return shell;
    }

    private static SimCommands Repository(params string[] lines) =>
        Shell(["git config --global user.name Sam", "git config --global user.email sam@example.com", "git init -q p", "cd p",
            "printf 'a\\nb\\nc\\n' > f.txt", "git add f.txt", "git commit -m first", .. lines]);

    [Fact]
    public void A_commit_has_the_id_real_git_gives_it()
    {
        SimCommands shell = Repository("mkdir d; echo z > d/z", "git add .");

        shell.Run("git commit -m 'add z'").Output.Should().Be("[master 1a35139] add z\n 1 file changed, 1 insertion(+)\n create mode 100644 d/z\n");
        shell.Run("git log --oneline").Output.Should().Be("1a35139 add z\n5e709fe first\n");
    }

    [Fact]
    public void Status_and_diff_show_what_changed()
    {
        SimCommands shell = Repository("printf 'a\\nB\\nc\\n' > f.txt", "echo n > new");

        shell.Run("git status -s").Output.Should().Be(" M f.txt\n?? new\n");
        shell.Run("git diff").Output.Should().Contain("@@ -1,3 +1,3 @@\n a\n-b\n+B\n c\n");
        shell.Run("git restore f.txt; git status -s").Output.Should().Be("?? new\n");
    }

    [Fact]
    public void A_merge_with_a_clash_is_marked_and_can_be_finished()
    {
        SimCommands shell = Repository(
            "git switch -c side", "printf 'a\\nSIDE\\nc\\n' > f.txt", "git commit -am side",
            "git switch master", "printf 'a\\nMAIN\\nc\\n' > f.txt", "git commit -am main");

        SimCommands.Result merge = shell.Run("git merge side");

        merge.Code.Should().Be(1);
        merge.Output.Should().Contain("CONFLICT (content): Merge conflict in f.txt");
        shell.Run("cat f.txt").Output.Should().Be("a\n<<<<<<< HEAD\nMAIN\n=======\nSIDE\n>>>>>>> side\nc\n");
        shell.Run("git status -s").Output.Should().Be("UU f.txt\n");
        shell.Run("git commit -m early").Code.Should().Be(128);

        shell.Run("printf 'a\\nBOTH\\nc\\n' > f.txt; git add f.txt; git commit -m joined").Code.Should().Be(0);
        shell.Run("git log -n 1").Output.Should().Contain("Merge: ");
        shell.Run("git status").Output.Should().Contain("nothing to commit, working tree clean");
    }

    [Fact]
    public void Changes_to_both_of_two_distant_places_merge_on_their_own()
    {
        SimCommands shell = Repository(
            "seq 1 20 > n", "git add n", "git commit -m numbers", "git switch -c side", "sed -i 's/^2$/two/' n", "git commit -am two",
            "git switch master", "sed -i 's/^18$/eighteen/' n", "git commit -am eighteen");

        shell.Run("git merge side").Output.Should().Contain("Merge made by the 'ort' strategy.");
        shell.Run("grep -c '[a-z]' n").Output.Should().Be("2\n");
    }

    [Fact]
    public void Revert_and_reset_undo()
    {
        SimCommands shell = Repository("echo d >> f.txt", "git commit -am more");

        shell.Run("git revert --no-edit HEAD").Output.Should().Contain("Revert \"more\"");
        shell.Run("cat f.txt").Output.Should().Be("a\nb\nc\n");
        shell.Run("git reset --hard HEAD~2").Output.Should().StartWith("HEAD is now at 5e709fe first");
    }

    [Fact]
    public void Git_refuses_what_a_real_one_refuses_and_says_what_it_lacks()
    {
        Shell("git status").Run("git status").Error.Should().Contain("not a git repository");
        Shell("git init -q p; cd p; touch f; git add f").Run("git commit -m x").Error.Should().Contain("Please tell me who you are");
        Repository().Run("sudo git status").Error.Should().Contain("dubious ownership");
        Repository().Run("git push").Error.Should().Contain("No configured push destination");
        Repository().Run("git bisect").Error.Should().Contain("does not have git bisect");
        Repository("echo x > .env", "echo .env > .gitignore").Run("git status -s").Output.Should().Be("?? .gitignore\n");
    }
}
