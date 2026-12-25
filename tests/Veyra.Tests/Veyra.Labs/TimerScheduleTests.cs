using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Timers are judged by when they run, however the schedule is written.</summary>
public sealed class TimerScheduleTests
{
    private static string Timer(params string[] lines) => $"[Timer]\n{string.Join('\n', lines)}\n\n[Install]\nWantedBy=timers.target\n";

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("OnCalendar=daily")]
    [InlineData("OnCalendar=Daily")]
    [InlineData("OnCalendar=daily UTC")]
    [InlineData("OnCalendar=*-*-* 02:00:00")]
    [InlineData("OnCalendar=*-*-* 2:00")]
    [InlineData("OnCalendar=02:00")]
    [InlineData("OnCalendar=*-* 02:00")]
    [InlineData("OnCalendar=*-*-1..31 23:45")]
    [InlineData("OnCalendar=Mon..Sun 03:00")]
    [InlineData("OnCalendar=Monday,Tue..Sun *-*-* 03:00")]
    [InlineData("OnCalendar=*-01..12-* 03:00")]
    [InlineData("OnCalendar=Mon..Fri 02:00\nOnCalendar=Sat,Sun 04:00")]
    [InlineData("OnCalendar=hourly\nOnCalendar=\nOnCalendar=01:00")]
    [InlineData("OnCalendar=monthly\nOnCalendar=02:00")]
    [InlineData("OnBootSec=10min\nOnUnitActiveSec=1d")]
    [InlineData("OnActiveSec=1min\nOnUnitActiveSec=24h")]
    public void ATimerThatRunsOnceADay_IsDaily(string lines) => CheckCatalog.RunsDaily(Timer(lines)).Should().BeTrue();

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("OnCalendar=hourly")]
    [InlineData("OnCalendar=weekly")]
    [InlineData("OnCalendar=monthly")]
    [InlineData("OnCalendar=*-*-01 02:00")]
    [InlineData("OnCalendar=Mon..Fri 02:00")]
    [InlineData("OnCalendar=*-*-* 02,14:00")]
    [InlineData("OnCalendar=*-*-* *:00")]
    [InlineData("OnCalendar=*-*-* 25:00")]
    [InlineData("OnCalendar=every night")]
    [InlineData("OnCalendar=daily\nOnUnitActiveSec=1h")]
    [InlineData("OnUnitActiveSec=1d")]
    [InlineData("OnCalendar=daily\nOnCalendar=")]
    public void AnyOtherTimer_IsNotDaily(string lines) => CheckCatalog.RunsDaily(Timer(lines)).Should().BeFalse();

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("OnCalendar=minutely")]
    [InlineData("OnCalendar=*:0/5")]
    [InlineData("OnCalendar=*-*-* *:00/5:00")]
    [InlineData("OnCalendar=*:00,05,10,15,20,25,30,35,40,45,50,55")]
    [InlineData("OnCalendar=*:1/5")]
    [InlineData("OnCalendar=*:0..59/2")]
    [InlineData("OnCalendar=*:0/10\nOnCalendar=*:5/10")]
    [InlineData("OnBootSec=1min\nOnUnitActiveSec=5min")]
    public void ATimerWithNoLongGap_FiresOften(string lines) => CheckCatalog.FiresOften(Timer(lines)).Should().BeTrue();

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("OnCalendar=hourly")]
    [InlineData("OnCalendar=*:0/10")]
    [InlineData("OnCalendar=*:0/7:00,30\nOnCalendar=daily")]
    [InlineData("OnCalendar=09..17:0/5")]
    [InlineData("OnCalendar=Mon..Fri *:0/5")]
    [InlineData("OnUnitActiveSec=1min")]
    [InlineData("OnBootSec=1min\nOnUnitActiveSec=1h")]
    public void ATimerWithALongGap_DoesNot(string lines) => CheckCatalog.FiresOften(Timer(lines)).Should().BeFalse();
}
