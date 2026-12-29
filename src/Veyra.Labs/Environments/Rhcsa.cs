using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Environments;

/// <summary>
/// The RHCSA practice tasks. An operation or a check is named "rhcsa_AREA_WHAT". Its script runs on a real Rocky
/// Linux machine; the simulator reads the same name and arguments back from the command and looks at its own machine,
/// after restarting a copy of it, as the exam does before it grades.
/// </summary>
public static partial class RhcsaCatalog
{
    public const string Prefix = "rhcsa_";

    /// <summary>The operation that turns a simulated machine into the practice server.</summary>
    public const string Server = "rhcsa_server";

    public static string ToScript(StepSpec step)
    {
        Require(step.Args, step.Op);
        return step.Op == Server ? ""
            : StorageScript(step.Op, step.Args) ?? NetworkScript(step.Op, step.Args) ?? BootScript(step.Op, step.Args)
                ?? AdminScript(step.Op, step.Args) ?? Exam4Script(step.Op, step.Args) ?? ExamOperation(step.Op, step.Args) ?? throw new InvalidDataException($"'{step.Op}' is not an approved operation.");
    }

    public static CheckProbe Probe(ConditionSpec check)
    {
        Require(check.Args, check.Type);
        var script = StorageCheck(check.Type, check.Args) ?? NetworkCheck(check.Type, check.Args) ?? BootCheck(check.Type, check.Args)
            ?? AdminCheck(check.Type, check.Args) ?? ManualsCheck(check.Type, check.Args) ?? Exam4Check(check.Type, check.Args) ?? ExamCheck(check.Type, check.Args) ?? throw new InvalidDataException($"'{check.Type}' is not an approved check.");
        if (script.Contains('\'')) throw new InvalidDataException($"{check.Type} cannot be quoted safely.");
        var named = new StringBuilder(check.Type);
        foreach (var (key, value) in check.Args.OrderBy(a => a.Key, StringComparer.Ordinal)) named.Append(' ').Append(key).Append('=').Append(value);
        return new($"bash -c '{{ {script} ; }} && echo ok' #{named}", o => o.Trim() == "ok");
    }

    /// <summary>The check a command made by <see cref="Probe"/> stands for.</summary>
    internal static (string Type, Dictionary<string, string> Args)? Read(string command)
    {
        var at = command.LastIndexOf("' #" + Prefix, StringComparison.Ordinal);
        if (at < 0) return null;
        var words = command[(at + 3)..].Split(' ');
        return (words[0], words.Skip(1).Select(w => w.Split('=', 2)).ToDictionary(w => w[0], w => w[1]));
    }

    // Arguments go into scripts that run as root, so only plain words get through.
    private static void Require(IReadOnlyDictionary<string, string> args, string name)
    {
        foreach (var (key, value) in args)
            if (!Plain().IsMatch(key) || !Plain().IsMatch(value))
                throw new InvalidDataException($"{name}: '{key}' may hold letters, digits and . _ / : @ , = + % - only.");
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._/:@,=+%-]*\z")] private static partial Regex Plain();
}
