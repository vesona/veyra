namespace Veyra.Labs.Simulated;

/// <summary>The bash habits of the practice server's terminal: "> " lines, history expansion and Ctrl+R.</summary>
public sealed partial class SimTerminal
{
    // The lines of a command that is not finished yet.
    private string? _more;
    // What Ctrl+R is looking for, or null when it is not searching.
    private string? _search;
    private int _found;
    // The rows below the prompt that the drawn line takes.
    private int _rowsDrawn;

    /// <summary>Takes the line that was entered. Returns false when there is nothing to run yet.</summary>
    private bool Entered(ref string line)
    {
        var typed = _more is null ? line : BashInput.Join(_more, line);
        if (BashInput.Unfinished(typed) && typed.Length < 8000)
        {
            _more = typed;
            _output(Prompt());
            return false;
        }
        _more = null;
        var (expanded, missing) = BashInput.Expand(typed.Trim(), _history);
        if (expanded is null)
        {
            _output($"bash: {missing}: event not found\r\n{Prompt()}");
            return false;
        }
        // bash shows what it is about to run.
        if (expanded != typed.Trim()) _output(expanded.Replace("\n", "\r\n") + "\r\n");
        line = expanded;
        return true;
    }

    // Rocky sets HISTCONTROL=ignoredups, so the same line twice in a row is kept once.
    private void Remember(string line)
    {
        if (line.Length > 0 && !(_machine.IsRhcsa && _history.Count > 0 && _history[^1] == line)) _history.Add(line);
        _historyAt = _history.Count;
    }

    /// <summary>Ctrl+R: searches back through history while the learner types. Returns true when the key was used.</summary>
    private bool SearchKey(string key)
    {
        if (_commands.Pending is not null || _commands.ProgramPrompt is not null) return false;
        if (_search is null)
        {
            if (key != "\x12") return false;
            (_search, _found) = ("", _history.Count);
            ClearGhost();
            DrawSearch();
            return true;
        }
        if (key == "\x12") Find(_found - 1);
        else if (key is "\x7f" or "\b")
        {
            if (_search.Length > 0) _search = _search[..^1];
            Find(_history.Count - 1);
        }
        else if (key.Length == 1 && !char.IsControl(key[0]))
        {
            _search += key;
            Find(Math.Min(_found, _history.Count - 1));
        }
        else
        {
            // Any other key leaves the search with the found line on the prompt, then does its own work.
            var take = key is not ("\x03" or "\x07");
            _search = null;
            if (!take) { _line.Clear(); _cursor = 0; }
            Redraw();
            return key == "\x07";
        }
        DrawSearch();
        return true;
    }

    private void Find(int from)
    {
        for (var i = from; i >= 0 && _search!.Length > 0; i--)
        {
            if (!_history[i].Contains(_search, StringComparison.Ordinal)) continue;
            _found = i;
            _line.Clear().Append(_history[i]);
            _cursor = _line.Length;
            return;
        }
    }

    private void DrawSearch() => _output($"\r(reverse-i-search)`{_search}': {_line.ToString().Replace("\n", " ")}\x1b[K");
}
