using System.Text;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Starting the practice server in the rescue target from its own screen, as Rocky Linux 10.3 does it.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaRescueTests
{
    private const string Password = "Copper-Bridge-27";

    private static SimMachine AtTheConsole()
    {
        SimMachine machine = new SimulatedLab().Machine;
        machine.Apply(new StepSpec { Op = "rhcsa_cover_console", Args = new() { ["password"] = Password } });
        return machine;
    }

    [Fact]
    public void The_terminal_goes_through_the_menu_hides_the_password_and_stays_open_after_exit()
    {
        StringBuilder screen = new();
        bool closed = false;
        using SimTerminal terminal = new(AtTheConsole(), 100, 30, t => screen.Append(t), () => closed = true);
        terminal.Write("sudo systemctl reboot\r");
        Assert.Contains("GRUB version", screen.ToString());
        terminal.Write("e\rsystemd.unit=rescue.target\rboot\r");
        Assert.Contains("Give root password for maintenance", screen.ToString());
        terminal.Write("wrong\r");
        Assert.Contains("Login incorrect", screen.ToString());
        screen.Clear();
        terminal.Write(Password + "\r");
        Assert.DoesNotContain(Password, screen.ToString());
        Assert.EndsWith("[root@servera ~]# ", screen.ToString());
        terminal.Write("exit\r");
        Assert.False(closed);
        Assert.EndsWith("[student@servera ~]$ ", screen.ToString());
    }

    [Fact]
    public void In_rescue_mode_only_the_base_system_runs()
    {
        SimCommands shell = new(AtTheConsole());
        foreach (string line in new[] { "sudo systemctl reboot", "e", "systemd.unit=rescue.target", "boot", Password })
        {
            shell.Run(line);
        }

        Assert.Equal("root", shell.Run("whoami").Output.Trim());
        Assert.Equal("inactive", shell.Run("systemctl is-active sshd").Output.Trim());
        Assert.Equal("active", shell.Run("systemctl is-active rescue.target").Output.Trim());
        Assert.Contains("systemd.unit=rescue.target", shell.Run("cat /proc/cmdline").Output);
        Assert.StartsWith("multi-user.target", shell.Run("systemctl get-default").Output);
        shell.Run("systemctl default");
        Assert.Equal("student", shell.Run("whoami").Output.Trim());
        Assert.Equal("active", shell.Run("systemctl is-active sshd").Output.Trim());
    }

    [Fact]
    public void A_saved_rescue_target_is_where_every_start_ends()
    {
        SimCommands shell = new(AtTheConsole());
        shell.Run("sudo systemctl set-default rescue.target");
        Assert.Contains("rescue mode", shell.Run("sudo systemctl reboot").Output);
        shell.Run(Password);
        shell.Run("systemctl set-default multi-user.target");
        shell.Run("systemctl reboot");
        shell.Run("");
        Assert.Equal("student", shell.Run("whoami").Output.Trim());
    }
}
