using System.Collections.Generic;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests;

/// <summary>The places and words are what netplan 1.2 on Ubuntu 26.04 printed for the same files.</summary>
[Trait("Category", "Labs")]
public sealed class NetplanTests
{
    private const string Head = "network:\n  version: 2\n  ethernets:\n    enp0s3:\n      dhcp4: false\n      addresses: [10.0.2.15/24]\n      routes:\n";
    private const string First = "        - to: default\n          via: 10.0.2.2\n";

    [Theory]
    [InlineData("        - to: 10.20.0.0/24\n            via: 10.0.2.254\n", "11:16: Invalid YAML: inconsistent indentation")]
    [InlineData("        - to: 10.20.0.0/24\n         via: 10.0.2.254\n", "11:10: Invalid YAML: did not find expected '-' indicator")]
    [InlineData("      - to: 10.20.0.0/24\n        via: 10.0.2.254\n", "10:7: Invalid YAML: inconsistent indentation")]
    [InlineData("          - to: 10.20.0.0/24\n            via: 10.0.2.254\n", "10:11: Invalid YAML: inconsistent indentation")]
    [InlineData("       - to: 10.20.0.0/24\n         via: 10.0.2.254\n", "10:8: Invalid YAML: inconsistent indentation")]
    [InlineData("        - to: 10.20.0.0/24\n\t  via: 10.0.2.254\n", "11:1: Invalid YAML: tabs are not allowed for indent")]
    public void A_mistake_is_reported_where_netplan_reports_it(string second, string expected)
    {
        (List<RouteLab.Route> _, Yaml.Problem? problem) = Netplan.Routes(Head + First + second);
        $"{problem!.Line}:{problem.Column}: {problem.Message}".Should().Be(expected);
    }

    [Theory]
    [InlineData("        - to: 10.20.0.0/24\n          via: 10.0.2.254\n")]
    [InlineData("        - via: 10.0.2.254\n          to: \"10.20.0.0/24\" # the office\n")]
    [InlineData("        -   to: 10.20.0.0/24\n            via: '10.0.2.254'\n")]
    public void Any_sound_layout_is_read(string second)
    {
        (List<RouteLab.Route> routes, Yaml.Problem? problem) = Netplan.Routes(Head + First + second);
        problem.Should().BeNull();
        routes.Should().Contain(new RouteLab.Route("10.20.0.0/24", "10.0.2.254"));
    }

    [Theory]
    [InlineData("      routes: [{to: default, via: 10.0.2.2}, {to: 10.20.0.0/24, via: 10.0.2.254}]\n")]
    [InlineData("      routes:\n        - {to: default, via: 10.0.2.2}\n        - {to: \"10.20.0.0/24\", via: 10.0.2.254}\n")]
    [InlineData("      gateway4: 10.0.2.2\n      accept-ra: false\n      link-local: []\n      routes:\n        - to: 10.20.0.0/24\n          via: 10.0.2.254\n")]
    public void One_line_and_older_forms_are_read_as_netplan_reads_them(string rest)
    {
        (List<RouteLab.Route> routes, Yaml.Problem? problem) = Netplan.Routes(Head[..^"      routes:\n".Length] + rest);
        problem.Should().BeNull();
        routes.Should().BeEquivalentTo([new RouteLab.Route("default", "10.0.2.2"), new RouteLab.Route("10.20.0.0/24", "10.0.2.254")]);
    }

    [Fact]
    public void A_list_left_open_is_refused() =>
        Netplan.Routes(Head + First + "        - {to: 10.20.0.0/24, via: 10.0.2.254\n").Problem!.Message.Should().Contain("did not find expected ',' or '}'");

    [Fact]
    public void A_list_may_start_in_the_column_of_its_key() =>
        Netplan.Routes(Head + "      - to: default\n        via: 10.0.2.2\n").Problem.Should().BeNull();
}
