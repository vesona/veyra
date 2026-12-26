using System;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>The clock is told the time, so these do not depend on how fast or busy the computer is.</summary>
public sealed class SimScriptClockTests
{
    private TimeSpan _time, _processor;

    private SimScriptClock Clock() => new(() => _time, () => _processor);

    private void Pass(int seconds, int had) =>
        (_time, _processor) = (_time + TimeSpan.FromSeconds(seconds), _processor + TimeSpan.FromSeconds(had));

    [Theory]
    [InlineData(4, 4, false)]
    [InlineData(5, 5, true)]
    [InlineData(30, 2, false)]
    [InlineData(60, 0, true)]
    public void Clock_time_alone_does_not_stop_a_script(int seconds, int had, bool stopped)
    {
        SimScriptClock clock = Clock();
        Pass(seconds, had);
        clock.Expired().Should().Be(stopped);
    }

    [Fact]
    public void Each_command_starts_the_time_again_and_none_counts_while_one_runs()
    {
        SimScriptClock clock = Clock();
        Pass(4, 4);
        clock.Began();
        Pass(100, 100);
        clock.Expired().Should().BeFalse();
        clock.Ended();
        Pass(4, 4);
        clock.Expired().Should().BeFalse();
        Pass(1, 1);
        clock.Expired().Should().BeTrue();
    }
}
