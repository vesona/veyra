using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Environments;

/// <summary>
/// A server with a second router behind which another network lies: the routes in force, the ones netplan would set
/// at the next start, and what each of them reaches. Simulated only, because a wrong route on a real VM can cut it off.
/// </summary>
public static class RouteLab
{
    public const string Netplan = "/etc/netplan/50-server.yaml";
    public const string Address = "10.0.2.15";
    public const string Internet = "10.0.2.2";
    public const string Office = "10.0.2.254";
    public const string Network = "10.20.0.0/24";
    public const string FileServer = "10.20.0.10";
    public const string OtherServer = "10.20.0.11";
    public const string Outside = "8.8.8.8";

    /// <summary>"default", a network or one address, and the router to send through.</summary>
    public sealed record Route(string To, string Via);

    public static string Yaml(IEnumerable<Route> routes) =>
        "network:\n  version: 2\n  ethernets:\n    enp0s3:\n      dhcp4: false\n      addresses: [" + Address + "/24]\n      routes:\n"
        + string.Concat(routes.Select(r => $"        - to: {r.To}\n          via: {r.Via}\n"));

    /// <summary>The routes written in netplan files, or what is wrong with them.</summary>
    public static (List<Route> Routes, string? Error) Read(string yaml)
    {
        var routes = new List<Route>();
        string? to = null, via = null, error = null;
        int? block = null;
        void Close()
        {
            if (to is null && via is null) return;
            if (to is null || via is null) error ??= "Error in network definition: a route needs both 'to' and 'via'";
            else if (to != "default" && Prefix(to) is null) error ??= $"Error in network definition: invalid route destination '{to}'";
            else if (!IsAddress(via)) error ??= $"Error in network definition: invalid route gateway '{via}'";
            else routes.Add(new(to, via));
            to = via = null;
        }
        foreach (var line in yaml.Split('\n'))
        {
            if (line.Contains('\t')) error ??= "Invalid YAML: tabs are not allowed for indentation";
            var text = line.Split('#')[0].TrimEnd();
            if (text.Length == 0) continue;
            var indent = text.Length - text.TrimStart().Length;
            var word = text.Trim();
            if (word == "routes:") { Close(); block = indent; continue; }
            if (block is null) continue;
            if (indent < block || indent == block && !word.StartsWith('-')) { Close(); block = null; continue; }
            if (word.StartsWith('-')) { Close(); word = word[1..].Trim(); }
            var at = word.IndexOf(':');
            if (at < 0) { error ??= $"Invalid YAML near '{word}'"; continue; }
            var value = word[(at + 1)..].Trim().Trim('"', '\'');
            if (word[..at] == "to") to = value;
            else if (word[..at] == "via") via = value;
        }
        Close();
        return (routes, error);
    }

    public static bool IsAddress(string text) =>
        text.Split('.').Length == 4 && IPAddress.TryParse(text, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    private static uint Number(string address)
    {
        var bytes = IPAddress.Parse(address).GetAddressBytes();
        return (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
    }

    /// <summary>A destination as its network number and length, or null when it is not one.</summary>
    public static (uint Network, int Length)? Prefix(string to)
    {
        if (to is "default" or "0.0.0.0/0") return (0, 0);
        var parts = to.Split('/');
        if (parts.Length > 2 || !IsAddress(parts[0])) return null;
        var length = 32;
        if (parts.Length == 2 && !(int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out length) && length <= 32)) return null;
        var mask = length == 0 ? 0u : uint.MaxValue << (32 - length);
        var number = Number(parts[0]);
        // As ip does: a network may not have bits set past its length.
        return (number & mask) == number ? (number, length) : null;
    }

    /// <summary>The router an address is sent to (empty when it is on this network), or null when no route covers it.</summary>
    public static string? NextHop(IEnumerable<Route> routes, string address)
    {
        var target = Number(address);
        if ((target & 0xFFFFFF00) == (Number(Address) & 0xFFFFFF00)) return "";
        return routes.Select(r => (r.Via, Prefix: Prefix(r.To)!.Value))
            .Where(r => r.Prefix.Length == 0 || (target & uint.MaxValue << (32 - r.Prefix.Length)) == r.Prefix.Network)
            .OrderByDescending(r => r.Prefix.Length).Select(r => r.Via).FirstOrDefault();
    }

    /// <summary>Whether something at this address answers when the server's packets go the way these routes send them.</summary>
    public static bool Answers(IEnumerable<Route> routes, string address) => NextHop(routes, address) switch
    {
        null => false,
        "" => address is Address or Internet or Office,
        Internet => address is Outside or "1.1.1.1",
        Office => address is FileServer or OtherServer,
        _ => false,
    };
}

public static partial class OperationCatalog
{
    public const string RouteNetwork = "route_network";

    private static bool ValidateRoute(StepSpec step)
    {
        if (step.Op != RouteNetwork) return false;
        Arg(step, "fault", RouteFaultPattern());
        return true;
    }

    [GeneratedRegex(@"\A(missing|default|host)\z")] private static partial Regex RouteFaultPattern();
}

public static partial class CheckCatalog
{
    private static CheckProbe? RouteProbe(ConditionSpec check)
    {
        if (check.Type is not ("route_reaches" or "route_persists")) return null;
        var address = check.Args["address"];
        if (!RouteLab.IsAddress(address)) throw new InvalidDataException($"'{address}' is not an address.");
        return check.Type == "route_reaches"
            ? new($"ping -c1 -W1 {address}", o => o.Contains(" 1 received"))
            // What the next start would use.
            : new("cat /etc/netplan/*.yaml", o => RouteLab.Read(o) is ({ } routes, null) && RouteLab.Answers(routes, address));
    }
}
