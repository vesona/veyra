namespace Veyra.Labs.Simulated;

// Commands that stop and ask: a password, a passphrase, yes or no, or the next line of an sftp session.
public sealed partial class SimCommands
{
    private sealed record Question(string Text, bool Secret, Func<string, Result> Then);

    private Question? _asking;

    /// <summary>The question a command is waiting on, or null. The next line typed answers it.</summary>
    public string? Waiting => _asking?.Text;

    /// <summary>Whether what is typed in answer stays off the screen.</summary>
    public bool Secret => _asking?.Secret ?? false;

    // Only somebody at the terminal can be asked; inside a script there is nobody.
    private bool CanAsk => Interactive && Nesting == 0;

    private Result Ask(string text, bool secret, Func<string, Result> then, string said = "", string errors = "")
    {
        _asking = new(text, secret, then);
        return new Result(said, 0, errors);
    }

    /// <summary>Gives the waiting command the line that was typed.</summary>
    public Result Answer(string line)
    {
        lock (machine.Gate)
        {
            if (_asking is not { } question) return new Result("");
            _asking = null;
            var result = question.Then(line);
            _status = result.Code;
            return result;
        }
    }

    /// <summary>Ctrl+C at a question.</summary>
    public void CancelQuestion()
    {
        _asking = null;
        _status = 130;
    }
}
