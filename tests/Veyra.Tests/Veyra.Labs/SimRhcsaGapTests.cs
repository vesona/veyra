using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimRhcsaGapTests
{
    private static SimulatedLab Server()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        return lab;
    }

    // Types at the terminal as root and returns what was shown.
    private static string AsRoot(SimulatedLab lab, params string[] lines)
    {
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 120, 40, s => shown.Append(s), () => { });
        terminal.Write("sudo -i\r");
        shown.Clear();
        foreach (string line in lines)
        {
            terminal.Write(line + "\r");
        }

        return shown.ToString();
    }

    [Fact]
    public void A_bad_fstab_line_is_reported_by_findmnt_and_mount()
    {
        string shown = AsRoot(Server(), "echo 'UUID=1111-2222 /mnt xfs defaults 0 0' >> /etc/fstab", "findmnt --verify", "mount -a");
        shown.Should().Contain("[E] unreachable on boot required source: UUID=1111-2222").And.Contain("systemd still uses the old version")
            .And.Contain("mount: /mnt: can't find UUID=1111-2222.");
        AsRoot(Server(), "cp /etc/fstab /tmp/t", "echo '/dev/vdb /mnt' >> /tmp/t", "mount -a -T /tmp/t").Should().Contain("parse error at line");
    }

    [Fact]
    public void A_swap_file_is_made_used_and_kept_over_a_restart()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "dd if=/dev/zero of=/swapfile bs=1M count=256", "chmod 600 /swapfile", "mkswap /swapfile",
            "echo '/swapfile none swap defaults 0 0' >> /etc/fstab", "swapon -a", "reboot");
        AsRoot(lab, "swapon --show", "ls -l /swapfile", "rm -f /swapfile").Should().Contain("/swapfile file      256M")
            .And.Contain(" 268435456 ").And.Contain("Operation not permitted");
    }

    [Fact]
    public void An_immutable_file_stays_and_the_mark_is_saved()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "touch /root/a", "chattr +i /root/a");
        SimulatedLab restored = Server();
        restored.Machine.Import(lab.Machine.Export());
        AsRoot(restored, "lsattr /root/a", "rm -f /root/a", "echo x > /root/a").Should().Contain("----i----------------- /root/a")
            .And.Contain("rm: cannot remove '/root/a': Operation not permitted").And.Contain("bash: /root/a: Operation not permitted");
    }

    [Fact]
    public void Sealert_explains_a_refused_page()
    {
        string shown = AsRoot(Server(), "dnf -y install httpd", "systemctl start httpd", "echo hi > /root/index.html",
            "mv /root/index.html /var/www/html/", "curl -s -w '%{http_code}' -o /dev/null http://localhost/", "sealert -a /var/log/audit/audit.log",
            "systemctl show -p MainPID --value httpd");
        shown.Should().Contain("403").And.Contain("# /sbin/restorecon -v /var/www/html/index.html").And.Contain("1300");
    }
}
