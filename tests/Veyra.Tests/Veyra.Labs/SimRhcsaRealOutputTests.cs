using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

// What a real Rocky Linux 10.3 printed, where the practice server once said something else.
[Trait("Category", "Labs")]
public sealed class SimRhcsaRealOutputTests
{
    private static SimCommands Root(params StepSpec[] steps)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        foreach (StepSpec step in steps)
        {
            lab.Machine.Apply(step);
        }

        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        return shell;
    }

    [Fact]
    public void A_program_in_usr_sbin_is_not_found_under_bin()
    {
        SimCommands shell = Root();
        shell.Run("dnf provides '*/bin/ss'").Code.Should().Be(1);
        shell.Run("dnf provides '*/sbin/ss'").Output.Should().Contain("Filename    : /usr/sbin/ss");
    }

    [Fact]
    public void A_mistyped_share_is_access_denied()
    {
        SimCommands shell = Root(new StepSpec { Op = "rhcsa_network_export", Args = new Dictionary<string, string> { ["path"] = "/srv/nfs-demo/projects" } });
        shell.Run("mkdir -p /mnt/test");
        SimCommands.Result result = shell.Run("mount -t nfs serverb:/srv/nfs-demo/nothing /mnt/test");
        (result.Output + result.Error).Should().Contain("mount.nfs: access denied by server while mounting serverb:/srv/nfs-demo/nothing");
    }

    [Fact]
    public void The_documents_of_a_package_are_files_not_folders()
    {
        SimCommands shell = Root();
        string[] listed = shell.Run("rpm -qd chrony").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        listed.Should().NotContain("/usr/share/doc/chrony");
        listed.Should().Contain("/usr/share/doc/chrony/README").And.Contain("/usr/share/doc/chrony/chrony.keys.example");
    }

    [Fact]
    public void A_ping_past_the_gateway_is_lost_without_a_word()
    {
        SimCommands.Result result = Root().Run("ping -c 1 -W 1 192.0.2.99");
        result.Code.Should().Be(1);
        result.Output.Should().Contain("1 packets transmitted, 0 received, 100% packet loss");
        (result.Output + result.Error).Should().NotContain("Unreachable").And.NotContain("unreachable");
    }

    [Fact]
    public void Ping_prints_the_full_name_and_leaves_an_address_as_typed()
    {
        SimCommands shell = Root();
        shell.Run("ping -c 1 serverb").Output.Should().StartWith("PING serverb.lab.example.com (172.25.250.11) 56(84) bytes of data.")
            .And.Contain("--- serverb.lab.example.com ping statistics ---");
        shell.Run("ping -c 1 172.25.250.11").Output.Should().Contain("64 bytes from 172.25.250.11: icmp_seq=1");
        shell.Run("ping -c 1 ::1").Output.Should().StartWith("PING ::1 (::1) 56 data bytes").And.Contain("64 bytes from ::1: icmp_seq=1");
    }

    [Fact]
    public void A_volume_group_has_seven_attribute_places()
    {
        SimCommands shell = Root();
        shell.Run("vgcreate lessonvg /dev/vdb").Code.Should().Be(0);
        shell.Run("vgs lessonvg").Output.Should().Contain("wz--n--");
    }

    [Fact]
    public void The_login_settings_explain_home_mode_as_the_real_file_does()
    {
        string shown = Root().Run("grep HOME_MODE /etc/login.defs").Output;
        shown.Should().Contain("# home directories if HOME_MODE is not set.")
            .And.Contain("# HOME_MODE is used by useradd(8) and newusers(8) to set the mode for new");
    }

    [Fact]
    public void A_transaction_names_packages_with_their_epoch()
    {
        SimCommands shell = Root();
        shell.Run("dnf install -y nmap-ncat").Code.Should().Be(0);
        string shown = shell.Run("dnf history info last").Output;
        shown.Should().Contain("User           : Super User <root>").And.Contain("Persistence    : Persist");
        shown.Should().MatchRegex(@"    Install libpcap-14:1\.10\.4-\S+\.x86_64 +@baseos");
    }
}
