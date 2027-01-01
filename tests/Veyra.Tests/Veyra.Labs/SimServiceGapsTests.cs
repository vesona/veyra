using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimServiceGapsTests
{
    private static SimCommands Shell(SimMachine machine) => new(machine) { Interactive = false };

    private static void Unit(SimMachine machine, string name, string text) => machine.Put(SimMachine.UnitFolder + name, text);

    [Fact]
    public void Starting_a_unit_starts_what_it_wants_and_requires()
    {
        SimMachine machine = new();
        SimCommands shell = Shell(machine);
        Unit(machine, "database.service", "[Service]\nExecStart=/bin/sleep infinity\n");
        Unit(machine, "cache.service", "[Service]\nExecStart=/bin/sleep infinity\n");
        Unit(machine, "app.service", "[Unit]\nRequires=database.service\nWants=cache.service absent.service\n[Service]\nExecStart=/bin/sleep infinity\n");
        shell.Run("sudo systemctl daemon-reload", SimMachine.Learner);

        Assert.Equal(0, shell.Run("sudo systemctl start app", SimMachine.Learner).Code);
        Assert.Equal("active\nactive\n", shell.Run("systemctl is-active database cache", SimMachine.Learner).Output);
    }

    [Fact]
    public void A_required_unit_that_fails_keeps_a_unit_ordered_after_it_from_starting()
    {
        SimMachine machine = new();
        SimCommands shell = Shell(machine);
        Unit(machine, "database.service", "[Service]\nExecStart=/bin/false\n");
        Unit(machine, "app.service", "[Unit]\nRequires=database.service\nAfter=database.service\n[Service]\nExecStart=/bin/sleep infinity\n");
        shell.Run("sudo systemctl daemon-reload", SimMachine.Learner);

        SimCommands.Result started = shell.Run("sudo systemctl start app", SimMachine.Learner);

        Assert.Contains("A dependency job for app.service failed.", started.Error);
        Assert.Contains("failed with result 'dependency'", shell.Run("journalctl -u app", SimMachine.Learner).Output);
    }

    [Fact]
    public void What_a_service_prints_is_in_its_journal()
    {
        SimMachine machine = new();
        SimCommands shell = Shell(machine);
        machine.Put("/usr/local/bin/hello.sh", "#!/bin/bash\necho Hello from the script\n", mode: "755");
        Unit(machine, "hello.service", "[Service]\nType=oneshot\nExecStart=/usr/local/bin/hello.sh\n");
        shell.Run("sudo systemctl daemon-reload", SimMachine.Learner);
        shell.Run("sudo systemctl start hello", SimMachine.Learner);

        string journal = shell.Run("journalctl -u hello", SimMachine.Learner).Output;

        Assert.Contains("hello.sh[", journal);
        Assert.Contains("Hello from the script", journal);
    }

    [Fact]
    public void A_unit_on_the_Rocky_server_starts_what_it_requires()
    {
        SimMachine machine = new();
        machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(machine) { Interactive = false };
        machine.Put("/etc/systemd/system/first.service", "[Service]\nExecStart=/bin/sleep infinity\n");
        machine.Put("/etc/systemd/system/second.service", "[Unit]\nRequires=first.service\n[Service]\nExecStart=/bin/sleep infinity\n");
        shell.Run("systemctl daemon-reload", "root");

        Assert.Equal(0, shell.Run("systemctl start second", "root").Code);
        Assert.Equal("active\n", shell.Run("systemctl is-active first").Output);
    }
}
