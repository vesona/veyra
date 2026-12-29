using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>SSH: the server's settings, keys, and copying files between the two machines.</summary>
public sealed partial class SimMachine
{
    internal const string SshdConfig = "/etc/ssh/sshd_config";
    private const string SshdDropIns = "/etc/ssh/sshd_config.d/";
    private const string SshdPorts = "/run/veyra/sshd-ports";
    internal static readonly string[] KeyNames = ["id_ed25519", "id_ecdsa", "id_rsa"];

    private void SetUpSsh()
    {
        Put(SshdConfig, "# The OpenSSH server. The first value found for a setting is the one used.\nInclude /etc/ssh/sshd_config.d/*.conf\n\n"
            + "#Port 22\n#PermitRootLogin prohibit-password\n#PubkeyAuthentication yes\nAuthorizedKeysFile\t.ssh/authorized_keys\nSubsystem sftp /usr/libexec/openssh/sftp-server\n", mode: "600");
        Put(SshdDropIns + "50-redhat.conf", "# Settings of the distribution\nSyslogFacility AUTHPRIV\nChallengeResponseAuthentication no\nGSSAPIAuthentication yes\n"
            + "UsePAM yes\nX11Forwarding yes\nPrintMotd no\n", mode: "600");
    }

    /// <summary>The server's settings in the order sshd reads them: the drop-ins first, then the main file.</summary>
    private IEnumerable<(string Key, string Value)> SshdSettings()
    {
        var files = Files.Keys.Where(p => p.StartsWith(SshdDropIns, StringComparison.Ordinal) && p.EndsWith(".conf", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Append(SshdConfig);
        foreach (var path in files)
            foreach (var line in (Files.GetValueOrDefault(path)?.Content ?? "").Split('\n'))
            {
                var words = line.Trim().Split([' ', '\t', '='], 2, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 2 && !words[0].StartsWith('#') && words[0] != "Include") yield return (words[0].ToLowerInvariant(), words[1].Trim());
            }
    }

    internal string SshdSetting(string key, string otherwise) =>
        SshdSettings().Where(s => s.Key == key.ToLowerInvariant()).Select(s => s.Value).FirstOrDefault() ?? otherwise;

    internal string? SshdConfigError()
    {
        string[] known = ["port", "permitrootlogin", "pubkeyauthentication", "passwordauthentication", "authorizedkeysfile", "subsystem", "syslogfacility",
            "challengeresponseauthentication", "kbdinteractiveauthentication", "gssapiauthentication", "gssapicleanupcredentials", "usepam", "x11forwarding",
            "printmotd", "allowusers", "denyusers", "allowgroups", "denygroups", "maxauthtries", "clientaliveinterval", "listenaddress", "banner", "strictmodes"];
        var bad = SshdSettings().FirstOrDefault(s => !known.Contains(s.Key));
        if (bad.Key is not null) return $"/etc/ssh/sshd_config: Bad configuration option: {bad.Key}";
        foreach (var (key, value) in SshdSettings())
        {
            var fine = key switch
            {
                "permitrootlogin" => value is "yes" or "no" or "prohibit-password" or "without-password" or "forced-commands-only",
                "passwordauthentication" or "pubkeyauthentication" or "strictmodes" => value is "yes" or "no",
                "port" => int.TryParse(value, out var port) && port is > 0 and < 65536,
                _ => true,
            };
            if (!fine) return $"/etc/ssh/sshd_config: unsupported option \"{value}\" for {key}.";
        }
        return null;
    }

    private IEnumerable<int> ConfiguredSshPorts()
    {
        var ports = SshdSettings().Where(s => s.Key == "port" && int.TryParse(s.Value, out _)).Select(s => int.Parse(s.Value, CultureInfo.InvariantCulture)).Distinct().ToList();
        return ports.Count > 0 ? ports : [22];
    }

    private string? StartingSshd()
    {
        if (SshdConfigError() is { } error)
        {
            Log("sshd", error);
            return "Job for sshd.service failed because the control process exited with error code.\nSee \"systemctl status sshd.service\" and \"journalctl -xeu sshd.service\" for details.";
        }
        var bound = new List<int>();
        foreach (var port in ConfiguredSshPorts())
        {
            var denied = false;
            SelinuxBind("sshd", port, ref denied);
            if (denied) Log("sshd", $"error: Bind to port {port} on 0.0.0.0 failed: Permission denied.");
            else bound.Add(port);
        }
        if (bound.Count == 0) return "Job for sshd.service failed because the control process exited with error code.\nSee \"systemctl status sshd.service\" and \"journalctl -xeu sshd.service\" for details.";
        Put(SshdPorts, string.Join('\n', bound) + "\n");
        return null;
    }

    internal IEnumerable<int> PortsConfigured() => ConfiguredSshPorts();

    partial void SelinuxBind(string process, int port, ref bool denied);

    /// <summary>Whether the named server is running and bound to a port.</summary>
    internal bool Listens(string service, int port) => IsUnitActive(service + ".service") && PortsOf(service).Contains(port);

    internal IEnumerable<int> PortsOf(string service) =>
        (Files.GetValueOrDefault(service == "sshd" ? SshdPorts : HttpdPorts)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => int.Parse(p, CultureInfo.InvariantCulture));

    internal static string HomeFolder(string user) => user == "root" ? "/root" : $"/home/{user}";

    internal static (string Public, string Private) NewKey(string type, string comment, bool passphrase)
    {
        var body = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var kind = type switch { "rsa" => "ssh-rsa", "ecdsa" => "ecdsa-sha2-nistp256", _ => "ssh-ed25519" };
        var head = type switch { "rsa" => "AAAAB3NzaC1yc2EAAAADAQAB", "ecdsa" => "AAAAE2VjZHNhLXNoYTItbmlzdHAyNTY", _ => "AAAAC3NzaC1lZDI1NTE5AAAAI" };
        return ($"{kind} {head}{body} {comment}\n",
            $"-----BEGIN OPENSSH PRIVATE KEY-----\n{head}{body}\n{(passphrase ? "protected\n" : "")}-----END OPENSSH PRIVATE KEY-----\n");
    }

    // The part of a public key line that names the key: the long word after its type.
    private static string? KeyBody(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is var w
        && Array.FindIndex(w, x => x.StartsWith("ssh-", StringComparison.Ordinal) || x.StartsWith("ecdsa-", StringComparison.Ordinal)) is var at and >= 0 && at + 1 < w.Length
            ? w[at + 1] : null;

    /// <summary>The private keys of a user on this machine, as (path, body, needs a passphrase).</summary>
    internal IEnumerable<(string Body, bool Passphrase)> IdentityKeys(string user, string? identity)
    {
        var folder = HomeFolder(user) + "/.ssh/";
        var configured = Regex.Matches(Files.GetValueOrDefault(folder + "config")?.Content ?? "", "^\\s*IdentityFile\\s+(\\S+)", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value.Replace("~", HomeFolder(user), StringComparison.Ordinal));
        foreach (var path in identity is not null ? [identity] : KeyNames.Select(n => folder + n).Concat(configured))
        {
            if (!Files.TryGetValue(path, out var file) || !file.Content.StartsWith("-----BEGIN OPENSSH PRIVATE KEY", StringComparison.Ordinal)) continue;
            // ssh will not use a private key that others can read.
            if ((file.Mode & Octal("077")) != 0 || file.Owner != user && user != "root") continue;
            var lines = file.Content.Split('\n');
            yield return (lines[1], lines.Contains("protected"));
        }
    }

    /// <summary>Why a key does not let somebody in as <paramref name="user"/> here, or null when it does.</summary>
    internal string? KeyRefused(string user, string body)
    {
        if (!UserExists(user)) return "no such user";
        if (user == "root" && SshdSetting("permitrootlogin", "prohibit-password") is "no" or "forced-commands-only") return "root may not log in";
        if (!UserMayUseSsh(user)) return "user not allowed";
        if (SshdSetting("pubkeyauthentication", "yes") == "no") return "public keys are turned off";
        var home = HomeFolder(user);
        var keys = SshdSetting("authorizedkeysfile", ".ssh/authorized_keys").Split(' ')[0].Replace("%h", home, StringComparison.Ordinal).Replace("%u", user, StringComparison.Ordinal);
        var path = keys.StartsWith('/') ? keys : $"{home}/{keys}";
        if (!Files.TryGetValue(path, out var file) || !file.Content.Split('\n').Any(l => KeyBody(l) == body)) return "the key is not in authorized_keys";
        if (SshdSetting("strictmodes", "yes") != "no")
            foreach (var part in new[] { home, path[..path.LastIndexOf('/')], path })
                if (Files.TryGetValue(part, out var item) && ((item.Mode & Octal("022")) != 0 || item.Owner != user && item.Owner != "root"))
                    return $"bad ownership or modes for {part}";
        return null;
    }

    internal bool UserMayUseSsh(string user)
    {
        var allow = SshdSetting("allowusers", "");
        var deny = SshdSetting("denyusers", "");
        return (allow.Length == 0 || allow.Split(' ').Contains(user)) && !deny.Split(' ').Contains(user);
    }

    /// <summary>A user with a home folder, for the tasks that need somebody to log in as.</summary>
    internal void AddNetworkUser(string name, string? home = null)
    {
        // Where the account files are the accounts, the user goes into them.
        if (IsRhcsa)
        {
            AddRhcsaUser(name, home: home);
            return;
        }
        Groups.TryAdd(name, []);
        UserShells[name] = "/bin/bash";
        home ??= HomeFolder(name);
        if (!Files.ContainsKey(home))
        {
            Put(home + "/.bashrc", "# .bashrc\n", name, name);
            Files[home] = new SimFile { IsDirectory = true, Owner = name, Group = name, Mode = Octal("700"), Modified = Now };
        }
    }

    private bool ApplySshTask(StepSpec step)
    {
        var args = step.Args;
        switch (step.Op)
        {
            case "rhcsa_network_remote_user":
                Peers[PeerName].AddNetworkUser(args["user"]);
                // The password the real setup gives the same user.
                Peers[PeerName].SetPassword(args["user"], "redhat-lab");
                return true;
            case "rhcsa_network_local_user":
                AddNetworkUser(args["user"]);
                return true;
            case "rhcsa_network_key_setup":
                // The key somebody set up earlier: the pair here, the public half on serverb.
                var home = HomeFolder(args["user"]);
                var key = NewKey("ed25519", $"{args["user"]}@servera", passphrase: false);
                Put($"{home}/.ssh/id_ed25519", key.Private, args["user"], args["user"], "600");
                Put($"{home}/.ssh/id_ed25519.pub", key.Public, args["user"], args["user"], "644");
                Put($"{home}/.ssh/known_hosts", "serverb ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIsimulated\n", args["user"], args["user"], "644");
                var there = HomeFolder(args["to"]);
                Peers[PeerName].Put($"{there}/.ssh/authorized_keys", key.Public, args["to"], args["to"], "600");
                Peers[PeerName].Files[$"{there}/.ssh"].Owner = args["to"];
                Peers[PeerName].Files[$"{there}/.ssh"].Mode = Octal("700");
                Files[$"{home}/.ssh"].Owner = args["user"];
                Files[$"{home}/.ssh"].Mode = Octal("700");
                return true;
            case "rhcsa_network_remote_sshd":
                var peer = Peers[PeerName];
                peer.Put($"{SshdDropIns}{args["file"]}.conf", $"{args["key"]} {args["value"]}\n", mode: "600");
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
                var there = Peers.GetValueOrDefault(args.GetValueOrDefault("host", PeerName));
                return there is not null && there.IsUnitActive("sshd.service") && SourceTo("172.25.250.11") is not null
                    && IdentityKeys(args["user"], null).Any(k => !k.Passphrase && there.KeyRefused(args["to"], k.Body) is null);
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
    private Result SshFamily(string command, List<string> args, string stdin, string user) => command switch
    {
        "ssh" => Ssh(args, stdin, user),
        "ssh-keygen" => SshKeygen(args, user),
        "ssh-copy-id" => SshCopyId(args, user),
        "sshd" => SshdCommand(args, user),
        _ => Scp(command, args, user),
    };

    private Result SshKeygen(List<string> args, string user)
    {
        string type = "ed25519", passphrase = "";
        string? file = null, comment = null;
        var asked = false;
        for (var i = 0; i < args.Count; i++)
        {
            var next = i + 1 < args.Count ? args[i + 1] : "";
            switch (args[i])
            {
                case "-t": type = next; i++; break;
                case "-f": file = next; i++; break;
                case "-N": passphrase = next; asked = true; i++; break;
                case "-C": comment = next; i++; break;
                case "-b": i++; break;
                case "-q": break;
                default: return Fail("usage: ssh-keygen [-q] [-t ed25519|rsa|ecdsa] [-f file] [-N passphrase] [-C comment]");
            }
        }
        if (type is not ("rsa" or "ed25519" or "ecdsa")) return Fail($"unknown key type {type}");
        var folder = SimMachine.HomeFolder(user) + "/.ssh";
        var path = file is null ? $"{folder}/id_{type}" : Full(file);
        if (machine.Files.ContainsKey(path)) return Fail($"Generating public/private {type} key pair.\n{path} already exists.\nOverwrite (y/n)? n  (remove the old key first if you want a new one)");
        if (path.StartsWith(folder + "/", StringComparison.Ordinal) && !machine.Files.ContainsKey(folder))
            machine.Files[folder] = new SimFile { IsDirectory = true, Owner = user, Group = user, Mode = SimMachine.Octal("700"), Modified = machine.Now };
        var key = SimMachine.NewKey(type, comment ?? $"{user}@{StaticName()}", passphrase.Length > 0);
        if (Write(path, key.Private, user) is { } why) return Fail($"Saving key \"{path}\" failed: {why}");
        machine.Files[path].Mode = SimMachine.Octal("600");
        Write(path + ".pub", key.Public, user);
        machine.Files[path + ".pub"].Mode = SimMachine.Octal("644");
        var print = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(key.Public))).TrimEnd('=');
        return new Result($"Generating public/private {type} key pair.\n"
            + (asked ? "" : "Enter passphrase for key (empty for no passphrase): \nEnter same passphrase again: \n")
            + $"Your identification has been saved in {path}\nYour public key has been saved in {path}.pub\nThe key fingerprint is:\nSHA256:{print} {comment ?? $"{user}@{StaticName()}"}\n");
    }

    // "user@host" as the machine and the user to be there, or what ssh says instead.
    private (SimMachine? Peer, string User, string Host, Result? Error) SshTo(string target, string user, int port)
    {
        var at = target.LastIndexOf('@');
        var (who, host) = at < 0 ? (user, target) : (target[..at], target[(at + 1)..]);
        if (machine.Lookup(host) is not { } found) return (null, who, host, Fail($"ssh: Could not resolve hostname {host}: Name or service not known", 255));
        var address = found.Address;
        var self = address.StartsWith("127.", StringComparison.Ordinal) || machine.OwnAddresses().Contains(address);
        var peer = self ? machine : machine.PeerAt(address);
        if (peer is null) return (null, who, host, Fail($"ssh: connect to host {host} port {port}: {(machine.SourceTo(address) is null ? "Network is unreachable" : "No route to host")}", 255));
        if (!peer.Listens("sshd", port)) return (null, who, host, Fail($"ssh: connect to host {host} port {port}: Connection refused", 255));
        if (!self && !peer.FirewallLets(machine.SourceTo(address)!, port)) return (null, who, host, Fail($"ssh: connect to host {host} port {port}: No route to host", 255));
        return (peer, who, host, null);
    }

    // Logs in: the host key first, then a key when one is accepted, otherwise the password. "then" gets what ssh said
    // on the way, and runs once the login has succeeded.
    private Result SignIn(SimMachine peer, string who, string host, string user, string? identity, bool batch, string strict, Func<string, Result> then)
    {
        var known = SimMachine.HomeFolder(user) + "/.ssh/known_hosts";
        var said = "";
        Result Failed(string why) => new("", 255, said + why);
        void Remember()
        {
            var folder = SimMachine.HomeFolder(user) + "/.ssh";
            if (!machine.Files.ContainsKey(folder)) machine.Files[folder] = new SimFile { IsDirectory = true, Owner = user, Group = user, Mode = SimMachine.Octal("700"), Modified = machine.Now };
            Write(known, $"{host} ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIsimulated\n", user, append: true);
            said = $"Warning: Permanently added '{host}' (ED25519) to the list of known hosts.\n";
        }

        if (machine.Files.GetValueOrDefault(known)?.Content.Contains(host + " ", StringComparison.Ordinal) == true) return Login();
        if (strict is "no" or "accept-new")
        {
            Remember();
            return Login();
        }
        if (batch || strict == "yes" || !CanAsk) return Failed("Host key verification failed.\n");
        Result Answered(string answer)
        {
            if (answer == "yes")
            {
                Remember();
                return Login();
            }
            return answer == "no" ? Failed("Host key verification failed.\n") : Ask("Please type 'yes', 'no' or the fingerprint: ", false, Answered);
        }
        return Ask($"The authenticity of host '{host}' can't be established.\nThis key is not known by any other names.\nAre you sure you want to continue connecting (yes/no/[fingerprint])? ", false, Answered);

        Result Login()
        {
            var folder = SimMachine.HomeFolder(user) + "/.ssh/";
            foreach (var path in identity is not null ? [identity] : SimMachine.KeyNames.Select(n => folder + n))
                if (machine.Files.TryGetValue(path, out var file) && file.Owner == user && (file.Mode & SimMachine.Octal("077")) != 0)
                    said += $"@         WARNING: UNPROTECTED PRIVATE KEY FILE!          @\nPermissions 0{Convert.ToString(file.Mode, 8)} for '{path}' are too open.\nThis private key will be ignored.\n";
            foreach (var key in machine.IdentityKeys(user, identity))
            {
                if (peer.KeyRefused(who, key.Body) is { } reason)
                {
                    peer.Log("sshd", $"Authentication refused for {who}: {reason}");
                    continue;
                }
                if (!key.Passphrase) return then(said);
                if (batch || !CanAsk) continue;
                return Ask("Enter passphrase for key: ", true, _ => then(""), errors: said);
            }
            var passwords = peer.SshdSetting("passwordauthentication", "yes") != "no";
            var denied = $"{who}@{host}: Permission denied ({(passwords ? "publickey,gssapi-keyex,gssapi-with-mic,password" : "publickey,gssapi-keyex,gssapi-with-mic")}).\n";
            if (batch || !passwords || !CanAsk) return Failed(denied);
            var prompt = $"{who}@{host}'s password: ";
            var tries = 0;
            Result Typed(string typed)
            {
                // As on a real server, a refused account is asked like any other and never told why.
                var root = who != "root" || peer.SshdSetting("permitrootlogin", "prohibit-password") == "yes";
                if (root && peer.UserMayUseSsh(who) && peer.CanLogIn(who, typed)) return then("");
                return ++tries < 3 ? Ask(prompt, true, Typed, errors: "Permission denied, please try again.\n") : new Result("", 255, denied);
            }
            return Ask(prompt, true, Typed, errors: said);
        }
    }

    // The names under which this login went out by ssh, by how deep it is, to say so on the way back.
    private readonly Dictionary<int, string> _sshLogins = [];
    private string _left = "";

    private void NoteLeaving() => _left = _sshLogins.Remove(_logins.Count, out var host) ? $"Connection to {host} closed.\n" : "";

    /// <summary>What ssh says once its session has ended, to show after "logout".</summary>
    internal string LeftNote()
    {
        var note = _left;
        _left = "";
        return note;
    }

    private Result SshdCommand(List<string> args, string user)
    {
        if (user != "root") return Fail("bash: sshd: command not found", 127);
        if (args is not (["-t"] or ["-T"])) return Fail("sshd: the practice server has sshd -t and sshd -T. Start and stop it with systemctl.");
        if (machine.SshdConfigError() is { } error) return Fail(error, 255);
        if (args[0] == "-t") return new Result("");
        var shown = new StringBuilder();
        foreach (var port in machine.PortsConfigured()) shown.Append(CultureInfo.InvariantCulture, $"port {port}\n");
        foreach (var (key, fallback) in new[] { ("permitrootlogin", "prohibit-password"), ("pubkeyauthentication", "yes"), ("passwordauthentication", "yes") })
        {
            var value = machine.SshdSetting(key, fallback);
            shown.Append($"{key} {(value == "prohibit-password" ? "without-password" : value)}\n");
        }
        foreach (var key in new[] { "allowusers", "denyusers", "allowgroups", "denygroups" })
            foreach (var name in machine.SshdSetting(key, "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                shown.Append($"{key} {name}\n");
        return new Result(shown.ToString());
    }

    private Result Ssh(List<string> args, string stdin, string user)
    {
        var port = 22;
        string? identity = null, target = null;
        var batch = false;
        var strict = "ask";
        var i = 0;
        for (; i < args.Count && target is null; i++)
        {
            var next = i + 1 < args.Count ? args[i + 1] : "";
            if (args[i] == "-p") { int.TryParse(next, out port); i++; }
            else if (args[i] == "-i") { identity = Full(next); i++; }
            else if (args[i] == "-l") i++;
            else if (args[i] == "-o")
            {
                batch |= next.Equals("BatchMode=yes", StringComparison.OrdinalIgnoreCase);
                if (next.StartsWith("StrictHostKeyChecking=", StringComparison.OrdinalIgnoreCase)) strict = next[(next.IndexOf('=') + 1)..];
                i++;
            }
            else if (args[i].StartsWith('-')) continue;
            else target = args[i];
        }
        if (target is null) return Fail("usage: ssh [-i identity_file] [-p port] [user@]hostname [command]", 255);
        var login = args.IndexOf("-l");
        if (login >= 0 && login + 1 < args.Count && !target.Contains('@')) target = $"{args[login + 1]}@{target}";
        var (peer, who, host, error) = SshTo(target, user, port);
        if (error is not null) return error;
        var rest = args.Skip(i).ToList();
        return SignIn(peer!, who, host, user, identity, batch, strict, said =>
        {
            if (rest.Count > 0)
            {
                var answer = On(peer!, who).Run(string.Join(' ', rest), who, stdin);
                return new Result(answer.Output, answer.Code, said + answer.Error);
            }
            if (!Interactive || Nesting > 0) return new Result("", 0, said);
            Enter(peer!, who);
            _sshLogins[_logins.Count] = host;
            return new Result($"Last login from {machine.Name}\n", 0, said);
        });
    }

    /// <summary>A shell of its own on a machine, as one user, in their home folder.</summary>
    private SimCommands On(SimMachine target, string user)
    {
        var shell = new SimCommands(target) { Interactive = false, Nesting = Nesting + 1, Spent = Spent };
        shell._loginUser = user;
        shell.Cwd = target.HomeDirOf(user);
        return shell;
    }

    private Result SshCopyId(List<string> args, string user)
    {
        string? identity = null, target = null;
        var port = 22;
        for (var i = 0; i < args.Count; i++)
            if (args[i] == "-i" && i + 1 < args.Count) identity = Full(args[++i]);
            else if (args[i] == "-p" && i + 1 < args.Count) int.TryParse(args[++i], out port);
            else if (args[i] == "-o" && i + 1 < args.Count) i++;
            else if (!args[i].StartsWith('-')) target = args[i];
        if (target is null) return Fail("Usage: /usr/bin/ssh-copy-id [-h|-?|-f|-n|-s] [-i [identity_file]] [-p port] [user@]hostname");
        var folder = SimMachine.HomeFolder(user) + "/.ssh/";
        var pub = identity is null
            ? SimMachine.KeyNames.Select(n => folder + n + ".pub").FirstOrDefault(machine.Files.ContainsKey)
            : identity.EndsWith(".pub", StringComparison.Ordinal) ? identity : identity + ".pub";
        if (pub is null || Read(pub, user).Content is not { } key) return Fail("\n/usr/bin/ssh-copy-id: ERROR: No identities found");
        var (peer, who, host, error) = SshTo(target, user, port);
        if (error is not null) return new Result("", 1, $"/usr/bin/ssh-copy-id: ERROR: {error.Error}");
        return SignIn(peer!, who, host, user, identity is null ? null : pub[..^4], batch: false, "ask", said =>
        {
            var home = SimMachine.HomeFolder(who);
            var remoteFolder = home + "/.ssh";
            if (!peer!.Files.ContainsKey(remoteFolder)) peer.Files[remoteFolder] = new SimFile { IsDirectory = true, Owner = who, Group = who, Mode = SimMachine.Octal("700"), Modified = peer.Now };
            var authorized = remoteFolder + "/authorized_keys";
            var had = peer.Files.GetValueOrDefault(authorized)?.Content ?? "";
            if (had.Contains(key.Trim(), StringComparison.Ordinal))
                return new Result("/usr/bin/ssh-copy-id: WARNING: All keys were skipped because they already exist on the remote system.\n", 0, said);
            if (peer.Files.TryGetValue(authorized, out var file)) file.Content = had + key;
            else peer.Put(authorized, key, who, who, "600");
            return new Result($"\nNumber of key(s) added: 1\n\nNow try logging into the machine, with: \"ssh '{target}'\"\nand check to make sure that only the key(s) you wanted were added.\n\n", 0, said);
        });
    }

    // scp [-r] source target, and sftp user@host:file [local]: one side here, the other on serverb.
    private Result Scp(string command, List<string> args, string user)
    {
        var words = new List<string>();
        var recursive = false;
        var preserve = false;
        var port = 22;
        string? identity = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i] == "-P" && i + 1 < args.Count) int.TryParse(args[++i], out port);
            else if (args[i] == "-i" && i + 1 < args.Count) identity = Full(args[++i]);
            else if (args[i] == "-o" && i + 1 < args.Count) i++;
            else if (args[i].StartsWith('-'))
            {
                recursive |= args[i].Contains('r');
                preserve |= args[i].Contains('p');
            }
            else words.Add(args[i]);
        if (command == "sftp")
        {
            if (words is not [var from, ..] || !from.Contains(':'))
                return Fail("The practice server has no interactive sftp. Give the file to fetch: sftp user@host:/path [folder here], or use scp.");
            if (words.Count == 1) words.Add(".");
        }
        if (words.Count < 2) return Fail("usage: scp [-r] [-P port] source ... target");
        var target = words[^1];
        var sources = words.Take(words.Count - 1).ToList();
        var push = Remote(target) is not null;
        var remotes = words.Select(Remote).Where(r => r is not null).Select(r => r!.Value.Who).Distinct().ToList();
        if (remotes.Count == 0 || push && sources.Any(s => Remote(s) is not null) || !push && sources.Any(s => Remote(s) is null))
            return Fail("scp: one of the two sides must be on another machine, written as user@host:path");
        if (remotes.Count > 1) return Fail("scp: the practice server copies from one remote machine at a time");
        var (peer, who, host, error) = SshTo(remotes[0], user, port);
        if (error is not null) return error;
        return SignIn(peer!, who, host, user, identity, batch: false, "ask", greeting =>
        {
            var said = new StringBuilder();
            foreach (var source in sources)
            {
                var (up, down) = (Remote(target), Remote(source));
                var theirs = (up ?? down)!.Value.Path;
                var there = theirs.StartsWith('/') ? theirs : $"{SimMachine.HomeFolder(who)}/{theirs}".TrimEnd('/', '.');
                if (there.Length > 1) there = there.TrimEnd('/');
                var (from, fromPath, fromUser) = down is null ? (machine, Full(source), user) : (peer!, there, who);
                var (to, toPath, toUser) = down is null ? (peer!, there, who) : (machine, Full(target), user);
                if (!from.Files.TryGetValue(fromPath, out var file)) return Fail($"scp: {(down is null ? source : theirs)}: No such file or directory");
                if (!from.Allows(file, fromUser, 4)) return Fail($"scp: {fromPath}: Permission denied");
                if (file.IsDirectory && !recursive) return Fail($"scp: {fromPath}: not a regular file");
                var name = fromPath[(fromPath.LastIndexOf('/') + 1)..];
                var into = to.Files.TryGetValue(toPath, out var existing) && existing.IsDirectory ? $"{toPath}/{name}" : toPath;
                var parent = into[..into.LastIndexOf('/')];
                if (parent.Length > 0 && !to.Files.ContainsKey(parent)) return Fail($"scp: {into}: No such file or directory");
                var folder = to.Files.GetValueOrDefault(into) ?? to.Files.GetValueOrDefault(parent);
                if (folder is not null && !to.Allows(folder, toUser, 2)) return Fail($"scp: {into}: Permission denied");
                foreach (var path in from.Files.Keys.Where(p => p == fromPath || p.StartsWith(fromPath + "/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
                {
                    var item = from.Files[path];
                    var put = into + path[fromPath.Length..];
                    to.Files[put] = new SimFile { Content = item.Content, Owner = toUser, Group = toUser, Mode = item.Mode, IsDirectory = item.IsDirectory, Modified = preserve ? item.Modified : to.Now };
                    if (!item.IsDirectory) said.Append($"{path[(path.LastIndexOf('/') + 1)..],-40}100% {item.Content.Length,5}    {item.Content.Length / 100 + 1}.0KB/s   00:00\n");
                }
            }
            return new Result(said.ToString(), 0, greeting);
        });

        static (string Who, string Path)? Remote(string text) => text.IndexOf(':') is var at and > 0 && !text[..at].Contains('/')
            ? (text[..at], text[(at + 1)..] is { Length: > 0 } path ? path : ".") : null;
    }
}
