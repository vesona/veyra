using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimRockyDifferenceTests
{
    private static SimCommands Shell()
    {
        SimMachine machine = new();
        machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        return new(machine) { Interactive = false };
    }

    [Fact]
    public void Verifying_packages_finds_changes_and_reinstalling_puts_them_right()
    {
        SimCommands shell = Shell();
        shell.Run("dnf install -y chrony httpd nfs-utils autofs", "root");
        Assert.Equal("", shell.Run("rpm -Va", "root").Output);

        shell.Run("chmod 600 /etc/chrony.conf", "root");
        shell.Run("rm /usr/sbin/chronyd", "root");
        string found = shell.Run("rpm -V chrony", "root").Output;
        Assert.Contains(".M.......  c /etc/chrony.conf", found);
        Assert.Contains("missing      /usr/sbin/chronyd", found);

        shell.Run("dnf reinstall -y chrony", "root");
        Assert.Equal("", shell.Run("rpm -V chrony", "root").Output);
        Assert.Contains("config(chrony) = ", shell.Run("rpm -qR chrony").Output);
    }

    [Fact]
    public void Sudo_logs_the_session_it_opens_and_closes()
    {
        SimCommands shell = Shell();
        shell.Run("sudo true", SimMachine.Learner);

        string log = shell.Run("grep sudo /var/log/secure", "root").Output;

        Assert.Contains("session opened for user root(uid=0) by student(uid=", log);
        Assert.Contains("session closed for user root", log);
    }

    [Fact]
    public void Host_and_dig_ask_DNS_and_not_the_hosts_file()
    {
        SimCommands shell = Shell();
        shell.Run("echo '10.9.9.9 onlyhosts.example.com' >> /etc/hosts", "root");

        Assert.Contains("NXDOMAIN", shell.Run("host onlyhosts.example.com").Output);
        Assert.Contains("10.9.9.9", shell.Run("getent hosts onlyhosts.example.com").Output);
        Assert.Equal("serverb has address 172.25.250.11\n", shell.Run("host serverb").Output);
    }

    [Fact]
    public void Nfsstat_and_automount_report_once_their_packages_are_there()
    {
        SimCommands shell = Shell();
        Assert.Equal(127, shell.Run("automount -m", "root").Code);

        shell.Run("dnf install -y autofs nfs-utils", "root");
        shell.Run("systemctl enable --now autofs", "root");

        Assert.Contains("Mount point: /misc", shell.Run("automount -m", "root").Output);
        Assert.Equal(0, shell.Run("nfsstat -m").Code);
    }
}
