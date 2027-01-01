using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

/// <summary>
/// The limit on open files. The shell and login results were printed by Ubuntu 26.04; the service ones follow
/// systemd's manual.
/// </summary>
public sealed class SimLimitTests
{
    private static SimCommands Server()
    {
        SimCommands shell = new(new SimMachine()) { Interactive = false };
        shell.Run("sudo useradd -m ben; sudo mkdir -p /etc/security/limits.d");
        return shell;
    }

    private static string Said(SimCommands shell, string line)
    {
        SimCommands.Result result = shell.Run(line);
        return result.Output + result.Error;
    }

    [Fact]
    public void A_shell_has_a_soft_limit_it_may_raise_up_to_the_hard_one()
    {
        SimCommands shell = Server();
        Said(shell, "ulimit -n; ulimit -Hn").Should().Be("1024\n524288\n");
        Said(shell, "ulimit -Sn 4096; ulimit -n; ulimit -Hn").Should().Be("4096\n524288\n");
        Said(shell, "ulimit -n 100; ulimit -Hn").Should().Be("100\n");
        Said(shell, "ulimit -n 200").Should().Be("bash: ulimit: open files: cannot modify limit: Operation not permitted\n");
        Said(shell, "ulimit -Hn 50").Should().Be("bash: ulimit: open files: cannot modify limit: Invalid argument\n");
    }

    [Theory]
    [InlineData("ben soft nofile 4096", "4096\n524288\n")]
    [InlineData("ben hard nofile 512", "512\n512\n")]
    [InlineData("ben - nofile 2048", "2048\n2048\n")]
    [InlineData("* soft nofile 2500", "2500\n524288\n")]
    [InlineData("@adm soft nofile 3000", "1024\n524288\n")]
    public void A_new_login_reads_the_limit_files(string line, string said)
    {
        SimCommands shell = Server();
        shell.Run($"echo '{line}' | sudo tee /etc/security/limits.d/ben.conf");
        Said(shell, "sudo su - ben -c 'ulimit -Sn; ulimit -Hn'").Should().Be(said);
        // The shell that was already open keeps what it had.
        Said(shell, "ulimit -n").Should().Be("1024\n");
    }

    [Fact]
    public void A_service_takes_its_limit_from_its_unit_after_a_reload()
    {
        SimCommands shell = Server();
        shell.Run("printf '[Service]\\nExecStart=/usr/bin/sleep infinity\\n' | sudo tee /etc/systemd/system/ticker.service; sudo systemctl daemon-reload");
        Said(shell, "systemctl show ticker -p LimitNOFILE; systemctl show ticker -p LimitNOFILESoft").Should().Be("LimitNOFILE=524288\nLimitNOFILESoft=1024\n");
        shell.Run("sudo mkdir -p /etc/systemd/system/ticker.service.d; printf '[Service]\\nLimitNOFILE=1024:8192\\n' | sudo tee /etc/systemd/system/ticker.service.d/limits.conf");
        Said(shell, "systemctl show ticker -p LimitNOFILE").Should().Be("LimitNOFILE=524288\n");
        shell.Run("sudo systemctl daemon-reload");
        Said(shell, "systemctl show ticker -p LimitNOFILE; systemctl show ticker -p LimitNOFILESoft").Should().Be("LimitNOFILE=8192\nLimitNOFILESoft=1024\n");
    }
}
