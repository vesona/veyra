using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

public sealed partial class SimTerminal
{
    private Pager? _pager;

    // Shows the page a command asked for. False when it asked for none.
    private bool ShowPage(string said)
    {
        if (_commands.TakePage() is not { } page) return false;
        _output(said);
        _pager = new Pager(this, page);
        _pager.Draw();
        return true;
    }

    /// <summary>
    /// Reads a long text a screen at a time, as less does under man: space and b, the arrows, g and G, / and ? to search,
    /// n and N for the next match, h for the keys and q to leave.
    /// </summary>
    private sealed class Pager
    {
        private const string Keys = """
            SUMMARY OF LESS COMMANDS

            q                      Exit.
            e  j  Enter  Down      Forward one line.
            y  k  Up               Backward one line.
            f  Space  PageDown     Forward one window.
            b  PageUp              Backward one window.
            d  u                   Forward or backward half a window.
            g  G                   Go to the first or the last line. A number first goes to that line.
            /pattern               Search forward for the pattern.
            ?pattern               Search backward for the pattern.
            n  N                   Repeat the search, or repeat it the other way.
            h                      Display this help.

            Press q to return to the page.
            """;

        private readonly SimTerminal _terminal;
        private readonly SimCommands.PagerPage _page;
        private List<string> _lines = [];
        private int _width, _top, _number;
        private bool _help, _opened;
        private Regex? _search;
        private bool _searchBackward;
        private StringBuilder? _typing;
        private bool _typingBackward;
        private string _message = "";

        public Pager(SimTerminal terminal, SimCommands.PagerPage page)
        {
            (_terminal, _page) = (terminal, page);
            Wrap();
        }

        private int Height => Math.Max(2, _terminal._rows - 1);

        private int Last => Math.Max(0, _lines.Count - Height);

        // Long lines are folded to the window, keeping their marks for bold and underline.
        private void Wrap()
        {
            _width = Math.Max(20, _terminal._columns);
            var text = _help ? Keys : _page.Text;
            _lines = [];
            foreach (var line in text.Replace("\t", "        ").Replace("\x1b", "").TrimEnd('\n').Split('\n'))
            {
                var part = new StringBuilder();
                var shown = 0;
                var mark = '\x03';
                foreach (var c in line)
                {
                    if (c is '\x01' or '\x02' or '\x03') { mark = c; part.Append(c); continue; }
                    if (shown == _width)
                    {
                        _lines.Add(part.ToString());
                        part.Clear();
                        if (mark != '\x03') part.Append(mark);
                        shown = 0;
                    }
                    part.Append(c);
                    shown++;
                }
                _lines.Add(part.ToString());
            }
        }

        public void Key(string key)
        {
            _message = "";
            if (_typing is not null) { Type(key); return; }
            if (key.Length == 1 && char.IsAsciiDigit(key[0]))
            {
                _number = Math.Min(_number * 10 + (key[0] - '0'), 1_000_000);
                Draw();
                return;
            }
            var count = _number;
            _number = 0;
            switch (key)
            {
                case "q" or "Q":
                    if (!_help) { Leave(); return; }
                    _help = false;
                    Wrap();
                    _top = 0;
                    break;
                case "h" or "H": _help = true; Wrap(); _top = 0; break;
                case " " or "f" or "\x06" or "\x1b[6~": Move(count > 0 ? count : Height); break;
                case "b" or "\x02" or "\x1b[5~": Move(-(count > 0 ? count : Height)); break;
                case "d" or "\x04": Move(Height / 2); break;
                case "u" or "\x15": Move(-Height / 2); break;
                case "e" or "j" or "\r" or "\n" or "\x1b[B": Move(Math.Max(1, count)); break;
                case "y" or "k" or "\x1b[A": Move(-Math.Max(1, count)); break;
                case "g" or "<" or "\x1b[H": _top = Math.Clamp(count - 1, 0, Math.Max(0, _lines.Count - 1)); break;
                case "G" or ">" or "\x1b[F": _top = count > 0 ? Math.Clamp(count - 1, 0, Math.Max(0, _lines.Count - 1)) : Last; break;
                case "/" or "?": _typing = new StringBuilder(); _typingBackward = key == "?"; break;
                case "n": Search(_searchBackward, again: true); break;
                case "N": Search(!_searchBackward, again: true); break;
            }
            Draw();
        }

        private void Type(string key)
        {
            var typing = _typing!;
            switch (key)
            {
                case "\r" or "\n":
                    _typing = null;
                    if (typing.Length > 0)
                    {
                        // Under man, a search in small letters finds capitals too. A plain less does not.
                        var typed = typing.ToString();
                        _search = SimCommands.Pattern(typed, _page.Manual is not null && !typed.Any(char.IsUpper));
                        _searchBackward = _typingBackward;
                        Search(_searchBackward, again: false);
                    }
                    else Search(_typingBackward, again: true);
                    break;
                case "\x03" or "\x1b": _typing = null; break;
                case "\x7f" or "\b":
                    if (typing.Length == 0) _typing = null;
                    else typing.Length--;
                    break;
                default:
                    if (key.Length == 1 && !char.IsControl(key[0]) && typing.Length < 200) typing.Append(key);
                    break;
            }
            Draw();
        }

        private bool Found(int line)
        {
            try { return _search!.IsMatch(SimCommands.Plain(_lines[line])); }
            catch (RegexMatchTimeoutException) { return false; }
        }

        // The line with the next match becomes the top line.
        private void Search(bool backward, bool again)
        {
            if (_search is null) { _message = "No previous regular expression"; return; }
            var step = backward ? -1 : 1;
            for (var line = again || backward ? _top + step : _top; line >= 0 && line < _lines.Count; line += step)
                if (Found(line)) { _top = line; return; }
            _message = "Pattern not found";
        }

        private void Move(int lines) => _top = Math.Clamp(_top + lines, 0, Math.Max(_top, Last));

        private string Shown(int line)
        {
            var text = _lines[line];
            if (_search is not null && Found(line))
            {
                var plain = SimCommands.Plain(text);
                return _search.Replace(plain, m => m.Length == 0 ? "" : $"\x1b[7m{m.Value}\x1b[0m");
            }
            return text.Replace("\x01", "\x1b[1m").Replace("\x02", "\x1b[4m").Replace("\x03", "\x1b[0m") + "\x1b[0m";
        }

        private string Status()
        {
            if (_message.Length > 0) return $"\x1b[7m{_message}  (press RETURN)\x1b[0m";
            if (_typing is not null) return (_typingBackward ? "?" : "/") + _typing;
            var end = _top >= Last;
            if (_help) return "\x1b[7mHELP -- Press q when done\x1b[0m";
            var line = _top + 1;
            if (_page.Manual is not null)
            {
                var place = _top == 0 && !end ? "line 1"
                    : end ? $"line {line}/{_lines.Count} (END)"
                    : $"line {line}/{_lines.Count} {Math.Min(100, (_top + Height) * 100 / _lines.Count)}%";
                return $"\x1b[7m Manual page {_page.Manual} {place} (press h for help or q to quit)\x1b[0m";
            }
            if (end) return "\x1b[7m(END)\x1b[0m";
            return !_opened && _page.File.Length > 0 ? $"\x1b[7m{_page.File}\x1b[0m" : ":";
        }

        public void Draw()
        {
            if (_width != Math.Max(20, _terminal._columns)) Wrap();
            _top = Math.Clamp(_top, 0, Math.Max(0, _lines.Count - 1));
            var screen = new StringBuilder("\x1b[?1049h\x1b[2J\x1b[H");
            for (var row = 0; row < Height; row++)
                screen.Append(_top + row < _lines.Count ? Shown(_top + row) : "~").Append("\r\n");
            var status = Status();
            // A status line wider than the window would scroll the page away.
            if (status.StartsWith("\x1b[7m", StringComparison.Ordinal) && status.Length - 8 >= _width) status = status[..(_width + 3)] + "\x1b[0m";
            screen.Append(status);
            _opened = true;
            _terminal._output(screen.ToString());
        }

        private void Leave()
        {
            _terminal._pager = null;
            _terminal._output("\x1b[?1049l" + _terminal.Prompt());
        }
    }
}
