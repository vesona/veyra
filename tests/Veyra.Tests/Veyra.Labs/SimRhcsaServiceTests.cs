using System;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Services that go wrong on the practice server, and what systemctl says about them.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaServiceTests
{
    // A root shell on a practice server, with a one-off service that runs one command.
    private static SimCommands Root(string command)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        shell.Run($"printf '[Unit]\\nDescription=Nightly job\\n[Service]\\nType=oneshot\\nExecStart={command}\\n' > /etc/systemd/system/nightly.service");
        shell.Run("systemctl daemon-reload").Code.Should().Be(0);
        return shell;
    }

    [Fact]
    public void A_one_off_service_that_goes_wrong_is_shown_as_failed()
    {
        SimCommands shell = Root("/usr/bin/false");

        SimCommands.Result start = shell.Run("systemctl start nightly");
        start.Code.Should().Be(1);
        start.Error.Should().StartWith("Job for nightly.service failed");

        shell.Run("systemctl status nightly").Output.Should().StartWith("× nightly.service - Nightly job").And.Contain("Active: failed (Result: exit-code)");
        shell.Run("systemctl is-active nightly").Output.Should().Be("failed\n");
        shell.Run("systemctl is-failed nightly").Code.Should().Be(0);
        shell.Run("systemctl --failed").Output.Should().Contain("nightly.service").And.Contain("1 loaded units listed.").And.NotContain("crond.service");
        shell.Run("systemctl list-units --state failed").Output.Should().Be(shell.Run("systemctl --state=failed").Output);
    }

    [Fact]
    public void A_failure_is_forgotten_once_the_service_works_or_is_reset()
    {
        SimCommands shell = Root("/usr/bin/false");
        shell.Run("systemctl start nightly");
        shell.Run("systemctl reset-failed nightly").Code.Should().Be(0);
        shell.Run("systemctl is-failed nightly").Output.Should().Be("inactive\n");

        shell.Run("systemctl start nightly");
        shell.Run("sed -i 's/false/true/' /etc/systemd/system/nightly.service; systemctl daemon-reload");
        shell.Run("systemctl start nightly").Code.Should().Be(0);
        shell.Run("systemctl --failed").Output.Should().Contain("0 loaded units listed.");
    }

    [Fact]
    public void A_dash_before_the_program_lets_it_go_wrong()
    {
        SimCommands shell = Root("-/usr/bin/false");
        shell.Run("systemctl start nightly").Code.Should().Be(0);
        shell.Run("systemctl is-failed nightly").Code.Should().Be(1);
    }

    [Fact]
    public void A_killed_service_has_failed_and_a_stopped_one_has_not()
    {
        SimCommands shell = Root("/usr/bin/true");
        shell.Run("kill -9 $(pidof chronyd); systemctl is-failed chronyd").Output.Should().Be("failed\n");
        // Rocky's own crond unit has Restart=on-failure.
        shell.Run("kill -9 $(pidof crond); systemctl is-active crond").Output.Should().Be("active\n");
        shell.Run("systemctl stop atd; systemctl is-failed atd").Output.Should().Be("inactive\n");
    }

    [Fact]
    public void A_command_typed_over_two_lines_does_not_break_the_list_of_processes()
    {
        SimCommands shell = Root("/usr/bin/true");
        shell.Run("sleep 500 'first\npid=7' &");
        SimCommands.Result list = shell.Run("ps aux");
        list.Error.Should().BeEmpty();
        list.Output.Should().Contain("sleep 500 first pid=7").And.Contain("systemd");
    }

    [Fact]
    public void A_background_command_writes_to_the_file_it_was_given()
    {
        SimCommands shell = Root("/usr/bin/true");
        shell.Run("echo one > /tmp/quick &").Output.Should().Be("[1] 2990\n[1]+  Done                    echo one > /tmp/quick\n");
        shell.Run("cat /tmp/quick").Output.Should().Be("one\n");

        // A program that goes on for a while has its file from the start.
        shell.Run("sleep 600 > /tmp/slow 2>&1 &").Error.Should().BeEmpty();
        shell.Run("test -f /tmp/slow").Code.Should().Be(0);
        shell.Run("sleep 600 > /missing/slow &").Error.Should().Contain("No such file or directory");

        shell.Run("nohup echo two &").Error.Should().Contain("nohup.out");
        shell.Run("cat nohup.out").Output.Should().Be("two\n");
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 3, 2, 10, 0, 30, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Pass(TimeSpan time) => _now += time;
    }

    // The same root shell, with a timer that is due each minute, on a clock the test moves.
    private static (SimCommands Shell, Clock Clock) WithClock()
    {
        Clock clock = new();
        SimulatedLab lab = new(clock);
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        shell.Run("printf '#!/bin/bash\\ndate +%%H:%%M >> /tmp/runs\\n' > /usr/local/bin/stamp; chmod +x /usr/local/bin/stamp");
        shell.Run("printf '[Service]\\nType=oneshot\\nExecStart=/usr/local/bin/stamp\\n' > /etc/systemd/system/stamp.service");
        shell.Run("printf '[Timer]\\nOnCalendar=*:*\\n' > /etc/systemd/system/stamp.timer");
        shell.Run("systemctl daemon-reload").Code.Should().Be(0);
        return (shell, clock);
    }

    [Theory]
    [InlineData("echo '* * * * * /usr/local/bin/stamp' | crontab -")]
    [InlineData("systemctl start stamp.timer")]
    public void After_a_long_pause_the_newest_runs_are_made_each_at_its_own_time(string schedule)
    {
        (SimCommands shell, Clock clock) = WithClock();
        shell.Run(schedule).Code.Should().Be(0);

        clock.Pass(TimeSpan.FromHours(9));

        string[] runs = shell.Run("cat /tmp/runs").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        runs.Should().OnlyHaveUniqueItems().And.HaveCountGreaterThan(150).And.HaveCountLessThan(210);
        runs[^1].Should().Be("19:00");
        runs[^2].Should().Be("18:59");
    }

    [Fact]
    public void A_job_of_at_sees_the_time_it_was_planned_for()
    {
        (SimCommands shell, Clock clock) = WithClock();
        shell.Run("echo /usr/local/bin/stamp | at 10:20").Code.Should().Be(0);

        clock.Pass(TimeSpan.FromHours(2));

        shell.Run("cat /tmp/runs; date +%H:%M").Output.Should().Be("10:20\n12:00\n");
    }

    [Fact]
    public void Lsattr_lists_the_top_folder()
    {
        SimCommands shell = Root("/usr/bin/true");
        shell.Run("lsattr /").Output.Should().Contain(" /etc\n");
    }
}
