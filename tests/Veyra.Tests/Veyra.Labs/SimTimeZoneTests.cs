using System;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimTimeZoneTests
{
    private sealed class Abroad : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    }

    [Fact]
    public void A_practice_server_starts_in_UTC_and_timedatectl_still_moves_it()
    {
        SimMachine machine = new(new Abroad());
        machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(machine) { Interactive = false };
        shell.Run("touch /tmp/stamp");

        Assert.Equal("+0000\n", shell.Run("date +%z").Output);
        Assert.Equal(shell.Run("date -u +%Y-%m-%d").Output[..10], shell.Run("stat -c %y /tmp/stamp").Output[..10]);
        Assert.EndsWith("+0000\n", shell.Run("stat -c %y /tmp/stamp").Output);

        shell.Run("timedatectl set-timezone Europe/Helsinki", "root");
        Assert.Equal("+0200\n", shell.Run("date +%z").Output);
    }
}
