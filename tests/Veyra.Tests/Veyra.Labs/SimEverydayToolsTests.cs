using System.Text;
using System;
using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>Loops, read, crontab, traceroute and the editors, compared with Ubuntu 24.04.</summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimEverydayToolsTests
{
    private static SimCommands.Result Run(string line) => new SimCommands(new SimMachine()).Run(line);

    [Theory]
    [InlineData("i=0; while [ $i -lt 3 ]; do echo $i; i=$((i+1)); done", "0\n1\n2\n")]
    [InlineData("i=0; until [ $i -ge 2 ]; do i=$((i+1)); echo $i; done", "1\n2\n")]
    [InlineData("while false; do echo never; done; echo $?", "0\n")]
    [InlineData("for n in 1 2 3 4; do if [ $n = 2 ]; then continue; fi; if [ $n = 4 ]; then break; fi; echo $n; done", "1\n3\n")]
    [InlineData("printf 'a\\nb\\n' > f; while read -r line; do echo \"<$line>\"; done < f", "<a>\n<b>\n")]
    [InlineData("printf 'x:1\\n' | while IFS=: read -r name n; do echo \"$n $name\"; done", "1 x\n")]
    [InlineData("v=before; echo after | while read v; do :; done; echo $v", "before\n")]
    public void Loops_run_as_in_bash(string line, string output) => Run(line).Output.Should().Be(output);

    [Fact]
    public void A_loop_that_never_ends_is_stopped_and_says_so() =>
        Run("while true; do :; done").Error.Should().Contain("until you press Ctrl+C");

    [Fact]
    public void A_crontab_is_kept_listed_and_removed()
    {
        SimCommands shell = new(new SimMachine());

        shell.Run("crontab -l").Error.Trim().Should().Be("no crontab for student");
        shell.Run("echo '*/5 1-3 * jan mon true' | crontab -").Code.Should().Be(0);
        shell.Run("crontab -l").Output.Should().Be("*/5 1-3 * jan mon true\n");
        shell.Run("crontab -r").Code.Should().Be(0);
        shell.Run("crontab -r").Code.Should().Be(1);
        shell.Run("crontab -u root -l").Error.Should().Contain("must be privileged");
    }

    [Theory]
    [InlineData("99 * * * * true", ":0: bad minute")]
    [InlineData("* * * *", ":1: bad day-of-week")]
    [InlineData("@sometimes true", ":0: bad time specifier")]
    public void A_table_cron_would_refuse_is_refused(string table, string fault)
    {
        SimCommands.Result result = Run($"echo '{table}' | crontab -");

        result.Code.Should().Be(1);
        result.Error.Should().Contain(fault);
    }

    [Fact]
    public void Traceroute_reaches_this_machine_and_shows_silence_beyond_it()
    {
        Run("traceroute 127.0.0.1").Output.Should().StartWith("traceroute to 127.0.0.1 (127.0.0.1), 30 hops max, 60 byte packets\n 1  localhost");
        Run("traceroute -m 2 10.0.2.2").Output.Should().EndWith(" 1  * * *\n 2  * * *\n");
        Run("traceroute nosuch.invalid").Code.Should().Be(2);
    }

    [Theory]
    [InlineData("vim notes")]
    [InlineData("vi notes")]
    public void Vim_says_it_is_not_simulated_and_opens_nothing(string line)
    {
        StringBuilder screen = new();
        SimTerminal terminal = new(new SimMachine(), 120, 30, t => screen.Append(t), () => { });
        screen.Clear();

        terminal.Write(line + "\r");

        screen.ToString().Should().Contain("is not simulated here").And.NotContain("\x1b[2J");
    }

    [Fact]
    public void Nano_saves_with_ctrl_o_and_enter_as_the_real_one_does()
    {
        SimMachine machine = new();
        SimTerminal terminal = new(machine, 120, 30, _ => { }, () => { });

        terminal.Write("nano hello.txt\r");
        terminal.Write("hi\x0f\r\x18");
        terminal.Write("cp hello.txt copy.txt\r");

        machine.Files["/home/student/copy.txt"].Content.Should().Be("hi\n");
    }

    [Fact]
    public void Nano_finds_a_word_cuts_its_line_and_pastes_it_elsewhere()
    {
        SimMachine machine = new();
        SimTerminal terminal = new(machine, 120, 30, _ => { }, () => { });

        terminal.Write("nano list.txt\r");
        terminal.Write("one\rtwo\rthree");
        terminal.Write("\x1b[A\x1b[A\x1b[H");
        terminal.Write("\x17");
        foreach (char key in "thr\r")
        {
            terminal.Write(key.ToString());
        }

        terminal.Write("\x0b\x1b[A\x1b[A\x15");
        terminal.Write("\x0f\r\x18");

        machine.Files["/home/student/list.txt"].Content.Should().Be("three\none\ntwo\n");
    }

    [Fact]
    public void Nano_keeps_an_empty_line_after_the_text_for_the_next_one()
    {
        SimMachine machine = new();
        SimTerminal terminal = new(machine, 120, 30, _ => { }, () => { });
        terminal.Write("printf 'a\\nb\\nc\\n' > letters.txt\r");

        // The last line is cut and typed anew, then one is added below it. Real nano 7.2 writes the same.
        terminal.Write("nano letters.txt\r\u0006c\r\x0bX\x1b[B\x1b[B\x1b[BY\x0f\r\x18");

        machine.Files["/home/student/letters.txt"].Content.Should().Be("a\nb\nX\nY\n");
    }

    [Fact]
    public void Nano_asks_before_it_drops_changes_and_for_the_name_to_write()
    {
        SimMachine machine = new();
        StringBuilder screen = new();
        SimTerminal terminal = new(machine, 120, 30, text => screen.Append(text), () => { });

        terminal.Write("nano plan.txt\r");
        screen.ToString().Should().Contain("[ New File ]");
        terminal.Write("one\x18");
        screen.ToString().Should().Contain("Save modified buffer?");
        terminal.Write("n");
        machine.Files.Should().NotContainKey("/home/student/plan.txt");

        terminal.Write("nano plan.txt\rone\x18y");
        screen.ToString().Should().Contain("File Name to Write: plan.txt");
        terminal.Write("\r");
        machine.Files["/home/student/plan.txt"].Content.Should().Be("one\n");

        terminal.Write("nano plan.txt\r");
        screen.ToString().Should().Contain("[ Read 1 line ]");
    }

    [Fact]
    public void Crontab_e_saves_what_was_typed_in_the_editor()
    {
        SimMachine machine = new();
        SimTerminal terminal = new(machine, 120, 30, _ => { }, () => { });

        terminal.Write("crontab -e\r");
        terminal.Write("@daily true\r");
        terminal.Write("\x0f\r\x18");

        machine.Files["/var/spool/cron/crontabs/student"].Content.Should().StartWith("@daily true\n");
    }
}

[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimCronTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 3, 2, 10, 0, 30, TimeSpan.Zero); // a Monday

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Pass(TimeSpan time) => _now += time;
    }

    private static (SimCommands Shell, Clock Clock) Server()
    {
        Clock clock = new();
        return (new SimCommands(new SimMachine(clock)), clock);
    }

    private static int Lines(SimCommands shell, string file) => int.Parse(shell.Run($"wc -l < {file}").Output.Trim(), System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("* * * * *", 10, 10)]
    [InlineData("*/5 * * * *", 20, 4)]
    [InlineData("3 10 * * mon", 60, 1)]
    [InlineData("3 10 * * tue", 60, 0)]
    [InlineData("3 10 2 * tue", 60, 1)]
    [InlineData("@hourly", 120, 2)]
    public void A_job_runs_once_for_each_time_it_came_due(string when, int minutes, int runs)
    {
        (SimCommands shell, Clock clock) = Server();
        shell.Run("touch ran");
        shell.Run($"echo '{when} echo x >> ran' | crontab -").Code.Should().Be(0);

        clock.Pass(TimeSpan.FromMinutes(minutes));

        Lines(shell, "ran").Should().Be(runs);
    }

    [Fact]
    public void Cron_starts_jobs_at_home_feeds_them_what_follows_percent_and_logs_them()
    {
        (SimCommands shell, Clock clock) = Server();
        shell.Run("printf '* * * * * cat > got%%one%%two\\n* * * * * echo lost; date +\\\\%%H > hour\\n' > table; crontab table");

        clock.Pass(TimeSpan.FromMinutes(1));

        shell.Run("cat got").Output.Should().Be("one\ntwo\n");
        shell.Run("cat hour").Output.Should().Be("10\n");
        shell.Run("sudo journalctl").Output.Should().Contain("(student) CMD (echo lost; date").And.Contain("No MTA installed, discarding output");
    }
}
