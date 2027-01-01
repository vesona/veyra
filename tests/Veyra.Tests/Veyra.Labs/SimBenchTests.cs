using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Veyra.Labs.Bench;
using Veyra.Labs;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

[Trait("Category", "Labs")]
public sealed class SimBenchTests
{
    private readonly SimBench _bench = new();

    private string Run(string machine, string command)
    {
        SimCommands.Result said = new SimCommands(_bench.Machine(machine)!.Machine).Run(command);
        return said.Output + said.Error;
    }

    // A switch, a router, an Ubuntu server on port 1, a Rocky server on port 2 and a computer on port 3.
    private void Rack()
    {
        foreach (string kind in (string[])[BenchKind.Switch, BenchKind.Router, BenchKind.Ubuntu, BenchKind.Rocky, BenchKind.Computer])
        {
            _bench.Add(kind).Should().NotBeNull();
        }
        int port = 1;
        foreach (string node in (string[])["web01", "files01", "laptop", "router1"])
        {
            _bench.Plug(new(node, 1), new("switch1", port++)).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task A_terminal_says_which_machine_it_is_on_after_ssh_too()
    {
        Rack();
        StringBuilder screen = new();
        using ITerminalSession session = await _bench.Machine("web01")!.OpenTerminalAsync(80, 24, text => screen.Append(text), () => { }, TestContext.Current.CancellationToken);
        var terminal = (SimTerminal)session;
        terminal.Where.Should().Be(("web01", "Ubuntu"));
        string address = _bench.Machine("files01")!.Machine.BenchNic().Addresses[0].Split('/')[0];

        terminal.Write($"ssh student@{address}\r");
        terminal.Write(SimBench.Password + "\r");

        terminal.Where.Should().Be(("files01", "Rocky Linux"));
        terminal.Write("exit\r");
        terminal.Where.Should().Be(("web01", "Ubuntu"));
    }

    [Fact]
    public void A_computer_keeps_its_address_when_another_machine_leaves_the_rack()
    {
        Rack();
        static string Held(SimBench bench) => bench.Addresses().Single(a => a.Node == "laptop").Address!;
        string before = Held(_bench);

        _bench.Remove("web01").Should().BeTrue();

        Held(_bench).Should().Be(before);
        SimBench again = new();
        again.Import(JsonSerializer.Deserialize<BenchState>(JsonSerializer.Serialize(_bench.Export()))!);
        Held(again).Should().Be(before);
    }

    [Fact]
    public void Rocky_has_iptables_and_its_rules_count_beside_firewalld()
    {
        Rack();
        Run("files01", "rpm -q iptables-nft").Should().Contain("iptables-nft-1.8.11");
        Run("files01", "sudo iptables -S").Should().Contain("-P INPUT ACCEPT");
        string address = _bench.Machine("files01")!.Machine.BenchNic().Addresses[0].Split('/')[0];
        Run("web01", $"nc -zv {address} 22").Should().Contain("succeeded");

        Run("files01", "sudo iptables -A INPUT -p tcp --dport 22 -j DROP; sudo iptables -A INPUT -p icmp -j DROP").Should().BeEmpty();

        Run("web01", $"nc -zv -w 1 {address} 22").Should().Contain("timed out");
        Run("web01", $"ping -c 1 {address}").Should().Contain("100% packet loss");
    }

    [Fact]
    public void A_bench_machine_goes_by_its_own_name_everywhere()
    {
        Rack();

        Run("files01", "hostname; cat /etc/hosts; sudo journalctl --no-pager; sudo journalctl --no-pager -u NetworkManager")
            .Should().Contain(" files01 systemd[1]").And.NotContain("servera").And.NotContain("serverb");
    }

    [Fact]
    public void Docker_run_names_the_new_container_after_the_download()
    {
        Rack();

        SimCommands.Result said = new SimCommands(_bench.Machine("web01")!.Machine) { Interactive = true }.Run("sudo docker run -d nginx");

        said.Mixed.Should().StartWith("Unable to find image").And.EndWith(said.Output);
    }

    private void SetPort(int port, int vlan, string mode = "access", bool up = true)
    {
        SwitchSettings settings = _bench.Switch("switch1")!;
        SwitchPort[] ports = [.. settings.Running.Ports];
        ports[port - 1] = new(vlan, mode, up);
        _bench.Configure("switch1", settings with { Running = settings.Running with { Vlans = new() { [1] = "default", [2] = "servers" }, Ports = ports } }).Should().BeTrue();
    }

    [Fact]
    public void Servers_have_fixed_addresses_and_a_computer_is_given_one()
    {
        Rack();

        _bench.Addresses().Select(a => a.Address).Should().Equal("10.0.0.20", "10.0.0.30", "10.0.0.103");
        Run("web01", "ip route").Should().Contain("default via 10.0.0.1");
        Run("laptop", "ip -br a").Should().Contain("10.0.0.103/24");
        Run("files01", "ip -br a").Should().Contain("10.0.0.30/24");
        _bench.Lines().Should().Contain(l => l.From == "laptop" && l.Result == BenchResult.Given);
    }

    [Fact]
    public void Machines_reach_each_other_by_name_and_it_shows_on_the_wire()
    {
        Rack();

        Run("laptop", "ping -c 1 web01").Should().Contain("1 received");
        Run("files01", "ping -c 1 laptop").Should().Contain("1 received");
        Run("web01", "nc -zv files01 22").Should().Contain("succeeded");
        _bench.Lines().Should().Contain(l => l.From == "laptop" && l.To == "web01" && l.What == "ping" && l.Result == BenchResult.Answered);
    }

    [Fact]
    public void An_unplugged_cable_stops_every_program_and_the_machine_says_so()
    {
        Rack();
        string cable = _bench.Cables.Single(c => c.A.Node == "web01").Id;

        _bench.Unplug(cable).Should().BeTrue();

        Run("laptop", "ping -c 1 10.0.0.20").Should().Contain("Destination Host Unreachable");
        Run("laptop", "nc -zv 10.0.0.20 22").Should().Contain("No route to host");
        Run("web01", "ip link").Should().Contain("NO-CARRIER");
        Run("web01", "ping -c 1 10.0.0.30").Should().Contain("Network is unreachable");
        _bench.Plug(new("web01", 1), new("switch1", 7));
        Run("laptop", "ping -c 1 10.0.0.20").Should().Contain("1 received");
    }

    [Fact]
    public void A_web_server_answers_once_it_runs_and_the_firewall_lets_it()
    {
        Rack();
        Run("laptop", "curl http://files01").Should().Contain("curl: (7)");

        Run("files01", "sudo dnf -y install httpd");
        Run("files01", "echo hello | sudo tee /var/www/html/index.html");
        Run("files01", "sudo systemctl enable --now httpd");
        Run("laptop", "curl http://files01").Should().Contain("curl: (7)", "firewalld still refuses");
        Run("files01", "sudo firewall-cmd --add-service=http");

        Run("laptop", "curl http://files01").Should().Be("hello\n");
        Run("web01", "curl -sI http://files01").Should().StartWith("HTTP/1.1 200 OK");
    }

    private const string OwnFirewall = """
        table inet filter {
            chain input {
                type filter hook input priority 0; policy drop;
                iif "lo" accept
                ct state established,related accept
                RULES
            }
        }

        """;

    // The rules are loaded as a file, as "nft -f" does it.
    private void Guard(string machine, string rules)
    {
        _bench.Machine(machine)!.Machine.LoadRules(OwnFirewall.Replace("RULES", rules));
        Run(machine, "sudo nft list ruleset").Should().Contain(rules);
    }

    [Theory]
    [InlineData("tcp dport 22 accept", true, true)]
    [InlineData("tcp dport 80 accept", false, false)]
    [InlineData("udp dport 53 accept", false, false)]
    [InlineData("ip saddr 10.0.0.103 tcp dport 22 accept", true, false)]
    [InlineData("ip saddr != 10.0.0.103 tcp dport 22 accept", false, true)]
    [InlineData("ip saddr 10.0.0.0/27 accept", false, true)]
    [InlineData("ip saddr { 10.0.0.30, 10.0.0.103 } tcp dport { 22, 80 } accept", true, true)]
    public void A_firewall_on_Ubuntu_decides_for_each_other_machine(string rule, bool laptop, bool files)
    {
        Rack();
        Guard("web01", rule);

        Run("laptop", "nc -zv web01 22").Contains("succeeded").Should().Be(laptop);
        Run("files01", "nc -zv web01 22").Contains("Connected").Should().Be(files);
        Run("web01", "nc -zv localhost 22").Should().Contain("succeeded", "the rule for lo lets the server reach itself");
    }

    [Fact]
    public void A_port_closed_with_one_rule_is_closed_for_the_others_and_opens_again()
    {
        Rack();
        Guard("web01", "tcp dport { 22, 80 } accept");
        Run("laptop", "nc -zv web01 22").Should().Contain("succeeded");

        Run("web01", "sudo nft insert rule inet filter input tcp dport 22 drop");
        Run("laptop", "nc -zv web01 22").Should().Contain("timed out");
        _bench.Lines().Should().Contain(l => l.From == "laptop" && l.What == "ssh, port 22" && l.Result == BenchResult.NoReply);

        Run("web01", "sudo nft flush ruleset");
        Run("laptop", "nc -zv web01 22").Should().Contain("succeeded");
    }

    [Theory]
    [InlineData("tcp dport 22 accept", false)]
    [InlineData("icmp type echo-request accept", true)]
    [InlineData("meta l4proto icmp accept", true)]
    [InlineData("ip saddr 10.0.0.103 accept", true)]
    [InlineData("ip saddr 10.0.0.30 accept", false)]
    public void A_firewall_that_drops_the_rest_answers_ping_only_when_a_rule_says_so(string rule, bool answers)
    {
        Rack();
        Guard("web01", rule);

        Run("laptop", "ping -c 1 web01").Should().Contain(answers ? "1 received" : "0 received");
        Run("web01", "ping -c 1 laptop").Should().Contain("1 received", "an answer to its own question comes back");
    }

    [Fact]
    public void A_folder_served_by_python_on_Rocky_answers_the_other_machines()
    {
        Rack();
        Run("files01", "sudo mkdir -p /srv/www; echo hi | sudo tee /srv/www/index.html");
        Run("files01", @"printf '[Service]\nExecStart=/usr/bin/python3 -m http.server 8000 --directory /srv/www\n' | sudo tee /etc/systemd/system/files.service");
        Run("files01", "sudo systemctl daemon-reload; sudo systemctl start files.service");
        Run("files01", "curl -s http://localhost:8000/").Should().Be("hi\n");
        Run("laptop", "curl http://files01:8000/").Should().Contain("curl: (7)", "firewalld still refuses");

        Run("files01", "sudo firewall-cmd --add-port=8000/tcp");

        Run("laptop", "curl -s http://files01:8000/").Should().Be("hi\n");
        Run("web01", "curl -sI http://files01:8000/none").Should().Contain("404 Not Found").And.Contain("SimpleHTTP");
        Run("files01", "sudo journalctl --no-pager -u files.service").Should().Contain("10.0.0.103 - - [").And.Contain("10.0.0.20 - - [");
    }

    [Fact]
    public void A_container_on_Ubuntu_serves_the_other_machines()
    {
        Rack();
        Run("web01", "sudo docker run -d -p 80:80 nginx");

        Run("laptop", "curl -sI http://web01").Should().Contain("200 OK").And.Contain("nginx");
    }

    [Fact]
    public void Switch_ports_and_router_rules_decide_as_in_the_network_builder()
    {
        Rack();
        // The web server moves to a network of its own, over a trunk to the router.
        SetPort(1, 2);
        SetPort(4, 1, "trunk");
        _bench.Configure("router1", new RouterSettings([new("office", 1, "10.0.0.1", true), new("servers", 2, "10.0.2.1", false)], [new("office", "Internet", "Allow")])).Should().BeTrue();
        Run("web01", "sudo sed -i 's/10.0.0./10.0.2./g' /etc/netplan/50-cloud-init.yaml");
        Run("web01", "sudo netplan apply");

        Run("web01", "ping -c 1 10.0.2.1").Should().Contain("1 received");
        Run("laptop", "ping -c 1 10.0.2.20").Should().Contain("0 received", "no rule lets the office in");

        RouterSettings router = _bench.Router("router1")!;
        _bench.Configure("router1", router with { Rules = [.. router.Rules, new("office", "servers", "Allow")] });

        Run("laptop", "ping -c 1 web01").Should().Contain("1 received").And.Contain("ttl=63");
        Run("web01", "ping -c 1 10.0.0.30").Should().Contain("0 received", "the rule is one way");
        SetPort(1, 2, up: false);
        Run("laptop", "ping -c 1 10.0.2.20").Should().Contain("0 received");
    }

    [Fact]
    public void Ssh_between_Rocky_servers_goes_over_the_bench()
    {
        Rack();
        _bench.Add(BenchKind.Rocky)!.Id.Should().Be("files02");
        _bench.Plug(new("files02", 1), new("switch1", 5));
        SimCommands shell = new(_bench.Machine("files02")!.Machine);
        shell.Run("ssh -o StrictHostKeyChecking=no student@files01");

        shell.Run(SimBench.Password);

        shell.Run("hostname").Output.Should().Be("files01\n");
    }

    [Fact]
    public void There_is_room_for_four_machines_one_switch_and_one_router()
    {
        Rack();

        _bench.Add(BenchKind.Computer)!.Id.Should().Be("laptop2");
        _bench.Add(BenchKind.Ubuntu).Should().BeNull();
        _bench.Add(BenchKind.Switch).Should().BeNull();
        _bench.Add("printer").Should().BeNull();
        _bench.Plug(new("laptop2", 1), new("switch1", 1)).Should().BeNull("the port is taken");
        _bench.Remove("laptop").Should().BeTrue();
        _bench.Cables.Should().NotContain(c => c.A.Node == "laptop");
    }

    [Fact]
    public void Going_back_to_a_mark_restores_machines_cables_and_settings()
    {
        Rack();
        Run("files01", "sudo dnf -y install httpd");
        string mark = JsonSerializer.Serialize(_bench.Export());

        Run("web01", "echo changed | sudo tee /etc/motd");
        Run("files01", "sudo systemctl enable --now httpd");
        Run("web01", "sudo ip link set enp0s3 down");
        SetPort(2, 2);
        _bench.Unplug(_bench.Cables[0].Id);
        BenchState saved = JsonSerializer.Deserialize<BenchState>(mark)!;
        _bench.ChangedSince("web01", saved).Should().Contain(("/etc/motd", "new"));
        _bench.Import(saved);

        JsonSerializer.Serialize(_bench.Export()).Should().Be(mark);
        Run("laptop", "ping -c 1 web01").Should().Contain("1 received");
        Run("files01", "systemctl is-active httpd").Should().Be("inactive\n");
    }

    [Fact]
    public void A_restored_Rocky_server_restarts_with_its_own_settings()
    {
        Rack();
        _bench.Import(_bench.Export());
        Run("files01", "sudo nmcli con mod enp1s0 ipv4.method auto ipv4.addresses '' ipv4.gateway '' ipv4.dns ''");
        Run("files01", "sudo systemctl reboot");

        Run("files01", "ip route").Should().Contain("default via 10.0.0.1").And.Contain("proto dhcp");
        Run("files01", "cat /etc/resolv.conf").Should().Contain("nameserver 10.0.0.1");
        Run("laptop", "ping -c 1 files01").Should().Contain("1 received");
    }

    [Fact]
    public async Task Ssh_opens_a_shell_from_the_computer_and_a_pulled_cable_ends_it()
    {
        Rack();
        SimBench bench = _bench;
        StringBuilder screen = new();
        using ITerminalSession terminal = await bench.Machine("laptop")!.OpenTerminalAsync(120, 30, text => screen.Append(text), () => { }, TestContext.Current.CancellationToken);
        terminal.Write("ssh student@web01\r");
        screen.ToString().Should().Contain("student@web01's password: ");
        terminal.Write("wrong\r");
        screen.ToString().Should().Contain("Permission denied, please try again.");
        terminal.Write($"{SimBench.Password}\r");
        screen.Clear();
        terminal.Write("hostname\r");
        screen.ToString().Should().Contain("web01\r\n").And.Contain("@web01");
        terminal.Write("exit\r");
        screen.ToString().Should().Contain("Connection to web01 closed.");

        terminal.Write($"ssh web01\r{SimBench.Password}\r");
        BenchCable cable = bench.Cables.First(c => c.A.Node == "web01" || c.B.Node == "web01");
        bench.Unplug(cable.Id);
        screen.Clear();
        terminal.Write("ls\r");
        screen.ToString().Should().Contain("Broken pipe").And.Contain("@laptop");
    }

    [Fact]
    public async Task Ssh_runs_one_command_on_another_machine_after_the_password()
    {
        Rack();
        SimBench bench = _bench;
        StringBuilder screen = new();
        using ITerminalSession terminal = await bench.Machine("web01")!.OpenTerminalAsync(120, 30, text => screen.Append(text), () => { }, TestContext.Current.CancellationToken);
        terminal.Write($"ssh student@files01 hostname\r{SimBench.Password}\r");
        screen.ToString().Should().Contain("files01\r\n");
        bench.Lines().Should().Contain(l => l.What == "ssh, port 22" && l.Result == BenchResult.Answered);
    }

    [Fact]
    public async Task A_database_answers_another_machine_and_the_wire_shows_when_it_does_not()
    {
        Rack();
        Run("laptop", "psql -h web01 -U postgres -c 'select 1'").Should().Contain("psql: error: connection to server at").And.Contain("Connection refused");
        _bench.Lines().Should().Contain(l => l.What == "database, port 5432" && l.Result == BenchResult.Refused);

        Run("web01", "sudo docker run -d --name db -p 5432:5432 -e POSTGRES_PASSWORD=secret postgres:18");
        Run("laptop", "PGPASSWORD=secret psql -h web01 -U postgres -c 'create table stock (item text); insert into stock values (1)'").Should().Contain("INSERT 0 1");
        Run("laptop", "PGPASSWORD=wrong psql -h web01 -U postgres -c 'select 1'").Should().Contain("password authentication failed");

        StringBuilder screen = new();
        using ITerminalSession terminal = await _bench.Machine("laptop")!.OpenTerminalAsync(120, 30, text => screen.Append(text), () => { }, TestContext.Current.CancellationToken);
        terminal.Write("psql -h web01 -U postgres\r");
        screen.ToString().Should().Contain("Password for user postgres: ");
        terminal.Write("secret\r");
        screen.ToString().Should().Contain("postgres=# ");
        screen.Clear();
        terminal.Write("select * from stock;\r");
        screen.ToString().Should().Contain("(1 row)");
    }

    [Fact]
    public void Two_networks_share_the_routers_one_port_over_a_trunk()
    {
        Rack();
        SetPort(2, 2);
        SetPort(4, 1, "trunk");
        RouterSettings router = _bench.Router("router1")!;
        _bench.Configure("router1", router with
        {
            Nets = [.. router.Nets, new("servers", 2, "10.0.2.1", true)],
            Rules = [.. router.Rules, new("office", "servers", "Allow")],
        }).Should().BeTrue();
        Run("files01", "sudo nmcli con mod enp1s0 ipv4.addresses 10.0.2.30/24 ipv4.gateway 10.0.2.1 ipv4.dns 10.0.2.1");
        Run("files01", "sudo nmcli con up enp1s0");

        Run("web01", "ping -c 1 10.0.2.30").Should().Contain("1 received").And.Contain("ttl=63");
        Run("web01", "traceroute -n 10.0.2.30").Should().Contain(" 1  10.0.0.1").And.Contain(" 2  10.0.2.30");
        Run("files01", "ping -c 1 10.0.0.20").Should().Contain("0 received", "the rule goes one way");
        _bench.Lines().Should().Contain(l => l.From == "web01" && l.To == "files01" && l.What == "ping, via router1" && l.Result == BenchResult.Answered);
    }
}
