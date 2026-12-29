using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>The routes in force on a server with a second router. Kept in a file, so they are saved and restored with the rest.</summary>
public sealed partial class SimMachine
{
    private const string RouteState = "/run/systemd/netif/routes";

    public bool HasRoutes => Files.ContainsKey(RouteState);

    public List<RouteLab.Route> Routes
    {
        get => [.. Files[RouteState].Content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ')).Select(p => new RouteLab.Route(p[0], p[1]))];
        set => Put(RouteState, string.Concat(value.Select(r => $"{r.To} {r.Via}\n")));
    }

    private void ApplyRoutes(StepSpec step)
    {
        RouteLab.Route internet = new("default", RouteLab.Internet), office = new(RouteLab.Network, RouteLab.Office);
        List<RouteLab.Route> routes = step.Args["fault"] switch
        {
            "missing" => [internet],
            "default" => [new("default", RouteLab.Office), office],
            "indent" => [internet, office],
            _ => [internet, office, new(RouteLab.FileServer + "/32", RouteLab.Internet)],
        };
        var file = RouteLab.Yaml(routes);
        if (step.Args["fault"] == "indent")
        {
            // The office route was added by hand with one line too deep, so netplan refused the file and nothing changed.
            file = file.Replace($"          via: {RouteLab.Office}", $"            via: {RouteLab.Office}", StringComparison.Ordinal);
            routes = [internet];
        }
        Put(RouteLab.NetplanFile, file, "root", "root", "600");
        Routes = routes;
    }
}
