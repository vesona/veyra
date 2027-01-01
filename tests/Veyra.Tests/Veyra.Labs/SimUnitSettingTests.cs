using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Service settings and firewall commands behave as they did on a real Ubuntu 26.04 server (checked 2026-12-29).</summary>
[Trait("Category", "Labs")]
public sealed class SimUnitSettingTests
{
    private const string Unit = "/etc/systemd/system/job.service", Rules = "/etc/nftables.conf";

    private static SimCommands Shell(string? unit = null)
    {
        SimCommands shell = new(new SimMachine());
        if (unit is not null)
        {
            shell.Write(Unit, unit, "root").Should().BeNull();
        }
        return shell;
    }

    [Fact]
    public void A_new_unit_starts_without_a_reload_but_an_edited_one_does_not_change()
    {
        SimCommands shell = Shell("[Service]\nType=oneshot\nExecStart=/usr/bin/touch /tmp/first\n");
        shell.Run("sudo systemctl start job").Code.Should().Be(0);
        shell.Run("ls /tmp/first").Code.Should().Be(0);

        shell.Write(Unit, "[Service]\nType=oneshot\nExecStart=/usr/bin/touch /tmp/second\n", "root");
        shell.Run("sudo systemctl start job");
        shell.Run("ls /tmp/second").Code.Should().NotBe(0);
        shell.Run("sudo systemctl daemon-reload && sudo systemctl start job").Code.Should().Be(0);
        shell.Run("ls /tmp/second").Code.Should().Be(0);
    }

    [Fact]
    public void A_failed_start_check_stops_the_job_and_marks_it_failed()
    {
        SimCommands shell = Shell("[Service]\nType=oneshot\nExecStartPre=/usr/bin/test -s /srv/none\nExecStart=/usr/bin/touch /tmp/ran\n");
        shell.Run("sudo systemctl start job").Code.Should().NotBe(0);
        shell.Run("systemctl is-failed job").Output.Should().Be("failed\n");
        shell.Run("ls /tmp/ran").Code.Should().NotBe(0);
    }

    [Fact]
    public void An_unmet_assert_refuses_the_start_but_leaves_the_unit_inactive()
    {
        SimCommands shell = Shell("[Unit]\nAssertFileNotEmpty=/srv/none\n\n[Service]\nType=oneshot\nExecStart=/usr/bin/touch /tmp/ran\n");
        shell.Run("sudo systemctl start job").Code.Should().NotBe(0);
        shell.Run("systemctl is-active job").Output.Should().Be("inactive\n");
    }

    [Fact]
    public void Exec_start_has_no_shell_so_a_redirect_makes_no_file()
    {
        SimCommands shell = Shell("[Service]\nType=oneshot\nExecStart=/usr/bin/echo hello >> /tmp/log\n");
        shell.Run("sudo systemctl start job");
        shell.Run("ls /tmp/log").Code.Should().NotBe(0);
    }

    [Fact]
    public void Standard_output_can_append_to_a_file()
    {
        SimCommands shell = Shell("[Service]\nType=oneshot\nStandardOutput=append:/tmp/log\nExecStart=/usr/bin/echo hello\n");
        shell.Run("sudo systemctl start job && sudo systemctl start job").Code.Should().Be(0);
        shell.Run("sudo cat /tmp/log").Output.Should().Be("hello\nhello\n");
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("ReadWritePaths=/srv/out\n", true)]
    public void A_made_up_account_sees_a_read_only_disk(string setting, bool written)
    {
        SimCommands shell = Shell($"[Service]\nType=oneshot\nDynamicUser=yes\n{setting}ExecStart=/usr/bin/touch /srv/out/made\n");
        shell.Run("sudo mkdir -m 777 /srv/out").Code.Should().Be(0);
        (shell.Run("sudo systemctl start job").Code == 0).Should().Be(written);
        (shell.Run("ls /srv/out/made").Code == 0).Should().Be(written);
    }

    [Fact]
    public void Nft_checks_a_file_without_loading_it_and_changes_a_policy()
    {
        SimCommands shell = Shell();
        shell.Write(Rules, "flush ruleset\ntable inet t {\n\tchain input {\n\t\ttype filter hook input priority 0; policy accept;\n\t}\n}\n", "root");
        shell.Run($"sudo nft -c -f {Rules}").Code.Should().Be(0);
        shell.Run("sudo nft list ruleset").Output.Should().NotContain("table inet t");
        shell.Run($"sudo nft -f {Rules} && sudo nft chain inet t input '{{ policy drop; }}'").Code.Should().Be(0);
        shell.Run("sudo nft list ruleset").Output.Should().Contain("policy drop");
    }

    [Fact]
    public void Ubuntu_has_the_www_data_account()
    {
        SimCommands shell = Shell();
        shell.Run("getent passwd www-data").Output.Should().StartWith("www-data:x:33:33:").And.Contain("/var/www");
        shell.Run("getent group").Output.Should().Contain("www-data:x:33:");
    }

    [Theory]
    [InlineData("tcp dport 8085 accept", "False")]
    [InlineData("ip saddr 127.0.0.1 tcp dport 8085 accept", "True")]
    [InlineData("iif lo accept", "True")]
    public void A_port_is_closed_to_others_unless_a_rule_opens_it(string rule, string expected)
    {
        SimMachine machine = new();
        SimCommands shell = new(machine);
        shell.Write(Rules, $"flush ruleset\ntable inet t {{\n\tchain input {{\n\t\ttype filter hook input priority 0; policy drop;\n\t\t{rule}\n\t}}\n}}\n", "root");
        shell.Run($"sudo nft -f {Rules}").Code.Should().Be(0);
        NetworkFaults.ClosedToOthers(shell.Run("sudo nft list ruleset").Output, 8085).ToString().Should().Be(expected);
    }

    [Fact]
    public void A_here_document_typed_or_pasted_at_the_terminal_writes_the_file()
    {
        SimulatedLab lab = new();
        SimTerminal terminal = new(lab.Machine, 120, 40, _ => { }, () => { });
        foreach (string line in (string[])["sudo tee /usr/local/bin/x.sh >/dev/null <<'EOF'", "#!/bin/sh", "echo \"$HOME\"", "EOF", "sudo chmod +x /usr/local/bin/x.sh"])
        {
            terminal.Write(line + "\r");
        }

        lab.Machine.Files["/usr/local/bin/x.sh"].Content.Should().Be("#!/bin/sh\necho \"$HOME\"\n");
    }
}
