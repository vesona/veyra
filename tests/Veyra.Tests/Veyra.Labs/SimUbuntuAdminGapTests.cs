using System;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Admin commands behave as they do on Ubuntu 24.04; the expected text was read from real runs.</summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimUbuntuAdminGapTests
{
    /// <summary>A day in the middle of a month: on the last one, "daily" and "monthly" both mean tomorrow.</summary>
    private sealed class MidMonth : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2027, 3, 8, 14, 30, 5, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private readonly SimMachine _machine = new(new MidMonth());
    private readonly SimCommands _shell;

    public SimUbuntuAdminGapTests() => _shell = new SimCommands(_machine) { Interactive = false };

    private SimCommands.Result Run(string line) => _shell.Run(line);

    private string Output(string line) => Run(line).Output;

    private void Setup(params string[] lines)
    {
        foreach (string line in lines)
        {
            SimCommands.Result result = Run(line);
            result.Code.Should().Be(0, "{0}: {1}", line, result.Error);
        }
    }

    [Fact]
    public void UsermodG_ChangesThePrimaryGroup_AndTheHomeFolderFollows()
    {
        Setup("sudo useradd -m sam", "sudo groupadd ops", "sudo usermod -g ops sam");

        Output("id -gn sam").Should().Be("ops\n");
        Output("getent passwd sam").Should().Contain($":{_machine.Files["/home/sam"].Group switch { "ops" => Output("getent group ops").Split(':')[2], _ => "?" }}:");
        Output("getent group sam").Should().StartWith("sam:x:");
        _machine.Files["/home/sam"].Group.Should().Be("ops");

        SimCommands.Result missing = Run("sudo usermod -g nope sam");
        missing.Code.Should().Be(6);
        missing.Error.Should().Be("usermod: group 'nope' does not exist\n");
    }

    [Fact]
    public void Gpasswd_SetsTheMembers_AndTakesTheLongOptions()
    {
        Setup("sudo useradd sam", "sudo useradd priya", "sudo groupadd dev", "sudo gpasswd -M sam,priya dev");
        Output("getent group dev").Should().EndWith(":priya,sam\n");

        Run("sudo gpasswd -M sam,zed dev").Code.Should().Be(3);
        Output("getent group dev").Should().EndWith(":priya,sam\n");

        Output("sudo gpasswd --delete sam dev").Should().Be("Removing user sam from group dev\n");
        Output("sudo gpasswd --add sam dev").Should().Be("Adding user sam to group dev\n");

        Setup("sudo gpasswd -M \"\" dev");
        Output("getent group dev").Should().EndWith(":\n");
    }

    [Fact]
    public void Userdel_RemovesTheUser_AndKeepsWhatRealUserdelKeeps()
    {
        Setup("sudo useradd -m sam", "sudo userdel sam");
        Run("getent passwd sam").Code.Should().Be(2);
        Run("getent group sam").Code.Should().Be(2);
        _machine.Files["/home/sam"].Owner.Should().MatchRegex(@"\A\d+\z");

        Setup("sudo useradd -m priya", "sudo groupadd ops", "sudo usermod -g ops priya");
        SimCommands.Result kept = Run("sudo userdel -r priya");
        kept.Code.Should().Be(0);
        kept.Error.Should().Contain("group priya not removed because it is not the primary group of user priya.");
        _machine.Files.Should().NotContainKey("/home/priya");
        Run("getent group priya").Code.Should().Be(0);

        Run("sudo userdel sam").Error.Should().Be("userdel: user 'sam' does not exist\n");
        Run($"sudo userdel {SimMachine.Learner}").Code.Should().Be(8);
    }

    [Theory]
    [InlineData("a x\\nb x\\n", "0,/x/s//y/", "a y\nb x\n")]
    [InlineData("x\\nx\\n", "0,/x/s//y/", "y\nx\n")]
    [InlineData("x\\nx\\n", "0,/x/d", "x\n")]
    [InlineData("1\\na\\n2\\n3\\n", "/a/,+1d", "1\n3\n")]
    [InlineData("a x\\nb x\\n", "/a/s//Q/", "Q x\nb x\n")]
    [InlineData("a\\nb", "", "a\nb")]
    [InlineData("a\\nb", "$a\\", "a\nb\n")]
    public void Sed_ReadsTheseAsGnuSedDoes(string text, string script, string expected)
    {
        Setup($"printf '{text}' > f");

        Output($"sed '{script}' f").Should().Be(expected);
    }

    [Fact]
    public void Sed_EndsALastLineInPlace_AndRefusesWhatGnuSedRefuses()
    {
        Setup("printf 'a\\nb' > f", "sed -i -e '$a\\' f");
        Output("cat f").Should().Be("a\nb\n");

        Run("sed '0,5p' f").Error.Should().Be("sed: -e expression #1, char 4: invalid usage of line address 0\n");
    }

    [Fact]
    public void SedInPlace_OnSomeoneElsesFileInTmp_IsRefused()
    {
        Setup("sudo useradd sam", "sudo useradd priya", "echo hi > /tmp/o", "sudo chown sam /tmp/o", "sudo chmod 666 /tmp/o");

        SimCommands.Result refused = Run("sudo -u priya sed -i s/hi/yo/ /tmp/o");
        refused.Code.Should().Be(4);
        refused.Error.Should().Contain("Operation not permitted");
        Output("cat /tmp/o").Should().Be("hi\n");

        Setup("sudo -u sam sed -i s/hi/yo/ /tmp/o");
        Output("cat /tmp/o").Should().Be("yo\n");
    }

    [Fact]
    public void FindMtime_WorksWithDelete()
    {
        Setup("mkdir d", "touch d/new d/old");
        _machine.Files[$"/home/{SimMachine.Learner}/d/old"].Modified = _machine.Now.AddDays(-10);

        Output("find d -type f -mtime +7").Should().Be("d/old\n");
        Output("find d -type f -mtime -7").Should().Be("d/new\n");
        Setup("find d -type f -mtime +7 -delete");
        Output("ls d").Should().Be("new\n");
    }

    [Theory]
    [InlineData("123", "== +([0-9])", "yes")]
    [InlineData("12a", "== +([0-9])", "no")]
    [InlineData("v1.22", "== v+([0-9]).+([0-9])", "yes")]
    [InlineData("ab", "== @(ab|cd)", "yes")]
    [InlineData("12", "!= +([[:digit:]])", "no")]
    public void ExtendedGlobs_WorkInsideATestInAScript(string value, string test, string expected)
    {
        Setup($"printf 'shopt -s extglob\\nif [[ $1 {test} ]]; then echo yes; else echo no; fi\\n' > t.sh");

        Output($"bash t.sh {value}").Should().Be(expected + "\n");
    }

    [Fact]
    public void Sleep_TakesInfinity() => Run("sleep infinity").Code.Should().Be(0);

    [Fact]
    public void AOneshotUnit_RunsEveryExecStartInOrder()
    {
        Unit("m.service", "[Service]\nType=oneshot\nExecStart=/bin/touch /tmp/a\nExecStart=/bin/mv /tmp/a /tmp/b\n");
        Setup("sudo systemctl start m");

        _machine.Files.Should().ContainKey("/tmp/b").And.NotContainKey("/tmp/a");

        Unit("p.service", "[Service]\nType=oneshot\nExecStart=/bin/false\nExecStart=/bin/touch /tmp/c\n");
        Run("sudo systemctl start p").Code.Should().NotBe(0);
        _machine.Files.Should().NotContainKey("/tmp/c");
    }

    [Fact]
    public void ASimpleUnit_WithTwoExecStarts_IsNotLoaded()
    {
        Unit("n.service", "[Service]\nExecStart=/bin/true\nExecStart=/bin/true\n");

        Run("sudo systemctl start n").Error.Should().Contain("Unit n.service has a bad unit file setting.");
        Output("systemctl status n").Should().Contain("Loaded: bad-setting");
    }

    [Fact]
    public void AnEditedBackupTimer_TakesEffectOnlyAfterDaemonReload()
    {
        _machine.Apply(new StepSpec { Op = OperationCatalog.InstallBackup, Args = { ["data"] = "orders" } });
        Setup("sudo systemctl enable --now veyra-backup.timer");
        string before = Output("systemctl list-timers");

        Setup($"sudo sed -i 's/-\\* 02/-01 02/' {BackupJob.TimerPath}");
        Output("systemctl list-timers").Should().Be(before);
        Run("systemctl status veyra-backup.timer").Error.Should().Contain("changed on disk");

        Setup("sudo systemctl daemon-reload");
        Output("systemctl list-timers").Should().NotBe(before);
    }

    [Fact]
    public void Reenable_MakesTheLinkAnew()
    {
        Unit("t.timer", "[Timer]\nOnCalendar=daily\n[Install]\nWantedBy=timers.target\n");
        Setup("sudo systemctl enable t.timer", "sudo sed -i 's/timers.target/multi-user.target/' /etc/systemd/system/t.timer");

        string again = Output("sudo systemctl reenable t.timer");

        again.Should().Contain("Removed").And.Contain("multi-user.target.wants/t.timer");
        Run("sudo systemctl reenable nothing").Error.Should().Be("Failed to reenable unit: Unit file nothing.service does not exist.\n");
    }

    [Fact]
    public void RsyncBackup_KeepsWhatItOverwritesAndDeletes()
    {
        Setup("mkdir s d", "echo new1 > s/f", "echo old > d/f", "echo gone > d/extra", "rsync -ab --delete s/ d/");

        Output("cat d/f~").Should().Be("old\n");
        Output("cat d/extra~").Should().Be("gone\n");
        Output("cat d/f").Should().Be("new1\n");

        Setup("echo newer > s/f", "rsync -a --backup-dir=kept s/ d/");
        Output("cat d/kept/f").Should().Be("new1\n");
    }

    [Fact]
    public void DockerRunMount_BindsAFolder_AndDoesNotMakeAMissingOne()
    {
        Setup("sudo mkdir /srv/site");

        SimCommands.Result missing = Run("sudo docker run --mount type=bind,src=/nonexist,dst=/data alpine true");
        missing.Code.Should().Be(125);
        missing.Error.Should().Contain("bind source path does not exist: /nonexist");
        _machine.Files.Should().NotContainKey("/nonexist");

        Setup("sudo docker run -d --name web --mount type=bind,source=/srv/site,target=/usr/share/nginx/html,readonly nginx");
        Output("sudo docker inspect web").Should().Contain("\"Source\": \"/srv/site\"").And.Contain("\"RW\": false");
    }

    private void Unit(string name, string text)
    {
        _machine.Put(SimMachine.UnitFolder + name, text);
        Setup("sudo systemctl daemon-reload");
    }
}
