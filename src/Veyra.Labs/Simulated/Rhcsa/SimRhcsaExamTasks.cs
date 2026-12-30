using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The hardest mock exam on the simulated machine. Its set-up and its checks are the scripts of
/// Environments/RhcsaExamTasks.cs, run in the simulated shell as root. Only cron and timers are read here instead.
/// </summary>
public sealed partial class SimMachine
{
    private const string ExamScriptFile = "/run/veyra/exam.sh";

    private bool ApplyExamTask(StepSpec step)
    {
        if (RhcsaCatalog.ExamScript(step.Op, step.Args) is not { } script) return false;
        if (RunScript("set -e\n" + script) is { Code: not 0 } failed) throw new InvalidDataException($"{step.Op}: {failed.Output}{failed.Error}");
        return true;
    }

    private bool? ExamHolds(string type, IReadOnlyDictionary<string, string> args) => type switch
    {
        RhcsaCatalog.ExamCron => CronMatches(args["user"], args["path"], Numbers(args["minutes"]), Numbers(args["hours"]), WeekDays(args["days"])),
        RhcsaCatalog.ExamTimer => ActiveTimers().Where(IsUnitEnabled).Any(t => TimerTarget(t) == args["unit"]
            && UnitSettingsOf(t).GetValueOrDefault("Persistent") is "true" or "yes" or "1" or "on"
            && Triggers(t).Calendar.Any(c => c.Normal == $"*-*-* {args["at"]}:00")),
        // Both are a finished start: the graphical target takes the multi-user target with it.
        "rhcsa_exam_reached" => BootStage.Length == 0,
        _ => RhcsaCatalog.ExamScript(type, args) is { } script ? RunScript(script).Code == 0 : null,
    };

    private SimCommands.Result RunScript(string script)
    {
        Put(ExamScriptFile, script + "\n", mode: "700");
        var said = RunAs("bash " + ExamScriptFile, "root");
        Files.Remove(ExamScriptFile);
        return said;
    }

    // "1-5" as the days of the week it stands for. Day 0 is Sunday.
    private static Func<DateTime, bool> WeekDays(string list)
    {
        var days = Numbers(list);
        return day => days.Contains((int)day.DayOfWeek);
    }

    // "0,20,40" or "6-18" as the numbers they stand for.
    private static int[] Numbers(string list) => [.. list.Split(',').Select(p => p.Split('-'))
        .Select(p => (From: int.Parse(p[0], CultureInfo.InvariantCulture), To: int.Parse(p[^1], CultureInfo.InvariantCulture)))
        .SelectMany(p => Enumerable.Range(p.From, p.To - p.From + 1))];
}
