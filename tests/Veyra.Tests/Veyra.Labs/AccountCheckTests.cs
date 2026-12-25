using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>An account counts as working when its owner can really sign in again, by whichever fix.</summary>
public sealed class AccountCheckTests
{
    private static bool Passes(string type, string printed) =>
        CheckCatalog.Probe(new ConditionSpec { Type = type }).Passes(printed);

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("labuser P 2026-01-01 0 99999 7 -1\n", true)]
    [InlineData("labuser PS 2026-01-01 0 99999 7 -1\n", true)]
    [InlineData("labuser L 2026-01-01 0 99999 7 -1\n", false)]
    [InlineData("labuser LK 2026-01-01 0 99999 7 -1\n", false)]
    // No password at all, so the old one does not sign in.
    [InlineData("labuser NP 2026-01-01 0 99999 7 -1\n", false)]
    public void Unlocked_MeansThePasswordWorks(string printed, bool passes) => Passes("user_unlocked", printed).Should().Be(passes);

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("never", true)]
    [InlineData("Dec 31, 2099", true)]
    [InlineData("Jan 01, 1970", false)]
    public void NotExpired_AllowsAnEndDateStillAhead(string date, bool passes) =>
        Passes("user_not_expired", $"Last password change\t: Jan 01, 2026\nAccount expires\t\t: {date}\n").Should().Be(passes);

    [Theory]
    [Trait("Category", "Labs")]
    [Trait("Speed", "Fast")]
    [InlineData("/bin/bash", true)]
    [InlineData("/usr/bin/bash", true)]
    [InlineData("/bin/sh", false)]
    [InlineData("/usr/sbin/nologin", false)]
    public void Bash_IsBashByEitherPath(string shell, bool passes) =>
        Passes("user_shell_bash", $"labuser:x:1001:1001::/home/labuser:{shell}\n").Should().Be(passes);
}
