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
        "rhcsa_network_resolves" => $"[ \"$(getent ahosts {args["name"]} | awk \"NR==1 {{print \\$1}}\")\" = {args["address"]} ]",
        "rhcsa_network_profile_untouched" => $"nmcli -g ipv4.addresses con show {args["name"]} | grep -qw {args["address"]}",
        "rhcsa_network_firewall_running" => "systemctl is-active -q firewalld && systemctl is-enabled -q firewalld",
        // The firewall is asked what it would do with each way in; rich rules are matched as written.
        "rhcsa_network_firewall_open" => PortOpen(args),
        "rhcsa_network_firewall_closed" => $"systemctl is-active -q firewalld && ! {PortOpen(args)}",
        "rhcsa_network_web" =>
            $"{OnPeer} curl -sf -m 5 http://servera:{args.GetValueOrDefault("port", "80")}/{args.GetValueOrDefault("file", "")} | grep -q {args.GetValueOrDefault("page", "")}",
        "rhcsa_network_key_login" =>
            $"runuser -l {args["user"]} -c \"ssh -o BatchMode=yes -o PasswordAuthentication=no {args["to"]}@{args.GetValueOrDefault("host", "serverb")} true\"",
        "rhcsa_network_remote_has" => $"{OnPeer} \"grep -q \\\"{args.GetValueOrDefault("text", "")}\\\" {args["path"]}\"",
        "rhcsa_network_local_has" => $"grep -q \"{args.GetValueOrDefault("text", "")}\" {args["path"]}",
        // Looking in the folder first starts a mount that waits to be used.
        "rhcsa_network_mounted" =>
            $"ls {args["target"]}/. >/dev/null 2>&1; findmnt -n -t nfs,nfs4 -o SOURCE {args["target"]} | grep -q \":{args["source"].Split(':')[^1]}/*$\""
            + $" && {{ grep -v ^# /etc/fstab | grep -qw {args["target"]} || systemctl is-enabled -q $(systemd-escape -p --suffix=mount {args["target"]}); }}",
        // The folders may be closed to root, as server exports usually are, so only the mount itself is judged.
        "rhcsa_network_automounted" =>
            $"systemctl is-enabled -q autofs && ! grep -v ^# /etc/fstab | grep -qw {args["target"]} && {{ ls {args["target"]}/. >/dev/null 2>&1; "
            + $"findmnt -n -t nfs,nfs4 -o SOURCE {args["target"]} | grep -q \":{args["source"].Split(':')[^1]}/*$\"; }}"
            + (args.GetValueOrDefault("writable") == "yes" ? $" && findmnt -n -t nfs,nfs4 -o OPTIONS {args["target"]} | grep -qw ^rw" : ""),
        "rhcsa_network_connection" => $"test \"$(nmcli -g GENERAL.CONNECTION dev show {args["device"]})\" = {args["name"]}",
        _ => null,
    };

    // True when a connection from the address to the port would be let in. firewalld is asked for its zones, and the
    // zone that takes the address is judged the way the firewall would: rules that refuse first, then what it lets in.
    private static string InProfileOf(IReadOnlyDictionary<string, string> args, string setting, string value) =>
        args.TryGetValue("device", out var device)
            ? $" && nmcli -g ipv4.{setting},ipv6.{setting} con show \"$(nmcli -g GENERAL.CONNECTION device show {device})\" | grep -qw {args[value]}"
            : "";

    private static string PortOpen(IReadOnlyDictionary<string, string> args)
    {
        var (port, from) = (args["port"], args.GetValueOrDefault("from", "172.25.250.11"));
        var proto = args.GetValueOrDefault("proto", "tcp");
        // Braces, so that what follows the last line of the program still reads as shell.
        return $"{{ python3 - {port} {proto} {from} {args.GetValueOrDefault("device", "enp1s0")} <<\"EOF\"\n" + FirewallJudge + "\nEOF\n}";
    }

    private const string FirewallJudge = """
        import ipaddress, re, subprocess, sys
        port, proto, source = int(sys.argv[1]), sys.argv[2], ipaddress.ip_address(sys.argv[3])

        def ask(*words):
            return subprocess.run(["firewall-cmd", *words], capture_output=True, text=True).stdout.strip()

        def within(network):
            try:
                return source in ipaddress.ip_network(network, False)
            except ValueError:
                return False

        def covers(listed):
            numbers, _, kind = listed.partition("/")
            low, _, high = numbers.partition("-")
            return kind == proto and int(low) <= port <= int(high or low)

        def serves(name):
            found = re.search(r"^ *ports: (.*)$", ask("--info-service=" + name), re.M)
            return bool(found) and any(covers(p) for p in found.group(1).split())

        zone = next((z for z in ask("--get-zones").split() if any(within(s) for s in ask("--zone=" + z, "--list-sources").split())), "")
        zone = zone or ask("--get-zone-of-interface=" + sys.argv[4]) or ask("--get-default-zone")
        rules = ask("--zone=" + zone, "--list-rich-rules").splitlines()
        for rule in sorted(rules, key=lambda r: r.endswith("accept")):
            at = re.search(r"source (NOT )?address=\"([^\"]+)\"", rule)
            if at and within(at.group(2)) == bool(at.group(1)):
                continue
            service = re.search(r"service name=\"([^\"]+)\"", rule)
            if service and not serves(service.group(1)):
                continue
            single = re.search(r"port port=\"([^\"]+)\" protocol=\"([^\"]+)\"", rule)
            if single and not covers(single.group(1) + "/" + single.group(2)):
                continue
            if re.search(r"\b(reject|drop)\b", rule):
                sys.exit(1)
            if re.search(r"\baccept\b", rule):
                sys.exit(0)
        opened = (re.search(r"^ *target: ACCEPT$", ask("--zone=" + zone, "--list-all"), re.M)
                  or any(serves(s) for s in ask("--zone=" + zone, "--list-services").split())
                  or any(covers(p) for p in ask("--zone=" + zone, "--list-ports").split()))
        sys.exit(0 if opened else 1)
        """;
}
