using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>What takes more than one line on the practice server: "crontab -e", typing an at job, and "cat > file".</summary>
public sealed partial class SimTerminal
{
    private List<string>? _atLines;
    private string _atTime = "", _atUser = "";
    // The "cat > file" that the typed lines are for, or null for an at job.
    private string? _typedFor;

    private bool RhcsaSystemLine(string line)
    {
        if (_atLines is not null)
        {
            _atLines.Add(line);
            _output(Prompt());
            return true;
        }
        if (TypedFile().Match(line) is { Success: true } typed)
        {
            // The shell opens the file before cat waits, so a file that may not be written says so at once.
            SimCommands.Result opened = new("");
            Watch(line, () => opened = _commands.Run($": {typed.Groups["to"].Value}"));
            _changed?.Invoke();
            if (opened.Code != 0) _output((opened.Output + opened.Error).Replace("\n", "\r\n") + Prompt());
            else (_atLines, _typedFor) = ([], $"cat >> {typed.Groups["file"].Value}");
            return true;
        }
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var user = _commands.User;
        if (words is ["sudo", ..]) (user, words) = ("root", words[1..]);
        if (words is ["crontab", "-e"] or ["crontab", "-u", _, "-e"] or ["crontab", "-e", "-u", _])
        {
            var owner = words.Count == 4 ? words[words.IndexOf("-u") + 1] : user;
            if (words.Count == 4 && user != "root" || !_commands.Machine.UserExists(owner) || !_commands.Machine.MaySchedule(user, "cron")) return false;
            var held = _commands.Machine.Text(SimMachine.CronSpool + owner);
            OpenEditor("/tmp/crontab." + owner, user, held, table => _commands.EditedCrontab(table, owner));
            return true;
        }
        if (words.Count < 2 || words[0] != "at" || words[1].StartsWith('-') || line.IndexOfAny(['|', '<', '>', ';', '&']) >= 0) return false;
        var time = string.Join(' ', words.Skip(1));
        if (!_commands.Machine.MaySchedule(user, "at") || SimCommands.AtTime(time, _commands.Machine.Now).Item1 is null) return false;
        (_atLines, _atTime, _atUser) = ([], time, user);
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
            var end = "END";
            while (lines.Contains(end)) end += "_";
            SimCommands.Result written = new("");
            if (lines.Count > 0) Watch(typedFor, () => written = _commands.Run($"{typedFor} <<'{end}'\n{string.Join('\n', lines)}\n{end}"));
            _changed?.Invoke();
            _output((written.Output + written.Error).Replace("\n", "\r\n") + Prompt());
            return true;
        }
        var said = lines.Count == 0 ? "" : _commands.QueueTyped(time, string.Join('\n', lines) + "\n", _atUser);
        _changed?.Invoke();
        _output("<EOT>\r\n" + said.Replace("\n", "\r\n") + Prompt());
        return true;
    }

    [GeneratedRegex(@"\Acat\s*(?<to>>>?\s*(?<file>[^\s|;&<>()]+))\s*\z")]
    private static partial Regex TypedFile();
}

public sealed partial class SimCommands
{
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
