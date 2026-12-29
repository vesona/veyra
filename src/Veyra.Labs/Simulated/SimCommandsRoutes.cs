using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>ip route, netplan, ping and traceroute on a server with a second router, worded as the real ones are.</summary>
public sealed partial class SimCommands
{
    private static string RouteLine(RouteLab.Route r, bool isStatic) =>
        $"{(r.To.EndsWith("/32", StringComparison.Ordinal) ? r.To[..^3] : r.To)} via {r.Via} dev enp0s3{(isStatic ? " proto static" : "")} \n";

    private Result ShowRoutes(bool defaultOnly)
    {
        var routes = machine.Routes;
        var text = new StringBuilder(string.Concat(routes.Where(r => r.To == "default").Select(r => RouteLine(r, true))));
        if (!defaultOnly)
        {
            text.Append($"10.0.2.0/24 dev enp0s3 proto kernel scope link src {RouteLab.Address} \n");
            foreach (var r in routes.Where(r => r.To != "default").OrderBy(r => RouteLab.Prefix(r.To))) text.Append(RouteLine(r, true));
        }
        return new Result(text.ToString());
    }

    /// <summary>ip route add, replace and del, which change the routes in force and nothing on the disk.</summary>
    private Result ChangeRoute(List<string> args, string user)
    {
        if (user != "root") return Fail("RTNETLINK answers: Operation not permitted", 2);
        var verb = args[0];
        if (verb is not ("add" or "replace" or "del" or "delete") || args.Count < 2)
            return Fail("The simulated server has ip route add, replace and del: ip route add NETWORK via ROUTER");
        var to = args[1];
        string? via = null;
        for (var i = 2; i + 1 < args.Count; i += 2)
            if (args[i] == "via") via = args[i + 1];
            else if (args[i] != "dev" || args[i + 1] != "enp0s3") return Fail($"The simulated server does not have ip route {verb} ... {args[i]}.");
        if (to != "default" && RouteLab.Prefix(to) is null)
            return Fail(to.Contains('/') ? "Error: Invalid prefix for given prefix length." : $"Error: any valid prefix is expected rather than \"{to}\".");
        if (to != "default" && !to.Contains('/')) to += "/32";
        var routes = machine.Routes;
        var at = routes.FindIndex(r => RouteLab.Prefix(r.To) == RouteLab.Prefix(to));
        if (verb is "del" or "delete")
        {
            if (at < 0 || via is not null && routes[at].Via != via) return Fail("RTNETLINK answers: No such process", 2);
            routes.RemoveAt(at);
        }
        else
        {
            if (via is null) return Fail("The simulated server needs the router: ip route add NETWORK via ROUTER");
            if (!RouteLab.IsAddress(via) || RouteLab.NextHop([], via) != "" || via == RouteLab.Address)
                return Fail("Error: Nexthop has invalid gateway.", 2);
            if (at >= 0 && verb == "add") return Fail("RTNETLINK answers: File exists", 2);
            if (at >= 0) routes[at] = new(to, via);
            else routes.Add(new(to, via));
        }
        machine.Routes = routes;
        return new Result("");
    }

    private Result RoutedGet(string target, string user)
    {
        var uid = Id(user);
        return RouteLab.NextHop(machine.Routes, target) switch
        {
            null => Fail("RTNETLINK answers: Network is unreachable", 2),
            "" => new Result($"{target} dev enp0s3 src {RouteLab.Address} uid {uid} \n    cache \n"),
            var via => new Result($"{target} via {via} dev enp0s3 src {RouteLab.Address} uid {uid} \n    cache \n"),
        };
    }

    private Result RunNetplan(List<string> args, string user)
    {
        if (!machine.HasRoutes || args is not (["apply"] or ["generate"]))
            return Fail("The simulated server has netplan generate and netplan apply only.");
        if (user != "root") return Fail($"ERROR: netplan {args[0]} needs to be run as root.");
        var files = machine.Files.Where(f => f.Key.StartsWith("/etc/netplan/", StringComparison.Ordinal) && f.Key.EndsWith(".yaml", StringComparison.Ordinal))
            .OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
        var routes = new List<RouteLab.Route>();
        foreach (var (path, file) in files)
        {
            var (read, problem) = Environments.Netplan.Routes(file.Content);
            if (problem is not null) return Fail(Shown(path, file.Content, problem));
            routes.AddRange(read);
        }
        if (args[0] == "generate") return new Result("");
        if (routes.FirstOrDefault(r => RouteLab.NextHop([], r.Via) != "") is { } far)
            return Fail($"RTNETLINK answers: Nexthop has invalid gateway ({far.Via})");
        machine.Routes = [.. routes.DistinctBy(r => RouteLab.Prefix(r.To))];
        return new Result("");
    }

    // As netplan shows it: the place, then the line with a mark under the column.
    private static string Shown(string path, string content, Yaml.Problem problem)
    {
        var lines = content.Split('\n');
        var line = problem.Line <= lines.Length ? lines[problem.Line - 1] : "";
        return $"{path}:{problem.Line}:{problem.Column}: {problem.Message}:\n{line}\n{new string(' ', problem.Column - 1)}^";
    }

    private Result RoutedPing(string name, string address, int count, string header)
    {
        if (RouteLab.NextHop(machine.Routes, address) is null) return Fail("ping: connect: Network is unreachable", 2);
        var answered = address.StartsWith("127.", StringComparison.Ordinal) || RouteLab.Answers(machine.Routes, address);
        var replies = string.Concat(Enumerable.Range(1, answered ? count : 0).Select(n => $"64 bytes from {address}: icmp_seq={n} ttl=62 time=0.{400 + n * 37 % 90} ms\n"));
        var summary = $"\n--- {name} ping statistics ---\n{count} packets transmitted, {(answered ? count : 0)} received, {(answered ? 0 : 100)}% packet loss, time {(count - 1) * 1024}ms\n"
            + (answered ? "rtt min/avg/max/mdev = 0.412/0.446/0.487/0.021 ms\n" : "");
        return new Result(header + replies + summary, answered ? 0 : 1);
    }

    private string RoutedHops(string address, int most)
    {
        var via = RouteLab.NextHop(machine.Routes, address);
        var text = new StringBuilder();
        var hop = 1;
        if (via is { Length: > 0 }) text.Append($" {hop++}  {via}  0.312 ms  0.280 ms  0.270 ms\n");
        if (RouteLab.Answers(machine.Routes, address)) return text.Append($" {hop}  {address}  0.611 ms  0.590 ms  0.570 ms\n").ToString();
        for (; hop <= most; hop++) text.Append($"{hop,2}  * * *\n");
        return text.ToString();
    }
}
