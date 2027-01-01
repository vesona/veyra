using AwesomeAssertions;
using Veyra.Labs.Bench;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

[Trait("Category", "Labs")]
public sealed class SimIptablesTests
{
    private readonly SimBench _bench = new();

    private string Run(string machine, string command)
    {
        SimCommands.Result said = new SimCommands(_bench.Machine(machine)!.Machine).Run(command);
        return said.Output + said.Error;
    }

    // A switch with an Ubuntu server, a second Ubuntu server and a computer on it.
    private void Rack()
    {
        foreach (string kind in (string[])[BenchKind.Switch, BenchKind.Ubuntu, BenchKind.Ubuntu, BenchKind.Computer])
        {
            _bench.Add(kind).Should().NotBeNull();
        }
        int port = 1;
        foreach (string node in (string[])["web01", "web02", "laptop"])
        {
            _bench.Plug(new(node, 1), new("switch1", port++)).Should().NotBeNull();
        }
    }

    [Fact]
    public void Iptables_and_nft_change_the_same_rules()
    {
        Rack();

        Run("web01", "sudo iptables -A INPUT -p tcp --dport 80 -j DROP").Should().BeEmpty();
        Run("web01", "sudo nft list ruleset").Should().Contain("tcp dport 80 counter packets 0 bytes 0 drop");
        Run("web01", "sudo nft add rule ip filter INPUT tcp dport 81 reject");
        Run("web01", "sudo iptables -S INPUT").Should().Contain("-A INPUT -p tcp -m tcp --dport 80 -j DROP")
            .And.Contain("--dport 81 -j REJECT --reject-with icmp-port-unreachable");
        Run("web01", "sudo iptables -D INPUT -p tcp --dport 80 -j DROP").Should().BeEmpty();
        Run("web01", "sudo iptables -D INPUT -p tcp --dport 80 -j DROP").Should().Contain("Bad rule");
        Run("web01", "sudo iptables -F; sudo iptables -S").Should().NotContain("-A");
    }

    [Theory]
    [InlineData("sudo iptables -A INPUT -p tcp --dport 22 -j DROP", NetworkFaults.Answer.Dropped)]
    [InlineData("sudo iptables -A INPUT -p tcp --dport 22 -j REJECT", NetworkFaults.Answer.Rejected)]
    [InlineData("sudo iptables -A INPUT -p tcp -j DROP", NetworkFaults.Answer.Dropped)]
    [InlineData("sudo iptables -P INPUT DROP", NetworkFaults.Answer.Dropped)]
    [InlineData("sudo iptables -P INPUT DROP; sudo iptables -A INPUT -p tcp -j ACCEPT", NetworkFaults.Answer.Open)]
    [InlineData("sudo iptables -P INPUT DROP; sudo iptables -A INPUT -p tcp --dport 20:25 -j ACCEPT", NetworkFaults.Answer.Open)]
    [InlineData("sudo iptables -P INPUT DROP; sudo iptables -A INPUT -p udp -j ACCEPT", NetworkFaults.Answer.Dropped)]
    [InlineData("sudo iptables -P INPUT DROP; sudo iptables -A INPUT -p icmp -j ACCEPT", NetworkFaults.Answer.Dropped)]
    [InlineData("sudo iptables -P INPUT DROP; sudo iptables -A INPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT", NetworkFaults.Answer.Dropped)]
    [InlineData("sudo iptables -A INPUT -s 192.168.7.0/24 -j DROP", NetworkFaults.Answer.Open)]
    [InlineData("sudo iptables -A INPUT -s 10.0.0.0/24 -j DROP", NetworkFaults.Answer.Dropped)]
    [InlineData("sudo iptables -A INPUT -p tcp --dport 22 -j ACCEPT; sudo iptables -A INPUT -p tcp --dport 22 -j DROP", NetworkFaults.Answer.Open)]
    public void Rules_decide_what_another_machine_meets(string commands, NetworkFaults.Answer expected)
    {
        Rack();

        Run("web01", commands).Should().BeEmpty();

        NetworkFaults.FromOutside(_bench.Machine("web01")!.Machine.Ruleset, 22, "10.0.0.103").Should().Be(expected);
    }

    [Fact]
    public void A_machine_asking_itself_passes_the_input_rules_on_loopback()
    {
        Rack();
        Run("web01", "sudo iptables -P INPUT DROP");

        Run("web01", "nc -zv 127.0.0.1 22").Should().Contain("timed out");
        Run("web01", "sudo iptables -A INPUT -i lo -j ACCEPT; nc -zv 127.0.0.1 22").Should().Contain("succeeded");
    }

    [Fact]
    public void Reject_answers_at_once_and_drop_says_nothing()
    {
        Rack();

        Run("web01", "sudo iptables -A INPUT -p tcp --dport 22 -j REJECT");
        Run("web02", "nc -zv 10.0.0.20 22").Should().Contain("refused");
        Run("web01", "sudo iptables -F; sudo iptables -A INPUT -p tcp --dport 22 -j DROP");
        Run("web02", "nc -zv 10.0.0.20 22").Should().Contain("timed out");
        Run("web01", "sudo iptables -F; sudo iptables -A INPUT -p icmp -j REJECT");
        Run("web02", "ping -c 1 10.0.0.20").Should().Contain("Destination Port Unreachable");
    }

    [Fact]
    public void A_published_docker_port_goes_around_the_input_rules()
    {
        Rack();
        Run("web01", "sudo docker run -d --name web -p 8080:80 nginx:alpine");
        Run("web01", "sudo iptables -A INPUT -p tcp --dport 8080 -j DROP");

        Run("web02", "nc -zv 10.0.0.20 8080").Should().Contain("succeeded");
        Run("web01", "nc -zv 10.0.0.20 8080").Should().Contain("succeeded");
        // Asked at localhost it does pass the input rules.
        Run("web01", "nc -zv 127.0.0.1 8080").Should().Contain("timed out");
        Run("web01", "sudo docker stop web");
        Run("web02", "nc -zv 10.0.0.20 8080").Should().Contain("timed out");
    }
}
