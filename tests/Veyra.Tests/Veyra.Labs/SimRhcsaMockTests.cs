using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the mock exams brought to the practice server: more ways to do a thing, and set-up steps and checks told by their arguments.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaMockTests
{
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

    private static StepSpec Step(string op, params (string Key, string Value)[] args) => new() { Op = op, Args = args.ToDictionary(a => a.Key, a => a.Value) };

    private static string Ran(SimulatedLab lab, params string[] lines)
    {
        SimCommands shell = new(lab.Machine);
        return string.Concat(lines.Select(line => shell.Run(line)).Select(r => r.Output + r.Error));
    }

    private static async Task<bool> Holds(SimulatedLab lab, string type, params (string Key, string Value)[] args)
    {
        ConditionSpec asked = new() { Type = type, Args = args.ToDictionary(a => a.Key, a => a.Value) };
        CheckProbe probe = RhcsaCatalog.Probe(asked);
        return probe.Passes((await lab.RunChecksAsync([probe.Command], CancellationToken.None))[0]);
    }

    // What GNU tar 1.35 left out for the same patterns.
    [Theory]
    [InlineData("--exclude=web/static web", "web/ web/conf/ web/conf/x")]
    [InlineData("--exclude=static web", "web/ web/conf/ web/conf/x")]
    [InlineData("--exclude 'web/static/*' web", "web/ web/conf/ web/conf/x web/static/")]
    [InlineData("--exclude=./web/static web", "web/ web/conf/ web/conf/x web/static/ web/static/a.css")]
    [InlineData("--exclude=web/static ./web", "./web/ ./web/conf/ ./web/conf/x")]
    [InlineData("--exclude=eb/static web", "web/ web/conf/ web/conf/x web/static/ web/static/a.css")]
    public void Tar_leaves_out_a_folder_with_all_that_is_in_it(string arguments, string names) =>
        Ran(Server(), "mkdir -p web/static web/conf; touch web/static/a.css web/conf/x", $"tar -cf a.tar {arguments}", "tar -tf a.tar | sort | xargs").Trim().Should().Be(names);

    [Fact]
    public void Uname_tells_the_name_of_the_server_and_leaves_out_what_it_does_not_know() =>
        Ran(Server(), "uname -n", "uname -p", "uname -a").Should().StartWith("servera\nunknown\nLinux servera 6.12").And.EndWith("x86_64 GNU/Linux\n");

    [Fact]
    public void What_comes_through_a_pipe_waits_for_the_command_that_reads_it() =>
        Ran(Server(), "echo key | sudo sh -c 'mkdir -p /srv/k && cat >> /srv/k/keys; chmod 600 /srv/k/keys'", "sudo cat /srv/k/keys").Should().Be("key\n");

    [Fact]
    public void Lvresize_makes_a_volume_larger_or_smaller()
    {
        SimulatedLab lab = Server(Step("rhcsa_storage_volume", ("disk", "vdb"), ("pvmib", "2048"), ("group", "vg0"), ("volume", "data"), ("mib", "600"), ("fs", "ext4"), ("folder", "/data"), ("file", "a.txt"), ("text", "kept")));
        Ran(lab, "sudo lvresize -r -L +200M vg0/data").Should().Contain("to 800.00 MiB");
        Ran(lab, "sudo lvresize -L 800M vg0/data").Should().Contain("matches existing size");
        Ran(lab, "sudo umount /data", "sudo lvresize -r -L 500M vg0/data").Should().Contain("to 500.00 MiB");
    }

    [Fact]
    public async Task A_line_in_tmpfiles_makes_its_folder_at_every_start()
    {
        SimulatedLab lab = Server(Step("rhcsa_accounts_group", ("name", "crew")));
        Ran(lab, "echo 'd /run/tool 0770 root crew -' | sudo tee /etc/tmpfiles.d/tool.conf", "ls -d /run/tool").Should().Contain("No such file");
        Ran(lab, "sudo systemd-tmpfiles --create tool.conf", "stat -c '%U %G %a' /run/tool").Should().Be("root crew 770\n");
        (await Holds(lab, "rhcsa_mock_owned", ("path", "/run/tool"), ("owner", "root"), ("group", "crew"), ("mode", "770"))).Should().BeTrue();
    }

    [Fact]
    public async Task A_folder_made_by_hand_in_run_is_gone_after_a_start()
    {
        SimulatedLab lab = Server();
        Ran(lab, "sudo mkdir -m 770 /run/tool");
        (await Holds(lab, "rhcsa_mock_owned", ("path", "/run/tool"))).Should().BeFalse();
    }

    [Theory]
    [InlineData("ro,x-systemd.automount", true, true)]
    [InlineData("ro,nofail", true, true)]
    [InlineData("rw,nofail", false, true)]
    [InlineData("ro", true, false)]
    public async Task A_share_in_fstab_is_mounted_when_it_is_used_or_at_the_start(string options, bool readOnly, bool free)
    {
        SimulatedLab lab = Server(Step("rhcsa_network_export", ("path", "/shares/docs")));
        Ran(lab, "sudo mkdir /mnt/docs", $"echo 'serverb:/shares/docs /mnt/docs nfs {options} 0 0' | sudo tee -a /etc/fstab");
        (await Holds(lab, "rhcsa_network_mounted", ("target", "/mnt/docs"), ("source", "serverb:/shares/docs"))).Should().BeTrue();
        (await Holds(lab, "rhcsa_mock_mount_option", ("folder", "/mnt/docs"), ("option", "ro"))).Should().Be(readOnly);
        (await Holds(lab, "rhcsa_mock_mount_no_wait", ("folder", "/mnt/docs"))).Should().Be(free);
    }

    [Fact]
    public void A_unit_that_does_not_exist_is_not_active()
    {
        SimCommands.Result said = new SimCommands(Server().Machine).Run("systemctl is-active nosuch");
        (said.Output, said.Code).Should().Be(("inactive\n", 4));
    }

    [Fact]
    public void A_key_with_a_name_of_its_own_gets_the_folder_it_belongs_in() =>
        Ran(Server(), "ssh-keygen -q -N '' -f ~/.ssh/depot", "stat -c %a ~/.ssh ~/.ssh/depot").Should().Be("700\n600\n");

    // The arguments are written as in a web address, so that names with spaces and whole files fit in one word.
    [Fact]
    public async Task Text_and_names_with_spaces_travel_in_the_arguments()
    {
        SimulatedLab lab = Server(Step("rhcsa_mock_file", ("path", "/srv/a/two+words.txt"), ("text", "one%0Atwo%23"), ("mode", "640"), ("days", "40")));
        Ran(lab, "sudo cat '/srv/a/two words.txt'", "sudo find /srv/a -type f -mtime +30").Should().Be("one\ntwo#\n/srv/a/two words.txt\n");
        (await Holds(lab, "rhcsa_mock_lines", ("path", "/srv/a/two+words.txt"), ("lines", "one%0Atwo%23"))).Should().BeTrue();
        (await Holds(lab, "rhcsa_mock_lines", ("path", "/srv/a/two+words.txt"), ("lines", "one"))).Should().BeFalse();
    }
}
