using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>How services run and what is written down about them: units, the journal, scheduling and sudo's own lines. Compared with Rocky 10.3.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaServiceRunTests
{
    private const string Unit = "/etc/systemd/system/waiter.service";

    // A root shell on a practice server with a service of its own, made from these lines.
    private static SimCommands Root(string service = "ExecStart=/usr/bin/sleep infinity", string before = "")
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        shell.Run($"printf '[Unit]\\nDescription=Waiter\\n{before}[Service]\\n{service}\\n[Install]\\nWantedBy=multi-user.target\\n' > {Unit}");
        shell.Run("systemctl daemon-reload");
        shell.Run("systemctl start waiter");
        return shell;
    }

    private static string Said(SimCommands shell, string line)
    {
        SimCommands.Result result = shell.Run(line);
        return (result.Output + result.Error).TrimEnd('\n');
    }

    [Theory]
    [InlineData("ExecStart=/usr/bin/sleep infinity\\nNice=7", "", "7")]
    // The program under nice is the one that runs.
    [InlineData("ExecStart=/usr/bin/nice -n 7 /usr/bin/sleep infinity", "", "7")]
    // A setting under the wrong heading is ignored.
    [InlineData("ExecStart=/usr/bin/sleep infinity", "Nice=7\\n", "0")]
    public void A_service_runs_with_the_niceness_of_its_unit(string service, string before, string niceness)
    {
        SimCommands shell = Root(service, before);

        Said(shell, "ps -C sleep -o ni= ").Trim().Should().Be(niceness);
        Said(shell, "systemctl show -P MainPID waiter").Should().Be(Said(shell, "pgrep sleep"));
    }

    [Fact]
    public void Every_command_gives_a_service_the_same_process_number()
    {
        SimCommands shell = Root();
        shell.Run("dnf -y install httpd");
        shell.Run("systemctl start httpd");
        string pid = Said(shell, "systemctl show -P MainPID httpd");

        Said(shell, "systemctl status httpd").Should().Contain($"Main PID: {pid} ");
        Said(shell, "ss -tlnp").Should().Contain($"pid={pid},");
        Said(shell, "pgrep httpd").Should().Be(pid);
    }

    [Fact]
    public void The_journal_shows_the_last_start_alone()
    {
        SimCommands shell = Root();
        shell.Run("systemctl restart waiter");

        Said(shell, "journalctl -u waiter").Split("Started waiter.service").Should().HaveCount(3);
        Said(shell, "journalctl -I -u waiter").Split("Started waiter.service").Should().HaveCount(2);
        Said(shell, "journalctl -I").Should().Be("Using -I/--invocation= with an offset requires a unit. Please specify a unit name with -u/--unit=/--user-unit=.");
    }

    [Fact]
    public void Showing_a_unit_says_that_systemd_has_not_read_it_yet()
    {
        SimCommands shell = Root();
        Said(shell, "systemctl cat waiter").Should().NotContain("Warning");

        shell.Run($"echo '# later' >> {Unit}");

        Said(shell, "systemctl cat waiter").Should().Contain("# Warning: waiter.service changed on disk, the version systemd has loaded is outdated.");
    }

    [Fact]
    public void A_process_gets_a_real_time_policy_from_root_only()
    {
        SimCommands shell = Root();
        string pid = Said(shell, "pgrep sleep");

        Said(shell, $"runuser -u student -- chrt -r -p 10 {pid}").Should().Be($"chrt: failed to set pid {pid}'s policy: Operation not permitted");
        Said(shell, $"chrt -r -p 10 {pid}").Should().BeEmpty();
        Said(shell, $"chrt -p {pid}").Should().Be($"pid {pid}'s current scheduling policy: SCHED_RR\npid {pid}'s current scheduling priority: 10");
        Said(shell, $"ps -o ni=,cls=,rtprio= -p {pid}").Split(' ', System.StringSplitOptions.RemoveEmptyEntries).Should().Equal("-", "RR", "10");

        Said(shell, $"chrt -o -p 5 {pid}").Should().Be("chrt: unsupported priority value for the policy: 5: see --max for valid range");
        shell.Run($"chrt -o -p 0 {pid}");
        Said(shell, $"chrt -p {pid}").Should().StartWith($"pid {pid}'s current scheduling policy: SCHED_OTHER");
    }

    [Fact]
    public void Sudo_writes_down_each_command_and_who_was_refused()
    {
        SimCommands shell = Root();
        shell.Run("useradd ana; echo secret | passwd --stdin ana");
        shell.Run("runuser -u ana -- bash -c 'echo secret | sudo -S id'");
        shell.Run("exit");

        // The search is itself a command that sudo has just written down.
        string found = Said(shell, "sudo grep 'needle' /var/log/secure");
        found.Should().EndWith(": student : TTY=pts/0 ; PWD=/home/student ; USER=root ; COMMAND=/bin/grep needle /var/log/secure");
        Said(shell, "sudo grep 'NOT in sudoers' /var/log/secure").Should().Contain("ana : user NOT in sudoers ; ").And.Contain("COMMAND=/bin/id");
        Said(shell, "journalctl -t sudo -p warning").Should().NotContain("needle");
    }

    [Fact]
    public void Restarting_the_server_twice_is_not_restarting_the_service()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        lab.Machine.Apply(new StepSpec { Op = "rhcsa_system_program", Args = new() { ["name"] = "ledgerd", ["kind"] = "signal", ["notes"] = "yes" } });
        lab.Machine.Reboot();
        lab.Machine.Reboot();
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        Said(shell, "cut -d' ' -f1 /var/lib/ledgerd.starts | sort | uniq -d").Should().BeEmpty();

        shell.Run("systemctl restart ledgerd");
        Said(shell, "cut -d' ' -f1 /var/lib/ledgerd.starts | sort | uniq -d").Should().NotBeEmpty();
    }

    [Fact]
    public void A_job_queued_from_a_folder_its_owner_may_not_enter_runs_nothing()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo useradd nora");
        shell.Run("sudo systemctl enable --now atd");
        shell.Run("cd");
        shell.Run("echo id | sudo -u nora at 02:15");
        Said(shell, "sudo at -c 1").Should().Contain("cd /home/student ||");

        Said(shell, "echo id | sudo -iu nora at 02:15");
        Said(shell, "sudo at -c 2").Should().Contain("cd /home/nora ||");
        Said(shell, "sudo atq").Should().Contain("nora");
    }

    [Fact]
    public void A_unit_enabled_with_runtime_is_off_again_after_a_restart()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo systemctl disable --now atd");
        Said(shell, "sudo systemctl enable --runtime --now atd").Should().Contain("/run/systemd/system/");
        Said(shell, "systemctl is-enabled atd").Trim().Should().Be("enabled-runtime");

        lab.Machine.Reboot();
        SimCommands again = new(lab.Machine);
        Said(again, "systemctl is-enabled atd").Trim().Should().Be("disabled");
    }
}
