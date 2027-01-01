using System;
using System.Text;
using Veyra.Labs.Simulated;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

public sealed class SimQuestionScreenTests
{
    [Fact]
    public void AQuestionOfSeveralLinesStartsEachAtTheLeftEdge()
    {
        var screen = new StringBuilder();
        var lab = new SimulatedLab();
        lab.Machine.Apply(new StepSpec { Op = "rhcsa_server" });
        using var terminal = new SimTerminal(lab.Machine, 90, 30, text => screen.Append(text), () => { }, null, (_, work) => work());

        terminal.Write("ssh student@localhost\r");

        string said = screen.ToString();
        string question = said[said.IndexOf("The authenticity", StringComparison.Ordinal)..];
        Assert.Equal(3, question.Split("\r\n").Length - 1);
        Assert.DoesNotContain("\n", question.Replace("\r\n", "", StringComparison.Ordinal));

        // Editing what is typed draws only the last row again.
        screen.Clear();
        terminal.Write("ys\u001b[De");
        Assert.DoesNotContain("authenticity", screen.ToString());
    }
}
