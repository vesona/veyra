using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What mock exam 4 added to the practice server.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaExam4Tests
{
    private static SimulatedLab Server(params StepSpec[] steps)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        foreach (StepSpec step in steps)
        {
            lab.Machine.Apply(step);
        }

        return lab;
    }

    private static StepSpec Step(string op, params (string Key, string Value)[] args) => new() { Op = op, Args = args.ToDictionary(a => a.Key, a => a.Value) };

    // Types as root and returns what was printed, errors included.
    private static string AsRoot(SimulatedLab lab, params string[] lines)
    {
        SimCommands shell = new(lab.Machine) { Interactive = false };
        return string.Concat(lines.Select(l => shell.Run(l, "root")).Select(r => r.Output + r.Error));
    }

    private static async Task<bool> Holds(SimulatedLab lab, string type, params (string Key, string Value)[] args)
    {
        CheckProbe probe = RockyCatalog.Instance.Probe(new ConditionSpec { Type = type, Args = args.ToDictionary(a => a.Key, a => a.Value) });
        return probe.Passes((await lab.RunChecksAsync([probe.Command], TestContext.Current.CancellationToken))[0]);
    }

    [Fact]
    public async Task A_job_on_two_days_of_the_month_is_told_from_a_range()
    {
        (string, string)[] asked = [("user", "student"), ("path", "/usr/local/bin/sum"), ("minute", "45"), ("hour", "6"), ("days", "1,15")];
        SimulatedLab lab = Server(Step("rhcsa_system_script", ("name", "sum")));
        AsRoot(lab, "echo '45 6 1,15 * * /usr/local/bin/sum' | crontab -u student -");
        (await Holds(lab, "rhcsa_exam4_monthly", asked)).Should().BeTrue();
        AsRoot(lab, "echo '45 6 1-15 * * /usr/local/bin/sum' | crontab -u student -");
        (await Holds(lab, "rhcsa_exam4_monthly", asked)).Should().BeFalse();
    }

    [Fact]
    public async Task An_exam_script_sets_up_the_simulated_server_too()
    {
        SimulatedLab lab = Server(Step("rhcsa_exam4_three_parts", ("old", "OLD")), Step("rhcsa_exam4_handover"));
        (await Holds(lab, "rhcsa_exam4_no_label", ("disk", "vdc"), ("label", "OLD"), ("mib", "800"))).Should().BeFalse();
        (await Holds(lab, "rhcsa_storage_file", ("folder", "/srv/maps/north"), ("file", "north.txt"))).Should().BeTrue();
        AsRoot(lab, "parted -s /dev/vdc rm 2");
        (await Holds(lab, "rhcsa_exam4_no_label", ("disk", "vdc"), ("label", "OLD"), ("mib", "800"))).Should().BeTrue();
    }

    // The scripts run as root on a real machine, inside single quotes, with only plain words filled in.
    [Fact]
    public void An_argument_cannot_leave_its_script()
    {
        Action odd = () => RhcsaCatalog.ToScript(Step("rhcsa_exam4_lapsed_account", ("user", "a;reboot")));
        odd.Should().Throw<InvalidDataException>();
        Action unknown = () => RhcsaCatalog.ToScript(Step("rhcsa_exam4_nothing"));
        unknown.Should().Throw<InvalidDataException>();
    }
}
