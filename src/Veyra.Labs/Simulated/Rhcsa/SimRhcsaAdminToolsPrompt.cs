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
            // What runs next, such as the command after a sudo password, may have a question of its own to ask.
            _toTerminal = Interactive;
            try
            {
                var result = question.Answer(line);
                _status = result.Code;
                return result;
            }
#pragma warning disable CA1031 // Whatever was typed, the learner gets a message and the next prompt.
            catch (Exception fault)
#pragma warning restore CA1031
            {
                _status = 2;
                return Fail(Explain("bash", fault), 2);
            }
            finally { _toTerminal = false; }
        }
    }

    // At a prompt without a terminal window (the tasks' tests, the desktop) the next line typed answers the question.
    private Result? Answering(string line) => Nesting == 0 && Pending is not null ? Answer(line.Trim()) : null;

    /// <summary>Ctrl+C at a question.</summary>
    public void CancelQuestion()
    {
        Pending = null;
        EndWait();
        _status = 130;
    }
}
