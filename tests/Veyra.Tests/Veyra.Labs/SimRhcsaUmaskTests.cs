using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>The umask a login gets from the files its shell reads, also when a line in them is only for some users.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaUmaskTests
{
    [Theory]
    [InlineData("/etc/profile.d/ann.sh", "if [ \"$USER\" = ann ]; then\\n  umask 007\\nfi\\n")]
    [InlineData("/etc/profile.d/ann.sh", "[ \"$(id -un)\" = ann ] && umask 007\\n")]
    [InlineData("/etc/profile.d/ann.sh", "[ \"$LOGNAME\" = ann ] || return\\numask 007\\n")]
    [InlineData("/etc/profile", "case $USER in\\n  ann) umask 007 ;;\\nesac\\n")]
    [InlineData("/etc/bashrc", "if [ $UID -eq 2001 ]; then umask 007; fi\\n")]
    [InlineData("/home/ann/.bash_profile", "umask 007\\n")]
    [InlineData("/home/ann/.bashrc", "umask u=rwx,g=rwx,o=\\n")]
    public async Task Only_the_user_the_line_is_for_gets_the_umask(string file, string text)
    {
        SimulatedLab lab = Server("useradd -u 2001 ann", "useradd -u 2002 bob", $"printf '{text}' >> {file}");
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo su - ann -c umask").Output.Should().Be("0007\n");
        shell.Run("sudo su - bob -c umask").Output.Should().Be("0022\n");
        (await Holds(lab, "rhcsa_accounts_umask", ("user", "ann"), ("value", "0007"))).Should().BeTrue();
        (await Holds(lab, "rhcsa_accounts_umask", ("user", "bob"), ("value", "0022"))).Should().BeTrue();
        (await Holds(lab, "rhcsa_accounts_umask_new", ("value", "0022"))).Should().BeTrue();
    }

    [Fact]
    public async Task A_line_for_ordinary_users_reaches_new_ones_and_not_root()
    {
        SimulatedLab lab = Server("useradd ann", "printf 'if [ $(id -u) -ge 1000 ]; then\\n  umask 027\\nfi\\n' > /etc/profile.d/people.sh");
        (await Holds(lab, "rhcsa_accounts_umask_new", ("value", "0027"))).Should().BeTrue();
        (await Holds(lab, "rhcsa_accounts_umask", ("user", "ann"), ("value", "0027"))).Should().BeTrue();
        (await Holds(lab, "rhcsa_accounts_umask", ("user", "root"), ("value", "0022"))).Should().BeTrue();
        lab.Machine.Files["/etc/passwd"].Content.Should().NotContain("veyraprobe");
    }

    [Fact]
    public void A_script_can_ask_for_the_number_of_who_runs_it()
    {
        SimulatedLab lab = Server("useradd -u 2001 ann", "printf '#!/bin/bash\n[ $UID -eq 0 ] && [[ $EUID -eq 0 ]] && echo root || echo $EUID\n' > /usr/local/bin/me", "chmod 755 /usr/local/bin/me");
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo /usr/local/bin/me; sudo -u ann /usr/local/bin/me; echo $UID $EUID").Output.Should().Be("root\n2001\n1000 1000\n");
        shell.Run("bash -c 'echo $EUID'; for i in 1; do echo $UID; done").Output.Should().Be("1000\n1000\n");
    }

    private static SimulatedLab Server(params string[] lines)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        foreach (string line in lines)
        {
            shell.Run(line).Error.Should().BeEmpty(line);
        }

        return lab;
    }

    private static async Task<bool> Holds(SimulatedLab lab, string type, params (string Name, string Value)[] args)
    {
        CheckProbe probe = RockyCatalog.Instance.Probe(new ConditionSpec { Type = type, Args = args.ToDictionary(a => a.Name, a => a.Value) });
        return probe.Passes((await lab.RunChecksAsync([probe.Command], TestContext.Current.CancellationToken))[0]);
    }
}
