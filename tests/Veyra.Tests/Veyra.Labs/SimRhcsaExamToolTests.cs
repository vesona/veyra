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
