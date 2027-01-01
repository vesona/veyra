using System;
using System.Linq;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Places where a learner saw the practice server differ from Rocky Linux.</summary>
public class SimReaderFindingsTests
{
    private static SimCommands Shell()
    {
        SimMachine machine = new();
        machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        return new(machine) { Interactive = false };
    }

    [Fact]
    public void A_paused_process_ends_only_when_it_continues()
    {
        SimCommands shell = Shell();
        string pid = shell.Run("sleep 300 &").Output.Split(' ')[1].Trim();
        shell.Run($"kill -STOP {pid}");
        shell.Run($"kill {pid}");
        Assert.Contains("T", shell.Run($"ps -o stat= -p {pid}").Output);
        shell.Run($"kill -CONT {pid}");
        Assert.Equal("", shell.Run($"ps -o stat= -p {pid}").Output);
    }

    [Fact]
    public void What_another_users_shell_left_running_is_not_your_job()
    {
        SimCommands shell = Shell();
        shell.Run("sudo useradd nina");
        shell.Run("sudo su - nina -c 'sleep 300 &'");
        Assert.Equal("", shell.Run("jobs").Output);
        Assert.StartsWith("[1] ", shell.Run("sleep 200 &").Output);
    }

    [Fact]
    public void Ls_sorts_folders_by_the_size_it_shows()
    {
        System.Collections.Generic.IEnumerable<string> lines = Shell().Run("ls -lS /etc").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1);
        var sizes = lines.Select(l => long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[4], System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(sizes.OrderDescending(), sizes);
    }

    [Fact]
    public void Info_sets_out_a_core_utility_as_a_node()
    {
        string page = Shell().Run("info ls").Output;
        Assert.Contains("Node: ls invocation", page);
        Assert.Contains("'-S'", page);
        Assert.DoesNotContain("SYNOPSIS", page);
    }

    [Fact]
    public void A_sudoers_file_of_your_own_can_be_checked_without_root()
    {
        SimCommands shell = Shell();
        shell.Run("echo 'student ALL=(ALL) ALL' > /tmp/try");
        Assert.Contains("parsed OK", shell.Run("visudo -cf /tmp/try").Output);
        Assert.NotEqual(0, shell.Run("visudo -c").Code);
    }
}
