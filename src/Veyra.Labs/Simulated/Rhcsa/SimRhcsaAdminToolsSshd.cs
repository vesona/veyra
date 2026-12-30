using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>The SSH server: its configuration files, which are what really decides who gets in.</summary>
public sealed partial class SimMachine
{
    private const string SshdConfig = "/etc/ssh/sshd_config", SshdRunning = "/run/veyra/sshd.conf";

    private void SetUpSshServer()
    {
        var host = Files.ContainsKey(PeerMarker) ? "serverb" : "servera";
        if (!Files.ContainsKey(SshdConfig))
        {
            Put(SshdConfig,
                "#\t$OpenBSD: sshd_config,v 1.104 2021/07/02 05:11:21 dtucker Exp $\n\n"
                + "# This is the sshd server system-wide configuration file.  See\n# sshd_config(5) for more information.\n\n"
                + "# To modify the system-wide sshd configuration, create a  *.conf  file under\n#  /etc/ssh/sshd_config.d/  which will be automatically included below\n"
                + "Include /etc/ssh/sshd_config.d/*.conf\n\n"
                + "# If you want to change the port on a SELinux system, you have to tell\n# SELinux about this change.\n# semanage port -a -t ssh_port_t -p tcp #PORTNUMBER\n#\n"
                + "#Port 22\n#AddressFamily any\n#ListenAddress 0.0.0.0\n\n# Authentication:\n\n#LoginGraceTime 2m\n#PermitRootLogin prohibit-password\n#StrictModes yes\n#MaxAuthTries 6\n\n"
                + "#PubkeyAuthentication yes\n\nAuthorizedKeysFile\t.ssh/authorized_keys\n\n#PasswordAuthentication yes\n#PermitEmptyPasswords no\n\n"
                + "# override default of no subsystems\nSubsystem\tsftp\t/usr/libexec/openssh/sftp-server\n", "root", "root", "600");
            Put("/etc/ssh/sshd_config.d/40-redhat-crypto-policies.conf", "# This system is following system-wide crypto policy.\nInclude /etc/crypto-policies/back-ends/opensshserver.config\n", "root", "root", "600");
            Put("/etc/ssh/sshd_config.d/50-redhat.conf", "SyslogFacility AUTHPRIV\n\nChallengeResponseAuthentication no\n\nGSSAPIAuthentication yes\nGSSAPICleanupCredentials no\n\nUsePAM yes\n\nX11Forwarding yes\n\nPrintMotd no\n", "root", "root", "600");
            Files["/etc/ssh/sshd_config.d"].Mode = Octal("700");
            Put("/etc/ssh/ssh_config", "# This is the ssh client system-wide configuration file.  See\n# ssh_config(5) for more information.\n\nInclude /etc/ssh/ssh_config.d/*.conf\n");
            Put("/etc/ssh/ssh_config.d/50-redhat.conf", "Match final all\n\tGSSAPIAuthentication yes\n\tForwardX11Trusted yes\n");
        }
        var key = SimCommands.MakeKey("ed25519", 256, "host " + host);
        Put("/etc/ssh/ssh_host_ed25519_key.pub", $"ssh-ed25519 {key} \n");
        Put("/etc/ssh/ssh_host_ed25519_key", "-----BEGIN OPENSSH PRIVATE KEY-----\n-----END OPENSSH PRIVATE KEY-----\n", "root", "root", "600");
    }

    private static readonly Dictionary<string, string> SshdKeywords = new[]
    {
        "Port", "AddressFamily", "ListenAddress", "HostKey", "Include", "PermitRootLogin", "PubkeyAuthentication", "PasswordAuthentication",
        "PermitEmptyPasswords", "KbdInteractiveAuthentication", "ChallengeResponseAuthentication", "GSSAPIAuthentication", "GSSAPICleanupCredentials",
        "UsePAM", "X11Forwarding", "PrintMotd", "PrintLastLog", "SyslogFacility", "LogLevel", "Subsystem", "AuthorizedKeysFile", "AllowUsers", "DenyUsers",
        "AllowGroups", "DenyGroups", "MaxAuthTries", "MaxSessions", "LoginGraceTime", "StrictModes", "Banner", "ClientAliveInterval", "ClientAliveCountMax",
        "UseDNS", "AllowTcpForwarding", "AllowAgentForwarding", "AuthenticationMethods", "Match", "TCPKeepAlive", "Compression", "MaxStartups", "RekeyLimit",
        "IgnoreRhosts", "HostbasedAuthentication", "PermitTTY", "GatewayPorts", "PidFile", "Ciphers", "MACs", "KexAlgorithms", "PerSourcePenalties",
    }.ToDictionary(k => k.ToLowerInvariant(), k => k);

    /// <summary>
    /// What the configuration files say now, as sshd reads them: included files where they are included, the first value
    /// of a keyword winning, and "Match User" blocks kept apart as "user:NAME:keyword". The second part is what sshd -t
    /// complains of.
    /// </summary>
    internal (Dictionary<string, string> Settings, List<string> Errors) ReadSshdConfig()
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = new List<string>();
        var match = "";
        void Load(string path, int depth)
        {
            var lines = (Files.GetValueOrDefault(path)?.Content ?? "").Split('\n');
            for (var n = 0; n < lines.Length; n++)
            {
                var line = lines[n].Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var cut = line.IndexOfAny([' ', '\t', '=']);
                var (word, value) = cut < 0 ? (line, "") : (line[..cut], line[(cut + 1)..].Trim(' ', '\t', '=', '"'));
                var key = word.ToLowerInvariant();
                if (!SshdKeywords.ContainsKey(key)) { errors.Add($"{path}: line {n + 1}: Bad configuration option: {word}"); continue; }
                if (value.Length == 0) { errors.Add($"{path} line {n + 1}: missing argument."); continue; }
                if (key == "include")
                {
                    if (depth > 4) continue;
                    var pattern = new Regex(@"\A" + Regex.Escape(value.StartsWith('/') ? value : "/etc/ssh/" + value).Replace(@"\*", "[^/]*") + @"\z", RegexOptions.None, TimeSpan.FromSeconds(1));
                    foreach (var each in Files.Keys.Where(k => pattern.IsMatch(k)).Order(StringComparer.Ordinal).ToList()) Load(each, depth + 1);
                    continue;
                }
                if (key == "match")
                {
                    var words = value.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    match = words is ["all" or "All"] ? "" : words.Length == 2 && words[0].Equals("user", StringComparison.OrdinalIgnoreCase) ? $"user:{words[1]}:" : "ignored:";
                    continue;
                }
                var allowed = key switch
                {
                    "permitrootlogin" => (string[])["yes", "no", "prohibit-password", "without-password", "forced-commands-only"],
                    "passwordauthentication" or "pubkeyauthentication" or "permitemptypasswords" or "usepam" or "x11forwarding" or "strictmodes"
                        or "kbdinteractiveauthentication" or "gssapiauthentication" or "printmotd" => ["yes", "no"],
                    _ => null,
                };
                if (allowed is not null && !allowed.Contains(value)) { errors.Add($"{path} line {n + 1}: unsupported option \"{value}\"."); continue; }
                if (key == "port" && !(int.TryParse(value, out var port) && port is > 0 and < 65536)) { errors.Add($"{path} line {n + 1}: Badly formatted port number."); continue; }
                var name = match + key;
                if (key is "allowusers" or "denyusers" or "allowgroups" or "denygroups" or "port" && settings.TryGetValue(name, out var earlier)) settings[name] = earlier + " " + value;
                else settings.TryAdd(name, value);
            }
        }
        Load(SshdConfig, 0);
        if (!Files.ContainsKey(SshdConfig)) errors.Add($"{SshdConfig}: No such file or directory");
        return (settings, errors);
    }

    private string? StartingSshd()
    {
        var (settings, errors) = ReadSshdConfig();
        if (errors.Count > 0)
        {
            foreach (var error in errors) Log("sshd[1201]", error);
            return "Job for sshd.service failed because the control process exited with error code.\n"
                + "See \"systemctl status sshd.service\" and \"journalctl -xeu sshd.service\" for details.";
        }
        var ports = settings.GetValueOrDefault("port", "22").Split(' ').Where(p =>
        {
            var denied = false;
            SelinuxBind("sshd", int.Parse(p, System.Globalization.CultureInfo.InvariantCulture), ref denied);
            if (denied) Log("sshd[1201]", $"error: Bind to port {p} on 0.0.0.0 failed: Permission denied.");
            return !denied;
        }).ToList();
        if (ports.Count == 0)
            return "Job for sshd.service failed because the control process exited with error code.\n"
                + "See \"systemctl status sshd.service\" and \"journalctl -xeu sshd.service\" for details.";
        settings["port"] = string.Join(' ', ports);
        Put(SshdRunning, string.Concat(settings.Select(s => $"{s.Key}\t{s.Value}\n")), "root", "root", "600");
        return null;
    }

    /// <summary>A setting of the running server, for one who logs in.</summary>
    internal string Sshd(string keyword, string user, string otherwise)
    {
        var lines = (Files.GetValueOrDefault(SshdRunning)?.Content ?? "").Split('\n');
        foreach (var name in new[] { $"user:{user}:{keyword}", keyword })
            if (lines.FirstOrDefault(l => l.StartsWith(name + "\t", StringComparison.Ordinal)) is { } line)
                return line[(name.Length + 1)..];
        return otherwise;
    }

    /// <summary>
    /// Whether the running server lets this user in this way: "publickey", "password", or "publickey,password" for both together.
    /// AuthenticationMethods, when it is set, names every way that is enough.
    /// </summary>
    internal bool SshTakes(string way, string user)
    {
        if (way.Contains("publickey", StringComparison.Ordinal) && Sshd("pubkeyauthentication", user, "yes") != "yes") return false;
        if (way.Contains("password", StringComparison.Ordinal) && Sshd("passwordauthentication", user, "yes") != "yes") return false;
        var enough = Sshd("authenticationmethods", user, "any");
        return enough == "any" ? !way.Contains(',') : enough.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(way);
    }

    /// <summary>Whether the running server takes connections on this port.</summary>
    internal bool SshListens(int port) => IsUnitActive("sshd.service")
        && Sshd("port", "", "22").Split(' ').Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

public sealed partial class SimCommands
{
    private Result SshdCommand(List<string> args, string user)
    {
        if (user != "root") return Fail("bash: sshd: command not found", 127);
        if (args is not (["-t"] or ["-T"])) return Fail("sshd: the practice server has sshd -t and sshd -T. Start and stop it with systemctl.");
        var (settings, errors) = machine.ReadSshdConfig();
        if (errors.Count > 0) return Fail(string.Join('\n', errors) + (errors.Any(e => e.Contains("Bad configuration", StringComparison.Ordinal))
            ? $"\n{SshdConfigPath(errors)}: terminating, {errors.Count} bad configuration options" : ""), 255);
        if (args[0] == "-t") return new Result("");
        var shown = new StringBuilder();
        foreach (var (key, fallback) in new[] { ("port", "22"), ("permitrootlogin", "prohibit-password"), ("pubkeyauthentication", "yes"),
            ("passwordauthentication", "yes"), ("permitemptypasswords", "no"), ("maxauthtries", "6"), ("usepam", "no"), ("x11forwarding", "no"), ("authorizedkeysfile", ".ssh/authorized_keys") })
        {
            var value = settings.GetValueOrDefault(key, fallback);
            if (key == "port") foreach (var port in value.Split(' ')) shown.Append($"port {port}\n");
            else shown.Append($"{key} {(value == "prohibit-password" ? "without-password" : value)}\n");
        }
        shown.Append($"authenticationmethods {settings.GetValueOrDefault("authenticationmethods", "any")}\n");
        foreach (var key in new[] { "allowusers", "denyusers", "allowgroups", "denygroups" })
            if (settings.TryGetValue(key, out var names))
                foreach (var name in names.Split(' ')) shown.Append($"{key} {name}\n");
        return new Result(shown.ToString());

        static string SshdConfigPath(List<string> errors) => errors[0].Split([':', ' '])[0];
    }
}
