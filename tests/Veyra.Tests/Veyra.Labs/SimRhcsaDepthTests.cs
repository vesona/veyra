using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the deeper RHCSA tasks ask of the practice server.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaDepthTests
{
    private static readonly StepSpec _share = new() { Op = "rhcsa_network_export", Args = new Dictionary<string, string> { ["path"] = "/shares/docs" } };

    private static readonly StepSpec _data = new()
    {
        Op = "rhcsa_storage_volume",
        Args = new Dictionary<string, string>
        {
            ["disk"] = "vdb", ["pvmib"] = "1024", ["group"] = "vg0", ["volume"] = "data", ["mib"] = "600", ["fs"] = "xfs", ["folder"] = "/data", ["file"] = "report.txt",
        },
    };

    private static SimCommands Shell(params StepSpec[] setup)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        foreach (StepSpec step in setup)
        {
            lab.Machine.Apply(step);
        }

        return new SimCommands(lab.Machine);
    }

    [Fact]
    public void A_share_is_mounted_shown_and_unmounted_at_the_terminal()
    {
        SimCommands shell = Shell(_share);
        shell.Run("sudo mkdir /mnt/docs");
        shell.Run("echo 'serverb:/shares/docs /mnt/docs nfs ro 0 0' | sudo tee -a /etc/fstab");
        shell.Run("sudo mount -a").Code.Should().Be(0);
        shell.Run("findmnt -no SOURCE,FSTYPE /mnt/docs").Output.Should().Contain("serverb:/shares/docs").And.Contain("nfs");
        shell.Run("sudo umount /mnt/docs").Code.Should().Be(0);
        shell.Run("findmnt /mnt/docs").Code.Should().Be(1);
    }

    [Fact]
    public void An_autofs_package_installed_by_hand_mounts_on_demand()
    {
        SimCommands shell = Shell(_share);
        shell.Run("sudo dnf install -y autofs").Code.Should().Be(0);
        shell.Run("echo '/- /etc/auto.docs' | sudo tee /etc/auto.master.d/docs.autofs");
        shell.Run("echo '/mnt/docs -ro serverb:/shares/docs' | sudo tee /etc/auto.docs");
        shell.Run("sudo systemctl enable --now autofs");
        shell.Run("ls /mnt/docs").Output.Should().Contain("readme");
    }

    [Fact]
    public void Data_moves_from_one_disk_of_a_group_to_another()
    {
        SimCommands shell = Shell(_data);
        shell.Run("sudo vgs --noheadings -o vg_free_count vg0").Output.Trim().Should().Be("105");
        shell.Run("sudo pvmove /dev/vdb1").Code.Should().NotBe(0, "the group has no other disk");
        shell.Run("sudo vgextend vg0 /dev/vdc");
        shell.Run("sudo vgreduce vg0 /dev/vdb1").Code.Should().NotBe(0, "the disk is still in use");
        shell.Run("sudo pvmove /dev/vdb1").Output.Should().Contain("Moved: 100.00%");
        shell.Run("sudo vgreduce vg0 /dev/vdb1").Code.Should().Be(0);
        shell.Run("cat /data/report.txt").Output.Should().Contain("Keep this file");
    }

    [Fact]
    public void Quiet_questions_about_a_unit_answer_with_the_exit_status_only()
    {
        SimCommands shell = Shell();
        shell.Run("systemctl is-active --quiet crond").Should().Match<SimCommands.Result>(r => r.Code == 0 && r.Output == "");
        shell.Run("systemctl is-active --quiet nosuch").Should().Match<SimCommands.Result>(r => r.Code == 4 && r.Output == "" && r.Error == "");
        shell.Run("systemctl is-active nosuch crond").Should().Match<SimCommands.Result>(r => r.Code == 0 && r.Output == "inactive\nactive\n");
        shell.Run("systemctl is-enabled nosuch").Should().Match<SimCommands.Result>(r => r.Code == 4 && r.Output == "not-found\n");
    }

    [Fact]
    public void Root_cannot_run_a_file_nobody_may_run()
    {
        SimCommands shell = Shell();
        shell.Run("echo 'echo hi' > /tmp/a");
        shell.Run("sudo /tmp/a").Code.Should().NotBe(0);
        shell.Run("chmod u+x /tmp/a");
        shell.Run("sudo /tmp/a").Output.Should().Be("hi\n");
    }

    [Fact]
    public void Sudo_does_not_look_in_usr_local_bin()
    {
        SimCommands shell = Shell();
        shell.Run("sudo cp /etc/hostname /usr/local/bin/hello");
        shell.Run("echo 'echo hi' | sudo tee /usr/local/bin/hello");
        shell.Run("sudo chmod 755 /usr/local/bin/hello");
        shell.Run("hello").Output.Should().Be("hi\n");
        shell.Run("sudo hello").Code.Should().Be(1);
        shell.Run("sudo sh -c hello").Code.Should().Be(127);
        shell.Run("sudo /usr/local/bin/hello").Output.Should().Be("hi\n");
        shell.Run("sudo su - -c hello").Output.Should().Be("hi\n", "a login sets the path afresh");
    }

    [Fact]
    public void Undoing_a_group_install_takes_the_group_off_too()
    {
        SimCommands shell = Shell();
        shell.Run("sudo dnf group install -y 'Security Tools'").Code.Should().Be(0);
        shell.Run("dnf -q group list --installed").Output.Should().Contain("Security Tools");
        shell.Run("sudo dnf history undo -y last").Code.Should().Be(0);
        shell.Run("dnf -q group list --installed").Output.Should().NotContain("Security Tools");
    }

    private static StepSpec Step(string op, params (string Key, string Value)[] args) =>
        new() { Op = op, Args = args.ToDictionary(a => a.Key, a => a.Value) };

    [Fact]
    public void Each_earlier_start_has_a_journal_of_its_own()
    {
        SimCommands shell = Shell(Step("rhcsa_depth_earlier_starts", ("name", "order-sync"), ("older", "E1"), ("last", "E2")));
        shell.Run("journalctl --list-boots").Output.Split('\n').Should().Contain(l => l.StartsWith(" -2 ")).And.Contain(l => l.StartsWith("  0 "));
        shell.Run("sudo journalctl -b -1 -u order-sync -p err -o cat").Output.Should().Be("synchronisation failed with error E2: price list is locked\n");
        shell.Run("sudo journalctl -b -2 -u order-sync -p err -o cat").Output.Should().Contain("E1").And.NotContain("E2");
        shell.Run("sudo journalctl -b -u order-sync").Output.Should().NotContain("E2");
        shell.Run("sudo journalctl -b -7").Error.Should().Contain("No journal boot entry found for the specified boot (-7).");
    }

    [Fact]
    public void Flatpak_updates_the_app_that_is_named_and_no_other()
    {
        SimCommands shell = Shell(Step("rhcsa_software_flatpak_lab", ("at", "web")), Step("rhcsa_software_package", ("name", "flatpak"), ("state", "present")),
            Step("rhcsa_software_flatpak_app", ("remote", "lab"), ("app", "org.example.Notes")), Step("rhcsa_software_flatpak_app", ("remote", "lab"), ("app", "org.example.Timer")),
            Step("rhcsa_depth_flatpak_release", ("app", "org.example.Notes")), Step("rhcsa_depth_flatpak_release", ("app", "org.example.Timer")));
        shell.Run("flatpak remote-ls --updates").Output.Should().Contain("Notes").And.Contain("Timer").And.NotContain("Calculator");
        shell.Run("flatpak update -y org.example.Notes").Code.Should().Be(1, "the apps belong to the whole system");
        shell.Run("sudo flatpak update org.example.Notes");
        shell.Answer("y").Output.Should().Contain("Updates complete.");
        shell.Run("flatpak remote-ls --updates").Output.Should().Contain("Timer").And.NotContain("Notes");
        shell.Run("sudo flatpak update -y org.example.Notes").Output.Should().Contain("Nothing to update.");
        shell.Run("sudo flatpak update -y org.example.Calculator").Error.Should().Contain("org.example.Calculator not installed");
    }

    [Fact]
    public void A_share_can_be_found_when_the_server_lists_it()
    {
        SimCommands shell = Shell(Step("rhcsa_network_export", ("path", "/export/sales/media"), ("listed", "yes")));
        shell.Run("showmount -e serverb").Output.Should().Contain("/export/sales/media");
    }

    [Fact]
    public void A_key_with_a_name_of_its_own_makes_the_ssh_folder_too()
    {
        SimCommands shell = Shell();
        shell.Run("ssh-keygen -N '' -f ~/.ssh/backup").Output.Should().Contain("Created directory '/home/student/.ssh'.");
        shell.Run("ls ~/.ssh").Output.Should().Contain("backup.pub");
    }

    [Fact]
    public void Input_reaches_the_first_command_that_reads_it()
    {
        SimCommands shell = Shell();
        shell.Run("echo hello | ssh student@serverb 'mkdir -p x; cat > x/note; cat > x/rest; wc -l x/note x/rest'");
        shell.Answer("yes");
        shell.Answer("student").Output.Should().Contain("1 x/note").And.Contain("0 x/rest");
    }
    [Fact]
    public void What_ssh_prints_after_the_password_goes_to_the_file()
    {
        SimCommands shell = Shell();
        shell.Run("ssh student@serverb 'echo first; echo second' > ~/from-serverb");
        shell.Answer("yes");
        shell.Answer("student").Output.Should().BeEmpty();
        shell.Run("cat ~/from-serverb").Output.Should().Be("first\nsecond\n");
    }

    [Fact]
    public void A_connection_without_any_setting_asks_for_its_address()
    {
        SimCommands shell = Shell();
        shell.Run("sudo nmcli con add type ethernet ifname enp2s0 con-name plain").Output.Should().Contain("Connection 'plain'").And.Contain("successfully added");
        shell.Run("nmcli -g ipv4.method con show plain").Output.Should().Be("auto\n");
    }
}
