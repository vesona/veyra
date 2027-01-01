using System.Text;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>"systemctl edit" opens where systemd puts the cursor on a real Rocky Linux 10.3: under the first comment.</summary>
public sealed class SimRhcsaEditUnitTests
{
    [Theory]
    [InlineData("")]
    [InlineData("vim")]
    public void What_is_typed_at_once_becomes_the_drop_in(string editor)
    {
        var lab = new SimulatedLab();
        lab.Machine.Apply(new StepSpec { Op = "rhcsa_server" });
        var screen = new StringBuilder();
        using var terminal = new SimTerminal(lab.Machine, 100, 30, t => screen.Append(t), () => { });
        terminal.Write("sudo -i\r");
        if (editor.Length > 0)
        {
            terminal.Write($"export EDITOR={editor}\r");
        }

        terminal.Write("systemctl edit sshd\r");
        string typed = "[Service]\rNice=10\r";
        terminal.Write(editor == "vim" ? $"i{typed}\x1b:wq\r" : typed);
        if (editor != "vim")
        {
            terminal.Write("\x18");
            terminal.Write("y");
            terminal.Write("\r");
        }

        Assert.StartsWith("[Service]\nNice=10\n", lab.Machine.Text("/etc/systemd/system/sshd.service.d/override.conf"));
    }
}
