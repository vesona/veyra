using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

// Ordinary ways of writing a script, each of which the simulated server once refused or read wrongly.
public sealed class SimScriptWaysTests
{
    private static SimCommands.Result Run(string script) => new SimCommands(new SimulatedLab().Machine) { Interactive = false }.RunSource(script);

    [Theory]
    [InlineData("echo abc | rev", "cba\n")]
    [InlineData("printf 'a\\nb\\n' | tac", "b\na\n")]
    [InlineData("echo '  sales  ' | sed -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//'", "sales\n")]
    [InlineData("printf 'a\\r\\n' | sed 's/\\r$//'", "a\n")]
    [InlineData("echo '  a  ' | awk '{ sub(/^[ \\t]+/, \"\"); sub(/[ \\t]+$/, \"\"); print \"[\" $0 \"]\" }'", "[a]\n")]
    [InlineData("echo 'a,b c' | awk -F, '{ gsub(/ /, \"\", $2); n = split($0, p, /[, ]/); print $2, n, sprintf(\"%03d\", 7) }'", "bc 2 007\n")]
    [InlineData("echo 'from 1.2.3.4 port' | grep -oP 'from \\K\\S+'", "1.2.3.4\n")]
    [InlineData("while read -r l; do echo \"got $l\"; done < <(printf 'x\\ny\\n' | tr -d '\\r')", "got x\ngot y\n")]
    [InlineData("grep -c got <(echo got; echo not)", "1\n")]
    [InlineData("mkdir -p /tmp/a/in /tmp/b/in; echo x > /tmp/a/in/f; cp -r /tmp/a/. /tmp/b; find /tmp/b -type f", "/tmp/b/in/f\n")]
    [InlineData("printf 'a b\\n' | xargs -I{} echo '<{}>'", "<a b>\n")]
    [InlineData("printf 'a b\\nc\\n' | xargs -d '\\n' printf '%s;'", "a b;c;")]
    [InlineData("addgroup ops; adduser --gecos '' wil >/dev/null; adduser wil ops >/dev/null; id -nG wil; ls -d /home/wil", "wil ops\n/home/wil\n")]
    [InlineData("groupadd ops; groupadd -f ops; useradd -m -g ops yed; id -nG yed", "yed ops\n")]
    [InlineData("install -d -m 750 /srv/x; echo a > /tmp/f; install -m 600 /tmp/f /srv/x/f; stat -c '%a %n' /srv/x /srv/x/f", "750 /srv/x\n600 /srv/x/f\n")]
    public void The_way_is_understood(string script, string printed)
    {
        SimCommands.Result result = Run(script);

        result.Error.Should().BeEmpty();
        result.Output.Should().Be(printed);
    }

    [Fact]
    public void Systemctl_answers_about_a_units_state()
    {
        Run("systemctl show -p ActiveState --value ssh; systemctl is-active --quiet -- ssh && echo yes").Output.Should().Be("active\nyes\n");
    }

    [Fact]
    public void A_service_runs_its_script_as_bash_would()
    {
        SimCommands.Result result = Run("""
            printf '#!/bin/bash\nset -e\nnames=(one two)\n[ -e /tmp/none ] && exit 1\necho "${names[1]}" > /tmp/made\n' > /usr/local/bin/j.sh
            chmod 755 /usr/local/bin/j.sh
            printf '[Service]\nType=oneshot\nExecStart=/usr/local/bin/j.sh\n' > /etc/systemd/system/j.service
            systemctl daemon-reload
            systemctl start j
            cat /tmp/made
            """);

        result.Output.Should().Be("two\n");
    }
}
