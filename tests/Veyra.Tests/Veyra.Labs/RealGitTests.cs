using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Longer Git work between copies of a repository answers as a real Git does, commit ids included. RealGitCases.txt has what the real one printed.</summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class RealGitTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 2, 10, 0, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("two people")]
    [InlineData("merges and names")]
    [InlineData("undoing and sharing")]
    public void Git_AnswersAsARealOne(string story)
    {
        Clock clock = new();
        SimCommands shell = new(new SimMachine(clock)) { Interactive = false };
        shell.Run("mkdir -p /srv/git && chown student:student /srv/git", "root");
        List<string> wrong = [];
        string[] lines = [.. Lines().SkipWhile(l => l != "== " + story).Skip(1).TakeWhile(l => !l.StartsWith("== ", StringComparison.Ordinal))];
        lines.Should().NotBeEmpty();
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line == "+")
            {
                clock.Now = clock.Now.AddMinutes(1);
            }
            else if (line.StartsWith("@ ", StringComparison.Ordinal))
            {
                shell.Run(line[2..]);
            }
            else if (line.StartsWith("$ ", StringComparison.Ordinal))
            {
                string[] printed = [.. lines.Skip(i + 1).TakeWhile(l => l.StartsWith("  ", StringComparison.Ordinal))];
                string output = string.Concat(printed.Select(l => l[2..] + "\n"));
                int code = lines.ElementAtOrDefault(i + printed.Length + 1) is ['?', ' ', .. string number] ? int.Parse(number, System.Globalization.CultureInfo.InvariantCulture) : 0;
                SimCommands.Result here = shell.Run(line[2..]);
                if (here.Output + here.Error != output || here.Code != code)
                {
                    wrong.Add($"{line}\nreal: {output}[{code}]\nhere: {here.Output}{here.Error}[{here.Code}]");
                }
            }
        }

        wrong.Should().BeEmpty("these answer differently in a real Git:\n" + string.Join("\n", wrong));
    }

    private static string[] Lines()
    {
        using Stream stream = typeof(RealGitTests).Assembly.GetManifestResourceStream("RealGitCases.txt")!;
        using StreamReader reader = new(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n');
    }
}
