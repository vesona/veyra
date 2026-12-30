using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// What the network tasks set up and check about SSH. The server and the ssh commands themselves are in
/// SimRhcsaAdminTools*.cs.
/// </summary>
public sealed partial class SimMachine
{
    partial void SelinuxBind(string process, int port, ref bool denied);

    /// <summary>Whether the named server is running and bound to a port.</summary>
    internal bool Listens(string service, int port) => IsUnitActive(service + ".service") && PortsOf(service).Contains(port);

    internal IEnumerable<int> PortsOf(string service) =>
        (service == "sshd" ? Sshd("port", "", "22") : Files.GetValueOrDefault(HttpdPorts)?.Content ?? "")
        .Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(p => int.Parse(p, CultureInfo.InvariantCulture));

    internal static string HomeFolder(string user) => user == "root" ? "/root" : $"/home/{user}";

    /// <summary>A user with a home folder, for the tasks that need somebody to log in as.</summary>
    internal void AddNetworkUser(string name, string? home = null)
    {
        // The account files are the accounts here, so the account is made the way an administrator makes it.
        if (!UserExists(name))
            new SimCommands(this) { Interactive = false }.Run(home is null ? $"useradd {name}" : $"useradd -m -d {home} {name}", "root");
    }

    private bool ApplySshTask(StepSpec step)
    {
        var args = step.Args;
        switch (step.Op)
        {
            case "rhcsa_network_remote_user":
                Peers[PeerName].AddNetworkUser(args["user"]);
                Peers[PeerName].SetPassword(args["user"], "redhat-lab");
                return true;
            case "rhcsa_network_local_user":
                AddNetworkUser(args["user"]);
                return true;
            case "rhcsa_network_key_setup":
                // The key somebody set up earlier: the pair here, the public half on serverb.
                SimCommands.SetUpKey(this, args["user"], Peers[PeerName], args["to"]);
                return true;
            case "rhcsa_network_remote_sshd":
                var peer = Peers[PeerName];
                peer.Put($"/etc/ssh/sshd_config.d/{args["file"]}.conf", $"{args["key"]} {args["value"]}\n", mode: "600");
                peer.StopUnit("sshd.service");
                peer.StartUnit("sshd.service");
                return true;
            case "rhcsa_network_remote_mode":
                if (Peers[PeerName].Files.TryGetValue(args["path"], out var file)) file.Mode = Octal(args["mode"]);
                else
                {
                    var owner = args["user"];
                    Peers[PeerName].Files[args["path"]] = new SimFile { IsDirectory = true, Owner = owner, Group = owner, Mode = Octal(args["mode"]), Modified = Now };
                }
                return true;
            case "rhcsa_network_remote_file":
                Peers[PeerName].Put(args["path"], args.GetValueOrDefault("text", "quarterly-report") + "\n", mode: "644");
                return true;
            default:
                return false;
        }
    }

    private bool? SshHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        switch (type)
        {
            case "rhcsa_network_key_login":
                return Peers.GetValueOrDefault(args.GetValueOrDefault("host", PeerName)) is { } there && SourceTo("172.25.250.11") is not null
                    && SimCommands.KeyLogsIn(this, args["user"], there, args["to"], args.ContainsKey("named"), args.GetValueOrDefault("key"))
                    && (!args.ContainsKey("strict") || there.Sshd("strictmodes", args["to"], "yes") == "yes");
            case "rhcsa_network_remote_has":
                return Peers[PeerName].Files.TryGetValue(args["path"], out var remote) && remote.Content.Contains(args.GetValueOrDefault("text", ""), StringComparison.Ordinal);
            case "rhcsa_network_local_has":
                return Files.TryGetValue(args["path"], out var local) && !local.IsDirectory && local.Content.Contains(args.GetValueOrDefault("text", ""), StringComparison.Ordinal);
            default:
                return null;
        }
    }
}

public sealed partial class SimCommands
{
    /// <summary>A key pair without a passphrase for one user, trusted by an account on the other machine.</summary>
    internal static void SetUpKey(SimMachine here, string user, SimMachine there, string remoteUser)
    {
        var key = new SshKey("ssh-ed25519", MakeKey("ed25519", 256, $"{user}|set up earlier"), $"{user}@servera", "");
        var line = $"{key.Type} {key.Blob} {key.Comment}\n";
        var folder = SimMachine.HomeFolder(user) + "/.ssh";
        SshFolder(here, user);
        here.Put($"{folder}/id_ed25519", PrivateKey(key), user, user, "600");
        here.Put($"{folder}/id_ed25519.pub", line, user, user, "644");
        var host = there.Files["/etc/ssh/ssh_host_ed25519_key.pub"].Content.Trim();
        here.Put($"{folder}/known_hosts", $"serverb {host}\n", user, user, "644");
        SshFolder(there, remoteUser);
        there.Put($"{SimMachine.HomeFolder(remoteUser)}/.ssh/authorized_keys", line, remoteUser, remoteUser, "600");
    }

    /// <summary>Whether ssh gets in with a key alone, asking nothing.</summary>
    internal static bool KeyLogsIn(SimMachine here, string user, SimMachine there, string remoteUser, bool anyName = false, string? only = null) =>
        there.IsUnitActive("sshd.service") && there.SshTakes("publickey", remoteUser)
        && !(remoteUser == "root" && there.Sshd("permitrootlogin", remoteUser, "prohibit-password") == "no")
        && new SimCommands(here).AllowedIn(there, remoteUser)
        && (only is not null ? [only] : anyName ? here.Files.Keys.Where(p => p.StartsWith($"{SimMachine.HomeFolder(user)}/.ssh/", StringComparison.Ordinal)).Select(p => p.Split('/')[^1]) : ["id_rsa", "id_ecdsa", "id_ed25519"]).Any(name =>
            here.Files.TryGetValue($"{SimMachine.HomeFolder(user)}/.ssh/{name}", out var file)
            && !(file.Owner == user && (file.Mode & 0b000_111_111) != 0)
            && ReadKey(file.Content) is { Pass.Length: 0 } key && Trusts(there, remoteUser, key.Blob));
}
