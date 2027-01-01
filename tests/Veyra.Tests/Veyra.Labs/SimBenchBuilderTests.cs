using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using Veyra.Labs.Bench;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

/// <summary>
/// The bench and the network builder of Veyra Labs keep the same switch and router rules in two languages. These cases
/// are asked of both (there: web/e2e/builder-model.spec.ts), so that one cannot change without the other.
/// </summary>
[Trait("Category", "Labs")]
public sealed class SimBenchBuilderTests
{
    private sealed record Port(int Vlan = 1, string Mode = "access", bool Up = true);

    private sealed record Case(string Name, Dictionary<string, int> Computers, Dictionary<string, string> Addresses,
        int[]? Vlans = null, Dictionary<int, Port>? Ports = null, RouterNet[]? Nets = null, RouterRule[]? Rules = null,
        int? Router = null, string[][]? Reaches = null, string[][]? Blocked = null);

    private static readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web);

    private static readonly Case[] _cases = Read();

    private static Case[] Read()
    {
        using Stream file = typeof(SimBenchBuilderTests).Assembly.GetManifestResourceStream("wired-cases.json")!;
        return JsonSerializer.Deserialize<Case[]>(file, _options)!;
    }

    public static TheoryData<string> Names => [.. _cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    public void The_bench_and_the_builder_agree(string name)
    {
        Case the = _cases.Single(c => c.Name == name);
        SimBench bench = new();
        bench.Add(BenchKind.Switch);
        SwitchSettings settings = bench.Switch("switch1")!;
        SwitchPort[] ports = [.. settings.Running.Ports];
        foreach ((int number, Port port) in the.Ports ?? [])
        {
            ports[number - 1] = new(port.Vlan, port.Mode, port.Up);
        }

        Dictionary<int, string> vlans = new(settings.Running.Vlans);
        foreach (int vlan in the.Vlans ?? [])
        {
            vlans[vlan] = $"vlan{vlan}";
        }

        bench.Configure("switch1", settings with { Running = settings.Running with { Vlans = vlans, Ports = ports } }).Should().BeTrue();
        if (the.Router is { } at)
        {
            bench.Add(BenchKind.Router);
            bench.Configure("router1", new RouterSettings(the.Nets ?? [], the.Rules ?? [])).Should().BeTrue();
            bench.Plug(new("router1", 1), new("switch1", at)).Should().NotBeNull();
        }

        foreach ((string computer, int port) in the.Computers)
        {
            bench.Add(BenchKind.Computer)!.Id.Should().Be(computer);
            bench.Plug(new(computer, 1), new("switch1", port)).Should().NotBeNull();
        }

        string Address(string node) => bench.Addresses().Single(a => a.Node == node).Address ?? "";

        bool Reaches(string from, string to)
        {
            SimCommands.Result said = new SimCommands(bench.Machine(from)!.Machine)
                .Run($"ping -c 1 {(to == "internet" ? "8.8.8.8" : Address(to))}");
            return said.Code == 0;
        }

        foreach ((string node, string starts) in the.Addresses)
        {
            Address(node).Should().StartWith(starts, node);
        }

        foreach (string[] pair in the.Reaches ?? [])
        {
            Reaches(pair[0], pair[1]).Should().BeTrue($"{pair[0]} reaches {pair[1]}");
        }

        foreach (string[] pair in the.Blocked ?? [])
        {
            Reaches(pair[0], pair[1]).Should().BeFalse($"{pair[0]} does not reach {pair[1]}");
        }
    }
}
