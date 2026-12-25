using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>
/// Runs the daily-task check in real PowerShell, with a stand-in for the scheduled task. Without PowerShell it is skipped.
/// </summary>
public sealed class DailyTaskCheckTests
{
    [Theory]
    [Trait("Category", "Labs")]
    [InlineData("MSFT_TaskDailyTrigger", "DaysInterval = 1", true)]
    [InlineData("MSFT_TaskWeeklyTrigger", "WeeksInterval = 1; DaysOfWeek = 127", true)]
    [InlineData("MSFT_TaskTimeTrigger", "Repetition = @{ Interval = 'P1D' }", true)]
    [InlineData("MSFT_TaskTimeTrigger", "Repetition = @{ Interval = 'PT6H' }", true)]
    [InlineData("MSFT_TaskDailyTrigger", "DaysInterval = 30", false)]
    [InlineData("MSFT_TaskWeeklyTrigger", "WeeksInterval = 1; DaysOfWeek = 62", false)]
    [InlineData("MSFT_TaskTimeTrigger", "Repetition = @{ Interval = 'PT1H'; Duration = 'P1D' }", false)]
    [InlineData("MSFT_TaskDailyTrigger", "DaysInterval = 1; EndBoundary = '2027-01-01T00:00:00'", false)]
    [InlineData("MSFT_TaskTimeTrigger", "", false)]
    public void ATaskPasses_WhenItRunsEveryDay(string kind, string settings, bool passes)
    {
        string probe = WindowsCatalog.Instance.Probe(new ConditionSpec { Type = "win_task_daily" }).Command;
        string task = "function Get-ScheduledTask { param($TaskName) [pscustomobject]@{ Triggers = @([pscustomobject](@{ Enabled = $true; "
            + $"CimClass = @{{ CimClassName = '{kind}' }} }} + @{{ {settings} }})) }} }}\n";

        ProcessStartInfo start = new("pwsh") { RedirectStandardOutput = true };
        foreach (string argument in new[] { "-NoProfile", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(task + probe)) })
        {
            start.ArgumentList.Add(argument);
        }
        Process process;
        try { process = Process.Start(start)!; }
        catch (Win32Exception) { return; }
        using (process)
        {
            process.StandardOutput.ReadToEnd().Trim().Should().Be(passes ? "True" : "False");
        }
    }
}
