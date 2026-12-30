using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

[Trait("Category", "Labs")]
public sealed class SimRhcsaSelinuxTests
{
    private static (SimulatedLab Lab, SimCommands Shell) Root()
    {
        var lab = new SimulatedLab();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        var shell = new SimCommands(lab.Machine);
        shell.Run("sudo -i");
        return (lab, shell);
    }

    private static string Type(SimCommands shell, string path) => shell.Run($"ls -dZ {path}").Output.Split(':')[2];

    [Fact]
    public void A_moved_file_keeps_its_label_and_a_copy_gets_the_folders()
    {
        (SimulatedLab _, SimCommands shell) = Root();
        shell.Run("mkdir -p /var/www/html; echo a > /root/moved; echo b > /root/copied; echo c > /root/kept");
        shell.Run("mv /root/moved /var/www/html/; cp /root/copied /var/www/html/; cp -a /root/kept /var/www/html/");
        Type(shell, "/var/www/html/moved").Should().Be("admin_home_t");
        Type(shell, "/var/www/html/copied").Should().Be("httpd_sys_content_t");
        Type(shell, "/var/www/html/kept").Should().Be("admin_home_t");
        shell.Run("restorecon -Rv /var/www/html").Output.Should().Contain("Relabeled /var/www/html/moved");
        Type(shell, "/var/www/html/moved").Should().Be("httpd_sys_content_t");
    }

    [Fact]
    public void A_rule_changes_nothing_until_it_is_applied_and_chcon_does_not_last()
    {
        (SimulatedLab _, SimCommands shell) = Root();
        shell.Run("mkdir -p /srv/site; echo a > /srv/site/index.html");
        shell.Run("semanage fcontext -a -t httpd_sys_content_t '/srv/site(/.*)?'").Code.Should().Be(0);
        Type(shell, "/srv/site/index.html").Should().Be("var_t");
        shell.Run("restorecon -R /srv/site");
        Type(shell, "/srv/site/index.html").Should().Be("httpd_sys_content_t");
        shell.Run("chcon -t tmp_t /srv/site/index.html");
        shell.Run("touch /.autorelabel; reboot");
        shell.Run("sudo -i");
        Type(shell, "/srv/site/index.html").Should().Be("httpd_sys_content_t");
    }

    [Theory]
    [InlineData("chcon -t httpd_sys_content_t /srv/site")]
    [InlineData("semanage fcontext -a -t httpd_sys_content_t '/srv/site(/.*)?'; restorecon /srv/site")]
    [InlineData("semanage fcontext -a -t httpd_sys_content_t /srv/site; touch /.autorelabel; reboot")]
    public void A_new_type_on_a_folder_leaves_what_is_in_it_and_new_files_take_it(string change)
    {
        (SimulatedLab _, SimCommands shell) = Root();
        shell.Run("mkdir -p /srv/site/old; echo a > /srv/site/old/page");
        shell.Run(change);
        shell.Run("sudo -i");
        Type(shell, "/srv/site").Should().Be("httpd_sys_content_t");
        Type(shell, "/srv/site/old").Should().Be("var_t");
        Type(shell, "/srv/site/old/page").Should().Be("var_t");
        shell.Run("echo b > /srv/site/new");
        Type(shell, "/srv/site/new").Should().Be("httpd_sys_content_t");
    }

    [Fact]
    public void A_dry_restorecon_says_what_it_would_do_and_does_nothing()
    {
        (SimulatedLab _, SimCommands shell) = Root();
        shell.Run("mkdir /srv/site; echo a > /srv/site/page; chcon -R -t tmp_t /srv/site");
        shell.Run("restorecon -Rnv /srv/site").Output.Should().Be(
            "Would relabel /srv/site from unconfined_u:object_r:tmp_t:s0 to unconfined_u:object_r:var_t:s0\n"
            + "Would relabel /srv/site/page from unconfined_u:object_r:tmp_t:s0 to unconfined_u:object_r:var_t:s0\n");
        Type(shell, "/srv/site/page").Should().Be("tmp_t");
    }

    [Theory]
    [InlineData("chcon -Rt samba_share_t /srv/site")]
    [InlineData("chcon -Rvt samba_share_t /srv/site")]
    [InlineData("chcon -R -tsamba_share_t /srv/site")]
    [InlineData("chcon -R -u system_u -r object_r --type=samba_share_t /srv/site")]
    public void Chcon_reads_its_letters_together_or_apart(string command)
    {
        (SimulatedLab _, SimCommands shell) = Root();
        shell.Run("mkdir /srv/site; echo a > /srv/site/page");
        shell.Run(command).Code.Should().Be(0);
        Type(shell, "/srv/site/page").Should().Be("samba_share_t");
    }

    [Fact]
    public void Modes_booleans_and_ports_last_only_when_saved()
    {
        (SimulatedLab _, SimCommands shell) = Root();
        shell.Run("setenforce 0; setsebool httpd_can_sendmail on; setsebool -P httpd_use_nfs on");
        shell.Run("semanage port -a -t http_port_t -p tcp 82").Code.Should().Be(0);
        shell.Run("semanage port -a -t http_port_t -p tcp 80").Output.Should().Contain("modifying instead");
        shell.Run("reboot");
        shell.Run("sudo -i");
        shell.Run("getenforce").Output.Should().Be("Enforcing\n");
        shell.Run("getsebool httpd_can_sendmail httpd_use_nfs").Output.Should().Be("httpd_can_sendmail --> off\nhttpd_use_nfs --> on\n");
        shell.Run("semanage port -l | grep ^http_port_t").Output.Should().Contain("82, 80");
    }

    [Fact]
    public void The_usual_commands_show_contexts()
    {
        (SimulatedLab _, SimCommands shell) = Root();
        shell.Run("id -Z").Output.Should().StartWith("unconfined_u:");
        shell.Run("ps -eZ").Output.Should().Contain("sshd_t");
        shell.Run("stat -c %C /etc/hosts").Output.Should().Be("system_u:object_r:net_conf_t:s0\n");
        shell.Run("getenforce").Output.Should().Be("Enforcing\n");
    }

    [Fact]
    public void Semanage_takes_letters_written_together()
    {
        (SimulatedLab _, SimCommands shell) = Root();
        shell.Run("semanage fcontext -at httpd_sys_content_t '/srv/site(/.*)?'").Code.Should().Be(0);
        shell.Run("semanage fcontext -lC").Output.Should().Contain("/srv/site");
        shell.Run("semanage port -at http_port_t -p tcp 82").Code.Should().Be(0);
        shell.Run("semanage port -l | grep ^http_port_t").Output.Should().Contain("82");
    }

    [Fact]
    public void A_copy_of_the_site_somewhere_else_does_not_count()
    {
        var lab = new SimulatedLab();
        lab.Machine.Apply(new StepSpec { Op = "rhcsa_selinux_web", Args = new() { ["root"] = "/srv/website", ["port"] = "80" } });
        var shell = new SimCommands(lab.Machine);
        shell.Run("sudo -i");
        const string Check = "' #rhcsa_selinux_page root=/srv/website port=80";

        shell.Run("cp /srv/website/index.html /var/www/html/; mv /etc/httpd/conf.d/veyra-site.conf /root/; systemctl restart httpd");
        shell.Run("curl -s http://localhost/").Output.Should().Contain("veyra-ok");
        lab.Machine.RhcsaHolds(Check).Should().BeFalse();

        shell.Run("mv /root/veyra-site.conf /etc/httpd/conf.d/; semanage fcontext -a -t httpd_sys_content_t '/srv/website(/.*)?'; restorecon -R /srv/website; systemctl restart httpd");
        lab.Machine.RhcsaHolds(Check).Should().BeTrue();
    }
}
