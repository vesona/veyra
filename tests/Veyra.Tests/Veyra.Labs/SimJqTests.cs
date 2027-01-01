using Veyra.Labs.Environments;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

/// <summary>The expected output is what jq 1.8.1 printed.</summary>
[Trait("Category", "Labs")]
public sealed class SimJqTests
{
    private const string Data = """{"servers":[{"name":"web-1","public":true,"cost":40,"tags":["web","prod"],"owner":"maria"},{"name":"db-1","public":false,"cost":85.5,"tags":["db"],"owner":null}]}""";

    private static string Jq(string filter, string options = "-c") =>
        new SimCommands(new SimMachine()) { Interactive = false }.Run($"echo '{Data}' | jq {options} '{filter}'").Output;

    [Theory]
    [InlineData(".servers | length", "2\n")]
    [InlineData(".servers[].name", "\"web-1\"\n\"db-1\"\n")]
    [InlineData(".servers[] | select(.public) | .name", "\"web-1\"\n")]
    [InlineData(".servers[] | select(.owner == null) | .name", "\"db-1\"\n")]
    [InlineData(".servers[] | select(.tags | contains([\"prod\"])) | {name, cost}", "{\"name\":\"web-1\",\"cost\":40}\n")]
    [InlineData("[.servers[].cost] | add", "125.5\n")]
    [InlineData(".servers | sort_by(.cost) | reverse | .[0].name", "\"db-1\"\n")]
    [InlineData(".servers[] | \"\\(.name) costs \\(.cost)\"", "\"web-1 costs 40\"\n\"db-1 costs 85.5\"\n")]
    [InlineData(".servers[] | .owner // \"nobody\"", "\"maria\"\n\"nobody\"\n")]
    public void Reads_and_picks(string filter, string expected) => Jq(filter).Should().Be(expected);

    [Theory]
    [InlineData("del(.servers[0])")]
    [InlineData(".servers |= map(select(.public))")]
    [InlineData(".servers[0].cost = 1")]
    [InlineData(".servers[0].cost += 1")]
    public void A_change_is_refused_with_the_way_to_make_it(string filter) =>
        new SimCommands(new SimMachine()) { Interactive = false }.Run($"echo '{Data}' | jq '{filter}'").Error.Should().Contain("only reads");

    [Fact]
    public void A_digit_after_a_sed_group_stays_a_digit() =>
        new SimCommands(new SimMachine()) { Interactive = false }.Run("echo 'from 0' | sed 's/\\(from \\)0/\\110/'").Output.Should().Be("from 10\n");

    [Fact]
    public void Raw_output_and_rows() =>
        Jq(".servers[] | [.name, .cost] | @tsv", "-r").Should().Be("web-1\t40\ndb-1\t85.5\n");

    [Theory]
    [InlineData("{\n  \"a\": 1,\n}\n", "Expected another key-value pair at line 3, column 1")]
    [InlineData("{\n  \"a\": [1, 2,]\n}\n", "Expected another array element at line 2, column 14")]
    [InlineData("{\n  \"a\": 1\n  \"b\": 2\n}\n", "Expected separator between values at line 3, column 5")]
    [InlineData("{'a': 1}\n", "Invalid string literal; expected \", but got ' at line 1, column 5")]
    [InlineData("{\n  \"a\": [1,\n", "Unfinished JSON term at EOF at line 3, column 0")]
    public void A_mistake_is_reported_where_jq_reports_it(string text, string expected) =>
        JsonMistake.Find(text)!.Message.Should().Be(expected);
}
