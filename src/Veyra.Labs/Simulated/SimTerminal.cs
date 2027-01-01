using System.Text;

using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

public sealed class SimulatedLab : ILab
{
    public SimMachine Machine { get; }

    public SimulatedLab(TimeProvider? clock = null) => Machine = new(clock);

    /// <summary>Called after anything the learner does that may have changed the machine.</summary>
    public Action? Changed { get; set; }

    /// <summary>
    /// Told each command line and each file saved in the editor, with the work still to do, which it must run once. It lets
    /// the app compare the machine before and after. The line is empty for the answer to a question, which may be a password.
    /// Set it before a terminal opens.
    /// </summary>
    public Action<string, Action>? Observe { get; set; }

    public Task<string[]> RunChecksAsync(IReadOnlyList<string> commands, CancellationToken cancel)
    {
        // One restarted copy answers all of the practice server's checks, as one restart does in an exam. A check may try
        // something out on it, such as running the learner's script, but must leave alone what other checks look at.
        SimMachine? restarted = null;
        return Task.FromResult(commands.Select(c => Machine.IsRhcsa ? Graded(restarted ??= Restarted(), c) : Check(Copy(), c)).ToArray());
    }

    private SimMachine Restarted()
    {
        var copy = Copy();
        copy.Reboot();
        // The boot menu waits only for a learner who lost the root password. With nobody at the screen it runs out, and the server starts.
        if (copy.BootStage == "grub") copy.SetBootStage("");
        return copy;
    }

    // A Rocky check is a script for a real VM, which the simulated shell cannot run, so the machine is read instead.
    private static string Check(SimMachine copy, string command) => copy.IsRocky
        ? copy.RockyHolds(command) ? "ok\n" : ""
        // A check names the learner's home as it is on a real lab VM.
        : new SimCommands(copy) { Interactive = false }
            .Run(command.Replace(PracticeHome.VmHome + "/", $"/home/{SimMachine.Learner}/", StringComparison.Ordinal), "root").Output;

    // As the exam does, the practice server is restarted before it is graded. The copy is thrown away afterwards.
    private static string Graded(SimMachine restarted, string command) => restarted.RhcsaHolds(command) ? "ok\n" : "";

    // Checks look at a copy, so that running them leaves no trace for the learner to trip over.
    private SimMachine Copy()
    {
        var copy = new SimMachine(Machine.Clock) { SleepMovesClock = true };
        lock (Machine.Gate) copy.Import(Machine.Export());
        copy.Rename(Machine.Name);
        copy.CutOffFrom = Machine.CutOffFrom;
        return copy;
    }

    public Task<ITerminalSession> OpenTerminalAsync(int columns, int rows, Action<string> output, Action closed, CancellationToken cancel) =>
        Task.FromResult<ITerminalSession>(new SimTerminal(Machine, columns, rows, output, closed, Changed, Observe));
}

/// <summary>Line editing, history, tab completion and a small nano for the simulated shell.</summary>
public sealed partial class SimTerminal : ITerminalSession
{
    private readonly SimCommands _commands;
    private readonly SimMachine _machine;
    private readonly Action<string> _output;
    private readonly Action _closed;
    private readonly Action? _changed;
    private readonly Action<string, Action>? _observe;
    private readonly StringBuilder _line = new();
    private readonly List<string> _history = [];
    private readonly Lock _gate = new();
    private int _cursor;
    private int _historyAt;
    private int _columns;
    private int _rows;
    private Nano? _nano;
    private bool _done;
    private char _previous;
    // Opened from another terminal, by ssh.
    private readonly bool _opened;

    public SimTerminal(SimMachine machine, int columns, int rows, Action<string> output, Action closed, Action? changed = null,
        Action<string, Action>? observe = null, bool greet = true)
    {
        (_changed, _observe, _opened) = (changed, observe, !greet);
        _machine = machine;
        _commands = new SimCommands(machine) { DrawsBootMenu = true };
        (_columns, _rows, _output, _closed) = (columns, rows, output, closed);
        _commands.ScreenColumns = columns;
        _output(!greet ? _commands.BootMessage().Replace("\n", "\r\n", StringComparison.Ordinal) + Prompt() : Words.Wrap("\x1b[33mSimulated server.\x1b[0m This is not a real machine. Type \x1b[1mhelp\x1b[0m to see what works.",
            // A bench terminal narrows when the page opens a machine up, and lines already written are then cut mid-word.
            machine.Wire is null ? columns : Math.Min(columns, 46))
            .Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n"
            // A server that is not up shows what its screen stopped at.
            + _commands.BootMessage().Replace("\n", "\r\n", StringComparison.Ordinal) + Prompt());
        OpenBootMenu();
    }

    /// <summary>The machine that what is typed goes to, and the system it runs. It follows ssh there and back.</summary>
    public (string Name, string System) Where
    {
        get
        {
            lock (_gate) return _remote?.Where
                ?? (_commands.Machine.Name, _commands.Machine.IsRhcsa || _commands.Machine.IsRocky ? "Rocky Linux" : "Ubuntu");
        }
    }

    /// <summary>What the shell prints when it waits for a command. Empty while a program or an open quote waits for more.</summary>
    public string ShellPrompt
    {
        get
        {
            lock (_gate)
            {
                if (_remote is { } remote) return remote.ShellPrompt;
                return _commands.Pending is null && _commands.ProgramPrompt is null && _atLines is null && _more is null ? Prompt() : "";
            }
        }
    }

    private string ShortCwd()
    {
        var home = _commands.Home;
        return _commands.NamedCwd is var at && at.StartsWith(home) ? "~" + at[home.Length..] : at;
    }

    private int PromptWidth() => _more is not null ? 2 : _commands.Pending is { } asking ? asking.Prompt.Length - (asking.Prompt.LastIndexOf('\n') + 1) : _commands.ProgramPrompt is { } waiting ? waiting.Length
        : _commands.Machine.IsRhcsa ? RhcsaPrompt().Length : $"{SimMachine.Learner}@{_machine.Name}:{ShortCwd()}$ ".Length;

    // "[root@servera ~]# ", with only the last folder's name, as Rocky shows it.
    private string RhcsaPrompt()
    {
        // In the boot menu and the recovery shells there is no login to name.
        switch (_commands.Machine.BootStage.Split(' ')[0])
        {
            case "grub" or "grub-edit" or "rd-ask" or "rd-locked" or "rescue-ask": return "";
            case "rd": return "sh-5.2# ";
            case "init": return "bash-5.2# ";
        }
        var cwd = ShortCwd();
        var here = cwd is "~" or "/" ? cwd : cwd[(cwd.LastIndexOf('/') + 1)..];
        return $"[{_commands.User}@{_commands.Machine.Name} {here}]{(_commands.User == "root" ? '#' : '$')} ";
    }

    private string Prompt()
    {
        // A question may be several lines long, and a terminal needs the return before each new one.
        if (_commands.Pending is { } asking) return asking.Prompt.Replace("\n", "\r\n", StringComparison.Ordinal);
        if (_atLines is not null) return _typedFor is null ? "at> " : "";
        if (_more is not null) return "> ";
        if (_commands.ProgramPrompt is { } waiting) return waiting;
        if (_commands.Machine.IsRhcsa) return RhcsaPrompt();
        var cwd = ShortCwd();
        return $"\x1b[1;32m{SimMachine.Learner}@{_machine.Name}\x1b[0m:\x1b[1;34m{cwd}\x1b[0m$ ";
    }

    public void Resize(int columns, int rows)
    {
        lock (_gate)
        {
            (_columns, _rows) = (columns, rows);
            _commands.ScreenColumns = columns;
            _remote?.Resize(columns, rows);
            _nano?.Draw();
            _pager?.Draw();
            _vim?.Draw();
            _boot?.Draw();
        }
    }

    public void Write(string data)
    {
        lock (_gate)
        {
            for (var i = 0; i < data.Length && !_done; i++)
            {
                var c = data[i];
                var key = c.ToString();
                if (c == '\x1b' && i + 2 < data.Length && data[i + 1] is '[' or 'O')
                {
                    var end = i + 2;
                    while (end < data.Length - 1 && !(char.IsLetter(data[end]) || data[end] == '~')) end++;
                    key = data[i..(end + 1)];
                    i = end;
                }
                if (TypedThere(key)) continue;
                // Pasted text can use CRLF; treat it as one Enter.
                if (c == '\n' && _previous == '\r') { _previous = c; continue; }
                _previous = c;
                if (_boot is not null) _boot.Key(key);
                else if (_pager is not null) _pager.Key(key);
                else if (_vim is not null) _vim.Key(key);
                else if (_nano is not null) _nano.Key(key);
                else Key(key);
                OpenBootMenu();
            }
        }
    }

    /// <summary>More was typed than the line holds.</summary>
    private bool _cut;

    private void Key(string key)
    {
        if (_machine.IsRhcsa && SearchKey(key)) return;
        if (RhcsaKey(key)) return;
        switch (key)
        {
            case "\r" or "\n": Submit(); break;
            case "\x7f" or "\b":
                if (_cursor > 0) { _line.Remove(--_cursor, 1); Redraw(); }
                break;
            case "\x1b[3~":
                if (_cursor < _line.Length) { _line.Remove(_cursor, 1); Redraw(); }
                break;
            case "\x1b[D": if (_cursor > 0) { _cursor--; Redraw(); } break;
            case "\x1b[C": if (_cursor < _line.Length) { _cursor++; Redraw(); } break;
            case "\x1b[H" or "\x01": _cursor = 0; Redraw(); break;
            case "\x1b[F" or "\x05": _cursor = _line.Length; Redraw(); break;
            case "\x1b[A": Recall(_historyAt - 1); break;
            case "\x1b[B": Recall(_historyAt + 1); break;
            case "\x03": ClearGhost(); _commands.CancelQuestion(); _commands.EndWait(); _more = null; _line.Clear(); _cursor = 0; _cut = false; _output("^C\r\n" + Prompt()); break;
            case "\x0c": _output("\x1b[2J\x1b[H"); Redraw(); break;
            case "\x15": _line.Remove(0, _cursor); _cursor = 0; _cut = false; Redraw(); break;
            case "\t": if (_commands.Pending is null) Complete(); break;
            default:
                if (key.Length != 1 || char.IsControl(key[0])) break;
                if (_line.Length >= 1000) _cut = true;
                else
                {
                    _line.Insert(_cursor++, key);
                    // A password is typed unseen.
                    if (_commands.Pending is { Secret: true } || _commands.TypingRecoveryPassword) break;
                    if (_cursor == _line.Length) _output(Suggest() ? key + "\x1b[K" + Ghost() : key);
                    else Redraw();
                }
                break;
        }
    }

    private void Redraw()
    {
        if (_commands.Pending is { Secret: true } || _commands.TypingRecoveryPassword) return;
        var back = _line.Length - _cursor;
        // A recalled here-document takes several rows: the next drawing starts again at its first.
        var up = _rowsDrawn > 0 ? $"\x1b[{_rowsDrawn}A" : "";
        var line = _line.ToString();
        _rowsDrawn = line.Count(c => c == '\n');
        // The earlier lines of a question stay where they are: only the row being typed on is drawn again.
        var prompt = Prompt();
        _output(up + "\r" + prompt[(prompt.LastIndexOf('\n') + 1)..] + line.Replace("\n", "\r\n") + "\x1b[J" + (back > 0 ? $"\x1b[{back}D" : Ghost()));
    }

    private void Recall(int index)
    {
        if (index < 0 || index > _history.Count) return;
        _historyAt = index;
        _cut = false;
        _line.Clear().Append(index == _history.Count ? "" : _history[index]);
        _cursor = _line.Length;
        Redraw();
    }

    private void Submit()
    {
        ClearGhost();
        if (_commands.Pending is not null) { Answer(); return; }
        var typed = _line.ToString();
        var line = typed.Trim();
        _line.Clear();
        _cursor = 0;
        _output("\r\n");
        // Running the part that fitted could do something else than what was typed.
        if (_cut)
        {
            _cut = false;
            _output("That line is longer than 1000 characters, so none of it was run.\r\n" + Prompt());
            return;
        }
        if (_commands.ProgramPrompt is not null)
        {
            // What a waiting program is told is not a shell command: no history, and an empty line counts.
            SimCommands.Result told = new("");
            Watch(line, () => told = _commands.Run(line));
            _changed?.Invoke();
            _output((told.Output + told.Error).Replace("\n", "\r\n") + Prompt());
            return;
        }
        if ((_machine.IsRhcsa || _more is not null || BashInput.HasHereDocument(line)) && !_commands.InRecovery && _atLines is null)
        {
            line = typed;
            if (!Entered(ref line)) return;
            line = line.Trim();
        }
        // What a waiting command is given is not a command: it is kept as typed, and out of the history.
        if (_atLines is not null) line = typed;
        else if (!_commands.TypingRecoveryPassword) Remember(line);
        _commands.TypedLines = _history;
        if (_commands.Machine.IsRhcsa && RhcsaSystemLine(line)) return;

        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sudo = words.Length > 0 && words[0] == "sudo";
        var rest = words.Skip(sudo ? 1 : 0).ToArray();
        if (!_commands.InRecovery && rest is ["crontab", "-e"])
        {
            EditCrontab(sudo ? "root" : _commands.User);
            return;
        }
        if ((!_commands.InRecovery || _commands.EditsInRecovery) && _machine.IsRhcsa && OpenVim(rest, sudo)) return;
        if (!_commands.InRecovery && (rest is ["nano", _] && (!sudo || !_commands.Machine.IsRhcsa || _commands.Machine.MaySudo(_commands.User, "/usr/bin/nano"))
            || (sudo && !_commands.Machine.IsRhcsa && rest is ["visudo", "-f", _])) && rest[^1] is var file)
        {
            var user = sudo ? "root" : _commands.User;
            var path = _commands.Full(file);
            var (content, error) = _commands.Read(path, user);
            if (error is not null and not "No such file or directory") { _output($"nano: {file}: {error}\r\n{Prompt()}"); return; }
            _nano = new Nano(this, file, user, content);
            _nano.Draw();
            return;
        }
        switch (_commands.InRecovery || line is "exit" or "logout" && _commands.AtRescueShell ? "" : line)
        {
            case "logout" when !_commands.InLoginShell: break;
            case "exit" or "logout" when _commands.Leave():
                _output(_commands.LeftNote().Replace("\n", "\r\n") + Prompt());
                return;
            case "exit" or "logout":
                _done = true;
                _output("logout\r\n");
                _closed();
                return;
            case "clear": _output("\x1b[2J\x1b[3J\x1b[H" + Prompt()); return;
        }
        SimCommands.Result result = new("");
        // Jobs that came due run first, so that their changes are not taken for this command's.
        _commands.RunDueCron();
        // A password typed in a recovery shell is an answer too, which is watched without its words.
        if (_commands.TypingRecoveryPassword && _observe is not null) _observe("", () => result = _commands.Run(line));
        else Watch(line, () => result = _commands.Run(line));
        _changed?.Invoke();
        // "hostname; exit" ends a shell that was opened from another one, as "exit" alone does.
        if (_commands.Exited && !_commands.InRecovery && ExitAfter(result)) return;
        Show(result);
    }

    // Leaves the shell after what the line said. False at the first shell, which stays.
    private bool ExitAfter(SimCommands.Result result)
    {
        var said = (result.Mixed ?? result.Output + result.Error).Replace("\n", "\r\n");
        if (_commands.Leave())
        {
            _output(said + _commands.LeftNote().Replace("\n", "\r\n") + Prompt());
            return true;
        }
        if (!_opened) return false;
        _done = true;
        _output(said + "logout\r\n");
        _closed();
        return true;
    }

    // What a command said, then the file it wants edited or the prompt, its own question included.
    private void Show(SimCommands.Result result)
    {
        if (_commands.PendingShell is not null && OpenRemote()) return;
        if (_commands.PendingEdit is { } edit)
        {
            _commands.PendingEdit = null;
            _output((result.Output + result.Error).Replace("\n", "\r\n"));
            OpenEditor(edit.Path, "root", edit.Content, edit.Save, edit.Nano, edit.Line);
            return;
        }
        var said = (result.Mixed ?? result.Output + result.Error).Replace("\n", "\r\n");
        // passwd's question in a recovery shell is answered on its own line, with no shell prompt in front.
        if (_commands.TypingRecoveryPassword && said.EndsWith(": \r\n", StringComparison.Ordinal)) { _output(said[..^2]); return; }
        // A recovery shell opens with its prompt, which is put below it anyway.
        if (_commands.InRecovery && Prompt() is { Length: > 0 } prompt && said.EndsWith(prompt + "\r\n", StringComparison.Ordinal)) said = said[..^(prompt.Length + 2)];
        if (!ShowPage(said)) _output(said + Prompt());
    }

    // The line typed at a command's question.
    private void Answer()
    {
        var answer = _line.ToString();
        _line.Clear();
        _cursor = 0;
        _cut = false;
        SimCommands.Result result = new("");
        _output("\r\n");
        // The answer may be a password, so what is observed gets no words for it.
        void Work() => result = _commands.Answer(answer);
        lock (_machine.Gate)
        {
            if (_observe is null) Work();
            else _observe("", Work);
        }
        _changed?.Invoke();
        Show(result);
    }

    public void Dispose()
    {
        _remote?.Dispose();
        _done = true;
    }

    private void Watch(string line, Action work)
    {
        if (_observe is null || line.Length == 0) work();
        else _observe(line, work);
    }

    // "crontab -e": the table is edited like a file, and checked and kept when saved.
    private void EditCrontab(string user)
    {
        var (content, _) = _commands.Read("/var/spool/cron/crontabs/" + user, "root");
        _nano = new Nano(this, "/tmp/crontab", user, content ?? "# minute hour day month weekday command\n# The simulated server keeps this table but does not run its jobs.\n",
            table => _commands.SaveCrontab(table, user));
        _nano.Draw();
    }
}
