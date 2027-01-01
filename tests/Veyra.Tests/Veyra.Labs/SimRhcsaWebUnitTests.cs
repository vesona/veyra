using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimRhcsaWebUnitTests
{
    [Fact]
    public void PythonServingAFolderAsAService_StaysUpAndAnswers()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = "rhcsa_server" });
        SimCommands shell = new(lab.Machine) { Interactive = false };
        foreach (string line in new[]
        {
            "mkdir -p /srv/www && echo hi > /srv/www/index.html",
            "printf '[Unit]\\nDescription=Files\\n[Service]\\nExecStart=/usr/bin/python3 -m http.server 8000 --directory /srv/www\\n' > /etc/systemd/system/files.service",
            "systemctl daemon-reload", "systemctl start files.service",
        })
        {
            shell.Run(line, "root").Code.Should().Be(0, line);
        }

        shell.Run("systemctl is-active files.service", "root").Output.Should().Be("active\n");
        shell.Run("curl -s http://localhost:8000/", "root").Output.Should().Be("hi\n");
        shell.Run("ss -tlnp", "root").Output.Should().Contain(":8000").And.Contain("\"python3\"");
        shell.Run("systemctl stop files.service", "root");
        shell.Run("curl -s http://localhost:8000/", "root").Code.Should().Be(7);
    }
}
