using System.Text;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the objective check added: rescue mode from the server's own screen, the journal by time, IPv6 written in full.</summary>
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

    [Fact]
    public void The_journal_of_yesterday_can_be_searched_by_program_time_and_priority()
    {
        SimMachine machine = new SimulatedLab().Machine;
        machine.Apply(new StepSpec
        {
            Op = "rhcsa_cover_journal",
            Args = new() { ["name"] = "payroll-sync", ["at"] = "13:25", ["code"] = "4107", ["early"] = "4113", ["late"] = "4171", ["last"] = "4110" },
        });
        SimCommands shell = new(machine);
        string Errors(string more) => shell.Run("sudo journalctl -q -t payroll-sync -p err -o cat " + more + " | grep -oE '[0-9]+$' | xargs").Output.Trim();
        Assert.Equal("4113 4107 4171 4110", Errors(""));
        Assert.Equal("4113 4107 4171", Errors("--since yesterday --until today"));
        Assert.Equal("4107", Errors("--since \"$(date -d yesterday +%F) 13:00\" --until \"$(date -d yesterday +%F) 14:00\""));
        Assert.Equal("4110", Errors("-n 1"));
        Assert.Equal("2030-05-31", shell.Run("date -d 2030-05-31 +%F").Output.Trim());
        Assert.Equal(shell.Run("date -d '-1 day' +%F").Output, shell.Run("date --date='1 day ago' +%F").Output);
        Assert.Contains("invalid date", shell.Run("date -d someday").Error);
    }

    [Fact]
    public void An_IPv6_address_may_be_written_in_full()
    {
        SimMachine machine = new SimulatedLab().Machine;
        machine.Apply(new StepSpec { Op = "rhcsa_network_profile", Args = new() { ["name"] = "lab-net", ["device"] = "enp2s0", ["address"] = "192.168.50.20/24" } });
        SimCommands shell = new(machine);
        const string Full = "fd00:0050:0000:0000:0000:0000:0000:";
        shell.Run($"sudo nmcli connection modify lab-net ipv6.addresses {Full}0020/64 ipv6.gateway {Full}0001 ipv6.dns {Full}0001 ipv6.method manual");
        shell.Run("sudo nmcli connection up lab-net");
        Assert.Contains("fd00:50::20/64", shell.Run("ip -br address show enp2s0").Output);
        Assert.Contains("via fd00:50::1 ", shell.Run("ip -6 route").Output);
        Assert.Contains("nameserver fd00:50::1\n", shell.Run("cat /etc/resolv.conf").Output);
    }
}
