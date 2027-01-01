using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using Veyra.Labs;
using Veyra.Labs.Bench;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

/// <summary>Small things a learner meets on the bench, found by trying it on Windows.</summary>
[Trait("Category", "Labs")]
public sealed class SimBenchHabitsTests
{
    // A computer two hours ahead of UTC.
    private sealed class Abroad : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg");
    }

    private readonly SimBench _bench = new(new Abroad());

    public SimBenchHabitsTests()
    {
        foreach (string kind in (string[])[BenchKind.Switch, BenchKind.Router, BenchKind.Ubuntu, BenchKind.Rocky])
        {
            _bench.Add(kind).Should().NotBeNull();
        }

        _bench.Plug(new("web01", 1), new("switch1", 1)).Should().NotBeNull();
        _bench.Plug(new("files01", 1), new("switch1", 2)).Should().NotBeNull();
        _bench.Plug(new("router1", 1), new("switch1", 3)).Should().NotBeNull();
    }

    private string Run(string machine, string command)
    {
        SimCommands.Result said = new SimCommands(_bench.Machine(machine)!.Machine).Run(command);
        return said.Output + said.Error;
    }

    [Fact]
    public void The_card_of_a_Rocky_server_shows_the_web_server_that_runs()
    {
        Run("files01", "sudo dnf install -y httpd; sudo systemctl enable --now httpd");

        DeskMachine desk = new SimCommands(_bench.Machine("files01")!.Machine) { Interactive = false }.Desk();

        desk.Network.Listening.Select(l => l.Port).Should().Contain([22, 80]);
    }

    [Fact]
    public void Every_machine_of_the_rack_starts_in_UTC_whatever_the_computer_uses()
    {
        Run("files01", "date +%z").Trim().Should().Be("+0000");
        Run("web01", "date +%H").Should().Be(Run("files01", "date +%H"));

        Run("web01", "ping -c 1 files01");
        _bench.Lines()[^1].At.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void A_new_machine_has_only_just_started()
    {
        foreach (string machine in (string[])["web01", "files01"])
        {
            Run(machine, "uptime -p").Should().Be("up 0 minutes\n");
        }
    }

    [Fact]
    public async Task Clear_and_exit_work_inside_a_longer_line()
    {
        StringBuilder screen = new();
        using ITerminalSession terminal = await _bench.Machine("web01")!.OpenTerminalAsync(120, 30, t => screen.Append(t), () => { }, TestContext.Current.CancellationToken);

        terminal.Write("clear; echo done\r");
        screen.ToString().Should().Contain("\x1b[2J").And.NotContain("command not found");

        terminal.Write("ssh student@10.0.0.30\r");
        terminal.Write(SimBench.Password + "\r");
        screen.Clear();
        terminal.Write("hostname; exit\r");

        screen.ToString().Should().Contain("files01").And.Contain("Connection to 10.0.0.30 closed.");
        screen.Clear();
        terminal.Write("hostname\r");
        screen.ToString().Should().Contain("web01");
    }
}
