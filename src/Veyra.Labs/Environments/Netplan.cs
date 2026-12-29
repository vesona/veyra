namespace Veyra.Labs.Environments;

/// <summary>A netplan file read as netplan reads it, as far as the simulated server goes: its routes, or what is wrong.</summary>
public static class Netplan
{
    private static readonly string[] NetworkKeys = ["version", "renderer", "ethernets"];
    private static readonly string[] DeviceKeys =
        ["dhcp4", "dhcp6", "addresses", "routes", "nameservers", "optional", "mtu", "match", "set-name", "gateway4", "gateway6",
         "accept-ra", "link-local", "critical", "macaddress", "dhcp4-overrides", "dhcp6-overrides", "routing-policy"];
    private static readonly string[] RouteKeys = ["to", "via", "metric", "on-link", "table", "scope", "type"];

    public static (List<RouteLab.Route> Routes, Yaml.Problem? Problem) Routes(string text)
    {
        var routes = new List<RouteLab.Route>();
        var (root, problem) = Yaml.Parse(text);
        if (problem is not null) return (routes, problem with { Message = "Invalid YAML: " + problem.Message });
        return (routes, Network(root!, routes));
    }

    private static Yaml.Problem? Network(Yaml.Node root, List<RouteLab.Route> routes)
    {
        if (root is not Yaml.Mapping top) return Error("expected mapping (check indentation)", root);
        // The network block is read first, so its own mistakes come before a stray key beside it.
        if (top["network"] is not { } network) return Expect(root, ["network"], out _);
        if (Expect(network, NetworkKeys, out var inside) is { } inNetwork) return inNetwork;
        if (Expect(root, ["network"], out _) is { } beside && inside["ethernets"] is not Yaml.Scalar) return beside;
        if (inside["ethernets"] is not { } ethernets) return null;
        if (ethernets is not Yaml.Mapping devices) return Error("expected mapping (check indentation)", ethernets);
        foreach (var device in devices.Entries)
        {
            if (Expect(device.Value, DeviceKeys, out var settings) is { } inDevice) return inDevice;
            // The older way to write a default route: netplan warns that it is deprecated, and still sets it.
            if (settings["gateway4"] is Yaml.Scalar gateway)
            {
                if (!RouteLab.IsAddress(gateway.Value)) return Error($"invalid route gateway '{gateway.Value}'", gateway);
                routes.Add(new("default", gateway.Value));
            }
            if (settings["routes"] is not { } list) continue;
            if (list is not Yaml.Sequence items) return Error("expected sequence", list);
            foreach (var item in items.Items)
            {
                if (Expect(item, RouteKeys, out var route) is { } inRoute) return inRoute;
                if (route["to"] is not Yaml.Scalar to) return Error("a route needs 'to'", item);
                if (route["via"] is not Yaml.Scalar via)
                {
                    // netplan takes a network with no router, which leads nowhere here. A default route needs one.
                    if (to.Value != "default") continue;
                    return Error("a route needs both 'to' and 'via'", item);
                }
                if (to.Value != "default" && RouteLab.Prefix(to.Value) is null) return Error($"invalid route destination '{to.Value}'", to);
                if (!RouteLab.IsAddress(via.Value)) return Error($"invalid route gateway '{via.Value}'", via);
                routes.Add(new(to.Value, via.Value));
            }
        }
        return null;
    }

    private static Yaml.Problem? Expect(Yaml.Node node, string[] keys, out Yaml.Mapping mapping)
    {
        mapping = node as Yaml.Mapping ?? new([], node.Line, node.Column);
        if (node is not Yaml.Mapping) return Error("expected mapping (check indentation)", node);
        return mapping.Entries.FirstOrDefault(e => !keys.Contains(e.Key)) is { } odd
            ? new($"Error in network definition: unknown key '{odd.Key}'", odd.Line, odd.Column)
            : null;
    }

    private static Yaml.Problem Error(string what, Yaml.Node at) => new("Error in network definition: " + what, at.Line, at.Column);
}
