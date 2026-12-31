using Veyra.Labs.Bench;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// ssh between the machines of the open bench, by password. Between two Rocky servers the practice server's own ssh is
/// used instead, which has keys and copying too.
/// </summary>
public sealed partial class SimCommands
{
    /// <summary>A shell asked for on another machine. The terminal opens it and takes it from here.</summary>
    internal sealed record RemoteShell(SimMachine Target, string Host, Func<bool> StillThere);

    internal RemoteShell? PendingShell;

    // Null leaves the command to the practice server, which knows what both machines need.
    private Result? BenchSsh(List<string> args, string stdin, string user)
    {
        var options = new SshOptions();
        var i = 0;
        for (; i < args.Count && args[i].StartsWith('-'); i++)
        {
            var a = args[i];
            if (a.Length == 2 && a[1] is 'l' or 'p' or 'o' or 'i' && i + 1 < args.Count)
            {
                var value = args[++i];
                if (a[1] == 'l') options.User = value;
                else if (a[1] == 'o') options.Set(value);
                else if (a[1] == 'p' && !int.TryParse(value, out options.Port)) return Fail($"Bad port '{value}'", 255);
            }
        }
        if (i >= args.Count) return machine.IsRhcsa ? null : Fail("usage: ssh [-l login_name] [-o option] [-p port]\n           destination [command [argument ...]]", 255);
        var spec = args[i];
        var at = spec.LastIndexOf('@');
        var host = spec[(at + 1)..];
        var remoteUser = at > 0 ? spec[..at] : options.User ?? user;
        var command = string.Join(' ', args.Skip(i + 1));
        var port = options.Port == 0 ? 22 : options.Port;

        if (host == "localhost" || host == machine.Name) return machine.IsRhcsa ? null : Fail($"ssh: on the bench, sign in to another machine than this one", 255);
        if (BenchResolve(host) is not { } address)
            return machine.IsRhcsa ? null : Fail($"ssh: Could not resolve hostname {host}: {NoSuchName()}", 255);
        if (StaysHere(address)) return machine.IsRhcsa ? null : Fail($"ssh: on the bench, sign in to another machine than this one", 255);
        var (knock, route) = KnockOn(address, port);
        // Between two Rocky servers their own ssh takes over, unless rules written with iptables stop the connection.
        if (machine.IsRhcsa && route.Machine is { IsRhcsa: true } rocky
            && NetworkFaults.FromOutside(rocky.Ruleset, port, route.From) == NetworkFaults.Answer.Open) return null;

        NoteKnock((knock, route), address, port);
        Result Lost(string why) => Fail($"ssh: connect to host {host} port {port}: {why}", 255);
        if (knock is Knock.Refused) return Lost("Connection refused");
        if (knock is Knock.Rejected or Knock.NoHost) return Lost("No route to host");
        if (knock is Knock.NoRoute) return Lost("Network is unreachable");
        if (knock is Knock.Outside) return Fail("ssh: the internet is not simulated here: only ping reaches it", 255);
        if (knock is not Knock.Open || route.Machine is not { } target) return Lost("Connection timed out");

        var passwords = !target.IsRhcsa || target.SshTakes("password", remoteUser);
        var refused = $"{remoteUser}@{host}: Permission denied ({(passwords ? "publickey,password" : "publickey")}).";
        // With nobody at the screen there is no one to ask for the password.
        if (!passwords || !CanAsk) return Fail(refused, 255);
        var prompt = $"{remoteUser}@{host}'s password: ";
        var tries = 0;
        bool Fits(string typed) => target.IsRhcsa
            ? AllowedIn(target, remoteUser) && !(remoteUser == "root" && target.Sshd("permitrootlogin", remoteUser, "prohibit-password") != "yes")
                && !target.LockedUsers.GetValueOrDefault(remoteUser) && target.PasswordMatches(remoteUser, typed)
            : remoteUser == SimMachine.Learner && typed == SimBench.Password;
        Result Typed(string typed)
        {
            if (!Fits(typed)) return ++tries < 3 ? Ask(prompt, true, Typed, errors: "Permission denied, please try again.\n") : Fail(refused, 255);
            target.Log("sshd-session[1311]", $"Accepted password for {remoteUser} from {route.From} port 50522 ssh2");
            if (command.Length > 0) return On(target, remoteUser).Run(command, remoteUser, stdin);
            // A shell of its own at the screen is the student's. Others can run a command.
            if (remoteUser != SimMachine.Learner) return Fail($"ssh: on the bench, a shell opens for {SimMachine.Learner} only. Give ssh a command to run as {remoteUser}.", 255);
            PendingShell = new(target, host, () => machine.Wire!.To(address) is { Way: Way.Open } now && ReferenceEquals(now.Machine, target));
            return new Result("");
        }
        return Ask(prompt, true, Typed);
    }
}
