using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimRhcsaBaseTests
{
    private static (SimulatedLab Lab, SimCommands Shell) Server()
    {
        var lab = new SimulatedLab();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        return (lab, new SimCommands(lab.Machine));
    }

    [Fact]
    public void Becoming_root_and_going_back()
    {
        (SimulatedLab _, SimCommands shell) = Server();
        shell.Run("whoami").Output.Should().Be("student\n");
        shell.Run("sudo -i");
        shell.Run("whoami").Output.Should().Be("root\n");
        shell.Run("pwd").Output.Should().Be("/root\n");
        shell.Run("exit");
        shell.Run("whoami").Output.Should().Be("student\n");
    }

    [Fact]
    public void A_restart_keeps_what_was_enabled_and_drops_what_was_only_started()
    {
        (SimulatedLab _, SimCommands shell) = Server();
        shell.Run("sudo -i");
        shell.Run("systemctl disable crond").Code.Should().Be(0);
        shell.Run("systemctl stop sshd; systemctl is-active sshd").Output.Should().Be("inactive\n");
        shell.Run("reboot").Output.Should().Contain("closed");
        shell.User.Should().Be("student");
        shell.Run("systemctl is-active sshd crond").Output.Should().Be("active\ninactive\n");
    }

    [Fact]
    public void The_machine_is_saved_and_brought_back()
    {
        (SimulatedLab lab, SimCommands _) = Server();
        SimMachine copy = new();
        copy.Import(lab.Machine.Export());
        copy.IsRhcsa.Should().BeTrue();
        copy.Name.Should().Be("servera");
    }

    [Fact]
    public void A_question_asked_after_a_password_is_still_asked_at_the_terminal()
    {
        (SimulatedLab _, SimCommands shell) = Server();
        shell.Run("sudo rm /etc/sudoers.d/student");
        shell.Run("sudo dnf remove chrony");
        shell.Waiting.Should().Be("[sudo] password for student: ");
        shell.Answer("student").Output.Should().NotContain("Operation aborted");
        shell.Waiting.Should().Be("Is this ok [y/N]: ");
        SimCommands.Result no = shell.Answer("n");
        (no.Output + no.Error).Should().Contain("Operation aborted");
        shell.Waiting.Should().BeNull();
    }

    /// <summary>In the recovery shell a password that reads like a command is still the password.</summary>
    [Theory]
    [InlineData("reboot")]
    [InlineData("ls the new one")]
    public void A_recovery_password_may_start_with_the_name_of_a_command(string password)
    {
        var lab = new SimulatedLab();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        lab.Machine.Apply(new StepSpec { Op = "rhcsa_systems_lock_root" });
        var shell = new SimCommands(lab.Machine);
        foreach (string line in new[] { "reboot", "e", "init=/bin/bash", "boot", "mount -o remount,rw /", "passwd", password })
        {
            shell.Run(line);
        }
        shell.Run(password).Output.Should().Contain("password updated successfully");
        shell.Run("touch /.autorelabel");
        shell.Run("exec /usr/sbin/init");
        shell.Run("su -");
        shell.Answer(password);
        shell.User.Should().Be("root");
    }
}
