using System.Text;

namespace Veyra.Labs.Simulated;

public sealed partial class SimTerminal
{
    private BootMenu? _boot;

    private bool AtBootMenu => _commands.Machine.IsRhcsa && _commands.Machine.BootStage.Split(' ')[0] is "grub" or "grub-edit";

    // The menu takes over the screen as soon as the server waits at it, whatever brought it there.
    private void OpenBootMenu(bool afterAMessage = false)
    {
        if (_boot is not null || !AtBootMenu) return;
        _boot = new BootMenu(this, afterAMessage);
    }

    /// <summary>
    /// The boot menu, with the keys of GRUB: the arrows and Enter choose, e edits the highlighted entry, and in the editor
    /// Ctrl+x starts with the changed line and Esc throws the changes away. This class only reads keys and draws. What a
    /// start does is decided by SimCommands.RecoveryLine, which takes the same steps as typed lines.
    /// </summary>
    private sealed class BootMenu
    {
        // Rows of the box that stay empty below the text.
        private const int SpareRows = 3;
        private const string MenuHelp = "Use the \u25b2 and \u25bc keys to select which entry is highlighted. Press enter to boot the selected OS, or 'e' to edit the commands before booting.";
        private const string MenuWaits = "(A real server starts the highlighted entry by itself after a few seconds, unless you press an arrow key. This one waits.)";
        private const string EditorHelp = "Minimum Emacs-like screen editing is supported. Press Ctrl-x or F10 to boot, or ESC to discard edits and return to the GRUB menu.";

        private readonly SimTerminal _terminal;
        // The lines of the entry that is being edited. Nothing while the menu shows.
        private List<StringBuilder>? _lines;
        // Something was said that the menu would cover, so it comes with the next key.
        private bool _waits;
        private bool _rescue;
        private int _row, _column, _top;
        private string _status = "";

        public BootMenu(SimTerminal terminal, bool afterAMessage)
        {
            (_terminal, _waits) = (terminal, afterAMessage);
            // An entry opened in an earlier version of the app, which kept the editor on the machine.
            if (terminal._commands.Machine.BootStage.StartsWith("grub-edit", StringComparison.Ordinal)) terminal._commands.Run("esc");
            _rescue = terminal._commands.RescueHighlighted;
            if (_waits) terminal._output("Press any key to continue...");
            else Draw();
        }

        public void Key(string key)
        {
            // Another terminal of this server has started it meanwhile.
            if (!_terminal.AtBootMenu) { Close(); _terminal._output(_terminal.Prompt()); return; }
            if (_waits) { _waits = false; Draw(); return; }
            _status = "";
            if (_lines is null) Choose(key);
            else Edit(_lines, key);
            if (_terminal._boot == this) Draw();
        }

        private void Choose(string key)
        {
            switch (key)
            {
                case "\x1b[A" or "\x10": _rescue = false; break;
                case "\x1b[B" or "\x0e": _rescue = true; break;
                case "\r" or "\n": Start(edited: false, ""); break;
                case "e":
                    _lines = [.. SimCommands.BootLines(_terminal._commands.Machine, _rescue).Select(line => new StringBuilder(line))];
                    (_row, _column, _top) = (0, 0, 0);
                    break;
                case "c": _status = NoCommandLine; break;
            }
        }

        private const string NoCommandLine = "(The practice server has no GRUB command line.)";

        private void Edit(List<StringBuilder> lines, string key)
        {
            var line = lines[_row];
            switch (key)
            {
                case "\x1b": _lines = null; break;
                case "\x18" or "\x1b[21~": StartEdited(lines); break;
                case "\x03" or "\x1bOQ": _status = NoCommandLine; break;
                case "\x1b[A" or "\x10": Move(lines, -1); break;
                case "\x1b[B" or "\x0e": Move(lines, 1); break;
                case "\x1b[D" or "\x02":
                    if (_column > 0) _column--;
                    else if (_row > 0) _column = lines[--_row].Length;
                    break;
                case "\x1b[C" or "\x06":
                    if (_column < line.Length) _column++;
                    else if (_row < lines.Count - 1) (_row, _column) = (_row + 1, 0);
                    break;
                case "\x1b[H" or "\x01": _column = 0; break;
                case "\x1b[F" or "\x05": _column = line.Length; break;
                case "\x0b": line.Length = _column; break;
                case "\x15": line.Remove(0, _column); _column = 0; break;
                case "\r" or "\n":
                    lines.Insert(_row + 1, new StringBuilder(line.ToString(_column, line.Length - _column)));
                    line.Length = _column;
                    (_row, _column) = (_row + 1, 0);
                    break;
                case "\x7f" or "\b":
                    if (_column > 0) line.Remove(--_column, 1);
                    else if (_row > 0) { _column = lines[--_row].Length; JoinNext(lines); }
                    break;
                case "\x1b[3~" or "\x04":
                    if (_column < line.Length) line.Remove(_column, 1);
                    else if (_row < lines.Count - 1) JoinNext(lines);
                    break;
                default:
                    if (key.Length == 1 && !char.IsControl(key[0])) line.Insert(_column++, key);
                    break;
            }
        }

        private void Move(List<StringBuilder> lines, int by)
        {
            _row = Math.Clamp(_row + by, 0, lines.Count - 1);
            _column = Math.Min(_column, lines[_row].Length);
        }

        private void JoinNext(List<StringBuilder> lines)
        {
            lines[_row].Append(lines[_row + 1]);
            lines.RemoveAt(_row + 1);
        }

        // Ctrl+x: the words that were added to the line of the kernel count for this one start.
        private void StartEdited(List<StringBuilder> lines)
        {
            var was = Words(SimCommands.BootLines(_terminal._commands.Machine, _rescue).First(l => l.StartsWith("linux ", StringComparison.Ordinal)));
            var kernel = lines.Select(l => Words(l.ToString())).FirstOrDefault(words => words is ["linux", ..]);
            if (kernel is null) _status = "error: you need to load the kernel first.";
            else if (kernel.Count < 2 || kernel[1] != was[1]) _status = $"error: file `{(kernel.Count < 2 ? "" : kernel[1].Replace("($root)", "", StringComparison.Ordinal))}' not found.";
            else
            {
                foreach (var word in was) kernel.Remove(word);
                Start(edited: true, string.Join(' ', kernel));
            }

            static List<string> Words(string line) => [.. line.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        }

        private void Start(bool edited, string added)
        {
            List<string> steps = [];
            if (_rescue != _terminal._commands.RescueHighlighted) steps.Add(_rescue ? "down" : "up");
            if (edited) steps.Add("e");
            if (added.Length > 0) steps.Add(added);
            // What is written down about the learner's work names the key, not the word that stands for it.
            var did = string.Join(", ", steps.Append(edited ? "Ctrl+x" : "Enter"));
            steps.Add("boot");

            SimCommands.Result result = new("");
            _terminal.Watch(did, () => { foreach (var step in steps) result = _terminal._commands.Run(step); });
            _terminal._changed?.Invoke();
            Close();
            _terminal.Show(result);
            _terminal.OpenBootMenu(afterAMessage: true);
        }

        private void Close()
        {
            _terminal._boot = null;
            _terminal._output("\x1b[?25h\x1b[?1049l");
        }

        // ---- the screen ----------------------------------------------------------------------------

        public void Draw()
        {
            if (_waits) return;
            var columns = Math.Max(20, _terminal._columns);
            // A margin and a border on both sides.
            var width = columns - 4;
            var help = (_status.Length > 0 ? _status + "\n" : "") + (_lines is null ? MenuHelp + "\n" + MenuWaits : EditorHelp);
            var below = help.Split('\n').SelectMany(part => Words.Wrap(part, width).Split('\n')).ToList();
            // The title, an empty line and the two borders. The text below goes when the box has no room beside it.
            var height = _terminal._rows - 4 - below.Count;
            if (height < 3) (height, below) = (Math.Max(2, _terminal._rows - 4), []);

            var (inside, cursor) = _lines is null ? (Entries(width), null) : EditorLines(_lines, width, height);
            height = Math.Min(height, inside.Count + SpareRows);
            var screen = new StringBuilder("\x1b[?1049h\x1b[?25l\x1b[2J\x1b[H");
            const string Title = "GRUB version 2.12";
            screen.Append(new string(' ', Math.Max(0, (columns - Title.Length) / 2))).Append(Title).Append("\r\n\r\n");
            screen.Append(" \u250c").Append('\u2500', width).Append("\u2510\r\n");
            for (var row = 0; row < height; row++)
                screen.Append(" \u2502").Append(row < inside.Count ? inside[row] : new string(' ', width)).Append("\u2502\r\n");
            screen.Append(" \u2514").Append('\u2500', width).Append('\u2518');
            foreach (var line in below) screen.Append("\r\n  ").Append(line);
            if (cursor is var (down, across)) screen.Append($"\x1b[{down + 4};{across + 3}H\x1b[?25h");
            _terminal._output(screen.ToString());
        }

        private List<string> Entries(int width) => [.. SimCommands.BootTitles.Select((title, at) =>
        {
            var highlighted = at == (_rescue ? 1 : 0);
            var text = Fit((highlighted ? "*" : " ") + title, width);
            return highlighted ? $"\x1b[7m{text}\x1b[0m" : text;
        })];

        // A line wider than the box goes on below, with a backslash at the edge, as GRUB draws it.
        private (List<string> Rows, (int Row, int Column)? Cursor) EditorLines(List<StringBuilder> lines, int width, int height)
        {
            var (rows, at) = (new List<string>(), (Row: 0, Column: 0));
            var room = width - 1;
            for (var i = 0; i < lines.Count; i++)
            {
                var text = lines[i].ToString();
                if (i == _row) at = (rows.Count + _column / room, _column % room);
                for (var from = 0; from == 0 || from <= text.Length; from += room)
                {
                    var goesOn = text.Length - from >= room;
                    rows.Add(Fit(text[from..Math.Min(text.Length, from + room)], room) + (goesOn ? '\\' : ' '));
                }
            }
            if (at.Row < _top) _top = at.Row;
            if (at.Row >= _top + height) _top = at.Row - height + 1;
            return ([.. rows.Skip(_top).Take(height)], (at.Row - _top, at.Column));
        }

        private static string Fit(string text, int width) => text.Length > width ? text[..width] : text.PadRight(width);
    }
}
