using System.Text;

namespace Veyra.Labs.Simulated;

public sealed partial class SimTerminal
{
    /// <summary>The everyday part of nano: arrows move, ^O writes, ^X leaves, ^F finds, ^K cuts a line and ^U pastes.</summary>
    private sealed class Nano
    {
        // What the line above the keys asks for. It gets every key until it is answered.
        private enum Ask { Nothing, Word, FileName, SaveFirst }

        private readonly SimTerminal _terminal;
        private readonly string _user;
        // Set when a command waits for the text, such as crontab -e: it checks it and puts it in place.
        private readonly Func<string, string?>? _save;
        // As in nano, an empty line always follows the text: it is where the next line is typed.
        private readonly List<StringBuilder> _lines;
        // The lines ^K took out. Cuts made one after another are pasted together.
        private readonly List<string> _cut = [];
        private readonly StringBuilder _answer = new();
        private Ask _ask;
        private string _name, _status;
        private int _row, _column, _top;
        private bool _dirty, _cutting, _leaving;

        public Nano(SimTerminal terminal, string name, string user, string? content, Func<string, string?>? save = null)
        {
            (_terminal, _name, _user, _save) = (terminal, name, user, save);
            _lines = [.. (content ?? "").Split('\n').Select(line => new StringBuilder(line))];
            KeepLastLineEmpty();
            var machine = terminal._commands.Machine;
            var file = machine.Files.GetValueOrDefault(terminal._commands.Follow(terminal._commands.Full(name)));
            _status = content is null ? "[ New File ]"
                : save is null && file is not null && !machine.Allows(file, user, 2) ? $"[ File '{name}' is unwritable ]"
                : Counted("Read");
        }

        /// <summary>Puts the cursor on a line, counted from 1. Zero or less leaves it where it is.</summary>
        public void Go(int line)
        {
            if (line > 0) _row = Math.Min(line, _lines.Count) - 1;
        }

        public void Key(string key)
        {
            if (_ask == Ask.Nothing) Edit(key);
            else Answer(key);
            if (_terminal._nano != this) return;
            KeepLastLineEmpty();
            _row = Math.Min(_row, _lines.Count - 1);
            _column = Math.Min(_column, _lines[_row].Length);
            Draw();
        }

        private void Edit(string key)
        {
            var line = _lines[_row];
            var cutting = _cutting;
            _cutting = false;
            _status = "";
            switch (key)
            {
                case "\x18": if (_dirty) AskFor(Ask.SaveFirst); else Leave(); break;
                case "\x0f": AskFor(Ask.FileName, _name); break;
                case "\x13": Save(_name); break;
                // nano 8, as on Rocky Linux 10, finds with ^F. Older ones use ^W, which closes the tab in a browser.
                case "\x06" or "\x17": AskFor(Ask.Word); break;
                case "\x0b": Cut(cutting); break;
                case "\x15": Paste(); break;
                case "\x1b[A": _row = Math.Max(0, _row - 1); break;
                case "\x1b[B": _row++; break;
                case "\x1b[D":
                    if (_column > 0) _column--;
                    else if (_row > 0) _column = _lines[--_row].Length;
                    break;
                case "\x1b[C":
                    if (_column < line.Length) _column++;
                    else if (_row < _lines.Count - 1) { _row++; _column = 0; }
                    break;
                case "\x1b[H" or "\x01": _column = 0; break;
                case "\x1b[F" or "\x05": _column = line.Length; break;
                case "\r" or "\n":
                    _lines.Insert(_row + 1, new StringBuilder(line.ToString(_column, line.Length - _column)));
                    line.Length = _column;
                    _row++; _column = 0; _dirty = true;
                    break;
                case "\x7f" or "\b":
                    if (_column > 0) { line.Remove(--_column, 1); _dirty = true; }
                    else if (_row > 0) { _column = _lines[--_row].Length; JoinNext(); }
                    break;
                case "\x1b[3~":
                    if (_column < line.Length) { line.Remove(_column, 1); _dirty = true; }
                    else if (_row < _lines.Count - 1) JoinNext();
                    break;
                default:
                    if (key == "\t" || (key.Length == 1 && !char.IsControl(key[0]))) { line.Insert(_column++, key == "\t" ? " " : key); _dirty = true; }
                    break;
            }
        }

        private void AskFor(Ask what, string answer = "")
        {
            _ask = what;
            _answer.Clear().Append(answer);
        }

        private void Answer(string key)
        {
            if (key == "\x03") { (_ask, _leaving, _status) = (Ask.Nothing, false, "[ Cancelled ]"); return; }
            if (_ask == Ask.SaveFirst)
            {
                if (key is "n" or "N") Leave();
                else if (key is "y" or "Y") { _leaving = true; AskFor(Ask.FileName, _name); }
                return;
            }
            if (key is not ("\r" or "\n"))
            {
                if (key is "\x7f" or "\b") _answer.Length = Math.Max(0, _answer.Length - 1);
                else if (!key.Any(char.IsControl)) _answer.Append(key);
                return;
            }
            var (asked, text, leaving) = (_ask, _answer.ToString(), _leaving);
            (_ask, _leaving) = (Ask.Nothing, false);
            if (asked == Ask.Word) Find(text);
            else if (Save(text) && leaving) Leave();
        }

        /// <summary>Puts the cursor on the next place with the word, going back to the top after the last line.</summary>
        private void Find(string wanted)
        {
            if (wanted.Length == 0) { _status = "[ Cancelled ]"; return; }
            for (var step = 0; step <= _lines.Count; step++)
            {
                var row = (_row + step) % _lines.Count;
                var from = step == 0 ? Math.Min(_column + 1, _lines[row].Length) : 0;
                var at = _lines[row].ToString().IndexOf(wanted, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                (_row, _column) = (row, at);
                return;
            }
            _status = $"[ \"{wanted}\" not found ]";
        }

        private void Cut(bool another)
        {
            if (!another) _cut.Clear();
            _cutting = true;
            if (_row == _lines.Count - 1) return;
            _cut.Add(_lines[_row].ToString());
            _lines.RemoveAt(_row);
            _column = 0;
            _dirty = true;
        }

        private void Paste()
        {
            if (_cut.Count == 0) return;
            _lines.InsertRange(_row, _cut.Select(text => new StringBuilder(text)));
            _row += _cut.Count;
            _column = 0;
            _dirty = true;
        }

        private void JoinNext()
        {
            _lines[_row].Append(_lines[_row + 1]);
            _lines.RemoveAt(_row + 1);
            _dirty = true;
        }

        private void KeepLastLineEmpty()
        {
            if (_lines[^1].Length > 0) _lines.Add(new StringBuilder());
        }

        private bool Save(string name)
        {
            if (name.Length == 0) { _status = "[ Cancelled ]"; return false; }
            string? error = null;
            var (path, text) = (_terminal._commands.Full(name), string.Join('\n', _lines));
            _terminal.Watch($"nano {path}", () => error = _save is null ? _terminal._commands.Write(path, text, _user) : _save(text));
            _terminal._changed?.Invoke();
            _status = error is null ? Counted("Wrote") : $"[ Error writing {name}: {error} ]";
            if (error is null) (_name, _dirty) = (name, false);
            return error is null;
        }

        private void Leave()
        {
            _terminal._nano = null;
            _terminal._output("\x1b[?1049l" + _terminal.Prompt());
        }

        private string Counted(string did) => $"[ {did} {_lines.Count - 1} line{(_lines.Count == 2 ? "" : "s")} ]";

        public void Draw()
        {
            var height = Math.Max(3, _terminal._rows - 3);
            var width = Math.Max(20, _terminal._columns);
            if (_row < _top) _top = _row;
            if (_row >= _top + height) _top = _row - height + 1;
            var left = Math.Max(0, _column - width + 1);
            var screen = new StringBuilder("\x1b[?1049h\x1b[2J\x1b[H");
            screen.Append(Reversed(Title(width))).Append("\r\n");
            foreach (var line in _lines.Skip(_top).Take(height))
            {
                var text = line.ToString();
                if (text.Length > left) screen.Append(text.AsSpan(left, Math.Min(width, text.Length - left)));
                screen.Append("\r\n");
            }
            var question = _ask switch
            {
                Ask.Word => $"Search: {_answer}",
                Ask.FileName => $"File Name to Write: {_answer}",
                Ask.SaveFirst => "Save modified buffer? ",
                _ => "",
            };
            var start = _ask == Ask.Nothing ? Math.Max(1, (width - _status.Length) / 2 + 1) : 1;
            var bottom = _ask == Ask.Nothing ? _status : question.PadRight(width);
            screen.Append($"\x1b[{height + 2};{start}H{(bottom.Length > 0 ? Reversed(bottom) : "")}");
            screen.Append($"\x1b[{height + 3};1H{Keys()}");
            screen.Append(_ask == Ask.Nothing ? $"\x1b[{_row - _top + 2};{_column - left + 1}H" : $"\x1b[{height + 2};{Math.Min(question.Length + 1, width)}H");
            _terminal._output(screen.ToString());
        }

        /// <summary>The top line: which nano this is, the file, and whether it holds changes that are not saved.</summary>
        private string Title(int width)
        {
            var version = width < 50 ? "" : _terminal._machine.IsRhcsa ? "  GNU nano 8.1" : "  GNU nano 7.2";
            var state = _dirty ? "  Modified" : "";
            var room = width - version.Length - state.Length - 2;
            var name = _name.Length > room ? "..." + _name[^(room - 3)..] : _name;
            var gap = Math.Max(2, (width - name.Length) / 2 - version.Length);
            if (version.Length + gap + name.Length + state.Length > width) gap = 2;
            return (version + new string(' ', gap) + name).PadRight(width - state.Length) + state;
        }

        private string Keys()
        {
            static string Key(string key, string does) => $"{Reversed(key)} {does}  ";
            return _ask switch
            {
                Ask.SaveFirst => Key(" Y", "Yes") + Key(" N", "No") + Key("^C", "Cancel"),
                Ask.Word or Ask.FileName => Key("^C", "Cancel"),
                _ => Key("^O", "Write Out") + Key(_terminal._machine.IsRhcsa ? "^F" : "^W", "Where Is") + Key("^K", "Cut") + Key("^U", "Paste") + Key("^X", "Exit"),
            };
        }

        private static string Reversed(string text) => $"\x1b[7m{text}\x1b[0m";
    }
}
