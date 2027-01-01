using System;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

/// <summary>Ordinary things a script does, which must work as they do on a real server.</summary>
[Trait("Category", "Labs")]
public sealed class SimScriptToolTests
{
    private static SimCommands Shell()
    {
        var shell = new SimCommands(new SimMachine()) { Interactive = false };
        shell.Run("printf 'b 2\\na 1\\nb 3\\n' > nums; printf 'a\\nb\\nc\\n' > left; printf 'b\\nd\\n' > right");
        return shell;
    }

    [Theory]
    // awk
    [InlineData("awk '{ s[$1] += $2 } END { if (\"a\" in s && !(\"z\" in s)) print \"yes\" }' nums", "yes\n")]
    [InlineData("awk 'BEGIN { i = 0; while (i < 9) { i++; if (i == 2) continue; if (i == 4) break; print i } }'", "1\n3\n")]
    [InlineData("awk '{ print ($2 > 1 ? \"big\" : \"small\") }' nums", "big\nsmall\nbig\n")]
    [InlineData("awk 'NR == 1 { $2 = \"x\"; print }' nums", "b x\n")]
    [InlineData("awk '{ print $1 > \"out\" } $2 > 2 { print \"more\" >> \"out\" }' nums; cat out", "b\na\nb\nmore\n")]
    [InlineData("awk '{ a[$1] = 1 } END { delete a[\"a\"]; for (k in a) print k }' nums", "b\n")]
    // sed
    [InlineData("sed '1a after' left", "a\nafter\nb\nc\n")]
    [InlineData("sed '/b/i\\before' left", "a\nbefore\nb\nc\n")]
    [InlineData("sed '2,3c\\new' left", "a\nnew\n")]
    [InlineData("sed -n '$a end' left", "end\n")]
    // small tools
    [InlineData("paste -sd, left", "a,b,c\n")]
    [InlineData("paste left right", "a\tb\nb\td\nc\t\n")]
    [InlineData("comm -12 left right", "b\n")]
    [InlineData("comm -13 left right", "d\n")]
    [InlineData("comm left right", "a\n\t\tb\nc\n\td\n")]
    [InlineData("realpath left", "/home/learner/left\n")]
    [InlineData("find left -printf '%s %f %u\\n'", "6 left learner\n")]
    public void It_prints_what_a_server_prints(string command, string printed)
    {
        SimCommands.Result result = Shell().Run(command);
        (result.Error, result.Output).Should().Be(("", printed.Replace("learner", SimMachine.Learner, StringComparison.Ordinal)));
    }

    [Fact]
    public void Mktemp_makes_a_private_file_or_folder()
    {
        SimCommands shell = Shell();
        shell.Run("t=$(mktemp); d=$(mktemp -d); echo hi > \"$t\"; touch \"$d/x\"");
        shell.Run("cat \"$t\"; stat -c %a \"$t\" \"$d\"; ls \"$d\"").Output.Should().Be("hi\n600\n700\nx\n");
        shell.Run("mktemp nameXX").Code.Should().Be(1);
    }

    [Fact]
    public void Git_can_commit_quietly_and_answer_whether_anything_changed()
    {
        SimCommands shell = Shell();
        shell.Run("mkdir repo; cd repo; git init -q; git config user.name a; git config user.email a@b.c; echo 1 > f; git add f");
        shell.Run("git diff --cached --quiet").Code.Should().Be(1);
        SimCommands.Result commit = shell.Run("git commit -qm first");
        (commit.Code, commit.Output, commit.Error).Should().Be((0, "", ""));
        shell.Run("git diff --quiet").Code.Should().Be(0);
        shell.Run("echo 2 > f");
        shell.Run("git diff --quiet").Code.Should().Be(1);
        shell.Run("git commit --quiet -a --message=second; git log --oneline").Output.Should().Contain("second");
    }
}

/// <summary>Ways of writing a service unit that a real systemd accepts.</summary>
public sealed class SimServiceWordingTests
{
    [Theory]
    [InlineData("User=nobody\nExecStart=/usr/bin/python3 -m http.server 8088 --bind=127.0.0.1 --directory=/srv")]
    [InlineData("DynamicUser=yes\nExecStart=/usr/bin/env python3 -m http.server -b 127.0.0.1 -d /srv 8088")]
    [InlineData("User=nobody\nWorkingDirectory=/srv\nExecStart=/bin/sh -c 'exec python3 -m http.server -b 127.0.0.1 8088'")]
    public void The_page_is_served(string settings)
    {
        var shell = new SimCommands(new SimMachine()) { Interactive = false };
        shell.Run("sudo mkdir -p /srv; echo hello | sudo tee /srv/index.html");
        shell.Write("/etc/systemd/system/page.service", $"[Service]\n{settings}\n", "root").Should().BeNull();
        shell.Run("sudo systemctl daemon-reload && sudo systemctl start page").Code.Should().Be(0);
        shell.Run("curl -s http://127.0.0.1:8088/index.html").Output.Should().Be("hello\n");
    }

    [Fact]
    public void Crontab_takes_the_user_before_or_after_what_to_do()
    {
        var shell = new SimCommands(new SimMachine()) { Interactive = false };
        shell.Run("sudo crontab -l -u root").Error.Should().Contain("no crontab for root");
    }
}
