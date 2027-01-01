using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

public sealed partial class SimTerminal
{
    private Vim? _vim;

    // "vi FILE", "vim FILE" and "sudo vim +3 FILE". False when the line is something else.
    private bool OpenVim(string[] words, bool sudo)
    {
        if (words.Length == 0 || words[0] is not ("vi" or "vim")) return false;
        var line = 0;
        var rest = words[1..].ToList();
        if (rest is [['+', .. var at], ..] && int.TryParse(at, out line)) rest.RemoveAt(0);
        // Anything with options, several files or a pipe goes to the shell, which says what it cannot do.
        if (rest.Count != 1 || rest[0].StartsWith('-') || rest[0].IndexOfAny(['|', ';', '&', '>', '<', '*', '$']) >= 0) return false;
        var user = sudo ? "root" : _commands.User;
        var path = _commands.Full(rest[0]);
        var (content, error) = _commands.Read(path, user);
        if (error is not null and not "No such file or directory")
        {
            _output($"\"{rest[0]}\" {(error == "Is a directory" ? "is a directory: the practice editor opens files" : "[Permission Denied]")}\r\n{Prompt()}");
            return true;
        }
        _vim = new Vim(this, rest[0], path, user, content, error is not null);
        _vim.Go(line);
        _vim.Draw();
        return true;
    }

    // The editor visudo, vipw and crontab -e open: vi, as on Rocky Linux, or nano when it was asked for. "save" keeps the text.
    private void OpenEditor(string path, string user, string? content, Func<string, string?> save, bool nano, int line = 0)
    {
        if (nano)
        {
            _nano = new Nano(this, path, user, content ?? "", save);
            _nano.Go(line);
            _nano.Draw();
            return;
        }
        _vim = new Vim(this, path, path, user, content, isNew: false, save);
        _vim.Go(line);
        _vim.Draw();
    }

    /// <summary>The everyday part of vim: normal, insert and command-line modes.</summary>
    private sealed class Vim
    {
        private enum Mode { Normal, Insert, Command }

        private readonly SimTerminal _terminal;
        private readonly string _name, _path, _user;
        // Set when a command waits for the text, such as visudo: it checks it and puts it in place.
        private readonly Func<string, string?>? _save;
        private List<string> _lines;
        private int _row, _column, _top;
        private Mode _mode;
        private bool _dirty, _numbers, _readOnly;
        private string _message, _typed = "", _count = "", _pending = "", _search = "";
        private bool _searchBack;

        // What y and d took, and whether it was whole lines.
        private (string Text, bool Lines) _register = ("", false);
        private readonly Stack<(List<string> Lines, int Row, int Column)> _undo = new(), _redo = new();

        // The keys of the last change, which "." types again.
        private List<string> _last = [], _recording = [];
        private bool _changedNow, _replaying;

        public Vim(SimTerminal terminal, string name, string path, string user, string? content, bool isNew, Func<string, string?>? save = null)
        {
            _save = save;
            (_terminal, _name, _path, _user) = (terminal, name, path, user);
            var text = content ?? "";
            _lines = [.. (text.EndsWith('\n') ? text[..^1] : text).Split('\n')];
            var machine = terminal._commands.Machine;
            var file = machine.Files.GetValueOrDefault(terminal._commands.Follow(path));
            _readOnly = save is null && file is not null && !machine.Allows(file, user, 2);
            _message = isNew ? $"\"{name}\" [New]" : $"\"{name}\"{(_readOnly ? " [readonly]" : "")} {(text.Length == 0 ? 0 : _lines.Count)}L, {Encoding.UTF8.GetByteCount(text)}B";
        }

        public void Go(int line)
        {
            if (line <= 0) return;
            _row = Math.Clamp(line - 1, 0, _lines.Count - 1);
            _column = FirstWordAt(_lines[_row]);
        }

        private string Line => _lines[_row];

        private static int FirstWordAt(string line)
        {
            var at = line.Length - line.TrimStart().Length;
            return at == line.Length ? 0 : at;
        }

        // Before a change: remembered for "u".
        private void Keep()
        {
            _undo.Push(([.. _lines], _row, _column));
            _redo.Clear();
            _dirty = true;
            _changedNow = true;
            if (_readOnly) _message = "W10: Warning: Changing a readonly file";
        }

        public void Key(string key)
        {
            var wasNormal = _mode == Mode.Normal && _pending.Length == 0 && _count.Length == 0;
            if (wasNormal && !_replaying) (_recording, _changedNow) = ([], false);
            if (!_replaying && key != ".") _recording.Add(key);
            if (_mode == Mode.Insert) Insert(key);
            else if (_mode == Mode.Command) CommandLine(key);
            else Normal(key);
            if (_terminal._vim != this) return;
            if (!_replaying && _changedNow && _mode == Mode.Normal && _pending.Length == 0) (_last, _changedNow) = ([.. _recording], false);
            _row = Math.Clamp(_row, 0, _lines.Count - 1);
            // In normal mode the cursor stands on a character, not after the last one.
            _column = Math.Clamp(_column, 0, Math.Max(0, Line.Length - (_mode == Mode.Insert ? 0 : 1)));
            if (!_replaying) Draw();
        }

        private void Insert(string key)
        {
            switch (key)
            {
                case "\x1b" or "\x03":
                    _mode = Mode.Normal;
                    _column--;
                    _message = "";
                    break;
                case "\r" or "\n":
                    var rest = Line[_column..];
                    var indent = Line[..(Line.Length - Line.TrimStart().Length)];
                    if (indent.Length > _column) indent = indent[.._column];
                    _lines[_row] = Line[.._column];
                    _lines.Insert(++_row, indent + rest);
                    _column = indent.Length;
                    break;
                case "\x7f" or "\b":
                    if (_column > 0) _lines[_row] = Line.Remove(--_column, 1);
                    else if (_row > 0)
                    {
                        _column = _lines[_row - 1].Length;
                        _lines[_row - 1] += Line;
                        _lines.RemoveAt(_row--);
                    }
                    break;
                case "\x1b[3~": if (_column < Line.Length) _lines[_row] = Line.Remove(_column, 1); break;
                case "\x1b[A": _row = Math.Max(0, _row - 1); _column = Math.Min(_column, Line.Length); break;
                case "\x1b[B": _row = Math.Min(_lines.Count - 1, _row + 1); _column = Math.Min(_column, Line.Length); break;
                case "\x1b[D": _column = Math.Max(0, _column - 1); break;
                case "\x1b[C": _column = Math.Min(Line.Length, _column + 1); break;
                case "\x1b[H": _column = 0; break;
                case "\x1b[F": _column = Line.Length; break;
                default:
                    if (key == "\t" || (key.Length == 1 && !char.IsControl(key[0])))
                    {
                        if (_lines.Count < 20000 && Line.Length < 4000) _lines[_row] = Line.Insert(_column++, key);
                    }
                    break;
            }
        }

        private void StartInsert()
        {
            _mode = Mode.Insert;
            _message = "-- INSERT --";
        }

        // Where a motion goes, or null when the keys are not a motion.
        private (int Row, int Column, bool Lines, bool Includes)? Motion(string key, int times, bool counted)
        {
            var (row, column) = (_row, _column);
            static int Kind(char c) => char.IsWhiteSpace(c) ? 0 : char.IsLetterOrDigit(c) || c == '_' ? 1 : 2;
            switch (key)
            {
                case "h" or "\x1b[D" or "\x7f" or "\b": return (row, Math.Max(0, column - times), false, false);
                case "l" or "\x1b[C" or " ": return (row, Math.Min(Line.Length, column + times), false, false);
                case "j" or "\x1b[B": return (Math.Min(_lines.Count - 1, row + times), column, true, true);
                case "k" or "\x1b[A": return (Math.Max(0, row - times), column, true, true);
                case "0" or "\x1b[H": return (row, 0, false, false);
                case "^": return (row, FirstWordAt(Line), false, false);
                case "$" or "\x1b[F": return (Math.Min(_lines.Count - 1, row + times - 1), int.MaxValue, false, true);
                case "G" or "gg":
                    var target = counted ? Math.Min(times, _lines.Count) - 1 : key == "G" ? _lines.Count - 1 : 0;
                    return (target, FirstWordAt(_lines[target]), true, true);
                case "w":
                    for (var n = 0; n < times; n++)
                    {
                        var line = _lines[row];
                        if (column < line.Length)
                        {
                            var kind = Kind(line[column]);
                            while (column < line.Length && kind != 0 && Kind(line[column]) == kind) column++;
                            while (column < line.Length && Kind(line[column]) == 0) column++;
                        }
                        if (column >= line.Length && row < _lines.Count - 1) (row, column) = (row + 1, FirstWordAt(_lines[row + 1]));
                    }
                    return (row, column, false, false);
                case "b":
                    for (var n = 0; n < times; n++)
                    {
                        if (column == 0 && row > 0) column = _lines[--row].Length;
                        var line = _lines[row];
                        while (column > 0 && Kind(line[column - 1]) == 0) column--;
                        if (column > 0)
                        {
                            var kind = Kind(line[column - 1]);
                            while (column > 0 && Kind(line[column - 1]) == kind) column--;
                        }
                    }
                    return (row, column, false, false);
                case "e":
                    for (var n = 0; n < times; n++)
                    {
                        var line = _lines[row];
                        var at = column + 1;
                        while (at < line.Length && Kind(line[at]) == 0) at++;
                        if (at >= line.Length) break;
                        var kind = Kind(line[at]);
                        while (at + 1 < line.Length && Kind(line[at + 1]) == kind) at++;
                        column = at;
                    }
                    return (row, column, false, true);
                default: return null;
            }
        }

        private void Normal(string key)
        {
            if (_pending == "r")
            {
                _pending = "";
                if (key.Length == 1 && !char.IsControl(key[0]) && _column < Line.Length)
                {
                    Keep();
                    _lines[_row] = Line.Remove(_column, 1).Insert(_column, key);
                }
                return;
            }
            if (key.Length == 1 && char.IsAsciiDigit(key[0]) && (key != "0" || _count.Length > 0))
            {
                if (_count.Length < 6) _count += key;
                return;
            }
            var counted = _count.Length > 0;
            var times = counted ? int.Parse(_count, CultureInfo.InvariantCulture) : 1;
            if (key == "\x1b" || key == "\x03")
            {
                (_pending, _count, _message) = ("", "", key == "\x03" ? "Type  :qa  and press <Enter> to exit Vim" : "");
                return;
            }
            if (_pending == "g")
            {
                _pending = "";
                if (key == "g") Move(Motion("gg", times, counted));
                _count = "";
                return;
            }
            if (_pending == "Z")
            {
                (_pending, _count) = ("", "");
                if (key == "Z") { if (!_dirty || Save(_path, false)) Leave(); }
                else if (key == "Q") Leave();
                return;
            }
            if (_pending is "d" or "c" or "y" or "dg" or "yg" or "cg")
            {
                Operate(key, times, counted);
                return;
            }
            if (key is "d" or "c" or "y" or "r" or "g" or "Z")
            {
                _pending = key;
                return;
            }
            _count = "";
            _message = "";
            if (Motion(key, times, counted) is { } motion) { Move(motion); return; }
            switch (key)
            {
                case "\r" or "\n": _row = Math.Min(_lines.Count - 1, _row + times); _column = FirstWordAt(Line); break;
                case "i": Keep(); StartInsert(); break;
                case "I": Keep(); _column = FirstWordAt(Line); StartInsert(); break;
                case "a": Keep(); _column = Math.Min(Line.Length, _column + 1); StartInsert(); break;
                case "A": Keep(); _column = Line.Length; StartInsert(); break;
                case "o" or "O":
                    Keep();
                    var indent = Line[..(Line.Length - Line.TrimStart().Length)];
                    _lines.Insert(key == "o" ? ++_row : _row, indent);
                    _column = indent.Length;
                    StartInsert();
                    break;
                case "x" or "\x1b[3~" or "s":
                    if (Line.Length == 0) { if (key == "s") { Keep(); StartInsert(); } break; }
                    Keep();
                    var gone = Math.Min(times, Line.Length - _column);
                    _register = (Line.Substring(_column, gone), false);
                    _lines[_row] = Line.Remove(_column, gone);
                    if (key == "s") StartInsert();
                    break;
                case "X":
                    if (_column > 0) { Keep(); _lines[_row] = Line.Remove(--_column, 1); }
                    break;
                case "D" or "C":
                    Keep();
                    _register = (Line[_column..], false);
                    _lines[_row] = Line[.._column];
                    if (key == "C") StartInsert();
                    break;
                case "S": _pending = "c"; Operate("c", times, counted); break;
                case "Y": _pending = "y"; Operate("y", times, counted); break;
                case "J":
                    if (_row >= _lines.Count - 1) break;
                    Keep();
                    _column = Line.Length;
                    _lines[_row] = Line + (Line.Length == 0 || Line.EndsWith(' ') ? "" : " ") + _lines[_row + 1].TrimStart();
                    _lines.RemoveAt(_row + 1);
                    break;
                case "~":
                    if (_column >= Line.Length) break;
                    Keep();
                    var letter = Line[_column];
                    _lines[_row] = Line.Remove(_column, 1).Insert(_column, (char.IsUpper(letter) ? char.ToLowerInvariant(letter) : char.ToUpperInvariant(letter)).ToString());
                    _column++;
                    break;
                case "p" or "P":
                    if (_register.Text.Length == 0 && !_register.Lines) break;
                    Keep();
                    if (_register.Lines)
                    {
                        var added = Enumerable.Range(0, Math.Min(times, 1000)).SelectMany(_ => _register.Text.Split('\n')).ToList();
                        var at = key == "p" ? _row + 1 : _row;
                        _lines.InsertRange(at, added);
                        _row = at;
                        _column = FirstWordAt(Line);
                    }
                    else
                    {
                        var at = key == "p" && Line.Length > 0 ? _column + 1 : _column;
                        var parts = (Line[..at] + _register.Text + Line[at..]).Split('\n');
                        _lines.RemoveAt(_row);
                        _lines.InsertRange(_row, parts);
                        _column = at + _register.Text.Length - 1;
                    }
                    break;
                case "u": Swap(_undo, _redo, "Already at oldest change"); break;
                case "\x12": Swap(_redo, _undo, "Already at newest change"); break;
                case ".":
                    if (_replaying || _last.Count == 0) break;
                    _replaying = true;
                    foreach (var again in _last) Key(again);
                    _replaying = false;
                    break;
                case ":" or "/" or "?": _mode = Mode.Command; _typed = key; break;
                case "n" or "N": Find(_searchBack ^ (key == "N")); break;
                case "\x06" or "\x1b[6~": _row = Math.Min(_lines.Count - 1, _row + Height); break;
                case "\x02" or "\x1b[5~": _row = Math.Max(0, _row - Height); break;
                case "\x04": _row = Math.Min(_lines.Count - 1, _row + Height / 2); break;
                case "\x15": _row = Math.Max(0, _row - Height / 2); break;
                case "v" or "V" or "\x16": _message = "The practice editor has no visual mode. Use a count: 3dd, 3yy."; break;
                default: break;
            }
        }

        private void Move((int Row, int Column, bool Lines, bool Includes)? to)
        {
            if (to is not { } motion) return;
            (_row, _column) = (motion.Row, motion.Column);
        }

        // d, c and y with the motion that follows them.
        private void Operate(string key, int times, bool counted)
        {
            var verb = _pending[0];
            if (key == "g" && _pending.Length == 1) { _pending += "g"; return; }
            var named = _pending.Length == 2 && key == "g" ? "gg" : key;
            _pending = "";
            _count = "";
            (int Row, int Column, bool Lines, bool Includes) motion;
            if (named == verb.ToString()) motion = (Math.Min(_lines.Count - 1, _row + times - 1), 0, true, true);
            // As in vim, "cw" changes to the end of the word and leaves the space.
            else if (Motion(verb == 'c' && named == "w" ? "e" : named, times, counted) is { } found) motion = found;
            else return;
            if (verb != 'y') Keep();
            if (motion.Lines)
            {
                var (first, last) = (Math.Min(_row, motion.Row), Math.Max(_row, motion.Row));
                var taken = _lines.GetRange(first, last - first + 1);
                _register = (string.Join('\n', taken), true);
                if (verb == 'y')
                {
                    _row = first;
                    if (taken.Count > 2) _message = $"{taken.Count} lines yanked";
                    return;
                }
                _lines.RemoveRange(first, taken.Count);
                _row = first;
                if (verb == 'c') { _lines.Insert(first, ""); _column = 0; StartInsert(); return; }
                if (_lines.Count == 0) _lines.Add("");
                _row = Math.Min(_row, _lines.Count - 1);
                _column = FirstWordAt(Line);
                if (taken.Count > 2) _message = $"{taken.Count} fewer lines";
                return;
            }
            // Characters: a word at the end of a line stays on its line.
            var end = motion.Row > _row ? Line.Length : Math.Min(Line.Length, motion.Column == int.MaxValue ? Line.Length : motion.Column + (motion.Includes ? 1 : 0));
            var start = motion.Row < _row ? 0 : Math.Min(_column, motion.Row == _row ? motion.Column : _column);
            if (motion.Row == _row && motion.Column < _column) end = _column;
            end = Math.Max(start, end);
            _register = (Line[start..end], false);
            if (verb != 'y') _lines[_row] = Line.Remove(start, end - start);
            _column = start;
            if (verb == 'c') StartInsert();
        }

        private void Swap(Stack<(List<string> Lines, int Row, int Column)> from, Stack<(List<string> Lines, int Row, int Column)> to, string none)
        {
            if (from.Count == 0) { _message = none; return; }
            to.Push(([.. _lines], _row, _column));
            (_lines, _row, _column) = from.Pop();
            _dirty = _undo.Count > 0;
        }

        private void CommandLine(string key)
        {
            switch (key)
            {
                case "\x1b" or "\x03": _mode = Mode.Normal; _message = ""; break;
                case "\x7f" or "\b":
                    _typed = _typed[..^1];
                    if (_typed.Length == 0) _mode = Mode.Normal;
                    break;
                case "\r" or "\n":
                    _mode = Mode.Normal;
                    _message = "";
                    if (_typed[0] == ':') Run(_typed[1..].Trim());
                    else
                    {
                        if (_typed.Length > 1) _search = _typed[1..];
                        _searchBack = _typed[0] == '?';
                        Find(_searchBack);
                    }
                    break;
                default:
                    if (key.Length == 1 && !char.IsControl(key[0]) && _typed.Length < 500) _typed += key;
                    break;
            }
        }

        // A pattern as vim reads it, near enough: + ? | ( ) { are themselves unless a backslash stands before them.
        private static Regex? Pattern(string vim, bool anyCase)
        {
            var text = new StringBuilder();
            for (var i = 0; i < vim.Length; i++)
            {
                var c = vim[i];
                if (c == '\\' && i + 1 < vim.Length)
                {
                    var next = vim[++i];
                    text.Append(next is '+' or '?' or '|' or '(' or ')' or '{' ? next.ToString() : next is '<' or '>' ? @"\b" : "\\" + next);
                }
                else text.Append(c is '+' or '?' or '|' or '(' or ')' or '{' or '}' ? "\\" + c : c.ToString());
            }
            try { return new(text.ToString(), anyCase ? RegexOptions.IgnoreCase : RegexOptions.None, SimMachine.LongestMatch); }
            catch (ArgumentException) { return null; }
        }

        private void Find(bool backwards)
        {
            if (_search.Length == 0 || Pattern(_search, false) is not { } wanted) { _message = "E35: No previous regular expression"; return; }
            for (var step = 0; step <= _lines.Count; step++)
            {
                var row = ((_row + (backwards ? -step : step)) % _lines.Count + _lines.Count) % _lines.Count;
                var hits = wanted.Matches(_lines[row]).Select(m => m.Index)
                    .Where(at => step > 0 || (backwards ? at < _column : at > _column)).ToList();
                if (hits.Count == 0) continue;
                (_row, _column) = (row, backwards ? hits[^1] : hits[0]);
                _message = (backwards ? "?" : "/") + _search;
                return;
            }
            _message = $"E486: Pattern not found: {_search}";
        }

        private void Run(string command)
        {
            if (command.Length == 0) return;
            if (int.TryParse(command, out var line)) { Go(line); return; }
            if (command == "$") { Go(_lines.Count); return; }
            // :s and :d, with a range in front.
            var range = Regex.Match(command, @"\A(%|(\d+|\.|\$)(,(\d+|\.|\$))?)?\s*(s(?=\W)|d\z)(.*)\z");
            if (range.Success)
            {
                int At(string text, int otherwise) => text == "." ? _row : text == "$" ? _lines.Count - 1
                    : int.TryParse(text, out var n) ? Math.Clamp(n - 1, 0, _lines.Count - 1) : otherwise;
                var first = range.Groups[1].Value == "%" ? 0 : At(range.Groups[2].Value, _row);
                var last = range.Groups[1].Value == "%" ? _lines.Count - 1 : At(range.Groups[4].Value, first);
                if (last < first) (first, last) = (last, first);
                if (range.Groups[5].Value == "d")
                {
                    Keep();
                    _register = (string.Join('\n', _lines.GetRange(first, last - first + 1)), true);
                    _lines.RemoveRange(first, last - first + 1);
                    if (_lines.Count == 0) _lines.Add("");
                    _row = Math.Min(first, _lines.Count - 1);
                    return;
                }
                Substitute(range.Groups[6].Value, first, last);
                return;
            }
            var words = command.Split(' ', 2, StringSplitOptions.TrimEntries);
            var verb = words[0];
            var argument = words.Length > 1 ? words[1] : "";
            switch (verb)
            {
                case "q" or "quit" or "qa" or "qall":
                    if (_dirty) _message = "E37: No write since last change (add ! to override)";
                    else Leave();
                    break;
                case "q!" or "quit!" or "qa!" or "cq": Leave(); break;
                case "w" or "write" or "w!": Save(argument.Length > 0 ? _terminal._commands.Full(argument) : _path, verb == "w!"); break;
                case "wq" or "wq!" or "x" or "x!" or "xit" or "wqa" or "xa":
                    if ((verb.StartsWith('x') && !_dirty) || Save(_path, verb.EndsWith('!'))) Leave();
                    break;
                case "set" or "se":
                    if (argument is "nu" or "number") _numbers = true;
                    else if (argument is "nonu" or "nonumber") _numbers = false;
                    else if (argument is not ("paste" or "nopaste" or "ai" or "autoindent" or "et" or "expandtab" or "ts=4" or "sw=4" or "ts=2" or "sw=2"))
                        _message = $"E518: Unknown option: {argument}";
                    break;
                case "syntax" or "noh" or "nohlsearch": break;
                case "e!":
                    var (again, _) = _terminal._commands.Read(_path, _user);
                    Keep();
                    _lines = [.. (again ?? "").TrimEnd('\n').Split('\n')];
                    _dirty = false;
                    break;
                case "r" or "read":
                    var (content, error) = _terminal._commands.Read(_terminal._commands.Full(argument), _user);
                    if (error is not null) { _message = $"E484: Can't open file {argument}"; break; }
                    Keep();
                    _lines.InsertRange(_row + 1, content!.TrimEnd('\n').Split('\n'));
                    _row++;
                    break;
                case "help" or "h": _message = "Esc, then :wq saves and quits, :q! quits without saving. i types, x deletes, dd cuts a line, u undoes."; break;
                default:
                    _message = verb.StartsWith('!') ? "The practice editor cannot run commands. Leave it first." : $"E492: Not an editor command: {command}";
                    break;
            }
        }

        private void Substitute(string rest, int first, int last)
        {
            var mark = rest[0];
            var parts = new List<string> { "" };
            for (var i = 1; i < rest.Length; i++)
            {
                if (rest[i] == '\\' && i + 1 < rest.Length) parts[^1] += rest[i + 1] == mark ? rest[++i].ToString() : "\\" + rest[++i];
                else if (rest[i] == mark) parts.Add("");
                else parts[^1] += rest[i];
            }
            var flags = parts.Count > 2 ? parts[2] : "";
            var wanted = parts[0].Length > 0 ? parts[0] : _search;
            if (wanted.Length == 0 || Pattern(wanted, flags.Contains('i')) is not { } pattern) { _message = "E35: No previous regular expression"; return; }
            _search = wanted;
            // & is what was matched and \1 the first group.
            var with = Regex.Replace((parts.Count > 1 ? parts[1] : "").Replace("$", "$$", StringComparison.Ordinal), @"\\(\d)|\\&|&",
                m => m.Value == "&" ? "$0" : m.Value == "\\&" ? "&" : "${" + m.Groups[1].Value + "}");
            var count = 0;
            var changed = 0;
            var before = new List<string>(_lines);
            for (var row = first; row <= last; row++)
            {
                var found = pattern.Matches(_lines[row]).Count;
                if (found == 0) continue;
                _lines[row] = pattern.Replace(_lines[row], with, flags.Contains('g') ? -1 : 1);
                count += flags.Contains('g') ? found : 1;
                changed++;
                _row = row;
            }
            if (count == 0) { _message = $"E486: Pattern not found: {wanted}"; return; }
            _undo.Push((before, _row, _column));
            _redo.Clear();
            _dirty = _changedNow = true;
            _column = FirstWordAt(Line);
            if (count > 2) _message = $"{count} substitutions on {changed} line{(changed == 1 ? "" : "s")}";
        }

        private bool Save(string path, bool forced)
        {
            if (_readOnly && !forced && path == _path) { _message = "E45: 'readonly' option is set (add ! to override)"; return false; }
            var text = _lines is [""] ? "" : string.Join('\n', _lines) + "\n";
            string? error = null;
            var checkedByCommand = _save is not null && path == _path;
            _terminal.Watch($"vim {path}", () => error = checkedByCommand ? _save!(text) : _terminal._commands.Write(path, text, _user));
            _terminal._changed?.Invoke();
            // A command that checks the text says why it will not have it.
            if (error is not null) { _message = checkedByCommand ? error.Replace('\n', ' ') : $"\"{_name}\" E212: Can't open file for writing ({error})"; return false; }
            if (path == _path) _dirty = false;
            _message = $"\"{(path == _path ? _name : path)}\" {(text.Length == 0 ? 0 : _lines.Count)}L, {Encoding.UTF8.GetByteCount(text)}B written";
            return true;
        }

        private void Leave()
        {
            _terminal._vim = null;
            _terminal._output("\x1b[?1049l" + _terminal.Prompt());
        }

        private int Height => Math.Max(3, _terminal._rows - 1);

        public void Draw()
        {
            var height = Height;
            var width = Math.Max(20, _terminal._columns);
            var margin = _numbers ? 4 : 0;
            if (_row < _top) _top = _row;
            if (_row >= _top + height) _top = _row - height + 1;
            static string Spread(string text) => text.Replace("\t", "        ", StringComparison.Ordinal);
            var cursor = Spread(Line[..Math.Min(_column, Line.Length)]).Length;
            var left = Math.Max(0, cursor - (width - margin) + 1);
            var screen = new StringBuilder("\x1b[?1049h\x1b[2J\x1b[H");
            for (var i = 0; i < height; i++)
            {
                var row = _top + i;
                if (row < _lines.Count)
                {
                    if (_numbers) screen.Append(CultureInfo.InvariantCulture, $"\x1b[33m{row + 1,3}\x1b[0m ");
                    var text = Spread(_lines[row]);
                    if (text.Length > left) screen.Append(text.AsSpan(left, Math.Min(width - margin, text.Length - left)));
                }
                else screen.Append("\x1b[34m~\x1b[0m");
                screen.Append("\r\n");
            }
            var bottom = _mode == Mode.Command ? _typed : _message;
            if (bottom.Length > width - 14) bottom = bottom[..(width - 14)];
            screen.Append(bottom);
            if (_mode != Mode.Command)
            {
                screen.Append(CultureInfo.InvariantCulture, $"\x1b[{height + 1};{width - 12}H{_row + 1},{_column + 1}");
                screen.Append(CultureInfo.InvariantCulture, $"\x1b[{_row - _top + 1};{cursor - left + margin + 1}H");
            }
            _terminal._output(screen.ToString());
        }
    }
}
