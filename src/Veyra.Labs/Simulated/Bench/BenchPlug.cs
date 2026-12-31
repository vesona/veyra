using Veyra.Labs.Bench;

namespace Veyra.Labs.Simulated;

/// <summary>One machine's view of the bench it stands in. Everything that leaves the machine goes through here.</summary>
internal sealed class BenchPlug(SimBench bench, string node)
{
    public string Node => node;

    public BenchAddress Address => bench.AddressNow(node);

    public Route To(string address) => bench.RouteTo(node, address);

    public string? NameServer(string name) => bench.NameServerAnswer(node, name);

    /// <summary>The name servers this machine asks that are on the bench and can be reached.</summary>
    public bool AsksNameServerAt(string server) => Address.Dns.Contains(server) && To(server).Way == Way.Open;

    public void Note(Route route, string address, string what, string result) =>
        bench.Note(node, route.Node ?? address, route.Via is { } router ? $"{what}, via {router}" : what, result);
}
