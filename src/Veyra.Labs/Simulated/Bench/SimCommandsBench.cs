using System.Globalization;
using System.Text;
using Veyra.Labs.Bench;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The commands that use the network, for a machine on the open bench. A command not taken here, or one that stays on
/// the machine itself, runs as on any simulated server.
/// </summary>
public sealed partial class SimCommands
{
    private static readonly string[] BenchOnlyNames = ["ping", "traceroute", "curl", "wget", "nc", "ncat", "netcat"];

    private Result? OnBench(string command, List<string> args, string stdin, string user)
    {
        var plug = machine.Wire!;
        if (command == "ssh") return BenchSsh(args, stdin, user);
        if (command is "scp" or "sftp" && (!machine.IsRhcsa || args.Any(BenchUbuntu)))
            return Fail($"{command}: on the bench, {command} is only simulated between the Rocky servers", 127);
        // A default Rocky 10 has this command too: firewalld brings iptables-nft along.
        if (command == "iptables" && machine.IsRhcsa) return Iptables(args, user);
        if (args is ["--help"] or ["--version"] or ["-V"]) return null;
        switch (command)
        {
            case "ping": return BenchPing(args);
            case "traceroute": return BenchTraceroute(args);
            case "curl": return BenchCurl(args, user);
            case "wget" when !machine.IsRhcsa: return BenchWget(args, user);
            case "nc" or "ncat" or "netcat": return BenchNetcat(command, args);
            case "psql" or "pg_isready" when !machine.IsRhcsa: return BenchPsql(command, args, stdin, user);
        }
        // The rest is Ubuntu's: Rocky reads and changes its own card with nmcli and ip.
        if (machine.IsRhcsa) return null;
        return command switch
        {
            "ip" => BenchIp(args, user),
            "netplan" => BenchNetplan(args, user),
            "hostname" when args is ["-I" or "--all-ip-addresses"] => new Result((plug.Address.Address is { } own ? own + " " : "") + "\n"),
            "resolvectl" => BenchResolvectl(args),
            _ => null,
        };
    }

    // ---- names and ways ----------------------------------------------------------------------

    // Whether a "user@host:path" or "user@host" word names a machine of the rack that is no Rocky server.
    private bool BenchUbuntu(string word)
    {
        var host = word.Split(':')[0];
        host = host[(host.LastIndexOf('@') + 1)..];
        return (word.Contains(':') || word.Contains('@')) && BenchResolve(host) is { } address && !StaysHere(address)
            && machine.Wire!.To(address).Machine is { IsRhcsa: false };
    }

    private bool StaysHere(string address) => address == "::1" || address.StartsWith("127.", StringComparison.Ordinal)
        || address == machine.Wire!.Address.Address;

    private string? BenchResolve(string name) => machine.IsRhcsa ? machine.Lookup(name)?.Address : machine.Resolve(name);

    // As glibc tells them apart: a name server that cannot be reached is not the same as a name it does not know.
    private string NoSuchName() => machine.Wire!.Address.Dns.Any(machine.Wire.AsksNameServerAt)
        ? "Name or service not known" : "Temporary failure in name resolution";

    // ---- ping and traceroute -----------------------------------------------------------------

    private Result BenchPing(List<string> args)
    {
        int? asked = null;
        string? name = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-c" or "-W" or "-i" && i + 1 < args.Count)
            {
                var value = args[++i];
                if (a == "-c" && int.TryParse(value, out var n)) asked = n;
            }
            else if (a.StartsWith("-c", StringComparison.Ordinal) && int.TryParse(a[2..], out var attached)) asked = attached;
            else if (!a.StartsWith('-')) name = a;
        }
        if (name is null) return Fail("ping: usage error: Destination address required", 1);
        if (BenchResolve(name) is not { } address) return Fail($"ping: {name}: {NoSuchName()}", 2);
        var count = Math.Clamp(asked ?? 4, 1, 10);
        var here = StaysHere(address);
        var route = here ? null : machine.Wire!.To(address);
        if (route?.Way == Way.NoRoute) return Fail("ping: connect: Network is unreachable", 2);
        // A firewall that lets no ping in stays silent, as a machine that is not there does.
        var answers = here || route!.Way == Way.Open && (route.Machine is not { } target || !NetworkFaults.ClosedToPing(target.Ruleset, route.From));
        var routed = route is { Way: Way.Open } && !SimBenchWithin(address);
        var text = new StringBuilder($"PING {name} ({address}) 56(84) bytes of data.\n");
        var from = name == address ? address : $"{name} ({address})";
        for (var seq = 1; seq <= count; seq++)
            if (answers)
                text.Append($"64 bytes from {from}: icmp_seq={seq} ttl={(route?.Node == SimBench.Internet ? 55 : routed ? 63 : 64)} time={(route?.Node == SimBench.Internet ? "12." : here ? "0.0" : "0.4")}{21 + seq * 7 % 13} ms\n");
            else if (route!.Way == Way.NoHost) text.Append($"From {route.From} icmp_seq={seq} Destination Host Unreachable\n");
            // A firewall that rejects says so, where one that drops leaves the question hanging.
            else if (route is { Way: Way.Open, Machine: { } turning } && NetworkFaults.FromOutside(turning.Ruleset, 0, route.From) == NetworkFaults.Answer.Rejected)
                text.Append($"From {address} icmp_seq={seq} Destination Port Unreachable\n");
        text.Append($"\n--- {name} ping statistics ---\n{count} packets transmitted, {(answers ? count : 0)} received, {(answers ? 0 : 100)}% packet loss, time {(count - 1) * 1002}ms\n");
        if (answers) text.Append(here ? "rtt min/avg/max/mdev = 0.028/0.031/0.034/0.002 ms\n" : "rtt min/avg/max/mdev = 0.421/0.428/0.434/0.005 ms\n");
        if (route is not null) machine.Wire!.Note(route, address, "ping", answers ? BenchResult.Answered : BenchResult.NoReply);
        return new Result(text.ToString(), answers ? 0 : 1);
    }

    // Whether an address is on this machine's own network, so that nothing routes on the way.
    private bool SimBenchWithin(string address)
    {
        var mine = machine.Wire!.Address;
        return mine.Address is { } own && SimMachine.SameSubnet(address, $"{own}/{mine.Prefix}");
    }

    private Result BenchTraceroute(List<string> args)
    {
        var numbers = args.Contains("-n");
        var name = args.LastOrDefault(a => !a.StartsWith('-'));
        if (name is null) return Fail("Usage: traceroute [ -n ] host", 2);
        if (BenchResolve(name) is not { } address) return Fail($"{name}: {NoSuchName()}", 2);
        var text = new StringBuilder($"traceroute to {name} ({address}), 30 hops max, 60 byte packets\n");
        string Hop(string at) => numbers ? at : $"{at} ({at})";
        if (StaysHere(address)) return new Result(text.Append($" 1  {Hop(address)}  0.031 ms  0.008 ms  0.007 ms\n").ToString());
        var route = machine.Wire!.To(address);
        if (route.Way == Way.NoRoute) return Fail("connect: Network is unreachable");
        var hop = 1;
        if (!SimBenchWithin(address) && machine.Wire.Address.Gateway is { } gateway && machine.Wire.To(gateway).Way == Way.Open)
            text.Append($" {hop++}  {Hop(gateway)}  0.312 ms  0.280 ms  0.270 ms\n");
        if (route.Way == Way.Open) text.Append($" {hop}  {Hop(address)}  0.611 ms  0.590 ms  0.570 ms\n");
        else for (; hop <= 6; hop++) text.Append($"{hop,2}  * * *\n");
        return new Result(text.ToString());
    }

    // ---- connecting to a port ----------------------------------------------------------------

    private enum Knock { Open, Refused, Rejected, TimedOut, NoRoute, NoHost, Outside }

    /// <summary>What happens to a new connection from here to a port somewhere else.</summary>
    private (Knock Knock, Route Route) KnockOn(string address, int port)
    {
        var route = machine.Wire!.To(address);
        if (route.Way != Way.Open)
            return (route.Way switch { Way.NoRoute => Knock.NoRoute, Way.NoHost => Knock.NoHost, _ => Knock.TimedOut }, route);
        if (route.Node == SimBench.Internet) return (Knock.Outside, route);
        // The router itself offers nothing to connect to.
        if (route.Machine is not { } target) return (Knock.Refused, route);
        // Rocky has firewalld in front of the rules that iptables writes. Either can turn a connection away.
        if (target.IsRhcsa && !target.FirewallLets(route.From, port)) return (Knock.Rejected, route);
        // Docker sends a published port on to its container before the input rules see it.
        if (!new SimCommands(target).DockerPublishes(address, port) && NetworkFaults.FromOutside(target.Ruleset, port, route.From) is var answer and not NetworkFaults.Answer.Open)
            // nft's reject says "port unreachable", which the caller hears as refused.
            return (answer == NetworkFaults.Answer.Dropped ? Knock.TimedOut : Knock.Refused, route);
        return (new SimCommands(target).ListensAt(address, port) ? Knock.Open : Knock.Refused, route);
    }

    // Whether something on this machine takes connections to one of its addresses from outside.
    private bool ListensAt(string address, int port) => machine.IsRhcsa
        ? machine.SshListens(port) || machine.Listens("httpd", port) || port == 2049 && machine.IsUnitActive("nfs-server.service")
            || machine.FolderServer(port) is { } folder && (folder.Server.Address is "0.0.0.0" or "::" || folder.Server.Address == address)
        : Sockets().Any(s => s.Port == port && (s.Address is "0.0.0.0" or "::" || s.Address == address));

    private static string PortName(int port) => port switch
    {
        22 => "ssh, port 22", 80 => "web page, port 80", 443 => "web page, port 443", 5432 => "database, port 5432",
        8000 or 8080 => $"web page, port {port}", _ => $"port {port}",
    };

    private void NoteKnock((Knock Knock, Route Route) tried, string address, int port) => machine.Wire!.Note(tried.Route, address, PortName(port),
        tried.Knock switch { Knock.Open => BenchResult.Answered, Knock.Refused or Knock.Rejected => BenchResult.Refused, _ => BenchResult.NoReply });

    private Result? BenchNetcat(string command, List<string> args)
    {
        var letters = string.Concat(args.Where(a => a.StartsWith('-')).Select(a => a[1..].TrimEnd("0123456789".ToCharArray())));
        var words = args.Where((a, i) => !a.StartsWith('-') && (i == 0 || !(args[i - 1].StartsWith('-') && args[i - 1].EndsWith('w')))).ToList();
        if (!letters.Contains('z') || words is not [var host, var number] || !int.TryParse(number, out var port) || port is < 1 or > 65535) return null;
        var ncat = machine.IsRhcsa;
        var version = ncat && letters.Contains('v') ? "Ncat: Version 7.92 ( https://nmap.org/ncat )\n" : "";
        if (BenchResolve(host) is not { } address)
            return Fail(ncat ? $"{version}Ncat: Could not resolve hostname \"{host}\": {NoSuchName()}. QUITTING." : $"nc: getaddrinfo for host \"{host}\" port {port}: {NoSuchName()}", ncat ? 2 : 1);
        if (StaysHere(address)) return null;
        var tried = KnockOn(address, port);
        NoteKnock(tried, address, port);
        var named = host == address ? host : $"{host} ({address})";
        if (tried.Knock == Knock.Open)
            return new Result("", 0, !letters.Contains('v') ? "" : ncat ? $"{version}Ncat: Connected to {address}:{port}.\nNcat: 0 bytes sent, 0 bytes received in 0.01 seconds.\n"
                : $"Connection to {named} {port} port [tcp/*] succeeded!\n");
        var why = tried.Knock switch
        {
            Knock.Refused => "Connection refused",
            Knock.Rejected or Knock.NoHost => "No route to host",
            Knock.NoRoute => "Network is unreachable",
            _ => "Connection timed out",
        };
        return Fail(ncat ? $"{version}Ncat: {why}." : letters.Contains('v') ? $"nc: connect to {named} port {port} (tcp) failed: {why}" : "");
    }

    // ---- web requests ------------------------------------------------------------------------

    private sealed record ServedPage(int Status, string Body, string Server);

    // What a server on another machine says to a request, once a connection is open.
    private ServedPage? Serve(SimMachine target, Route route, string address, int port, string path, string method)
    {
        if (target.IsRhcsa && target.Listens("httpd", port))
        {
            var (status, body) = target.HttpPage(path);
            target.LogPage(method, path, status, body.Length, route.From);
            return new(status, body, "Apache/2.4.63 (Rocky Linux)");
        }
        if (target.IsRhcsa && target.FolderServer(port) is { } folder)
        {
            var (status, body) = target.FolderPage(folder.Unit, folder.Server, path, route.From);
            return new(status, body, "SimpleHTTP/0.6 Python/3.12.16");
        }
        if (target.Fetch("127.0.0.1", port, path) is var (code, content))
        {
            target.Log("python3[1500]", $"{route.From} - - [{target.Now:dd/MMM/yyyy HH:mm:ss}] \"{method} {path} HTTP/1.1\" {code} -");
            return new(code, content, "SimpleHTTP/0.6 Python/3.12.3");
        }
        if (!target.IsRhcsa && new SimCommands(target).DockerFetch("127.0.0.1", port, path, method) is { Status: > 0 } answer)
            return new(answer.Status, answer.Body, "nginx");
        return null;
    }

    private bool Elsewhere(string url)
    {
        if (!Uri.TryCreate(url.Contains("://") ? url : "http://" + url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.Trim('[', ']');
        if (host == "localhost" || host == machine.Name) return false;
        return BenchResolve(host) is not { } address || !StaysHere(address);
    }

    private Result? BenchCurl(List<string> args, string user)
    {
        if (CurlRequest.Read(args, out _) is not { } request || request.Urls.Count == 0 || !request.Urls.All(Elsewhere)) return null;
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        foreach (var url in request.Urls)
        {
            if (!Uri.TryCreate(url.Contains("://") ? url : "http://" + url, UriKind.Absolute, out var uri)) return Fail("curl: (3) URL rejected", 3);
            var host = uri.Host;
            var shown = "";
            var status = 0;
            void Failed(int number, string why)
            {
                code = number;
                errors.Append(request.Error($"curl: ({number}) {why}\n"));
            }
            if (BenchResolve(host) is not { } address) Failed(6, $"Could not resolve host: {host}");
            else if (uri.Scheme != "http") Failed(35, "The bench simulates plain http only, not https");
            else
            {
                var (knock, route) = KnockOn(address, uri.Port);
                var page = knock == Knock.Open ? Serve(route.Machine!, route, address, uri.Port, uri.AbsolutePath, request.Method) : null;
                if (knock != Knock.Outside) NoteKnock((knock, route), address, uri.Port);
                if (knock == Knock.Outside) Failed(1, "The internet is not simulated here: only ping reaches it");
                else if (knock == Knock.TimedOut) Failed(28, $"Failed to connect to {host} port {uri.Port} after 130000 ms: Couldn't connect to server");
                else if (knock != Knock.Open) Failed(7, $"Failed to connect to {host} port {uri.Port} after 1 ms: Couldn't connect to server");
                else if (page is null) Failed(52, "Empty reply from server");
                else
                {
                    status = page.Status;
                    if (request.Headers)
                        shown = $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 403 ? "Forbidden" : status == 404 ? "Not Found" : "Service Unavailable")}\nServer: {page.Server}\n"
                            + $"Content-Type: text/html; charset=utf-8\nContent-Length: {Encoding.UTF8.GetByteCount(page.Body)}\n\n";
                    if (request.Method != "HEAD") shown += page.Body;
                    if (status >= 400 && (request.Fail || request.FailWithBody))
                    {
                        if (request.Fail) shown = "";
                        Failed(22, $"The requested URL returned error: {status}");
                    }
                }
            }
            if (request.Target is not null and not "-")
            {
                if (request.Target != "/dev/null" && status > 0 && Write(Full(request.Target), shown, user) is { } refused) return Fail($"curl: (23) Failure writing output to destination, {refused}", 23);
            }
            else output.Append(shown);
            if (request.Format is { } format)
                output.Append(format.Replace("%{http_code}", status.ToString("000", CultureInfo.InvariantCulture)).Replace("%{response_code}", status.ToString("000", CultureInfo.InvariantCulture))
                    .Replace("\\n", "\n").Replace("%{url_effective}", uri.ToString()));
        }
        return new Result(output.ToString(), code, errors.ToString());
    }

    private Result? BenchWget(List<string> args, string user)
    {
        var quiet = args.Any(a => a == "--quiet" || a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('q'));
        string? target = null, url = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i].StartsWith('-') && args[i].EndsWith('O') && i + 1 < args.Count) target = args[++i];
            else if (args[i].StartsWith("-qO", StringComparison.Ordinal)) target = args[i][3..];
            else if (!args[i].StartsWith('-')) url = args[i];
        if (url is null || !Elsewhere(url) || !Uri.TryCreate(url.Contains("://") ? url : "http://" + url, UriKind.Absolute, out var uri)) return null;
        var got = BenchCurl(["-sS", uri.AbsoluteUri, "-w", "\u001f%{http_code}"], user)!;
        var at = got.Output.LastIndexOf('\u001f');
        var status = int.Parse(got.Output[(at + 1)..], CultureInfo.InvariantCulture);
        var body = got.Output[..at];
        var log = $"Connecting to {uri.Host}:{uri.Port}... ";
        if (status == 0) return new Result("", 4, quiet ? "" : log + "failed: " + got.Error.Replace("curl: ", "") );
        if (status != 200) return new Result("", 8, quiet ? "" : $"{log}connected.\nHTTP request sent, awaiting response... {status}\nERROR {status}.\n");
        var said = quiet ? "" : $"{log}connected.\nHTTP request sent, awaiting response... 200 OK\nLength: {Encoding.UTF8.GetByteCount(body)}\n";
        if (target == "-") return new Result(body, 0, said);
        var name = target ?? uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..];
        if (name.Length == 0) name = "index.html";
        return Write(Full(name), body, user) is { } why ? new Result("", 3, $"{name}: {why}\n") : new Result("", 0, said + (quiet ? "" : $"Saving to: '{name}'\n"));
    }

    // ---- Ubuntu's network card ---------------------------------------------------------------

    private Result BenchIp(List<string> args, string user)
    {
        var brief = args.Any(a => a is "-br" or "-brief");
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (words.Count == 0) return Fail("Usage: ip [ OPTIONS ] OBJECT { COMMAND | help }\n       where OBJECT := { address | link | route }", 255);
        var kind = "address".StartsWith(words[0], StringComparison.Ordinal) ? "address"
            : "route".StartsWith(words[0], StringComparison.Ordinal) ? "route"
            : "link".StartsWith(words[0], StringComparison.Ordinal) ? "link" : null;
        if (kind is null) return Fail($"Object \"{words[0]}\" is unknown, try \"ip help\".");
        var rest = words.Skip(1).ToList();
        var nic = machine.BenchNic();
        var now = machine.Wire!.Address;
        var addresses = nic.Dhcp ? (now.Address is { } leased ? [$"{leased}/{now.Prefix}"] : []) : nic.Addresses;
        var gateway = nic.Dhcp ? now.Gateway : nic.Gateway;

        if (rest is ["add" or "del" or "delete" or "set" or "replace" or "flush", ..])
        {
            if (user != "root") return Fail("RTNETLINK answers: Operation not permitted", 2);
            return ChangeBenchNic(kind, rest, nic with { Addresses = addresses, Gateway = gateway });
        }
        if (kind == "route")
        {
            if (rest is ["get", var target, ..])
                return machine.Wire.To(target).Way == Way.NoRoute ? Fail("RTNETLINK answers: Network is unreachable", 2)
                    : new Result(SimBenchWithin(target) ? $"{target} dev {SimMachine.BenchInterface} src {now.Address} \n" : $"{target} via {gateway} dev {SimMachine.BenchInterface} src {now.Address} \n");
            var table = new StringBuilder();
            if (nic.Up && now.Cabled)
            {
                if (gateway is not null) table.Append($"default via {gateway} dev {SimMachine.BenchInterface} proto {(nic.Dhcp ? "dhcp" : "static")} \n");
                foreach (var address in addresses)
                    if (address.Split('/') is [var ip, var bits] && !rest.Contains("default"))
                        table.Append($"{NetworkOf(ip, int.Parse(bits, CultureInfo.InvariantCulture))}/{bits} dev {SimMachine.BenchInterface} proto kernel scope link src {ip} \n");
            }
            return new Result(table.ToString());
        }

        var carrier = nic.Up && now.Cabled;
        var state = !nic.Up ? "DOWN" : carrier ? "UP" : "DOWN";
        var flags = !nic.Up ? "BROADCAST,MULTICAST" : carrier ? "BROADCAST,MULTICAST,UP,LOWER_UP" : "NO-CARRIER,BROADCAST,MULTICAST,UP";
        var named = rest.FirstOrDefault(w => w is not ("show" or "list" or "ls" or "dev"));
        if (named is not (null or "lo" or SimMachine.BenchInterface)) return Fail($"Device \"{named}\" does not exist.");
        var hardware = $"52:54:00:12:00:{(byte)machine.Name.Sum(c => c):x2}";
        var text = new StringBuilder();
        foreach (var (index, device) in new[] { (1, "lo"), (2, SimMachine.BenchInterface) })
        {
            if (named is not null && named != device) continue;
            var lo = device == "lo";
            var list = kind == "link" ? [] : lo ? ["127.0.0.1/8"] : nic.Up ? addresses : [];
            if (brief)
            {
                text.Append($"{device,-16} {(lo ? "UNKNOWN" : state),-14} {(kind == "link" ? (lo ? "00:00:00:00:00:00 <LOOPBACK,UP,LOWER_UP> " : $"{hardware} <{flags}> ") : string.Concat(list.Select(a => a + " ")))}\n");
                continue;
            }
            text.Append(lo ? "1: lo: <LOOPBACK,UP,LOWER_UP> mtu 65536 qdisc noqueue state UNKNOWN group default qlen 1000\n    link/loopback 00:00:00:00:00:00 brd 00:00:00:00:00:00\n"
                : $"{index}: {device}: <{flags}> mtu 1500 qdisc fq_codel state {state} group default qlen 1000\n    link/ether {hardware} brd ff:ff:ff:ff:ff:ff\n");
            foreach (var address in list)
                text.Append($"    inet {address} scope {(lo ? "host" : "global")}{(!lo && nic.Dhcp ? " dynamic" : "")} {device}\n       valid_lft forever preferred_lft forever\n");
        }
        return new Result(text.ToString());
    }

    private static string NetworkOf(string ip, int bits)
    {
        var bytes = System.Net.IPAddress.Parse(ip).GetAddressBytes();
        for (var i = 0; i < 4; i++) bytes[i] &= (byte)(bits >= 8 * (i + 1) ? 0xFF : bits <= 8 * i ? 0 : 0xFF << (8 * (i + 1) - bits));
        return new System.Net.IPAddress(bytes).ToString();
    }

    // "ip addr add", "ip link set" and "ip route add": in force at once and gone at the next "netplan apply".
    private Result ChangeBenchNic(string kind, List<string> rest, BenchNic nic)
    {
        const string help = "The bench has: ip link set enp0s3 up|down, ip addr add|del ADDRESS/24 dev enp0s3, ip route add|del default via ADDRESS";
        var words = rest.Where(w => w is not ("dev" or SimMachine.BenchInterface)).ToList();
        if (kind == "link" && words is ["set", "up" or "down"])
            machine.SetBenchNic(nic with { Up = words[1] == "up" });
        else if (kind == "address" && words is ["add", var added])
        {
            if (added.Split('/') is not [var ip, var bits] || !RouteLab.IsAddress(ip) || !int.TryParse(bits, out var n) || n is < 1 or > 32)
                return Fail($"Error: any valid prefix is expected rather than \"{added}\".");
            if (nic.Addresses.Contains(added)) return Fail("RTNETLINK answers: File exists", 2);
            // The first address counts, so a new one by hand takes the place of one that was leased.
            machine.SetBenchNic(nic with { Dhcp = false, Addresses = nic.Dhcp ? [added] : [.. nic.Addresses, added] });
        }
        else if (kind == "address" && words is ["del" or "delete", var gone])
        {
            if (!nic.Addresses.Contains(gone)) return Fail("RTNETLINK answers: Cannot assign requested address", 2);
            machine.SetBenchNic(nic with { Dhcp = false, Addresses = [.. nic.Addresses.Where(a => a != gone)], Gateway = nic.Addresses.Length == 1 ? null : nic.Gateway });
        }
        else if (kind == "route" && words is ["add", "default", "via", var via])
        {
            if (nic.Gateway is not null) return Fail("RTNETLINK answers: File exists", 2);
            if (!RouteLab.IsAddress(via) || !nic.Addresses.Any(a => SimMachine.SameSubnet(via, a))) return Fail("Error: Nexthop has invalid gateway.", 2);
            machine.SetBenchNic(nic with { Dhcp = false, Gateway = via });
        }
        else if (kind == "route" && words is ["del" or "delete", "default", ..])
        {
            if (nic.Gateway is null) return Fail("RTNETLINK answers: No such process", 2);
            machine.SetBenchNic(nic with { Dhcp = false, Gateway = null });
        }
        else return Fail(help);
        return new Result("");
    }

    private Result BenchNetplan(List<string> args, string user)
    {
        if (args is not (["apply"] or ["generate"] or ["get"])) return Fail("The bench has netplan apply, netplan generate and netplan get.");
        if (user != "root") return Fail($"ERROR: netplan {args[0]} needs to be run as root.");
        if (args[0] == "get") return new Result(machine.Files.GetValueOrDefault(SimMachine.NetplanFile)?.Content ?? "");
        if (args[0] == "generate")
        {
            foreach (var (path, file) in machine.Files.Where(f => f.Key.StartsWith("/etc/netplan/", StringComparison.Ordinal) && f.Key.EndsWith(".yaml", StringComparison.Ordinal)))
                if (Netplan.Routes(file.Content).Problem is { } problem) return Fail(Shown(path, file.Content, problem));
            return new Result("");
        }
        return machine.ApplyBenchNetplan() is var (at, wrong) ? Fail(Shown(at, machine.Files[at].Content, wrong)) : new Result("");
    }

    private Result BenchResolvectl(List<string> args)
    {
        if (args.Count > 0 && args is not ["status"]) return Fail("The bench has: resolvectl status");
        var servers = string.Join(' ', machine.Wire!.Address.Dns);
        return new Result($"Global\n  resolv.conf mode: stub\n\nLink 2 ({SimMachine.BenchInterface})\n"
            + (servers.Length == 0 ? "    Current Scopes: none\n" : $"    Current Scopes: DNS\nCurrent DNS Server: {machine.Wire.Address.Dns[0]}\n       DNS Servers: {servers}\n"));
    }
}
