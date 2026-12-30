using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>How shells start on Rocky: which umask they get, what they say at the end and why a program does not start. Compared with Rocky 10.3.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaShellStartTests
{
    // A root shell on a fresh practice server with the users ana and ben.
    private static SimCommands Root(params string[] lines)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        shell.Run("useradd ana; useradd ben");
        foreach (string line in lines)
        {
            shell.Run(line);
        }

        return shell;
    }

    private static string Said(SimCommands shell, string line)
    {
        SimCommands.Result result = shell.Run(line);
        return (result.Output + result.Error).TrimEnd('\n');
    }

    private const string OwnLine = "echo 'umask 027' >> /home/ana/.bashrc";
    private const string ForAll = "echo 'umask 007' > /etc/profile.d/zz.sh";
    private const string LoginDefs = "sed -i 's/^UMASK.*/UMASK 027/' /etc/login.defs";

    [Theory]
    // su gets its mask from PAM, whatever the caller's is. sudo and runuser go on with the caller's.
    [InlineData("umask 077", "su ana -c umask", "0022")]
    [InlineData("umask 077", "su - ana -c umask", "0022")]
    [InlineData("umask 077", "sudo -u ana bash -c umask", "0077")]
    [InlineData("umask 077", "sudo -i -u ana umask", "0077")]
    [InlineData("umask 077", "runuser -u ana -- bash -c umask", "0077")]
    // A user's own line: for logins and for shells at a prompt, not for a single command.
    [InlineData(OwnLine, "su ana -c umask", "0022")]
    [InlineData(OwnLine, "su ana -c 'bash -ic umask'", "0027")]
    [InlineData(OwnLine, "su - ana -c umask", "0027")]
    [InlineData(OwnLine, "runuser -u ana -- bash -c umask", "0022")]
    [InlineData(OwnLine, "runuser -l ana -c umask", "0027")]
    [InlineData("echo 'umask 027' >> /home/ana/.bash_profile", "su - ana -c umask", "0027")]
    [InlineData("echo 'umask 027' >> /home/ana/.bash_profile", "su ana -c 'bash -ic umask'", "0022")]
    // The files for everybody.
    [InlineData(ForAll, "su - ben -c umask", "0007")]
    [InlineData(ForAll, "su ben -c 'bash -ic umask'", "0007")]
    [InlineData(ForAll, "su ben -c umask", "0022")]
    [InlineData(ForAll + "; chmod 640 /etc/profile.d/zz.sh", "su - ben -c umask", "0022")]
    [InlineData(ForAll + "; chmod 640 /etc/profile.d/zz.sh", "bash -ic umask", "0007")]
    [InlineData("echo 'umask 007' >> /etc/profile", "su ben -c 'bash -ic umask'", "0022")]
    [InlineData(LoginDefs, "su ben -c umask", "0027")]
    [InlineData(LoginDefs, "su - ben -c umask", "0027")]
    [InlineData(LoginDefs, "sudo -i -u ben umask", "0022")]
    [InlineData("usermod -c 'Ana,umask=077' ana", "su - ana -c umask", "0077")]
    [InlineData("usermod -c 'Ana umask=077' ana", "su - ana -c umask", "0022")]
    public void A_shell_gets_the_umask_it_gets_on_Rocky(string setup, string line, string umask) => Said(Root(setup), line).Should().Be(umask);

    [Fact]
    public void Bash_opens_a_shell_inside_the_shell()
    {
        SimCommands shell = Root("export KEPT=1; LOST=2; cd /srv", ForAll, "bash");
        Said(shell, "echo \"$KEPT-$LOST\"; pwd; umask").Should().Be("1-\n/srv\n0007");
        Said(shell, "logout").Should().Be("bash: logout: not login shell: use `exit'");
        Said(shell, "exit").Should().Be("exit");
        Said(shell, "echo \"$KEPT-$LOST\"; umask").Should().Be("1-2\n0022");
        Said(shell, "exit").Should().Be("logout");
    }

    [Fact]
    public void Bash_runs_the_lines_it_is_given_in_a_pipe() =>
        Said(Root(), "echo 'echo hi from $USER; exit 3' | bash; echo $?").Should().Be("hi from root\n3");

    [Fact]
    public void Runuser_says_itself_why_a_program_does_not_start()
    {
        SimCommands shell = Root("mkdir /opt/x; printf '#!/bin/bash\\necho hi\\n' > /opt/x/a; printf '#!/bin/bsh\\n' > /opt/x/b; chmod 755 /opt/x/b");
        Said(shell, "runuser -u ana -- /opt/x/a").Should().Be("runuser: failed to execute /opt/x/a: Permission denied");
        Said(shell, "runuser -u ana -- /opt/x/b").Should().Be("runuser: failed to execute /opt/x/b: No such file or directory");
        Said(shell, "runuser -u ana -- /opt/x/none; echo $?").Should().Be("1\nrunuser: failed to execute /opt/x/none: No such file or directory");
        shell.Run("chmod 755 /opt/x/a; chmod 700 /opt/x");
        Said(shell, "runuser -u ana -- /opt/x/a").Should().Be("runuser: failed to execute /opt/x/a: Permission denied");
        shell.Run("chmod 755 /opt/x");
        Said(shell, "runuser -u ana -- /opt/x/a; runuser -u ana -- id -un").Should().Be("hi\nana");
    }

    [Fact]
    public void A_script_with_the_line_ends_of_Windows_finds_no_interpreter() =>
        Said(Root("printf '#!/bin/bash\\r\\necho hi\\r\\n' > w; chmod +x w"), "./w").Should().Be("bash: ./w: cannot execute: required file not found");

    [Theory]
    [InlineData("Europe/Berlin", "2030-06-30", "Jun 29, 2030")]
    [InlineData("Europe/Berlin", "2030-06-30 UTC", "Jun 30, 2030")]
    [InlineData("America/New_York", "2030-06-30", "Jun 30, 2030")]
    [InlineData("Etc/UTC", "2030-06-30", "Jun 30, 2030")]
    public void An_end_date_is_counted_in_the_time_zone_of_the_server(string zone, string date, string stored)
    {
        SimCommands shell = Root($"timedatectl set-timezone {zone}", $"chage -E '{date}' ana", $"usermod -e '{date}' ben");
        Said(shell, "chage -l ana | grep Account").Should().EndWith(stored);
        Said(shell, "chage -l ben | grep Account").Should().EndWith(stored);
    }

    [Fact]
    public void Cp_makes_links_in_place_of_copies()
    {
        SimCommands shell = Root("cd /tmp; echo one > a; echo two > c; mkdir d");
        Said(shell, "cp -l a b; cp -l a d; stat -c %h a").Should().Be("3");
        Said(shell, "echo more >> b; cat d/a").Should().Be("one\nmore");
        // Root's cp asks first. With the backslash the name means cp itself.
        Said(shell, "\\cp -l a c").Should().Be("cp: cannot create hard link 'c' to 'a': File exists");
        Said(shell, "\\cp -lf a c; stat -c %h c").Should().Be("4");
        Said(shell, "cp -s a s; readlink s").Should().Be("a");
        Said(shell, "cp -s a d/s").Should().Be("cp: d/s: can make relative symbolic links only in current directory");
    }

    [Theory]
    [InlineData("rhcsa_accounts_umask", "user=ana;value=0077;shell=plain")]
    [InlineData("rhcsa_accounts_expires", "user=ana;date=2030-06-30")]
    [InlineData("rhcsa_accounts_account", "name=ana;shell=login")]
    [InlineData("rhcsa_accounts_login", "user=ana;password=Winter-Gate-64")]
    [InlineData("rhcsa_first_shebang", "path=/usr/local/bin/greet")]
    [InlineData("rhcsa_combined_group_folder", "path=/srv/a;group=a;member=ana;mode=2770")]
    [InlineData("rhcsa_tools_report_runs", "")]
    [InlineData("rhcsa_tools_report_safe", "")]
    [InlineData("rhcsa_tools_path_types", "")]
    [InlineData("rhcsa_tools_path_usage", "")]
    public void The_check_for_a_real_server_is_valid_shell(string type, string args) => SimRhcsaNearMissTests.ReadsAsShell(type, args);
}
