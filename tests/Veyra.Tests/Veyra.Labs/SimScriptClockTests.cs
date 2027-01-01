using System;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>The clock is told the time, so these do not depend on how fast or busy the computer is.</summary>
[Trait("Category", "Labs")]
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
        clock.TookUp();
        Pass(seconds, had);
        clock.Expired().Should().Be(stopped);
    }

    [Fact]
    public void Each_command_starts_the_time_again_and_none_counts_while_one_runs()
    {
        SimScriptClock clock = Clock();
        clock.TookUp();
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

    // Other work of the app may use the processor all that time.
    [Fact]
    public void Waiting_for_a_thread_is_not_the_scripts_own_time()
    {
        SimScriptClock clock = Clock();
        Pass(50, 200);
        clock.Expired().Should().BeFalse();
        clock.Idle().Should().Be(TimeSpan.FromSeconds(50));
        clock.TookUp();
        Pass(3, 3);
        clock.LetGo();
        Pass(50, 200);
        clock.Expired().Should().BeFalse();
        clock.TookUp();
        clock.Idle().Should().Be(TimeSpan.Zero);
        Pass(1, 1);
        clock.Expired().Should().BeFalse();
        Pass(1, 1);
        clock.Expired().Should().BeTrue();
    }

    [Fact]
    public void Two_threads_at_once_count_once()
    {
        SimScriptClock clock = Clock();
        clock.TookUp();
        clock.TookUp();
        Pass(4, 8);
        clock.LetGo();
        clock.Expired().Should().BeFalse();
        clock.Idle().Should().Be(TimeSpan.Zero);
        Pass(1, 1);
        clock.Expired().Should().BeTrue();
    }
}
