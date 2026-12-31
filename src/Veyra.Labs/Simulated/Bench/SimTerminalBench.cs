namespace Veyra.Labs.Simulated;

/// <summary>A terminal inside a terminal: the shell that ssh opened on another machine of the open bench.</summary>
public sealed partial class SimTerminal
{
    private SimTerminal? _remote;
    private SimCommands.RemoteShell? _remoteAt;

    /// <summary>Opens the shell that was asked for, if one was. What is typed goes there until it ends.</summary>
    private bool OpenRemote()
    {
        if (_commands.PendingShell is not { } wanted) return false;
        _commands.PendingShell = null;
        _remoteAt = wanted;
        _remote = new SimTerminal(wanted.Target, _columns, _rows, _output, () => EndRemote($"Connection to {wanted.Host} closed."), _changed, greet: false);
        return true;
    }

    private void EndRemote(string said)
    {
        _remote = null;
        _remoteAt = null;
        _output(said + "\r\n" + Prompt());
    }

    /// <summary>Passes on what was typed. False when there is no other shell to pass it to.</summary>
    private bool TypedThere(string data)
    {
        if (_remote is not { } remote) return false;
        // A cable pulled or a server gone is found out when something is sent.
        if (data.Contains('\r') && !_remoteAt!.StillThere())
        {
            EndRemote("\r\nclient_loop: send disconnect: Broken pipe");
            return true;
        }
        remote.Write(data);
        return true;
    }
}
