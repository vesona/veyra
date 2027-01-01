using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>ssh: finding the other machine, its host key, and proving who is asking.</summary>
public sealed partial class SimCommands
{
    private sealed class SshOptions
    {
        public readonly List<string> Identities = [];
        public string? User;
        public int Port;
        public bool Batch;
        public bool Keys = true, Passwords = true;
        public string Strict = "ask";

        /// <summary>One "-o Name=value". False when it is one this server does not have.</summary>
        public bool Set(string option)
        {
            var at = option.IndexOfAny(['=', ' ']);
            if (at < 0) return false;
            var (name, value) = (option[..at].ToLowerInvariant(), option[(at + 1)..].Trim());
            if (name == "stricthostkeychecking") Strict = value;
            else if (name == "batchmode") Batch = value == "yes";
            else if (name == "port" && int.TryParse(value, out var port)) Port = port;
            else if (name == "user") User ??= value;
            else if (name == "identityfile") Identities.Add(value);
            else if (name == "pubkeyauthentication") Keys = value != "no";
            else if (name == "passwordauthentication") Passwords = value != "no";
            else if (name == "preferredauthentications") (Keys, Passwords) = (value.Split(',').Contains("publickey"), value.Split(',').Contains("password"));
            else return name is "connecttimeout" or "userknownhostsfile" or "loglevel";
            return true;
        }
    }

    // The names under which this login went out by ssh, by how deep it is, to say so on the way back.
    private readonly Dictionary<int, string> _sshLogins = [];
    private string _left = "";

    // How deep the shells are that are no login shells, such as those of "su NAME" and "bash".
    private readonly HashSet<int> _plainShells = [];

    internal bool InLoginShell => !_plainShells.Contains(_logins.Count);

    private void NoteLeaving() => _left = (_plainShells.Remove(_logins.Count) ? "exit\n" : "logout\n")
        + (_sshLogins.Remove(_logins.Count, out var host) ? $"Connection to {host} closed.\n" : "");

    /// <summary>What a shell says as it ends, and then ssh about its session.</summary>
    internal string LeftNote()
    {
        var note = _left;
        _left = "";
        return note;
    }

    // The machine the learner started on, which knows the others.
    private SimMachine FirstMachine => _logins.Count > 0 ? _logins.Last().Machine : machine;

    private SimMachine? FindHost(string host)
    {
        var name = host.ToLowerInvariant();
        if (name is "localhost" or "127.0.0.1" or "::1") return machine;
        var line = (machine.Files.GetValueOrDefault("/etc/hosts")?.Content ?? "").Split('\n')
            .Select(l => l.Split('#')[0].Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(w => w.Length > 1 && w.Contains(name));
        var known = line is null ? [name] : line.ToList();
        var first = FirstMachine;
        // Any other name the server can look up, by DNS or the hosts file, or a plain address.
        if (machine.Lookup(name) is { } found)
        {
            if (machine.OwnAddresses().Contains(found.Address)) return machine;
            if (machine.PeerAt(found.Address) is { } peer) return peer;
        }
        foreach (var each in first.Peers.Values.Prepend(first).Prepend(machine))
            if (known.Any(k => k == each.Name || k == each.Name + ".lab.example.com")) return each;
        return null;
    }

    private string AddressOf(SimMachine of) => of.Wire is { } plug ? plug.Address.Address ?? "0.0.0.0"
        : of.Name == "serverb" ? "172.25.250.11" : "172.25.250.10";

    /// <summary>A shell of its own on a machine, as one user, in their home folder.</summary>
    private SimCommands On(SimMachine target, string user)
    {
        var shell = new SimCommands(target) { Interactive = false, Nesting = Nesting + 1, Spent = Spent };
        shell._loginUser = user;
        shell.Cwd = HomeOf(user);
        return shell;
    }

    /// <summary>Whether a short name in the user's settings leads to an account, their own unless given, with the key of this name.</summary>
    internal bool PointsToKey(string host, string key, string user, string? account = null)
    {
        var options = new SshOptions();
        FromClientConfig(host, options, user);
        return (options.User ?? user) == (account ?? user) && options.Identities.Any(i => i.EndsWith("/" + key, StringComparison.Ordinal));
    }

    // ~/.ssh/config: a short name for a server, with its user, port and key.
    private string FromClientConfig(string host, SshOptions options, string user)
    {
        var (content, _) = Read(HomeOf(user) + "/.ssh/config", user);
        var applies = false;
        var real = host;
        foreach (var line in Lines(content ?? ""))
        {
            var words = line.Trim().Split((char[])[' ', '\t', '='], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 2 || words[0].StartsWith('#')) continue;
            var key = words[0].ToLowerInvariant();
            if (key == "host") applies = words.Skip(1).Any(w => Glob(w, true).IsMatch(host));
            else if (!applies) continue;
            else if (key == "hostname") real = words[1];
            else if (key == "user") options.User ??= words[1];
            else if (key == "port" && options.Port == 0 && int.TryParse(words[1], out var port)) options.Port = port;
            else if (key == "identityfile") options.Identities.Add(words[1]);
            else if (key is "stricthostkeychecking" && options.Strict == "ask") options.Strict = words[1];
        }
        return real;
    }

    /// <summary>
    /// Connects and logs in, asking on the way whatever ssh would ask, then carries on with the other machine and the
    /// name logged in as. <paramref name="closing"/> is what the program on top of ssh adds when it fails.
    /// </summary>
    private Result Connect(string spec, SshOptions options, string user, Func<SimMachine, string, Result> then, string closing = "")
    {
        var at = spec.LastIndexOf('@');
        var typed = spec[(at + 1)..];
        if (at > 0) options.User = spec[..at];
        var host = FromClientConfig(typed, options, user);
        var remoteUser = options.User ?? user;
        var port = options.Port == 0 ? 22 : options.Port;
        var errors = new StringBuilder();
        Result Lost(string why) => new("", 255, errors + why + "\n" + closing);

        var target = FindHost(host);
        if (target is null) return Lost($"ssh: Could not resolve hostname {host}: Name or service not known");
        // Between two machines the way there has to exist, and the other side's firewall has to let it in.
        if (!ReferenceEquals(target, machine))
        {
            if (machine.SourceTo(AddressOf(target)) is not { } source) return Lost($"ssh: connect to host {host} port {port}: Network is unreachable");
            if (target.SshListens(port) && !target.FirewallLets(source, port)) return Lost($"ssh: connect to host {host} port {port}: No route to host");
        }
        if (!target.SshListens(port)) return Lost($"ssh: connect to host {host} port {port}: Connection refused");

        var hostKey = (target.Files.GetValueOrDefault("/etc/ssh/ssh_host_ed25519_key.pub")?.Content ?? "").Split(' ') is [var type, var blob, ..] ? $"{type} {blob}" : "ssh-ed25519 none";
        var known = port == 22 ? host : $"[{host}]:{port}";
        var knownFile = HomeOf(user) + "/.ssh/known_hosts";
        var lines = Lines(Read(knownFile, user).Content ?? "");
        var entry = lines.FirstOrDefault(l => l.Split(' ')[0].Split(',').Contains(known));
        var print = Fingerprint(hostKey.Split(' ')[1]);
        void Remember()
        {
            SshFolder(machine, user);
            Write(knownFile, $"{known} {hostKey}\n", user, append: true);
            errors.Append($"Warning: Permanently added '{known}' (ED25519) to the list of known hosts.\n");
        }

        if (entry is not null && !entry.EndsWith(hostKey, StringComparison.Ordinal) && options.Strict != "no")
            return Lost("@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\n@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @\n@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\n"
                + "IT IS POSSIBLE THAT SOMEONE IS DOING SOMETHING NASTY!\n" + $"The fingerprint for the ED25519 key sent by the remote host is\n{print}.\n"
                + $"Add correct host key in {knownFile} to get rid of this message.\nOffending ED25519 key in {knownFile}:{lines.IndexOf(entry) + 1}\nHost key verification failed.");
        if (entry is not null) return Login();
        if (options.Strict is "no" or "accept-new") { Remember(); return Login(); }
        if (!CanAsk || options.Batch || options.Strict == "yes") return Lost("Host key verification failed.");

        var question = $"The authenticity of host '{known} ({AddressOf(target)})' can't be established.\nED25519 key fingerprint is {print}.\nThis key is not known by any other names.\nAre you sure you want to continue connecting (yes/no/[fingerprint])? ";
        Result Answered(string answer)
        {
            if (answer == "yes" || answer == print) { Remember(); return Login(); }
            if (answer == "no") return Lost("Host key verification failed.");
            return Ask("Please type 'yes', 'no' or the fingerprint: ", false, Answered);
        }
        return Ask(question, false, Answered);

        Result Login()
        {
            var said = errors.ToString();
            errors.Clear();
            var result = Authenticate(target, host, remoteUser, user, options, then, closing);
            return result with { Error = said + result.Error };
        }
    }

    private bool AllowedIn(SimMachine target, string name)
    {
        var groups = target.GroupsOf(name).ToHashSet(StringComparer.Ordinal);
        string[] Listed(string key) => target.Sshd(key, name, "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Named(string[] list) => list.Any(p => Glob(p.Split('@')[0], false).IsMatch(name));
        bool InGroup(string[] list) => list.Any(p => groups.Any(Glob(p, false).IsMatch));
        return target.UserExists(name) && !Named(Listed("denyusers")) && !InGroup(Listed("denygroups"))
            && (Listed("allowusers") is not { Length: > 0 } only || Named(only))
            && (Listed("allowgroups") is not { Length: > 0 } members || InGroup(members));
    }

    // What sshd writes about a sign-in: "journalctl -u sshd" shows it, and rsyslog copies it to /var/log/secure.
    private static void SshdSays(SimMachine target, string message)
    {
        target.Note("sshd-session[1311]", message, 6, "sshd.service", "authpriv");
        target.Syslog();
    }

    // Whether the server takes this public key for this account. As sshd, it ignores files others could have written.
    private static bool Trusts(SimMachine target, string name, string blob)
    {
        var home = target.HomeDirOf(name);
        foreach (var listed in target.Sshd("authorizedkeysfile", name, ".ssh/authorized_keys").Split(' '))
        {
            var path = listed.Replace("%h", home, StringComparison.Ordinal).Replace("%u", name, StringComparison.Ordinal);
            if (!path.StartsWith('/')) path = home + "/" + path;
            if (!target.Files.TryGetValue(path, out var file) || !file.Content.Split('\n').Any(l => !l.TrimStart().StartsWith('#') && l.Split(' ').Contains(blob))) continue;
            // sshd reads the file as the person who signs in, so one that only root may open is no use.
            var closed = target.Files.TryGetValue(path[..path.LastIndexOf('/')], out var folder) && !target.Allows(folder, name, 1);
            if (closed || !target.Allows(file, name, 4)) continue;
            if (target.Sshd("strictmodes", name, "yes") == "yes")
            {
                var loose = new[] { home, path[..path.LastIndexOf('/')], path }.FirstOrDefault(p =>
                    target.Files.TryGetValue(p, out var f) && ((f.Mode & 0b000_010_010) != 0 || (f.Owner != name && f.Owner != "root")));
                if (loose is not null)
                {
                    SshdSays(target, $"Authentication refused: bad ownership or modes for {(target.Files[loose].IsDirectory ? "directory" : "file")} {loose}");
                    continue;
                }
            }
            return true;
        }
        return false;
    }

    private Result Authenticate(SimMachine target, string host, string remoteUser, string user, SshOptions options, Func<SimMachine, string, Result> then, string closing)
    {
        // The other machine keeps its account files up to date before they are asked anything.
        new SimCommands(target).SyncAccountFiles();
        var root = target.Sshd("permitrootlogin", remoteUser, "prohibit-password");
        var allowed = AllowedIn(target, remoteUser) && !(remoteUser == "root" && root == "no");
        var (keys, passwords, both) = (target.SshTakes("publickey", remoteUser), target.SshTakes("password", remoteUser), target.SshTakes("publickey,password", remoteUser));
        // A server that wants a key and a password asks for the password once it has the key.
        var hasKey = false;
        var warnings = new StringBuilder();
        var from = $"from {AddressOf(machine)} port 50522";
        var known = target.UserExists(remoteUser);
        if (!known) SshdSays(target, $"Invalid user {remoteUser} {from}");
        else if (!AllowedIn(target, remoteUser) && (target.Sshd("denyusers", remoteUser, "") + target.Sshd("allowusers", remoteUser, "")).Length > 0)
            SshdSays(target, $"User {remoteUser} from {AddressOf(machine)} not allowed because {(target.Sshd("denyusers", remoteUser, "").Split(' ').Contains(remoteUser) ? "listed in DenyUsers" : "not listed in AllowUsers")}");
        Result Denied()
        {
            SshdSays(target, $"Connection closed by {(known ? "authenticating" : "invalid")} user {remoteUser} {AddressOf(machine)} port 50522 [preauth]");
            var ways = target.Sshd("authenticationmethods", remoteUser, "any") == "any" ? "publickey,gssapi-keyex,gssapi-with-mic" + (passwords ? ",password" : "")
                : hasKey ? "password" : string.Join(',', new[] { keys || both ? "publickey" : "", passwords ? "password" : "" }.Where(w => w.Length > 0));
            return new("", 255, $"{warnings}{remoteUser}@{host}: Permission denied ({ways}).\n{closing}");
        }

        Result In(SshKey? by = null)
        {
            var kind = by?.Type.Contains("rsa", StringComparison.Ordinal) == true ? "RSA" : by?.Type.Contains("ecdsa", StringComparison.Ordinal) == true ? "ECDSA" : "ED25519";
            SshdSays(target, by is null ? $"Accepted password for {remoteUser} {from} ssh2" : $"Accepted publickey for {remoteUser} {from} ssh2: {kind} {Fingerprint(by.Blob)}");
            // The account is looked at after the key or password is accepted, as PAM does.
            if (target.AccountRefusal(remoteUser) is { } refused)
                return new Result("", 255, $"{warnings}{refused}\nConnection closed by {AddressOf(target)} port 22\n");
            if (target.PasswordDue(remoteUser) is { } due)
                return new Result("", 1, $"{warnings}{due}\nPassword change required. Log in at the console or use su to set a new one.\n");
            if (target.FindUser(remoteUser) is { } entry && SimMachine.IsNoLoginShell(entry.Shell))
                return new Result("This account is currently not available.\n", 1, warnings.ToString());
            var result = then(target, remoteUser);
            return result with { Error = warnings + result.Error };
        }

        Result KeyFits(SshKey fits)
        {
            if (keys) return In(fits);
            hasKey = true;
            return Password();
        }

        var offered = options.Identities.Count > 0 ? options.Identities.ToList()
            : new[] { "id_rsa", "id_ecdsa", "id_ed25519" }.Select(n => $"{HomeOf(user)}/.ssh/{n}").ToList();
        foreach (var identity in offered)
        {
            var path = Full(identity);
            if (!machine.Files.TryGetValue(path, out var file))
            {
                if (options.Identities.Count > 0) warnings.Append($"Warning: Identity file {identity} not accessible: No such file or directory.\n");
                continue;
            }
            if (file.Owner == user && (file.Mode & 0b000_111_111) != 0)
            {
                warnings.Append("@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\n@         WARNING: UNPROTECTED PRIVATE KEY FILE!          @\n@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\n"
                    + $"Permissions 0{Convert.ToString(file.Mode, 8)} for '{path}' are too open.\nIt is required that your private key files are NOT accessible by others.\nThis private key will be ignored.\n");
                continue;
            }
            if (Read(path, user).Content is not { } content || ReadKey(content) is not { } key) continue;
            if (!allowed || !options.Keys || !(keys || both) || !Trusts(target, remoteUser, key.Blob)) continue;
            if (key.Pass.Length == 0) return KeyFits(key);
            if (!CanAsk || options.Batch) continue;
            var tries = 0;
            Result Phrase(string typed) => Hash(typed) == key.Pass ? KeyFits(key)
                : ++tries < 3 ? Ask($"Enter passphrase for key '{path}': ", true, Phrase) : Password();
            return Ask($"Enter passphrase for key '{path}': ", true, Phrase, errors: warnings.ToString());
        }
        return Password();

        Result Password()
        {
            if (!(passwords || hasKey) || !options.Passwords || !CanAsk || options.Batch) return Denied();
            var prompt = $"{remoteUser}@{host}'s password: ";
            var tries = 0;
            Result Typed(string typed)
            {
                if (allowed && !(remoteUser == "root" && root != "yes") && !target.LockedUsers.GetValueOrDefault(remoteUser) && target.PasswordMatches(remoteUser, typed)) return In();
                SshdSays(target, $"Failed password for {(known ? "" : "invalid user ")}{remoteUser} {from} ssh2");
                return ++tries < 3 ? Ask(prompt, true, Typed, errors: "Permission denied, please try again.\n") : Denied();
            }
            return Ask(prompt, true, Typed, errors: warnings.ToString());
        }
    }

    private Result Ssh(List<string> args, string stdin, string user)
    {
        const string Use = "usage: ssh [-i identity_file] [-l login_name] [-o option] [-p port]\n           destination [command [argument ...]]";
        var options = new SshOptions();
        var i = 0;
        for (; i < args.Count && args[i].StartsWith('-'); i++)
        {
            var a = args[i];
            if (a.Length == 2 && a[1] is 'i' or 'l' or 'p' or 'o' && i + 1 < args.Count)
            {
                var value = args[++i];
                if (a[1] == 'i') options.Identities.Add(value);
                else if (a[1] == 'l') options.User = value;
                else if (a[1] == 'o') { if (!options.Set(value)) return Fail($"ssh: the practice server does not have -o {value}", 255); }
                else if (!int.TryParse(value, out options.Port)) return Fail($"Bad port '{value}'", 255);
            }
            else if (a is not ("-t" or "-q" or "-n" or "-4" or "-T")) return Fail($"ssh: the practice server does not have {a}\n{Use}", 255);
        }
        if (i >= args.Count) return Fail(Use, 255);
        var spec = args[i];
        var command = string.Join(' ', args.Skip(i + 1));
        var named = spec[(spec.LastIndexOf('@') + 1)..];
        return Connect(spec, options, user, (target, remoteUser) =>
        {
            if (command.Length > 0) return On(target, remoteUser).Run(command, remoteUser, stdin);
            if (!CanAsk) return Fail("Pseudo-terminal will not be allocated because stdin is not a terminal.\nssh: inside a script, give ssh a command to run: ssh HOST COMMAND", 255);
            var hello = Enter(target, remoteUser);
            _sshLogins[_logins.Count] = named;
            return hello ?? new Result("");
        });
    }

    // ~/.ssh, made as ssh makes it.
    private static void SshFolder(SimMachine on, string user)
    {
        var folder = on.HomeDirOf(user) + "/.ssh";
        if (on.Files.ContainsKey(folder) || !on.Files.ContainsKey(on.HomeDirOf(user))) return;
        on.Files[folder] = new SimFile { IsDirectory = true, Owner = user, Group = user, Mode = SimMachine.Octal("700"), Modified = on.Now };
    }
}
