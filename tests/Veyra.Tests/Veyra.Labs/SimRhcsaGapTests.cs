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

    [Theory]
    [InlineData("cp big copy")]
    [InlineData("cp -a big copy")]
    [InlineData("rsync -a big copy")]
    [InlineData("install -m 644 big copy")]
    public void A_copy_of_a_file_made_by_dd_is_as_long_as_the_file(string copy) =>
        AsRoot(Server(), "dd if=/dev/zero of=big bs=1M count=3", copy, "stat -c 'length %s' copy").Should().Contain("\r\nlength 3145728\r\n");

    /// <summary>History expansion leaves a "!" alone that the shell itself reads.</summary>
    [Fact]
    public void An_exclamation_mark_in_a_pattern_or_a_name_is_not_history()
    {
        string shown = AsRoot(Server(), "mkdir d; cd d; touch apple pear", "ls [!a]*", "name=other; other=reached; echo ${!name}", "echo wow!nothing");
        shown.Should().Contain("\r\npear\r\n").And.Contain("\r\nreached\r\n").And.Contain("bash: !nothing: event not found");
        shown.Split("event not found").Should().HaveCount(2);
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
        shown.Should().Contain("403").And.Contain("# /sbin/restorecon -v /var/www/html/index.html").And.MatchRegex(@"--value httpd\r?\n[1-9]\d+\r?\n");
    }

    [Fact]
    public void Visudo_opens_vi_and_checks_what_it_saves()
    {
        SimulatedLab lab = Server();
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 120, 40, s => shown.Append(s), () => { });
        foreach (string key in (string[])["sudo visudo -f /etc/sudoers.d/x\r", "i", "sam ALL=(ALL) ALL", "\x1b", ":", "w", "q", "\r"])
        {
            terminal.Write(key);
        }

        lab.Machine.Files["/etc/sudoers.d/x"].Content.Should().Be("sam ALL=(ALL) ALL\n");
    }

    [Fact]
    public void Systemctl_edit_writes_a_drop_in()
    {
        SimulatedLab lab = Server();
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 120, 40, s => shown.Append(s), () => { });
        // Down to the empty line kept for the new settings, then write and leave as in nano.
        foreach (string key in (string[])["sudo systemctl edit sshd\r", "\x1b[B", "\x1b[B", "\x1b[B", "[Service]", "\r", "Restart=always", "\x0f", "\r", "\x18"])
        {
            terminal.Write(key);
        }

        lab.Machine.Files["/etc/systemd/system/sshd.service.d/override.conf"].Content.Should().Contain("[Service]\nRestart=always");
    }

    [Fact]
    public void A_recovery_password_is_not_shown_and_needs_the_relabel()
    {
        SimulatedLab lab = Server();
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 120, 40, s => shown.Append(s), () => { });
        lab.Machine.Put("/var/lib/veyralab/root-locked", "");
        lab.Machine.SetBootStage("init rw");
        foreach (string line in (string[])["passwd", "Sturdy-words-42", "Sturdy-words-42", "exec /sbin/init"])
        {
            terminal.Write(line + "\r");
        }

        shown.ToString().Should().NotContain("Sturdy").And.Contain("Login incorrect");
    }

    [Fact]
    public void A_traced_script_prints_each_line_before_what_it_does() =>
        AsRoot(Server(), "printf 'echo a\\necho b\\n' > s.sh", "bash -x s.sh").Should().Contain("+ echo a\r\na\r\n+ echo b\r\nb");

    [Fact]
    public void Tmp_is_sticky_and_the_documented_files_are_there()
    {
        string shown = AsRoot(Server(), "ls -ld /tmp /usr/bin/passwd /usr/bin/write", "readlink /etc/system-release", "info ls");
        shown.Should().Contain("drwxrwxrwt").And.Contain("-rwsr-xr-x. 1 root root 91424").And.Contain("-rwxr-sr-x. 1 root tty")
            .And.Contain("rocky-release").And.Contain("Node: ls invocation");
    }

    [Fact]
    public void Vgchange_sets_an_extent_size_that_fits_and_vgs_shows_it()
    {
        string shown = AsRoot(Server(), "vgcreate data /dev/vdb", "vgchange -s 8M data", "vgchange -s 2M data", "vgs -o +vg_extent_size");
        shown.Should().Contain("New extent size is not a perfect fit").And.Contain("successfully changed").And.Contain("Ext").And.Contain("2.00m");
    }

    [Fact]
    public void Mkswap_makes_the_swap_file_itself_and_vfat_takes_only_n()
    {
        string shown = AsRoot(Server(), "mkswap --file --size 100M /swapfile", "swapon /swapfile", "swapon --show", "mkfs.vfat -L boot /dev/vdb");
        shown.Should().Contain("size = 100 MiB (104853504 bytes)").And.Contain("/swapfile file      100M").And.Contain("invalid option -- 'L'");
    }

    [Fact]
    public void The_clock_is_set_by_hand_only_with_ntp_off()
    {
        string shown = AsRoot(Server(), "timedatectl set-time '2027-03-04 05:06:00'", "timedatectl set-ntp false",
            "timedatectl set-time '2027-03-04 05:06:00'", "date +%F");
        shown.Should().Contain("Automatic time synchronization is enabled").And.Contain("2027-03-04\r\n");
    }

    [Fact]
    public void A_time_server_has_an_address_and_hostname_sets_the_running_name()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "getent hosts time.example.com", "setenforce permissive", "getenforce", "hostname web1.lab.example", "hostname")
            .Should().Contain("time.example.com").And.Contain("Permissive").And.Contain("web1.lab.example\r\n");
        AsRoot(lab, "cat /etc/hostname").Should().Contain("servera");
    }

    [Fact]
    public void An_error_in_a_line_of_commands_stays_in_its_place() =>
        AsRoot(Server(), "setenforce nonsense; getenforce").Should().MatchRegex(@"(?s)usage:.*Enforcing");

    [Fact]
    public void Status_takes_a_process_id_and_cat_config_shows_the_drop_ins()
    {
        string shown = AsRoot(Server(), "systemctl status 1", "systemctl status 999999", "mkdir -p /etc/systemd/journald.conf.d",
            "printf '[Journal]\\nStorage=volatile\\n' > /etc/systemd/journald.conf.d/v.conf", "systemd-analyze cat-config systemd/journald.conf",
            "systemctl restart systemd-journald", "ls -d /run/log/journal", "ping -c1 localhost");
        shown.Should().Contain("init.scope").And.Contain("PID 999999 doesn't exist").And.Contain("# /etc/systemd/journald.conf.d/v.conf")
            .And.Contain("\r\n/run/log/journal\r\n").And.Contain("1 packets transmitted");
    }

    [Fact]
    public void A_new_time_zone_moves_old_times_with_it()
    {
        SimulatedLab lab = Server();
        AsRoot(lab, "sleep 600 &", "logger zone-marker");
        string before = AsRoot(lab, "journalctl -o short-iso | grep zone-marker");
        AsRoot(lab, "timedatectl set-timezone Asia/Tokyo").Should().NotContain("invalid");
        AsRoot(lab, "journalctl -o short-iso | grep zone-marker").Should().Contain("+09").And.NotBe(before);
        AsRoot(lab, "ps -o time= -p 1").Should().NotContain("08:00");
    }

    [Fact]
    public void Lvresize_goes_either_way_and_the_first_login_defs_line_counts()
    {
        string shown = AsRoot(Server(), "vgcreate data /dev/vdb", "lvcreate -L 500M -n a data", "lvresize -L 800M data/a", "lvresize -L 800M data/a",
            "lvresize -y -L 400M data/a", "printf 'PASS_MAX_DAYS 33\\n' >> /etc/login.defs", "useradd dup", "chage -l dup");
        shown.Should().Contain("to 800.00 MiB").And.Contain("matches existing size").And.Contain("to 400.00 MiB").And.Contain(": 99999");
    }

    [Fact]
    public void Dnf_swap_takes_one_package_out_as_the_other_comes_in() =>
        AsRoot(Server(), "dnf install -y nano", "dnf swap -y nano tmux", "rpm -q nano tmux").Should().Contain("package nano is not installed")
            .And.Contain("tmux-");

    [Fact]
    public void A_piped_key_reaches_the_other_machine_past_the_questions()
    {
        SimulatedLab lab = Server();
        string shown = AsRoot(lab, "echo piped-marker | ssh student@serverb \"mkdir -p .ssh && cat >> .ssh/authorized_keys\"", "yes", "student",
            "ssh student@serverb cat .ssh/authorized_keys", "student");
        shown.Should().Contain("piped-marker\r\n");
    }
}
