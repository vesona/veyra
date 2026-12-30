using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What people typed who solved the practice on real Rocky Linux 10.3 without hints, with that server's answers.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaBlindSolverTests
{
    private readonly SimulatedLab _lab = new();

    public SimRhcsaBlindSolverTests() => _lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });

    private string Root(params string[] lines)
    {
        SimCommands shell = new(_lab.Machine);
        string said = "";
        foreach (string line in lines)
        {
            SimCommands.Result result = shell.Run(line, "root");
            said = result.Output + result.Error;
        }

        return said;
    }

    [Fact]
    public void Sfdisk_makes_the_partitions_it_reads()
    {
        Root("printf 'label: gpt\\n,1G,L\\nsize=512M, type=swap\\n,,V\\n' | sfdisk /dev/vdb").Should()
            .Contain("/dev/vdb3: Created a new partition 3 of type 'Linux LVM' and of size 3.5 GiB.\n/dev/vdb4: Done.\n")
            .And.EndWith("/dev/vdb3 3147776 10483711 7335936 3.5G Linux LVM\n\nThe partition table has been altered.\nCalling ioctl() to re-read partition table.\nSyncing disks.\n");
        Root("lsblk -nro NAME,SIZE /dev/vdb").Should().Be("vdb 5G\nvdb1 1G\nvdb2 512M\nvdb3 3.5G\n");
        Root("sfdisk -d /dev/vdb > /tmp/table; sfdisk --delete /dev/vdb; sfdisk -q /dev/vdb < /tmp/table; lsblk -nro NAME,SIZE /dev/vdb").Should().EndWith("vdb 5G\nvdb1 1G\nvdb2 512M\nvdb3 3.5G\n");
        Root("sfdisk --delete /dev/vdb 3; echo ',300M' | sfdisk -a /dev/vdb").Should().Contain("/dev/vdb3: Created a new partition 3 of type 'Linux filesystem' and of size 300 MiB.\n");
        Root("sfdisk --part-type /dev/vdb 3 lvm; sfdisk --part-type /dev/vdb 3").Should().EndWith("E6D6D379-F507-44C2-A23C-238F2A3DF928\n");
    }

    [Fact]
    public void Sfdisk_changes_nothing_when_a_line_is_wrong_or_the_disk_is_in_use()
    {
        Root("printf ',1G\\n' | sfdisk -q /dev/vdb; printf 'label: gpt\\nbogus\\n' | sfdisk /dev/vdb").Should().Contain(">>> line 2: unsupported command\n").And.Contain("Leaving.\n");
        Root("printf 'label: gpt\\n,1G,nonsense\\n' | sfdisk /dev/vdb").Should().Contain("Failed to add #1 partition: Invalid argument\n");
        Root("mkfs.ext4 -q /dev/vdb1; mount /dev/vdb1 /mnt; echo ',2G' | sfdisk /dev/vdb").Should().EndWith("sfdisk: Use the --force flag to overrule all checks.\n");
        Root("lsblk -nro NAME,SIZE /dev/vdb").Should().Be("vdb 5G\nvdb1 1G\n");
    }

    [Theory]
    [InlineData("ps -o context= -p 1", "system_u:system_r:init_t:s0\n")]
    [InlineData("ps -eZ", "system_u:system_r:crond_t:s0-s0:c0.c1023 662 ?   00:00:00 crond\n")]
    [InlineData("ps -o pid,ni,lstart,args -p 1", "    PID  NI                  STARTED COMMAND\n      1   0 ")]
    [InlineData("top -bn2 | grep -c PID", "2\n")]
    [InlineData("systemctl show -p MainPID crond", "MainPID=662\n")]
    [InlineData("systemctl status crond", "   Main PID: 662 (crond)\n")]
    [InlineData("printf '[Service]\\nNice=5\\n' | systemctl edit --stdin --drop-in=nice crond; systemctl show -p Nice crond", "Nice=5\nSuccessfully installed edited file '/etc/systemd/system/crond.service.d/nice.conf'.\n")]
    [InlineData("crontab -lu student", "no crontab for student\n")]
    public void Answers_as_rocky_does(string line, string answer) => Root(line).Should().Contain(answer);

    [Fact]
    public void The_last_background_job_has_a_number()
    {
        string started = Root("sleep 100 &").Trim();
        string pid = started[(started.IndexOf(' ') + 1)..];
        Root("sleep 200 &", "echo $!").Trim().Should().MatchRegex("^\\d+$").And.NotBe(pid);
        Root("sleep 300 &", "for i in 1; do renice -n 5 -p $!; done").Should().Contain("new priority 5");
    }
}
