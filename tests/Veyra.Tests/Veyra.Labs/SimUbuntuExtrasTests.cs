using System;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the Ubuntu server has besides the tasks: its system cron tables, its clock and iptables.</summary>
[Trait("Category", "Labs")]
public sealed class SimUbuntuExtrasTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset At = start;
        public override DateTimeOffset GetUtcNow() => At;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static (SimCommands Shell, Clock Clock) Start()
    {
        Clock clock = new(new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.Zero));
        return (new SimCommands(new SimMachine(clock)) { Interactive = true }, clock);
    }

    [Fact]
    public void SystemCrontabAndCronD_RunTheirJobsAsTheNamedUser()
    {
        (SimCommands shell, Clock clock) = Start();
        shell.Run("echo '* * * * * root touch /tmp/from-crond' | sudo tee /etc/cron.d/note").Code.Should().Be(0);
        shell.Run("printf '#!/bin/sh\\ntouch /tmp/from-hourly\\n' | sudo tee /etc/cron.hourly/mark; sudo chmod +x /etc/cron.hourly/mark");
        clock.At = clock.At.AddMinutes(61);

        shell.Run("stat -c %U /tmp/from-crond /tmp/from-hourly").Output.Should().Be("root\nroot\n");
    }

    [Fact]
    public void TheJobsItCameWith_WriteNothingWhileTheirFoldersAreEmpty()
    {
        (SimCommands shell, Clock clock) = Start();
        clock.At = clock.At.AddMinutes(61);

        shell.Run("journalctl").Output.Should().NotContain("run-parts");
    }

    [Fact]
    public void Timedatectl_ShowsTheZoneAndThatTheClockIsKept()
    {
        (SimCommands shell, _) = Start();

        shell.Run("timedatectl").Output.Should().Contain("Mon 2027-01-04 10:00:00 UTC").And.Contain("System clock synchronized: yes");
    }

    [Fact]
    public void Iptables_ListsItsOwnEmptyChains_ToRootOnly()
    {
        (SimCommands shell, _) = Start();

        shell.Run("iptables -L").Error.Should().Contain("you must be root");
        shell.Run("sudo iptables -S").Output.Should().Be("-P INPUT ACCEPT\n-P FORWARD ACCEPT\n-P OUTPUT ACCEPT\n");
        shell.Run("sudo iptables -L -n").Output.Should().StartWith("Chain INPUT (policy ACCEPT)\ntarget     prot opt source               destination         \n\nChain FORWARD");
        shell.Run("sudo iptables -N mine").Error.Should().Contain("simulated server's iptables");
    }
}
