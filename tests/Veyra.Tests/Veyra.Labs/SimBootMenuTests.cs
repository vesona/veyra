using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>The boot menu with the keys of a real one: what the lesson on recovering a system tells the learner to press.</summary>
[Trait("Category", "Labs")]
public sealed class SimBootMenuTests : IDisposable
{
    private const string Up = "\x1b[A", Down = "\x1b[B", Esc = "\x1b", F10 = "\x1b[21~", End = "\x05", Start = "\x18";
    // The line that starts with linux is the fourth one of an entry.
    private const string ToTheKernelLine = Down + Down + Down + End;

    private readonly StringBuilder _screen = new();
    private readonly SimulatedLab _lab = new();
    private readonly SimTerminal _terminal;
    private readonly List<string> _did = [];

    public SimBootMenuTests()
    {
        _lab.Machine.Apply(new StepSpec { Op = "rhcsa_systems_lock_root" });
        _terminal = new SimTerminal(_lab.Machine, 90, 30, text => _screen.Append(text), () => { }, null, (did, work) => { _did.Add(did); work(); });
        Press("reboot\r");
    }

    public void Dispose() => _terminal.Dispose();

    // What the screen shows after the keys: the menu and the editor draw all of it each time.
    private string Press(string keys)
    {
        _screen.Clear();
        _terminal.Write(keys);
        string said = _screen.ToString();
        return said[Math.Max(0, said.LastIndexOf("\x1b[?1049h", StringComparison.Ordinal))..];
    }

    [Fact]
    public void Root_gets_a_new_password_with_the_keys_of_the_lesson()
    {
        Assert.Contains("*Rocky Linux (6.12", Press(Down + Up));
        Assert.Contains("linux ($root)/vmlinuz-6.12", Press("e"));
        Assert.EndsWith("bash-5.2# ", Press(ToTheKernelLine + " init=/bin/bash" + Start));
        Press("mount -o remount,rw /\rpasswd root\rGreen-Field-31\rGreen-Field-31\rtouch /.autorelabel\r");
        Assert.EndsWith("[student@servera ~]$ ", Press("exec /usr/sbin/init\r"));
        Assert.EndsWith("[root@servera ~]# ", Press("su -\rGreen-Field-31\r"));
        // The password is not written down, and the start says what was pressed.
        Assert.Contains("e, init=/bin/bash, Ctrl+x", _did);
        Assert.DoesNotContain(_did, did => did.Contains("Green-Field", StringComparison.Ordinal));
    }

    [Fact]
    public void The_rescue_entry_gives_a_shell_at_rd_break_without_a_password()
    {
        Assert.Contains("*Rocky Linux (0-rescue)", Press(Down));
        Press("e" + ToTheKernelLine + " rd.break" + F10);
        Assert.Contains("Press Enter for maintenance", _screen.ToString());
        Assert.EndsWith("sh-5.2# ", Press("\r"));
    }

    [Fact]
    public void Words_may_be_changed_anywhere_in_the_line()
    {
        // "ro" becomes "rw", so the shell can write at once. The line fits this width without going on below.
        _terminal.Resize(200, 30);
        string line = Press("e");
        int at = line[line.IndexOf("linux (", StringComparison.Ordinal)..].IndexOf(" ro ", StringComparison.Ordinal) + 3;
        Press(Down + Down + Down + string.Concat(Enumerable.Repeat("\x1b[C", at)) + "\x7fw" + End + " init=/bin/bash" + Start);
        Assert.Equal("touch /root/written\r\nbash-5.2# ", Press("touch /root/written\r"));
    }

    [Theory]
    [InlineData(" init=/bin/bash" + Esc, "Use the")]
    [InlineData("init=/bin/bash" + Start, "$ ")]
    [InlineData("\r init=/bin/bash" + Start, "$ ")]
    [InlineData("\x15" + Start, "you need to load the kernel first")]
    [InlineData("\x01" + "\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C\x1b[C" + "x" + Start, "not found")]
    public void A_line_that_says_something_else_does_something_else(string keys, string shown) => Assert.Contains(shown, Press("e" + ToTheKernelLine + keys));

    [Fact]
    public void A_message_stays_until_a_key_is_pressed()
    {
        Press("e" + ToTheKernelLine + " systemd.unit=rescue.target" + Start);
        Assert.Contains("the root account is locked", _screen.ToString());
        Assert.EndsWith("Press any key to continue...", _screen.ToString());
        Assert.Contains("GRUB version", Press(" "));
    }

    [Theory]
    [InlineData(38, 12)]
    [InlineData(20, 6)]
    [InlineData(200, 60)]
    public void It_fits_the_terminal_and_the_cursor_stays_in_sight(int columns, int rows)
    {
        _terminal.Resize(columns, rows);
        Fits(Press(Down));
        Fits(Press("e" + ToTheKernelLine + " init=/bin/bash"));

        void Fits(string drawn)
        {
            string[] lines = System.Text.RegularExpressions.Regex.Replace(drawn, "\x1b\\[[?0-9;]*[a-zA-Z]", "").Split("\r\n");
            Assert.True(lines.Length <= rows, $"{lines.Length} rows");
            Assert.All(lines, line => Assert.True(line.Length <= columns, line));
            if (drawn.EndsWith("\x1b[?25h", StringComparison.Ordinal))
            {
                Assert.Contains(lines, line => line.Contains("bash", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void A_terminal_opened_at_the_menu_shows_it_and_one_left_behind_gives_its_prompt_back()
    {
        StringBuilder other = new();
        using SimTerminal second = new(_lab.Machine, 90, 30, text => other.Append(text), () => { });
        Assert.Contains("GRUB version", other.ToString());
        Press("\r");
        second.Write("x");
        Assert.EndsWith("[student@servera ~]$ ", other.ToString());
    }
}
