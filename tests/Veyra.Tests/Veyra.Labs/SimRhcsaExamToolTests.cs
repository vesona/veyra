using System.Collections.Generic;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the harder mock exams need from the practice server: rescue mode, and tools that tell the truth.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaExamToolTests
{
    private static SimCommands Server(params (string Op, Dictionary<string, string> Args)[] setUp)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        foreach ((string op, Dictionary<string, string> args) in setUp)
        {
            lab.Machine.Apply(new StepSpec { Op = op, Args = args });
        }

        return new SimCommands(lab.Machine);
    }

    // Types the lines, each answering a question when one is waiting, and returns what the last one showed.
    private static string Type(SimCommands shell, params string[] lines)
    {
        string shown = "";
        foreach (string line in lines)
        {
            SimCommands.Result result = shell.Waiting is null ? shell.Run(line) : shell.Answer(line);
            shown = result.Output + result.Error;
        }

        return shown;
    }

    [Fact]
    public void Curl_shows_headers_talk_and_page_in_that_order()
    {
        SimCommands shell = Server(("rhcsa_network_web", []));
        shell.Run("curl -i http://localhost/").Output.Should().StartWith("HTTP/1.1 200 OK\n").And.Contain("\n\nintranet");
        SimCommands.Result told = shell.Run("curl -v http://localhost/");
        told.Output.Should().StartWith("intranet");
        told.Mixed.Should().Contain("< \nintranet");
    }

    [Fact]
    public void A_copy_keeps_its_moment_on_a_server_in_another_zone()
    {
        SimCommands shell = Server();
        Type(shell, "sudo timedatectl set-timezone Asia/Tokyo", "touch -d '2026-03-01 12:00' note", "scp -p note serverb:note", "yes", "student");

        Type(shell, "ssh serverb date -r note +%H:%M", "student").Should().Contain("03:00");
    }

    [Theory]
    [InlineData("gzip -z", "gz")]
    [InlineData("xz --compress", "xz")]
    public void Compressing_can_be_asked_for_by_name(string command, string ending)
    {
        SimCommands shell = Server();
        Type(shell, "echo kept > note", command + " note");

        shell.Run("ls note." + ending).Code.Should().Be(0);
    }

    [Fact]
    public void The_second_server_sees_the_first_one_as_it_is_now()
    {
        SimCommands shell = Server(("rhcsa_network_web", new() { ["port"] = "8008", ["page"] = "seen-from-here" }));
        Type(shell, "ssh student@serverb", "yes", "student");
        shell.Run("hostname").Output.Should().Be("serverb\n");
        shell.Run("curl -s http://servera:8008/").Code.Should().Be(7, "the firewall is still closed");
        shell.Run("ping -c 1 servera").Code.Should().Be(0);
        shell.Run("exit");
        shell.Run("hostname").Output.Should().StartWith("servera");
        shell.Run("firewall-cmd --add-port=8008/tcp", "root").Code.Should().Be(0);
        Type(shell, "ssh student@serverb", "student");
        shell.Run("hostname").Output.Should().Be("serverb\n");
        shell.Run("curl -s http://servera:8008/").Output.Should().StartWith("seen-from-here");
    }

    [Fact]
    public void A_set_up_service_has_its_package_and_its_programs()
    {
        SimCommands shell = Server(("rhcsa_network_web", []), ("rhcsa_network_autofs_installed", []));
        shell.Run("rpm -q autofs httpd").Code.Should().Be(0);
        shell.Run("httpd -t", "root").Error.Should().Contain("Syntax OK");
        shell.Run("cat /etc/httpd/conf.d/userdir.conf").Output.Should().StartWith("# ").And.NotContain("veyra");
    }

    [Fact]
    public void The_root_folder_shows_nothing_of_disks_that_are_not_mounted()
    {
        SimCommands shell = Server();
        shell.Run("mkfs.xfs /dev/vdb", "root").Code.Should().Be(0);
        shell.Run("mount /dev/vdb /mnt", "root").Code.Should().Be(0);
        shell.Run("touch /mnt/kept", "root");
        shell.Run("umount /mnt", "root").Code.Should().Be(0);
        shell.Run("ls -a /").Output.Should().NotContain("vol:");
        shell.Run("mount /dev/vdb /mnt", "root");
        shell.Run("ls /mnt").Output.Should().Contain("kept");
        shell.Run("ls -a /").Output.Should().NotContain("under:");
    }

    [Fact]
    public void A_mailbox_follows_its_owner_to_a_new_number()
    {
        SimCommands shell = Server();
        shell.Run("useradd -u 2450 oldscan", "root");
        shell.Run("usermod -u 2460 oldscan", "root");
        shell.Run("stat -c %u /var/spool/mail/oldscan", "root").Output.Should().Be("2460\n");
    }

    [Fact]
    public void Grubby_numbers_the_kernel_first_and_takes_its_number()
    {
        SimCommands shell = Server();
        shell.Run("grubby --info=ALL", "root").Output.Should().StartWith("index=0\n").And.Contain("\nindex=1\n");
        shell.Run("grubby --update-kernel=0 --args=quiet", "root").Code.Should().Be(0);
        shell.Run("grubby --info=0", "root").Output.Should().Contain("quiet");
        shell.Run("grubby --info=1", "root").Output.Should().NotContain("quiet");
        shell.Run("grubby --update-kernel=/boot/vmlinuz-0-rescue --args=quiet", "root").Code.Should().Be(0);
        shell.Run("grubby --info=1", "root").Output.Should().Contain("quiet");
        shell.Run("ls /boot").Output.Should().Contain("vmlinuz-").And.Contain("initramfs-").And.Contain("efi");
    }

    [Fact]
    public void Df_counts_in_the_block_size_it_is_asked_for()
    {
        SimCommands shell = Server();
        shell.Run("df -m /").Output.Should().Contain("1M-blocks").And.Contain(" 18165 ");
        shell.Run("df -BM /").Output.Should().Contain("1M-blocks").And.Contain(" 18165M ");
        shell.Run("df --block-size=1G /").Output.Should().Contain("1G-blocks").And.Contain(" 18 ");
        shell.Run("df --output=size -k / | tail -1").Output.Trim().Should().Be("18600960");
        shell.Run("df -i /").Output.Should().Contain("Inodes").And.Contain("9332736");
        shell.Run("df -h /").Output.Should().Contain("18G").And.Contain("10%");
    }

    [Fact]
    public void Chown_tells_what_it_did_when_asked()
    {
        SimCommands shell = Server();
        shell.Run("touch /tmp/mine", "root");
        shell.Run("chown -v student /tmp/mine", "root").Output.Should().Be("changed ownership of '/tmp/mine' from root to student\n");
        shell.Run("chown -v student:student /tmp/mine", "root").Output.Should().Be("changed ownership of '/tmp/mine' from student:root to student:student\n");
        shell.Run("chown -c student /tmp/mine", "root").Output.Should().BeEmpty();
        shell.Run("chgrp -v student /tmp/mine", "root").Output.Should().Be("group of '/tmp/mine' retained as student\n");
    }

    [Fact]
    public void Small_answers_are_as_on_a_real_server()
    {
        SimCommands shell = Server();
        shell.Run("getent group -- wheel").Code.Should().Be(0);
        shell.Run("ping -c 1 serverb").Output.Should().Contain("time 0ms");
        shell.Run("parted /dev/vdb mklabel gpt", "root").Output.Should().Contain("/etc/fstab");
        shell.Run("parted /dev/vdb unit MiB print free", "root").Output.Should().NotContain("/etc/fstab");
        shell.Run("ls -l / | grep -E ' (etc|boot)$' | cut -c 1-14").Output.Should().Contain("drwxr-xr-x.  5");
    }

    [Fact]
    public void The_package_server_of_the_lab_answers_curl()
    {
        SimCommands shell = Server(("rhcsa_software_flatpak_lab", []));
        shell.Run("curl -s http://repo.lab.example.com/flatpak/lab.flatpakrepo").Output.Should().StartWith("[Flatpak Repo]\n");
        shell.Run("curl http://repo.lab.example.com/flatpak/").Output.Should().Contain("lab.flatpakrepo");
    }

    [Fact]
    public void An_app_can_be_reinstalled_from_another_remote()
    {
        SimCommands shell = Server(("rhcsa_software_flatpak_lab", []), ("rhcsa_software_package", new() { ["name"] = "flatpak", ["state"] = "present" }),
            ("rhcsa_software_flatpak_app", new() { ["remote"] = "old", ["app"] = "org.example.Notes" }));
        Type(shell, "sudo flatpak remote-add new http://repo.lab.example.com/flatpak/lab.flatpakrepo", "sudo flatpak install -y --reinstall new org.example.Notes org.example.Platform", "sudo flatpak remote-delete old");
        shell.Run("flatpak list --columns=application,origin").Output.Should().Contain("org.example.Notes    new").And.NotContain("old");
        shell.Run("flatpak remotes").Output.Should().NotContain("old");
    }

    // Recorded on Rocky 10.3: the runtime still belongs to the remote that is gone, and flatpak asks for it.
    [Fact]
    public void A_runtime_left_from_a_remote_taken_away_by_force_stops_an_install()
    {
        SimCommands shell = Server(("rhcsa_software_flatpak_lab", []), ("rhcsa_software_package", new() { ["name"] = "flatpak", ["state"] = "present" }),
            ("rhcsa_software_flatpak_app", new() { ["remote"] = "old", ["app"] = "org.example.Notes" }));
        Type(shell, "sudo flatpak remote-add new http://repo.lab.example.com/flatpak/lab.flatpakrepo", "sudo flatpak uninstall -y org.example.Notes", "sudo flatpak remote-delete --force old");
        Type(shell, "sudo flatpak install -y new org.example.Notes").Should().Contain("error: Remote \"old\" not found");
        Type(shell, "sudo flatpak update -y").Should().Contain("Unable to update runtime/org.example.Platform/x86_64/1: Remote \"old\" not found");
        Type(shell, "sudo flatpak uninstall -y org.example.Platform", "sudo flatpak install -y new org.example.Notes");
        shell.Run("flatpak list --columns=application,origin").Output.Should().Contain("org.example.Notes    new").And.NotContain("old");
    }

    [Fact]
    public void Mkfs_fat_is_the_same_program_as_mkfs_vfat()
    {
        SimCommands shell = Server();
        Type(shell, "sudo mkfs.fat -F 32 -n EAST /dev/vdb").Should().Be("mkfs.fat 4.2 (2021-01-31)\n");
        shell.Run("lsblk -no FSTYPE,LABEL /dev/vdb").Output.Should().Contain("vfat").And.Contain("EAST");
    }

    [Fact]
    public void Rescue_mode_asks_for_the_root_password_and_goes_on_to_the_normal_target()
    {
        SimCommands shell = Server();
        Type(shell, "sudo systemctl set-default rescue.target", "sudo passwd root", "Coral-Reef-9", "Coral-Reef-9");
        Type(shell, "sudo reboot").Should().Contain("Give root password for maintenance");
        Type(shell, "wrong").Should().Contain("Login incorrect");
        Type(shell, "Coral-Reef-9");
        shell.User.Should().Be("root");
        Type(shell, "systemctl isolate multi-user.target");
        Type(shell, "whoami; pwd").Should().Be("student\n/home/student\n");
        Type(shell, "systemctl get-default").Should().Be("rescue.target\n");
    }

    [Fact]
    public void A_password_can_come_through_a_pipe()
    {
        SimCommands shell = Server();
        Type(shell, "sudo useradd alice", "printf 'Tq9-vLm2x\\nTq9-vLm2x\\n' | sudo passwd alice").Should().Contain("password updated successfully");
        Type(shell, "echo Tq9-vLm2x | su - alice -c whoami").Should().Contain("alice");
        Type(shell, "printf '1\\n2\\n' > list; while read n; do sudo su - alice -c \"echo $n\"; done < list").Should().Be("1\n2\n");
    }

    [Fact]
    public void The_kernel_line_can_choose_another_target_for_one_start()
    {
        SimCommands shell = Server();
        Type(shell, "sudo systemctl set-default rescue.target", "sudo reboot", "reset", "e", "systemd.unit=multi-user.target", "boot");
        Type(shell, "whoami; systemctl get-default").Should().StartWith("student\nrescue.target\n");
    }

    [Fact]
    public void A_kernel_argument_can_switch_selinux_to_permissive()
    {
        SimCommands shell = Server();
        Type(shell, "sudo grubby --update-kernel=ALL --args=enforcing=0", "sudo reboot");
        Type(shell, "getenforce").Should().Be("Permissive\n");
        Type(shell, "sudo grubby --update-kernel=ALL --remove-args=enforcing=0", "sudo reboot");
        Type(shell, "getenforce").Should().Be("Enforcing\n");
    }

    [Fact]
    public void A_new_user_number_takes_the_home_folder_along_and_leaves_other_files()
    {
        SimCommands shell = Server();
        Type(shell, "sudo useradd -u 2100 mara", "sudo touch /home/mara/notes /srv/plan", "sudo chown mara: /home/mara/notes /srv/plan");
        Type(shell, "sudo usermod -u 2200 -l mara2 -d /home/mara2 -m mara");
        Type(shell, "sudo stat -c %U /home/mara2/notes").Should().Be("mara2\n");
        Type(shell, "stat -c %u /srv/plan").Should().Be("2100\n");
        Type(shell, "sudo find /srv -nouser").Should().Be("/srv/plan\n");
        Type(shell, "sudo useradd -u 2100 pia", "stat -c %U /srv/plan").Should().Be("pia\n");
    }

    [Fact]
    public void Find_with_xdev_stays_on_its_own_file_system()
    {
        SimCommands shell = Server();
        Type(shell, "sudo mkfs.xfs /dev/vdb", "sudo mkdir /srv/data", "sudo mount /dev/vdb /srv/data", "sudo touch /srv/data/inside /srv/outside");
        Type(shell, "sudo find /srv -xdev").Should().Be("/srv\n/srv/data\n/srv/outside\n");
    }

    [Fact]
    public void Lvresize_grows_and_shrinks()
    {
        SimCommands shell = Server();
        Type(shell, "sudo vgcreate room /dev/vdb", "sudo lvcreate -n shelf -L 400M room");
        Type(shell, "sudo lvresize -L 600M room/shelf").Should().Contain("successfully resized");
        Type(shell, "sudo lvresize -L -200M room/shelf").Should().Contain("successfully resized");
        Type(shell, "sudo lvs room/shelf").Should().Contain("400.00m");
    }

    [Fact]
    public void Swap_space_is_used_by_priority()
    {
        SimCommands shell = Server();
        Type(shell, "sudo mkswap /dev/vdb", "echo '/dev/vdb none swap pri=7 0 0' | sudo tee -a /etc/fstab", "sudo swapon -a");
        Type(shell, "swapon --show=NAME,PRIO --noheadings").Should().MatchRegex(@"/dev/vdb\s+7\n");
    }

    [Fact]
    public void A_package_hidden_by_dnf_settings_can_be_let_through_once()
    {
        SimCommands shell = Server(("rhcsa_software_lab", new() { ["at"] = "/mnt/disc", ["baseos"] = "tree", ["appstream"] = "wget" }), ("rhcsa_exam_hidden_package", new() { ["at"] = "/mnt/disc", ["name"] = "tree" }));
        Type(shell, "sudo dnf install -y tree").Should().Contain("filtered out by exclude filtering");
        Type(shell, "sudo dnf install -y --disableexcludes=all tree").Should().NotContain("exclude filtering");
    }

    [Fact]
    public void A_check_of_an_exam_is_one_command_that_bash_can_read()
    {
        string command = RhcsaCatalog.Probe(new ConditionSpec
        {
            Type = "rhcsa_exam_host_is", Args = new() { ["name"] = "forecast", ["address"] = "172.25.250.11" },
        }).Command;
        // A line break before the closing ";" is a syntax error on a real server.
        command.Should().StartWith("bash -c '{ getent hosts forecast ").And.Contain("\" ; } && echo ok'");
    }
}
