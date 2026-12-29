namespace Veyra.Labs.Simulated;

// Commands that stop and ask: a password, a passphrase, yes or no, or the next line of an sftp session.
public sealed partial class SimCommands
{
    /// <summary>The question a command is waiting on, or null. The next line typed answers it.</summary>
    public string? Waiting => Pending?.Prompt;

    /// <summary>Whether what is typed in answer stays off the screen.</summary>
    public bool Secret => Pending?.Secret ?? false;

    // Only somebody at the terminal can be asked; inside a script there is nobody.
    private bool CanAsk => Interactive && Nesting == 0;

    private Result Ask(string text, bool secret, Func<string, Result> then, string said = "", string errors = "")
    {
        Pending = new(text, secret, then);
        return new Result(said, 0, errors);
    }

    /// <summary>Gives the waiting command the line that was typed.</summary>
    public Result Answer(string line)
    {
        lock (machine.Gate)
        {
            if (Pending is not { } question) return new Result("");
            Pending = null;
            _toTerminal = Interactive;
            var result = question.Answer(line);
            _toTerminal = false;
            _status = result.Code;
            return result;
        }
    }

    /// <summary>Ctrl+C at a question.</summary>
    public void CancelQuestion()
    {
        Pending = null;
        _status = 130;
    }
}
