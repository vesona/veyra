using System.Diagnostics;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Decides when a script that runs no commands has gone on too long. A busy computer must not stop a correct script, so
/// clock time alone is not enough: the time starts again at every command, stands still while one runs, and the
/// program must also have had the processor for that long. Loops that run commands are stopped by their number.
/// A script still waiting for a thread to run on is not going round, so only <see cref="Longest"/> applies to it.
/// </summary>
public sealed class SimScriptClock(Func<TimeSpan> time, Func<TimeSpan> processor)
{
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(5);
    /// <summary>However little the processor was had. Only a computer that hardly runs the program gets here.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    /// <summary>How long a script may do nothing at all, neither run a command nor use the processor, while threads are free.</summary>
    public static readonly TimeSpan Still = TimeSpan.FromSeconds(8);

    private readonly Lock _gate = new();
    private TimeSpan _from = time(), _had = processor();
    private int _commands;
    private bool _waiting;

    /// <summary>The script is waiting for a thread to run on.</summary>
    public void Waiting() { lock (_gate) _waiting = true; }

    public void Started()
    {
        lock (_gate)
        {
            _waiting = false;
            (_from, _had) = (time(), processor());
        }
    }

    public bool NeverStarted { get { lock (_gate) return _waiting; } }

    public static SimScriptClock Real()
    {
        long start = Stopwatch.GetTimestamp();
        return new(() => Stopwatch.GetElapsedTime(start), () => Environment.CpuUsage.TotalTime);
    }

    /// <summary>A command of the script starts. No time counts until it ends.</summary>
    public void Began() { lock (_gate) _commands++; }

    public void Ended()
    {
        lock (_gate)
        {
            _commands--;
            (_from, _had) = (time(), processor());
        }
    }

    /// <summary>Whether the script seems stuck, as a function that calls itself for ever is once its memory is used up.</summary>
    public bool Stuck()
    {
        lock (_gate) return _commands == 0 && !_waiting && time() - _from >= Still;
    }

    public bool Expired()
    {
        lock (_gate)
        {
            if (_commands > 0) return false;
            TimeSpan quiet = time() - _from;
            return quiet >= Longest || !_waiting && quiet >= Quiet && processor() - _had >= Quiet;
        }
    }
}
