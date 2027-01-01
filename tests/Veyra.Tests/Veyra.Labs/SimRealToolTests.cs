using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

/// <summary>Places where a learner's command must get the answer a real server gives.</summary>
[Trait("Category", "Labs")]
public sealed class SimRealToolTests
{
    private static SimCommands Shell(SimMachine machine) => new(machine) { Interactive = false };

    [Fact]
    public void One_missing_name_does_not_stop_chmod_or_chown()
    {
        SimCommands shell = Shell(new SimMachine());
        shell.Run("touch a b");
        (string _, int code, string error) = shell.Run("chmod 600 a nothing b");
        (code, error).Should().Be((1, "chmod: cannot access 'nothing': No such file or directory\n"));
        shell.Run("sudo chown root nothing a b");
        shell.Run("stat -c '%a %U' a b").Output.Should().Be("600 root\n600 root\n");
    }

    [Theory]
    [InlineData("reboot")]
    [InlineData("sudo shutdown -r now")]
    public void A_restart_is_answered_not_unknown(string command) =>
        Shell(new SimMachine()).Run(command).Error.Should().Contain("does not restart");

    [Theory]
    [InlineData("/usr/bin/systemctl restart *", "systemctl restart cron", true)]
    [InlineData("/usr/bin/systemctl restart *", "systemctl stop cron", false)]
    [InlineData("/usr/bin/systemctl * cron", "systemctl restart cron", true)]
    [InlineData("/usr/bin/*", "systemctl stop cron", true)]
    [InlineData("/usr/*", "systemctl stop cron", false)]
    public void A_star_in_a_sudo_rule_stands_for_text(string rule, string command, bool allowed)
    {
        var machine = new SimMachine();
        Shell(machine).Run("sudo mkdir -p /etc/sudoers.d");
        Shell(machine).Run($"echo '{SimMachine.Learner}x ALL=(root) NOPASSWD: {rule}' | sudo tee /etc/sudoers.d/t");
        machine.MaySudo(SimMachine.Learner + "x", "/usr/bin/" + command).Should().Be(allowed);
    }
}
