namespace Veyra.Labs.Environments;

/// <summary>
/// Real Rocky Linux scripts for the network tasks. The machine is servera with a spare card (enp2s0); serverb is a
/// second machine the person who prepares the lab provides, reachable as root with a key.
/// </summary>
public static partial class RhcsaCatalog
{
    private const string OnPeer = "ssh -o BatchMode=yes root@serverb";

    private static string? NetworkScript(string op, IReadOnlyDictionary<string, string> args) => op switch
    {
        "rhcsa_network_profile" =>
            $"nmcli con add type ethernet ifname {args["device"]} con-name {args["name"]} ipv4.method {args.GetValueOrDefault("method", "manual")}"
            + (args.ContainsKey("address") ? $" ipv4.addresses {args["address"]}" : "")
            + (args.ContainsKey("gateway") ? $" ipv4.gateway {args["gateway"]}" : "")
            + $" connection.autoconnect {args.GetValueOrDefault("autoconnect", "yes")}",
        "rhcsa_network_name" => $"hostnamectl set-hostname {args["name"]}",
        "rhcsa_network_hosts" => $"sed -i \"/[[:space:]]{args["name"]}\\b/d\" /etc/hosts && echo {args["address"]} {args["name"]} >> /etc/hosts",
        "rhcsa_network_zone" => "true"
            + (args.TryGetValue("service", out var s) ? $" && firewall-cmd --permanent --zone={args["zone"]} --add-service={s}" : "")
            + (args.TryGetValue("port", out var p) ? $" && firewall-cmd --permanent --zone={args["zone"]} --add-port={p}" : "")
            + (args.TryGetValue("source", out var f) ? $" && firewall-cmd --permanent --zone={args["zone"]} --add-source={f}" : "")
            + (args.TryGetValue("remove", out var r) ? $" && firewall-cmd --permanent --zone={args["zone"]} --remove-service={r}" : "")
            + " && firewall-cmd --reload",
        "rhcsa_network_web" =>
            $"dnf install -y httpd policycoreutils-python-utils && sed -i \"s/^Listen 80$/Listen {args.GetValueOrDefault("port", "80")}/\" /etc/httpd/conf/httpd.conf"
            + $" && echo {args.GetValueOrDefault("page", "intranet")} > /var/www/html/index.html && systemctl enable --now httpd",
        "rhcsa_network_local_user" => $"id {args["user"]} || useradd {args["user"]}",
        "rhcsa_network_remote_user" => $"{OnPeer} \"id {args["user"]} || useradd {args["user"]}; echo {args["user"]}:redhat-lab | chpasswd\"",
        "rhcsa_network_key_setup" =>
            $"runuser -l {args["user"]} -c \"mkdir -p -m 700 .ssh && test -f .ssh/id_ed25519 || ssh-keygen -q -N \\\"\\\" -f .ssh/id_ed25519\""
            + $" && runuser -l {args["user"]} -c \"ssh-keyscan serverb >> .ssh/known_hosts\""
            + $" && k=$(cat /home/{args["user"]}/.ssh/id_ed25519.pub) && {OnPeer} \"install -d -m 700 -o {args["to"]} -g {args["to"]} /home/{args["to"]}/.ssh"
            + $" && echo $k > /home/{args["to"]}/.ssh/authorized_keys && chown {args["to"]}: /home/{args["to"]}/.ssh/authorized_keys"
            + $" && restorecon -R /home/{args["to"]}/.ssh\"",
        "rhcsa_network_remote_mode" => $"{OnPeer} chmod {args["mode"]} {args["path"]}",
        "rhcsa_network_remote_sshd" => $"{OnPeer} \"echo {args["key"]} {args["value"]} > /etc/ssh/sshd_config.d/{args["file"]}.conf; systemctl restart sshd\"",
        "rhcsa_network_remote_file" => $"{OnPeer} \"echo {args.GetValueOrDefault("text", "quarterly-report")} > {args["path"]}\"",
        "rhcsa_network_export" =>
            $"dnf install -y nfs-utils && {OnPeer} \"dnf install -y nfs-utils && mkdir -p {args["path"]} && chmod {args.GetValueOrDefault("mode", "777")} {args["path"]}"
            + $" && echo {args.GetValueOrDefault("text", "shared-files")} > {args["path"]}/{args.GetValueOrDefault("file", "readme")}"
            + $" && (grep -q ^{args["path"]} /etc/exports || echo \\\"{args["path"]} *({args.GetValueOrDefault("access", "rw")},sync)\\\" >> /etc/exports)"
            + $" && systemctl enable --now nfs-server && exportfs -ra && firewall-cmd --permanent --add-service=nfs{(args.ContainsKey("listed") ? " --add-service=mountd --add-service=rpc-bind" : "")} && firewall-cmd --reload\"",
        "rhcsa_network_remote_home" =>
            $"{OnPeer} \"id {args["user"]} || useradd -d {args["base"]}/{args["user"]} {args["user"]}\""
            + $" && id {args["user"]} || useradd -M -d /rhome/{args["user"]} -u $({OnPeer} id -u {args["user"]}) {args["user"]}",
        "rhcsa_network_autofs_installed" => "dnf install -y autofs nfs-utils",
        _ => null,
    };

    private static string? NetworkCheck(string type, IReadOnlyDictionary<string, string> args) => type switch
    {
        "rhcsa_network_address" => $"ip -o addr show dev {args["device"]} | grep -qiw {args["address"]}",
        "rhcsa_network_static" =>
            $"c=$(nmcli -g GENERAL.CONNECTION dev show {args["device"]}) && test \"$(nmcli -g {args.GetValueOrDefault("family", "ipv4")}.method con show \"$c\")\" = manual",
        "rhcsa_network_gateway" => $"{{ ip route; ip -6 route; }} | grep -qiw \"via {args["gateway"]} dev {args["device"]}\"",
        // With a device, the setting must also be in the profile that card uses.
        "rhcsa_network_dns" => $"grep -qx \"nameserver {args["server"]}\" /etc/resolv.conf" + InProfileOf(args, "dns", "server"),
        "rhcsa_network_search" => $"grep ^search /etc/resolv.conf | grep -qw {args["domain"]}" + InProfileOf(args, "dns-search", "domain"),
        "rhcsa_network_only_address" => $"test \"$(ip -o -4 addr show dev {args["device"]} | awk \"{{ print \\$4 }}\")\" = {args["address"]}",
        "rhcsa_network_hostname" => $"test \"$(cat /etc/hostname)\" = {args["name"]}",
        "rhcsa_network_resolves" => $"[ \"$(getent ahosts {args["name"]} | awk \"NR==1 {{print \\$1}}\")\" = {args["address"]} ]"
            // With "only", no line of /etc/hosts may still give the name another address.
            + (args.ContainsKey("only") ? $" && ! grep -E \"^[^#]*[[:space:]]{args["name"]}([[:space:]]|$)\" /etc/hosts | grep -qv \"^[[:space:]]*{args["address"].Replace(".", "[.]")}[[:space:]]\"" : ""),
        "rhcsa_network_profile_untouched" => $"nmcli -g ipv4.addresses con show {args["name"]} | grep -qw {args["address"]}",
        "rhcsa_network_firewall_running" => $"systemctl is-active -q firewalld && systemctl is-enabled -q firewalld && {FirewallGuards}",
        // The firewall is asked what it would do with each way in; rich rules are matched as written.
        "rhcsa_network_firewall_open" => Firewall(args, "open"),
        "rhcsa_network_firewall_closed" => $"systemctl is-active -q firewalld && {Firewall(args, "closed")}",
        "rhcsa_network_web" =>
            $"{OnPeer} curl -sf -m 5 http://servera:{args.GetValueOrDefault("port", "80")}/{args.GetValueOrDefault("file", "")} | grep -q {args.GetValueOrDefault("page", "")}"
            // A server that was to move must have left its old port.
            + (args.TryGetValue("closed", out var old) ? $" && ! ss -Htln \"sport = :{old}\" | grep -q ." : ""),
        "rhcsa_network_key_login" =>
            // With "key", this key pair in ~/.ssh and no other. A server not seen before is no reason to refuse it.
            $"runuser -l {args["user"]} -c \"ssh -o BatchMode=yes -o PasswordAuthentication=no {(args.TryGetValue("key", out var key) ? $"-F none -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new -i .ssh/{key} " : "")}{args["to"]}@{args.GetValueOrDefault("host", "serverb")} true"
            // With "named", the key may have a name of its own, which the script then gives.
            + (args.ContainsKey("named") ? $" || {{ for k in .ssh/*.pub; do ssh -o BatchMode=yes -o PasswordAuthentication=no -i \\${{k%.pub}} {args["to"]}@{args.GetValueOrDefault("host", "serverb")} true && exit 0; done; exit 1; }}" : "") + "\""
            // With "strict", sshd must still refuse key files that others can change.
            + (args.ContainsKey("strict") ? $" && {OnPeer} sshd -T | grep -qx \"strictmodes yes\"" : ""),
        "rhcsa_network_remote_has" => $"{OnPeer} \"grep -q \\\"{args.GetValueOrDefault("text", "")}\\\" {args["path"]}\"",
        "rhcsa_network_local_has" => $"grep -q \"{args.GetValueOrDefault("text", "")}\" {args["path"]}",
        // Looking in the folder first starts a mount that waits to be used.
        "rhcsa_network_mounted" =>
            $"ls {args["target"]}/. >/dev/null 2>&1; findmnt -n -t nfs,nfs4 -o SOURCE {args["target"]} | grep -q \":{args["source"].Split(':')[^1]}/*$\""
            // "by=fstab" is for a ticket that names the file, "by=any" for one that leaves autofs open too.
            + (args.GetValueOrDefault("by") == "fstab" ? $" && grep -v ^# /etc/fstab | grep -qw {args["target"]}"
                : $" && {{ grep -v ^# /etc/fstab | grep -qw {args["target"]} || systemctl is-enabled -q $(systemd-escape -p --suffix=mount {args["target"]})"
                    + (args.GetValueOrDefault("by") == "any" ? " || systemctl is-enabled -q autofs" : "") + "; }"),
        // The folders may be closed to root, as server exports usually are, so only the mount itself is judged.
        "rhcsa_network_automounted" =>
            // autofs itself must wait at the path or above it; systemd can mount on use as well, under the name systemd-1.
            $"systemctl is-enabled -q autofs && findmnt -rn -t autofs -o TARGET,SOURCE | grep -v \" systemd-1$\" | while read -r at from; do case {args["target"]}/ in $at/*) echo waits;; esac; done | grep -q waits && ! grep -v ^# /etc/fstab | grep -qw {args["target"]} && {{ ls {args["target"]}/. >/dev/null 2>&1; "
            + $"findmnt -n -t nfs,nfs4 -o SOURCE {args["target"]} | grep -q \":{args["source"].Split(':')[^1]}/*$\"; }}"
            + (args.GetValueOrDefault("writable") == "yes" ? $" && findmnt -n -t nfs,nfs4 -o OPTIONS {args["target"]} | grep -qw ^rw" : ""),
        "rhcsa_network_connection" => $"test \"$(nmcli -g GENERAL.CONNECTION dev show {args["device"]})\" = {args["name"]}",
        _ => null,
    };

    // nmcli puts a backslash in front of each colon of an IPv6 address unless it is told not to.
    private static string InProfileOf(IReadOnlyDictionary<string, string> args, string setting, string value) =>
        args.TryGetValue("device", out var device)
            ? $" && nmcli -e no -g ipv4.{setting},ipv6.{setting} con show \"$(nmcli -g GENERAL.CONNECTION device show {device})\" | grep -qw {args[value]}"
            : "";

    // A zone that takes everything would open the asked port as well. Nobody asks for port 7, so it has to stay closed.
    private static string FirewallGuards => Firewall(new Dictionary<string, string> { ["port"] = "7" }, "closed");

    /// <summary>
    /// Asks the firewall about each of the ports for each of the addresses (both may be lists with commas). With "open"
    /// all of them must be let in, with "closed" none.
    /// </summary>
    private static string Firewall(IReadOnlyDictionary<string, string> args, string wanted)
    {
        var (port, from) = (args["port"], args.GetValueOrDefault("from", "172.25.250.11"));
        var proto = args.GetValueOrDefault("proto", "tcp");
        // Braces, so that what follows the last line of the program still reads as shell.
        return $"{{ python3 - {port} {proto} {from} {args.GetValueOrDefault("device", "enp1s0")} {wanted} <<\"EOF\"\n" + FirewallJudge + "\nEOF\n}";
    }

    private const string FirewallJudge = """
        import functools, ipaddress, re, subprocess, sys
        ports, proto, sources, device, wanted = sys.argv[1].split(","), sys.argv[2], sys.argv[3].split(","), sys.argv[4], sys.argv[5]

        @functools.cache
        def ask(*words):
            return subprocess.run(["firewall-cmd", *words], capture_output=True, text=True).stdout.strip()

        zones = {}
        for block in re.split(r"\n\s*\n", ask("--list-all-zones")):
            zones[block.split()[0]] = block

        def listed(zone, key):
            found = re.search("^ *" + key + ": (.*)$", zones[zone], re.M)
            return found.group(1).split() if found else []

        def within(source, network):
            if network.startswith("ipset:"):
                return any(within(source, entry) for entry in ask("--ipset=" + network[6:], "--get-entries").split())
            try:
                return source in ipaddress.ip_network(network, False)
            except ValueError:
                return False

        def covers(port, opened):
            numbers, _, kind = opened.partition("/")
            low, _, high = numbers.partition("-")
            return kind == proto and int(low) <= port <= int(high or low)

        def serves(port, name):
            found = re.search(r"^ *ports: (.*)$", ask("--info-service=" + name), re.M)
            return bool(found) and any(covers(port, p) for p in found.group(1).split())

        def concerns(rule, source, port):
            family = re.search(r"family=\"ipv([46])\"", rule)
            if family and int(family.group(1)) != source.version:
                return False
            if re.search(r"\b(protocol value|icmp-block|icmp-type|masquerade|forward-port|source-port|destination)\b", rule):
                return False
            at = re.search(r"source (NOT )?(address|ipset)=\"([^\"]+)\"", rule)
            if at and within(source, ("ipset:" if at.group(2) == "ipset" else "") + at.group(3)) == bool(at.group(1)):
                return False
            service = re.search(r"service name=\"([^\"]+)\"", rule)
            if service and not serves(port, service.group(1)):
                return False
            single = re.search(r"port port=\"([^\"]+)\" protocol=\"([^\"]+)\"", rule)
            return not single or covers(port, single.group(1) + "/" + single.group(2))

        # The order of firewalld: a lower priority first, at the same priority what refuses first, and the services and
        # ports of the zone with the rules of priority 0.
        def lets_in(source, port):
            zone = next((z for z in zones if any(within(source, s) for s in listed(z, "sources"))), "")
            zone = zone or ask("--get-zone-of-interface=" + device) or ask("--get-default-zone")
            opened = any(serves(port, s) for s in listed(zone, "services")) or any(covers(port, p) for p in listed(zone, "ports"))
            steps = [((0, 2), opened, True)]
            for rule in re.findall(r"^\s+(rule .*)$", zones[zone], re.M):
                priority = re.search(r"priority=\"(-?[0-9]+)\"", rule)
                verdict = re.search(r"\b(accept|reject|drop)\b", rule)
                if verdict:
                    accepts = verdict.group(1) == "accept"
                    steps.append(((int(priority.group(1)) if priority else 0, int(accepts)), concerns(rule, source, port), accepts))
            for _, applies, accepts in sorted(steps, key=lambda step: step[0]):
                if applies:
                    return accepts
            return listed(zone, "target") == ["ACCEPT"]

        answers = [lets_in(ipaddress.ip_address(source), int(port)) for source in sources for port in ports]
        sys.exit(0 if all(answers) and wanted == "open" or not any(answers) and wanted == "closed" else 1)
        """;
}
