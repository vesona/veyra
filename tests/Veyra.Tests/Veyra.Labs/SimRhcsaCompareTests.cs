using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the comparison with a real Rocky 10.3 server found and was then changed in the simulated one.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaCompareTests
{
    // Types the lines at a fresh practice server's terminal as root and returns what was shown.
    private static string AsRoot(params string[] lines)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 200, 40, s => shown.Append(s), () => { });
        terminal.Write("sudo -i\r");
        shown.Clear();
        foreach (string line in lines)
        {
            terminal.Write(line + "\r");
        }

        return shown.ToString();
    }

    [Fact]
    public void A_script_runs_in_the_folder_it_was_started_from()
    {
        string shown = AsRoot("mkdir /srv/q; cd /srv/q", "echo 'pwd; cat < list; touch made' > a.sh; echo entry > list", "bash a.sh; ls");
        shown.Should().Contain("/srv/q\r\nentry\r\na.sh  list  made");
    }

    [Fact]
    public void A_script_finds_what_was_exported_and_a_path_and_keeps_the_umask()
    {
        string shown = AsRoot("cd /tmp; echo 'echo \"[$A] [$B] $PATH\"; touch new' > a.sh", "export A=1; B=2; umask 077", "bash a.sh; ls -l new");
        shown.Should().Contain("[1] [] /").And.Contain("-rw-------. 1 root root 0 ");
    }

    [Fact]
    public void A_script_can_be_typed_into_a_file_line_by_line()
    {
        string shown = AsRoot("cat <<'E' > hello.sh", "#!/bin/bash", "echo \"Hello $1\"", "E", "chmod +x hello.sh; ./hello.sh Ana");
        shown.Should().Contain("Hello Ana").And.NotContain("event not found");
    }

    [Fact]
    public void Functions_lists_and_sourced_files_last_at_the_prompt()
    {
        string shown = AsRoot("f() { echo \"in $1\"; return 4; }", "f x; echo \"code $?\"", "a=(1 2 3); let y=a[1]*4", "echo ${a[2]} $y",
            "printf 'Z=7\\ncd /etc\\numask 027\\n' > s; . ./s", "echo \"Z is $Z\"; pwd; umask", "if [[ $Z == 7 ]]; then echo seven; fi");
        shown.Should().Contain("in x\r\ncode 4").And.Contain("3 8").And.Contain("Z is 7\r\n/etc\r\n0027").And.Contain("seven");
    }

    [Fact]
    public void A_mistake_in_a_harder_line_is_told_as_at_a_prompt() =>
        AsRoot("{ nosuch; echo ${missing:?not set}; }").Should().Contain("bash: nosuch: command not found\r\nbash: missing: not set");

    [Fact]
    public void Root_is_asked_before_a_file_is_removed_or_replaced()
    {
        string shown = AsRoot("cd /tmp; echo one > a; echo two > b", "cp a b", "n", "cat b", "rm a", "y", "ls a", "\\cp b c; \\cp b c", "rm -f b; ls b");
        shown.Should().Contain("cp: overwrite 'b'? ").And.Contain("\r\ntwo").And.Contain("rm: remove regular file 'a'? ")
            .And.Contain("ls: cannot access 'a': No such file or directory").And.Contain("ls: cannot access 'b': No such file or directory");
    }

    [Fact]
    public void A_new_login_reads_the_login_files_and_an_old_one_does_not()
    {
        string shown = AsRoot("echo \"alias k='echo from-alias'\" >> ~/.bashrc; echo 'export SITE=lab' > /etc/profile.d/site.sh", "k", "echo \"[$SITE]\"", "su -", "k", "echo \"[$SITE]\"");
        shown.Should().Contain("bash: k: command not found").And.Contain("[]").And.Contain("\r\nfrom-alias").And.Contain("[lab]");
    }

    [Fact]
    public void What_is_set_in_one_shell_is_not_there_in_the_next()
    {
        string shown = AsRoot("X=1; export Y=2; alias z='echo z'", "su - student", "echo \"[$X$Y]\"; z", "exit", "echo \"[$X$Y]\"; z", "su student", "echo \"<$X$Y>\"");
        shown.Should().Contain("\r\n[]").And.Contain("bash: z: command not found").And.Contain("\r\n[12]").And.Contain("\r\nz\r\n").And.Contain("\r\n<2>");
    }

    [Fact]
    public void A_script_is_run_by_name_only_from_a_folder_on_the_path()
    {
        string shown = AsRoot("printf '#!/bin/bash\\necho ran\\n' > /usr/local/bin/tool; chmod +x /usr/local/bin/tool", "su - student", "tool", "sudo tool", "sudo /usr/local/bin/tool",
            "PATH=/opt", "tool", "ls");
        shown.Should().Contain("\r\nran\r\n").And.Contain("sudo: tool: command not found").And.Contain("bash: tool: command not found").And.Contain("bash: ls: command not found");
    }

    [Fact]
    public void A_program_can_be_named_with_its_folder()
    {
        string shown = AsRoot("/usr/bin/id -u", "/usr/sbin/useradd pat; /bin/id -un pat", "/usr/bin/useradd kim");
        shown.Should().Contain("\r\n0\r\n").And.Contain("\r\npat\r\n").And.Contain("bash: /usr/bin/useradd: No such file or directory");
    }

    [Fact]
    public void Cron_looks_for_programs_in_two_folders_unless_the_table_says_more()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands root = new(lab.Machine);
        root.Run("printf '#!/bin/bash\\necho ran\\n' > /usr/local/bin/tool; chmod +x /usr/local/bin/tool", "root");
        root.Run("printf '@reboot tool > /tmp/short 2>&1\\nPATH=/usr/local/bin:/usr/bin\\n@reboot tool > /tmp/long 2>&1\\n' | crontab -", "root");
        lab.Machine.Reboot();
        root.Run("cat /tmp/short", "root").Output.Should().Contain("tool: command not found");
        root.Run("cat /tmp/long", "root").Output.Should().Be("ran\n");
    }
}
