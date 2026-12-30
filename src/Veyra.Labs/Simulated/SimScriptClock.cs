using System.Diagnostics;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Decides when a script that runs no commands has gone on too long. A busy computer must not stop a correct script, so
/// only the script's own time counts: while one of the app's threads works on it, not while it waits for one, and
/// only if the program had the processor for as long. Every command starts the time again, and none counts while one
/// runs. Loops that run commands are stopped by their number.
/// </summary>
public sealed class SimScriptClock(Func<TimeSpan> time, Func<TimeSpan> processor)
{
    /// <summary>The most time of its own a script may use without running a command.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(5);
    /// <summary>However little the processor was had. Only a computer that hardly runs the program gets here.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);
    /// <summary>How long no thread may work on the script while threads are free.</summary>
    public static readonly TimeSpan Still = TimeSpan.FromSeconds(8);

    private readonly Lock _gate = new();
    // When the script was last taken up or let go of, and what the program had of the processor at the last command.
    private TimeSpan _since = time(), _had = processor();
    private TimeSpan _own;
    private int _commands, _threads;

    public static SimScriptClock Real()
    {
        long start = Stopwatch.GetTimestamp();
        return new(() => Stopwatch.GetElapsedTime(start), () => Environment.CpuUsage.TotalTime);
    }

    /// <summary>A thread starts to work on the script. There may be several, as in a pipeline.</summary>
    public void TookUp()
    {
        lock (_gate)
            if (_threads++ == 0) _since = time();
    }

    public void LetGo()
    {
        lock (_gate)
        {
            if (--_threads > 0) return;
            TimeSpan now = time();
            _own += now - _since;
            _since = now;
        }
    }

    /// <summary>A command of the script starts. No time counts until it ends.</summary>
    public void Began() { lock (_gate) _commands++; }

    public void Ended()
    {
        lock (_gate)
        {
            _commands--;
            (_since, _had, _own) = (time(), processor(), TimeSpan.Zero);
        }
    }

    /// <summary>How long no thread has worked on the script, nor on a command of it.</summary>
    public TimeSpan Idle()
    {
        lock (_gate) return _commands == 0 && _threads == 0 ? time() - _since : TimeSpan.Zero;
    }

    public bool Expired()
    {
        lock (_gate)
        {
            if (_commands > 0) return false;
            TimeSpan own = _own + (_threads > 0 ? time() - _since : TimeSpan.Zero);
            return own >= Longest || own >= Quiet && processor() - _had >= Quiet;
        }
    }
}
