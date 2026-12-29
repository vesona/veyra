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
}
