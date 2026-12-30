using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>What takes more than one line on the practice server: "crontab -e", typing an at job, and "cat > file".</summary>
public sealed partial class SimTerminal
{
    private List<string>? _atLines;
    private string _atTime = "", _atUser = "";
    // The command that the typed lines are for, such as "cat > file" or "sudo chpasswd", or null for an at job.
    private string? _typedFor;
    // Whether that command repeats each line as soon as it has it.
    private bool _repeats;

    private bool RhcsaSystemLine(string line)
    {
        if (_atLines is not null)
        {
            _atLines.Add(line);
            _output((_repeats ? line + "\r\n" : "") + Prompt());
            return true;
        }
        if (TypedFile().Match(line) is { Success: true } typed)
        {
            // The shell opens the file before cat waits, so a file that may not be written says so at once.
            SimCommands.Result opened = new("");
            Watch(line, () => opened = _commands.Run($": {typed.Groups["to"].Value}"));
            _changed?.Invoke();
            if (opened.Code != 0) _output((opened.Output + opened.Error).Replace("\n", "\r\n") + Prompt());
            else (_atLines, _typedFor, _repeats) = ([], $"cat >> {typed.Groups["file"].Value}", false);
            return true;
        }
        if (_commands.WaitsForInput(line) is { } waiting)
        {
            // "mkdir a && tee a/b": what stands in front runs first, and decides whether the command is reached at all.
            var before = new SimCommands.Result("");
            if (waiting.Before.Length > 0)
            {
                Watch(waiting.Before, () => before = _commands.Run(waiting.Before));
                _changed?.Invoke();
                _output((before.Mixed ?? before.Output + before.Error).Replace("\n", "\r\n"));
            }
            if (waiting.Joint == "&&" && before.Code != 0 || waiting.Joint == "||" && before.Code == 0)
            {
                Watch(waiting.Rest, () => before = _commands.Run($"{(before.Code == 0 ? "true" : "false")} {waiting.Joint} {waiting.Rest}"));
                Show(before);
            }
            else (_atLines, _typedFor, _repeats) = ([], waiting.Rest, waiting.Repeats);
            return true;
        }
        var (user, editor, words) = Behind(line);
        if (words is ["crontab", "-e"] or ["crontab", "-u", _, "-e"] or ["crontab", "-e", "-u", _])
        {
            var owner = words.Count == 4 ? words[words.IndexOf("-u") + 1] : user;
            if (words.Count == 4 && user != "root" || !_commands.Machine.UserExists(owner) || !_commands.Machine.MaySchedule(user, "cron")) return false;
            var held = _commands.Machine.Text(SimMachine.CronSpool + owner);
            OpenEditor("/tmp/crontab." + owner, user, held, table => _commands.EditedCrontab(table, owner), SimCommands.ProgramOf(editor) == "nano");
            return true;
        }
        if (words.Count < 2 || words[0] != "at" || words[1].StartsWith('-') || line.IndexOfAny(['|', '<', '>', ';', '&']) >= 0) return false;
        var time = string.Join(' ', words.Skip(1));
        if (!_commands.Machine.MaySchedule(user, "at") || SimCommands.AtTime(time, _commands.Machine.Now).Item1 is null) return false;
        (_atLines, _atTime, _atUser, _repeats) = ([], time, user, false);
        _output("warning: commands will be executed using /bin/sh\r\nat> ");
        return true;
    }

    // Ctrl+D ends what is typed at "at>", and Ctrl+C gives it up.
    private bool RhcsaKey(string key)
    {
        if (_atLines is null || key is not ("\x04" or "\x03") || _line.Length > 0 && key == "\x04") return false;
        var (lines, time, typedFor) = (_atLines, _atTime, _typedFor);
        (_atLines, _typedFor) = (null, null);
        _line.Clear();
        _cursor = 0;
        if (key == "\x03") { _output("^C\r\n" + Prompt()); return true; }
        if (typedFor is not null)
        {
            SimCommands.Result done = new("");
            Watch(typedFor, () => done = _commands.RunTyped(typedFor, string.Concat(lines.Select(l => l + "\n"))));
            _changed?.Invoke();
            // What the command repeated is on the screen already.
            Show(_repeats ? done with { Output = "", Mixed = null } : done);
            return true;
        }
        var said = lines.Count == 0 ? "" : _commands.QueueTyped(time, string.Join('\n', lines) + "\n", _atUser);
        _changed?.Invoke();
        _output("<EOT>\r\n" + said.Replace("\n", "\r\n") + Prompt());
        return true;
    }

    // "sudo EDITOR=nano crontab -e" is "crontab -e" run by root, with nano as the editor.
    private (string User, string? Editor, List<string> Words) Behind(string line)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var (user, editor) = (_commands.User, _commands.EditorIn("VISUAL", "EDITOR"));
        while (words.Count > 0 && (words[0] == "sudo" || SimCommands.Assigned(words[0]) is not null))
        {
            // sudo leaves the caller's variables behind.
            if (words[0] == "sudo") (user, editor) = ("root", null);
            else if (SimCommands.Assigned(words[0]) is "EDITOR" or "VISUAL") editor = words[0][(words[0].IndexOf('=') + 1)..].Trim('"', '\'');
            words.RemoveAt(0);
        }
        return (user, editor, words);
    }

    [GeneratedRegex(@"\Acat\s*(?<to>>>?\s*(?<file>[^\s|;&<>()]+))\s*\z")]
    private static partial Regex TypedFile();
}

public sealed partial class SimCommands
{
    /// <summary>A line with a command that reads the keyboard: what runs before it, how that is joined to it ("&amp;&amp;" and the like), and the rest.</summary>
    internal sealed record KeyboardLine(string Before, string Joint, string Rest, bool Repeats);

    /// <summary>Finds the first command of a line that reads what is typed after it, up to Ctrl+D, as "sudo chpasswd" does.</summary>
    internal KeyboardLine? WaitsForInput(string line)
    {
        var end = 0;
        foreach (var (from, to) in ShellText.ListedCommands(line))
        {
            if (ReadsKeyboard(line[from..to]) is { } repeats) return new(line[..end], line[end..from], line[from..].Trim(), repeats);
            end = to;
        }
        return null;
    }

    // Null when the command does not wait for the keyboard, true when it repeats each line at once.
    private bool? ReadsKeyboard(string line)
    {
        var tokens = Tokenize(line);
        var words = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
            if (!tokens[i].Operator) words.Add(tokens[i].Text);
            else if (tokens[i].Text is ">" or ">>" or "2>" or "2>>" or "&>" or "&>>") i++;
            else if (tokens[i].Text is not "2>&1") return null;
        var root = User == "root";
        while (words.Count > 0 && (words[0] == "sudo" || Assigned(words[0]) is not null))
        {
            if (words[0] == "sudo")
            {
                root = true;
                while (words.Count > 1 && words[1].StartsWith('-'))
                {
                    if (words[1] is "-u" or "-g" && words.Count > 2) (root, words) = (words[2] == "root", [words[0], .. words[2..]]);
                    words.RemoveAt(1);
                }
            }
            words.RemoveAt(0);
        }
        if (words.Count == 0 || words.Contains("--help") || words.Contains("--version")) return null;
        var args = words[1..];
        var onlyOptions = args.All(a => a.StartsWith('-'));
        var toScreen = !tokens.Any(t => t is { Operator: true, Text: ">" or ">>" or "&>" or "&>>" });
        return WithoutFolder(words[0]) switch
        {
            "tee" => toScreen,
            "cat" when args.All(a => a is "-" or "-u") => toScreen,
            "cat" or "sort" or "wc" when onlyOptions => false,
            // Root's own: anyone else is turned away before a line is read.
            "chpasswd" when root && onlyOptions => false,
            "passwd" when root && args.Contains("--stdin") => false,
            "crontab" when args is [] or [.., "-"] => false,
            _ => null,
        };
    }

    /// <summary>Runs a line with what was typed for it.</summary>
    internal Result RunTyped(string line, string typed) => Run(line, SimMachine.Learner, typed);

    internal string? EditedCrontab(string table, string owner)
    {
        lock (machine.Gate) return SaveRhcsaCrontab(table, "/tmp/crontab", owner)?.Replace('\n', ' ');
    }

    internal string QueueTyped(string time, string commands, string user)
    {
        lock (machine.Gate)
        {
            var (when, why) = AtTime(time, machine.Now);
            return when is { } due ? Queue(due, commands, user) : why + "\n";
        }
    }
}
