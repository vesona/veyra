using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Things that work on the practice server just as they do on Rocky, found while playing half-right answers.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaNearMissTests
{
    // Types at the terminal as root and returns what was shown.
    private static string AsRoot(params string[] lines)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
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
    public void Cp_and_mv_take_the_folder_first() =>
        AsRoot("mkdir /tmp/to", "echo one > /tmp/a", "echo two > /tmp/b", "cp -t /tmp/to /tmp/a", "mv -t /tmp/to /tmp/b", "cat /tmp/to/a /tmp/to/b", "ls /tmp/b")
            .Should().Contain("one\r\ntwo").And.Contain("cannot access");

    [Fact]
    public void HOSTNAME_is_set_at_the_prompt_and_in_a_script() =>
        AsRoot("echo \"at $HOSTNAME\"", "echo 'echo \"in $HOSTNAME\"' > /tmp/s", "bash /tmp/s", "hostname").Should()
            .MatchRegex(@"at (servera\S*)\r\n[\s\S]*in \1\r\n[\s\S]*\1\r\n");

    [Fact]
    public void Ssh_keygen_makes_the_ssh_folder_for_a_key_with_its_own_name() =>
        AsRoot("ssh-keygen -N \"\" -f ~/.ssh/jobkey", "ls ~/.ssh").Should().Contain("jobkey.pub");

    [Fact]
    public void A_runtime_mask_is_gone_after_a_restart() =>
        AsRoot("systemctl mask --runtime --now chronyd", "systemctl is-enabled chronyd", "reboot", "sudo systemctl is-enabled chronyd").Should()
            .MatchRegex(@"/run/systemd/system/chronyd.service[\s\S]*masked[\s\S]*\r\nenabled");

    [Fact]
    public void Getent_ahosts_lists_every_address_of_a_name() =>
        AsRoot("echo '10.0.0.1 box' >> /etc/hosts", "echo '10.0.0.2 box' >> /etc/hosts", "getent ahostsv4 box").Should().Contain("10.0.0.1 ").And.Contain("10.0.0.2 ");

    /// <summary>The checks for a real server, as shell text. bash -n reads them without running anything.</summary>
    [Theory]
    [InlineData("rhcsa_accounts_sudo_only", "user=ann;commands=/usr/sbin/useradd,/usr/bin/passwd")]
    [InlineData("rhcsa_accounts_sudoers", "")]
    [InlineData("rhcsa_accounts_umask_new", "value=0027")]
    [InlineData("rhcsa_system_file_lacks", "path=/root/a;text=one,two")]
    [InlineData("rhcsa_system_file_names", "path=/root/a;text=one")]
    [InlineData("rhcsa_system_file_has", "path=/root/a;text=one;owner=root")]
    [InlineData("rhcsa_depth_script_args", "path=/usr/local/bin/a")]
    [InlineData("rhcsa_system_timer", "path=/usr/local/bin/a;minutes=15;user=root")]
    [InlineData("rhcsa_network_search", "domain=lab.example;device=enp2s0")]
    [InlineData("rhcsa_network_only_address", "device=enp2s0;address=192.168.50.10/24")]
    [InlineData("rhcsa_storage_partition_count", "disk=vdb;count=2")]
    [InlineData("rhcsa_storage_swap", "on=vdb;min=500;max=520")]
    public void The_check_for_a_real_server_is_valid_shell(string type, string args) => ReadsAsShell(type, args);

    internal static void ReadsAsShell(string type, string args)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Shell("bash", "-n", "-c", Script(type, args)).Should().Be(0);
    }

    [Theory]
    [InlineData("rhcsa_system_file_lacks", "text=finished,started", "disk full\n", true)]
    [InlineData("rhcsa_system_file_lacks", "text=finished,started", "disk full\nstarted\n", false)]
    [InlineData("rhcsa_system_file_names", "text=burner", "burner\n", true)]
    [InlineData("rhcsa_system_file_names", "text=burner", "root 1 init\nroot 2 burner\n", false)]
    public void The_check_for_a_real_server_reads_the_answer_file(string type, string args, string content, bool passes)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, content);
            (Shell("bash", "-c", Script(type, $"path={file};{args}")) == 0).Should().Be(passes);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string Script(string type, string args)
    {
        Dictionary<string, string> named = args.Split(';', StringSplitOptions.RemoveEmptyEntries).ToDictionary(a => a.Split('=')[0], a => a.Split('=')[1]);
        // The probe is: bash -c '...' and a comment.
        return RhcsaCatalog.Probe(new ConditionSpec { Type = type, Args = named }).Command.Split('\'')[1];
    }

    private static int Shell(string program, params string[] args)
    {
        using Process run = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardError = true, RedirectStandardOutput = true })!;
        run.WaitForExit();
        return run.ExitCode;
    }
}
