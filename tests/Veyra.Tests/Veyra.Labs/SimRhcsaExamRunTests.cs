using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;
using Result = Veyra.Labs.Simulated.SimCommands.Result;

namespace Veyra.Tests.Labs;

/// <summary>What sitting the mock exams from their texts alone showed: places where the server did not answer as Rocky 10.3 does.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaExamRunTests
{
    private static StepSpec Step(string op, params (string Key, string Value)[] args) =>
        new() { Op = op, Args = args.ToDictionary(a => a.Key, a => a.Value) };

    private static SimulatedLab Server(params StepSpec[] steps)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        foreach (StepSpec step in steps)
        {
            lab.Machine.Apply(step);
        }

        return lab;
    }

    private static string Root(SimulatedLab lab, string line)
    {
        Result result = new SimCommands(lab.Machine).Run(line, "root");
        return result.Output + result.Error;
    }

    private static async Task<bool> Holds(SimulatedLab lab, string type, (string Key, string Value)[] args)
    {
        CheckProbe probe = RhcsaCatalog.Probe(new() { Type = type, Args = args.ToDictionary(a => a.Key, a => a.Value) });
        return probe.Passes((await lab.RunChecksAsync([probe.Command], CancellationToken.None))[0]);
    }

    // Runs a line on serverb, reached from here as root.
    private static string OnServerb(SimulatedLab lab, string line)
    {
        Result result = new SimCommands(lab.Machine.Peers["serverb"]).Run(line, "root");
        return result.Output + result.Error;
    }

    [Fact]
    public void A_share_mounted_read_only_cannot_be_written()
    {
        SimulatedLab lab = Server(Step("rhcsa_network_export", ("path", "/shares/docs")));
        Root(lab, "mkdir /mnt/docs && mount -o ro serverb:/shares/docs /mnt/docs").Should().BeEmpty();
        Root(lab, "touch /mnt/docs/new").Should().Be("touch: cannot touch '/mnt/docs/new': Read-only file system\n");
        Root(lab, "echo x > /mnt/docs/readme").Should().Contain("Read-only file system");
        Root(lab, "rm -f /mnt/docs/readme").Should().Contain("Read-only file system");
        Root(lab, "cat /mnt/docs/readme").Should().Be("shared-files\n");

        Root(lab, "umount /mnt/docs && mount serverb:/shares/docs /mnt/docs && touch /mnt/docs/new").Should().BeEmpty();
    }

    [Fact]
    public void The_packages_behind_a_prepared_service_are_installed()
    {
        SimulatedLab lab = Server(Step("rhcsa_network_export", ("path", "/shares/docs")), Step("rhcsa_network_web"), Step("rhcsa_network_autofs_installed"));
        Root(lab, "rpm -q nfs-utils httpd autofs").Should().NotContain("not installed");
        OnServerb(lab, "rpm -q nfs-utils").Should().NotContain("not installed");
    }

    [Fact]
    public void Serverb_reaches_a_port_that_the_firewall_opens_on_servera()
    {
        SimulatedLab lab = Server(Step("rhcsa_network_web", ("page", "intranet"), ("port", "80")));
        OnServerb(lab, "curl -s http://172.25.250.10/").Should().Contain("Could not connect");
        Root(lab, "firewall-cmd --permanent --add-service=http && firewall-cmd --reload");
        OnServerb(lab, "curl -s http://172.25.250.10/").Should().Be("intranet\n");
        Root(lab, "tail -n 1 /var/log/httpd/access_log").Should().StartWith("172.25.250.11 ");
    }

    [Fact]
    public void A_share_only_the_server_locks_says_rw_and_still_refuses_writing()
    {
        SimulatedLab lab = Server(Step("rhcsa_network_export", ("path", "/shares/docs")));
        OnServerb(lab, "sed -i 's/rw/ro/' /etc/exports /etc/exports.d/*.exports; exportfs -ra");
        Root(lab, "mkdir -p /mnt/docs; mount serverb:/shares/docs /mnt/docs; findmnt -no OPTIONS /mnt/docs")
            .Should().StartWith("rw,relatime,vers=4.2,").And.Contain("clientaddr=172.25.250.10,local_lock=none,addr=172.25.250.11");
        Root(lab, "touch /mnt/docs/new").Should().Contain("Read-only file system");
    }

    [Fact]
    public void Nc_tells_a_closed_port_from_one_the_firewall_refuses()
    {
        SimulatedLab lab = Server();
        SimMachine far = lab.Machine.Peers["serverb"];
        OnServerb(lab, "nc -zv 172.25.250.10 22").Should().Contain("command not found");
        far.Apply(Step("rhcsa_software_package", ("name", "nmap-ncat"), ("state", "present")));
        OnServerb(lab, "nc -zv 172.25.250.10 22").Should().Contain("Ncat: Connected to 172.25.250.10:22.");
        OnServerb(lab, "nc -zvw 2 172.25.250.10 5432").Should().Contain("Ncat: No route to host.");
        Root(lab, "firewall-cmd --add-port=5432/tcp");
        OnServerb(lab, "nc -zv 172.25.250.10 5432").Should().Contain("Ncat: Connection refused.");
    }

    [Fact]
    public void Curl_with_i_shows_the_headers_before_the_page() =>
        Root(Server(Step("rhcsa_network_web")), "curl -si http://localhost/").Should().StartWith("HTTP/1.1 200 OK\n").And.EndWith("\n\nintranet\n");

    [Fact]
    public void Services_and_cron_jobs_do_not_take_the_umask_of_login_defs()
    {
        SimulatedLab lab = Server();
        Root(lab, "sed -i 's/^UMASK.*/UMASK 027/' /etc/login.defs");
        Root(lab, "printf '[Service]\\nType=oneshot\\nExecStart=/usr/bin/touch /srv/plain\\n' > /etc/systemd/system/plain.service");
        Root(lab, "printf '[Service]\\nType=oneshot\\nUMask=077\\nExecStart=/usr/bin/touch /srv/own\\n' > /etc/systemd/system/own.service");
        Root(lab, "systemctl daemon-reload && systemctl start plain own");
        lab.Machine.RunJob(lab.Machine.Now, "root", "touch /srv/cron");
        Root(lab, "stat -c '%a %n' /srv/plain /srv/own /srv/cron").Should().Be("644 /srv/plain\n600 /srv/own\n644 /srv/cron\n");
        Root(lab, "su - student -c umask").Should().Be("0027\n");
    }

    [Fact]
    public void Authentication_methods_can_shut_passwords_out()
    {
        SimulatedLab lab = Server();
        SimMachine far = lab.Machine.Peers["serverb"];
        far.SshTakes("password", "student").Should().BeTrue();
        OnServerb(lab, "echo 'AuthenticationMethods publickey' > /etc/ssh/sshd_config.d/00-keys.conf && systemctl reload sshd");
        far.SshTakes("password", "student").Should().BeFalse();
        far.SshTakes("publickey", "student").Should().BeTrue();
        OnServerb(lab, "echo 'AuthenticationMethods publickey,password' > /etc/ssh/sshd_config.d/00-keys.conf && systemctl reload sshd");
        far.SshTakes("publickey", "student").Should().BeFalse();
        far.SshTakes("publickey,password", "student").Should().BeTrue();
    }

    [Fact]
    public void A_test_login_without_the_key_is_refused_once_passwords_are_off()
    {
        SimulatedLab lab = Server(Step("rhcsa_network_key_setup", ("user", "student"), ("to", "student")));
        OnServerb(lab, "echo 'PasswordAuthentication no' > /etc/ssh/sshd_config.d/00-keys.conf && systemctl reload sshd");
        new SimCommands(lab.Machine).Run("ssh student@serverb uname -n", "student").Output.Should().Be("serverb\n");
        Result refused = new SimCommands(lab.Machine).Run("ssh -o PubkeyAuthentication=no student@serverb uname -n", "student");
        refused.Code.Should().Be(255);
        refused.Error.Should().Contain("Permission denied (publickey,gssapi-keyex,gssapi-with-mic).");
    }

    [Fact]
    public void Free_and_top_name_the_same_memory_and_swap()
    {
        SimulatedLab lab = Server();
        string[] totals = Root(lab, "free | awk 'NR > 1 {printf \"%.1f\\n\", $2 / 1024}'").Split('\n');
        totals[0].Should().NotBeEmpty();
        Root(lab, "top -bn1").Should().Contain($"MiB Mem : {totals[0],8} total,").And.Contain($"MiB Swap: {totals[1],8} total,");
        Root(lab, "swapoff -a; top -bn1 | grep Swap").Should().StartWith("MiB Swap:      0.0 total,");
    }

    [Fact]
    public void The_loopback_device_has_a_connection_of_its_own()
    {
        SimulatedLab lab = Server();
        Root(lab, "nmcli -t -f NAME,TYPE,DEVICE connection show").Should().Contain("lo:loopback:lo\n");
        Root(lab, "nmcli -g connection.type connection show lo").Should().Be("loopback\n");
    }

    [Fact]
    public void The_kernel_line_names_the_root_filesystem_that_is_mounted()
    {
        SimulatedLab lab = Server();
        string uuid = Root(lab, "findmnt -no UUID /").Trim();
        uuid.Should().NotBeEmpty();
        Root(lab, "cat /proc/cmdline").Should().Contain($"root=UUID={uuid} ");
        Root(lab, "grubby --info=DEFAULT").Should().Contain($"root=\"UUID={uuid}\"");
    }

    [Theory]
    [InlineData("ls -l --time-style=long-iso /etc/fstab | awk '{print $6, $7}'", @"\A\d{4}-\d\d-\d\d \d\d:\d\d\n\z")]
    [InlineData("ls --full-time /etc/fstab | awk '{print $7, $8}'", @"\A\d\d:\d\d:\d\d\.\d{9} [+-]\d{4}\n\z")]
    [InlineData("ls -l --time-style=+%Y /etc/fstab | awk '{print $6}'", @"\A\d{4}\n\z")]
    [InlineData("ls -l --time-style=odd /etc/fstab", "invalid argument ‘odd’ for ‘time style’")]
    public void Ls_writes_times_in_the_asked_form(string line, string shown) => Root(Server(), line).Should().MatchRegex(shown);

    [Fact]
    public void The_journal_is_asked_for_one_priority()
    {
        SimulatedLab lab = Server();
        Root(lab, "logger -p user.err exactly-err; logger -p user.crit rather-crit");
        Root(lab, "journalctl PRIORITY=3").Should().Contain("exactly-err").And.NotContain("rather-crit");
        Root(lab, "journalctl -p err").Should().Contain("exactly-err").And.Contain("rather-crit");
    }

    [Fact]
    public async Task A_saved_list_counts_with_or_without_the_account_of_another_task()
    {
        SimulatedLab lab = Server();
        (string, string)[] check = [("path", "/root/list"), ("source", "/etc/passwd"), ("ending", ":/sbin/nologin"), ("later", "svcscan:")];
        Root(lab, "grep ':/sbin/nologin$' /etc/passwd > /root/list");
        (await Holds(lab, "rhcsa_tools_lines_ending", check)).Should().BeTrue();
        Root(lab, "useradd -s /sbin/nologin svcscan");
        (await Holds(lab, "rhcsa_tools_lines_ending", check)).Should().BeTrue();
        Root(lab, "grep ':/sbin/nologin$' /etc/passwd > /root/list");
        (await Holds(lab, "rhcsa_tools_lines_ending", check)).Should().BeTrue();
        Root(lab, "sed -i 1d /root/list");
        (await Holds(lab, "rhcsa_tools_lines_ending", check)).Should().BeFalse();
    }

    [Fact]
    public void A_connection_carries_the_firewall_zone_of_its_card()
    {
        SimulatedLab lab = Server();
        string card = Root(lab, "nmcli -g GENERAL.CONNECTION device show enp1s0").Trim();
        Root(lab, $"nmcli connection modify {card} connection.zone internal").Should().BeEmpty();
        Root(lab, "firewall-cmd --get-zone-of-interface=enp1s0").Should().Be("internal\n");
        Root(lab, "firewall-cmd --get-active-zones").Should().Be("internal\n  interfaces: enp1s0\n");
        Root(lab, "firewall-cmd --zone=work --add-interface=enp1s0").Should().Be("Error: ZONE_CONFLICT: 'enp1s0' already bound to 'internal'\n");

        // The firewall hands a lasting change to NetworkManager.
        Root(lab, "firewall-cmd --permanent --zone=dmz --change-interface=enp1s0").Should().Be("The interface is under control of NetworkManager, setting zone to 'dmz'.\nsuccess\n");
        Root(lab, $"nmcli -g connection.zone connection show {card}").Should().Be("dmz\n");
        Root(lab, "firewall-cmd --permanent --zone=dmz --list-interfaces").Should().Be("enp1s0\n");
        Root(lab, "cat /etc/firewalld/zones/dmz.xml").Should().NotContain("interface");

        // Without --permanent it is gone after a reload.
        Root(lab, "firewall-cmd --zone=work --change-interface=enp1s0 && firewall-cmd --get-zone-of-interface=enp1s0").Should().EndWith("work\n");
        Root(lab, "firewall-cmd --reload && firewall-cmd --get-zone-of-interface=enp1s0").Should().EndWith("dmz\n");

        lab.Machine.Reboot();
        Root(lab, "firewall-cmd --get-zone-of-interface=enp1s0").Should().Be("dmz\n");
        Root(lab, $"nmcli connection modify {card} connection.zone ''; firewall-cmd --get-zone-of-interface=enp1s0").Should().Be("public\n");
    }

    [Fact]
    public void A_card_in_another_zone_is_held_to_the_rules_of_that_zone()
    {
        SimulatedLab lab = Server(Step("rhcsa_network_web"));
        Root(lab, "firewall-cmd --permanent --zone=internal --add-service=http; firewall-cmd --reload");
        OnServerb(lab, "curl -s http://172.25.250.10/").Should().Contain("Could not connect");
        Root(lab, "firewall-cmd --permanent --zone=internal --change-interface=enp1s0");
        OnServerb(lab, "curl -s http://172.25.250.10/").Should().Be("intranet\n");
    }

    [Fact]
    public void A_renamed_account_keeps_its_mailbox_and_its_home_folder_stays()
    {
        SimulatedLab lab = Server();
        Root(lab, "useradd rbell; usermod -l rosa rbell; ls -d /home/rbell").Should().Be("/home/rbell\n");
        Root(lab, "stat -c %U /var/spool/mail/rosa").Should().Be("rosa\n");
        Root(lab, "ls /var/spool/mail/rbell").Should().Contain("No such file");
    }

    [Fact]
    public void Su_without_a_dash_takes_the_umask_of_login_defs() => Root(Server(), "umask 077; su student -c umask").Should().Be("0022\n");

    [Fact]
    public void Nmcli_prints_the_chosen_fields_with_and_without_their_names()
    {
        SimulatedLab lab = Server();
        Root(lab, "nmcli -g IP4.ADDRESS device show enp1s0").Should().Be("172.25.250.10/24\n");
        Root(lab, "nmcli -t -f IP4.ADDRESS,GENERAL.DEVICE device show enp1s0").Should().Be("IP4.ADDRESS[1]:172.25.250.10/24\nGENERAL.DEVICE:enp1s0\n");
        Root(lab, "nmcli -g NOPE device show enp1s0").Should().StartWith("Error: 'device show': invalid field 'NOPE'; allowed fields: GENERAL,");
        string card = Root(lab, "nmcli -g GENERAL.CONNECTION device show enp1s0").Trim();
        Root(lab, $"nmcli -g connection.zone,ipv4.method connection show {card}").Should().Be("\nmanual\n");
        Root(lab, $"nmcli -t -f connection.zone,ipv4.method connection show {card}").Should().Be("connection.zone:\nipv4.method:manual\n");
    }

    [Fact]
    public void An_address_beside_the_automatic_ones_stays_over_a_restart()
    {
        SimulatedLab lab = Server();
        string card = Root(lab, "nmcli -g GENERAL.CONNECTION device show enp1s0").Trim();
        Root(lab, $"nmcli connection modify {card} ipv6.addresses fd00:250::31/64; nmcli connection up {card}");
        lab.Machine.Reboot();
        Root(lab, $"nmcli -g ipv6.method connection show {card}").Should().Be("auto\n");
        Root(lab, "ip -6 address show enp1s0").Should().Contain("inet6 fd00:250::31/64");
    }

    [Fact]
    public void A_fresh_server_has_timers_of_its_own_that_change_nothing()
    {
        SimulatedLab lab = Server();
        Root(lab, "systemctl list-timers").Should().Contain("logrotate.timer").And.Contain("fstrim.timer").And.Contain("dnf-makecache.timer").And.Contain("systemd-tmpfiles-clean.timer");
        Root(lab, "systemctl is-enabled logrotate.timer systemd-tmpfiles-clean.timer").Should().Be("enabled\nstatic\n");
        Root(lab, "systemctl disable --now fstrim.timer");
        lab.Machine.Reboot();
        Root(lab, "systemctl list-timers").Should().NotContain("fstrim").And.Contain("\n3 timers listed.");
    }

    [Fact]
    public void Status_shows_the_journal_of_this_start_only()
    {
        SimulatedLab lab = Server();
        Root(lab, "mkdir -p /var/log/journal; systemctl restart systemd-journald; systemctl restart crond");
        lab.Machine.Reboot();
        Root(lab, "systemctl status crond").Split("Started crond.service").Should().HaveCount(2);
        Root(lab, "journalctl -u crond").Split("Started crond.service").Length.Should().BeGreaterThan(2);
    }

    [Fact]
    public void A_new_filesystem_has_no_label_until_restorecon_and_keeps_it_on_the_disk()
    {
        SimulatedLab lab = Server();
        Root(lab, "mkfs.xfs -q /dev/vdb; mkdir -p /srv/www /mnt/b; mount /dev/vdb /srv/www; echo hi > /srv/www/index.html");
        Root(lab, "ls -dZ /srv/www /srv/www/index.html").Should().Contain("unlabeled_t:s0 /srv/www\n").And.Contain("unlabeled_t:s0 /srv/www/index.html\n");
        Root(lab, "restorecon -R /srv/www; ls -dZ /srv/www/index.html").Should().Contain("httpd_sys_content_t");
        Root(lab, "umount /srv/www; mount /dev/vdb /mnt/b; ls -Z /mnt/b").Should().Contain("httpd_sys_content_t");
        Root(lab, "umount /mnt/b; ls -dZ /srv/www").Should().NotContain("unlabeled_t");
    }
}
