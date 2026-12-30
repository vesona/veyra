using System.Text;

namespace Veyra.Labs.Environments;

/// <summary>
/// Set-up steps and checks that say in their arguments what to put where and what must come out, so that a mock exam can
/// ask for things no practice task asks for. Text is written as in a web address: + is a space, %0A a new line. On the
/// real machine it travels as base64, so nothing in it can be read as shell.
/// </summary>
public static partial class RhcsaCatalog
{
    /// <summary>The text an argument stands for.</summary>
    internal static string MockText(string written) => Uri.UnescapeDataString(written.Replace('+', ' '));

    private static string Packed(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static string Unpacked(string text) => $"$(echo {Packed(text)} | base64 -d)";

    // A path may hold a space, so it is always in quotes.
    private static string MockPath(string written) => $"\"{MockText(written)}\"";

    private static string? MockScript(string op, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        string Or(string key, string other) => args.GetValueOrDefault(key) ?? other;
        string script;
        switch (op)
        {
            // A file with this text. "append" adds to what is there, "days" makes it that old.
            case "rhcsa_mock_file":
            {
                var path = MockPath(A("path"));
                script = $"mkdir -p \"$(dirname {path})\"\necho {Packed(MockText(A("text")) + "\n")} | base64 -d {(Or("append", "no") == "yes" ? ">>" : ">")} {path}\n"
                    + $"chown {Or("owner", "root")}:{Or("group", Or("owner", "root"))} {path}\nchmod {Or("mode", "644")} {path}\n"
                    + (args.TryGetValue("days", out var days) ? $"touch -d \"{days} days ago\" {path}\n" : "");
                break;
            }
            // A folder with this owner, group and mode, new or already there.
            case "rhcsa_mock_folder":
            {
                var path = MockPath(A("path"));
                script = $"mkdir -p {path}\nchown {Or("owner", "root")}:{Or("group", Or("owner", "root"))} {path}\nchmod {Or("mode", "755")} {path}\n";
                break;
            }
            // A symbolic link, which may lead nowhere.
            case "rhcsa_mock_link":
                script = $"ln -sfn {A("to")} {A("path")}\nchown -h {Or("owner", "root")}: {A("path")}\n";
                break;
            // Changes an account the way a careless administrator would.
            case "rhcsa_mock_account":
                script = (args.TryGetValue("shell", out var shell) ? $"usermod -s {shell} {A("user")}\n" : "")
                    + (args.TryGetValue("expire", out var expire) ? $"chage -E {expire} {A("user")}\n" : "");
                break;
            default:
                return null;
        }
        return args.ContainsKey("host") ? $"echo {Packed(script)} | base64 -d | ssh -o BatchMode=yes root@{A("host")} bash" : script;
    }

    private static string? MockCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        string? Or(string key) => args.GetValueOrDefault(key);
        switch (type)
        {
            case "rhcsa_mock_owned":
            {
                var path = MockPath(A("path"));
                var tests = new List<string> { $"test -e {path}" };
                foreach (var (key, letter) in new[] { ("owner", "U"), ("group", "G"), ("mode", "a") })
                    if (Or(key) is { } wanted) tests.Add(wanted.Contains(',') ? $"stat -c %{letter} {path} | grep -qxE \"{wanted.Replace(',', '|')}\"" : $"test \"$(stat -c %{letter} {path})\" = {wanted}");
                return string.Join(" && ", tests);
            }
            // What one account may do with a file or folder, asked as that account. With "group" a member nobody named is
            // asked, so that access given to one person alone does not pass.
            case "rhcsa_mock_access":
            {
                var path = MockPath(A("path"));
                string May(string letter, string? wanted) => wanted is null ? ""
                    : $" && {(wanted == "yes" ? "" : "! ")}runuser -u {Or("user") ?? MockProbe} -- test -{letter} {path}";
                var asked = May("r", Or("read")) + May("w", Or("write")) + May("x", Or("enter"));
                return Or("group") is { } members ? AsNewMember(members, $"test -e {path}{asked}") : $"id {A("user")} >/dev/null && test -e {path}{asked}";
            }
            // What one member puts into a folder can be read by the others, also when that member shares nothing by default.
            case "rhcsa_mock_shared_with":
            {
                var made = $"{A("path")}/.veyra-new";
                return AsNewMember(A("group"), $"rm -f {made} && runuser -u {A("user")} -- sh -c \"umask 027; echo new > {made}\" && runuser -u {MockProbe} -- cat {made} >/dev/null; n=$?; rm -f {made}; test $n = 0");
            }
            case "rhcsa_mock_lines":
            {
                var sort = Or("order") == "no" ? " | sort" : "";
                return $"test \"$(grep -v \"^$\" {MockPath(A("path"))}{sort})\" = \"$(echo {Packed(MockText(A("lines")))} | base64 -d{sort})\"";
            }
            // Runs a line as an account and compares what it prints and how it ends.
            case "rhcsa_mock_prints":
            {
                var shell = Or("user") is { } user ? $"runuser -l {user} -s /bin/bash" : "bash";
                return $"o=$(echo {Packed(MockText(A("run")) + "\n")} | base64 -d | {shell} 2>/var/tmp/veyra-said); c=$?; test $c = {Or("code") ?? "0"} && test \"$o\" = \"{Unpacked(MockText(A("lines")))}\""
                    + (Or("complains") == "yes" ? " && test -s /var/tmp/veyra-said" : "");
            }
            // Every file of a folder is in an archive under one name, a part of it left out, and nothing else is.
            case "rhcsa_mock_archive":
                return $"{A("kind")} -t {A("path")} 2>/dev/null && l=$(tar -tf {A("path")} | sed \"s|^\\./||\") && ! echo \"$l\" | grep -qv \"^{A("top")}/\""
                    + (Or("lacks") is { } left ? $" && ! echo \"$l\" | grep -qE \"^{A("top")}/{left}(/|$)\"" : "")
                    + $" && for f in $(cd {A("source")} && find . -type f{(Or("lacks") is { } out_ ? $" ! -path \"./{out_}/*\"" : "")}); do echo \"$l\" | grep -qxF \"{A("top")}/${{f#./}}\" || exit 1; done";
            // A copy of a folder, a part of it left out, that belongs to this owner and group throughout.
            case "rhcsa_mock_copy":
                return $"test -d {A("path")} && for f in $(cd {A("source")} && find . -type f{(Or("lacks") is { } missing ? $" ! -path \"./{missing}/*\"" : "")}); do cmp -s {A("source")}/$f {A("path")}/$f || exit 1; done"
                    + (Or("lacks") is { } gone ? $" && test ! -e {A("path")}/{gone}" : "")
                    + (Or("owner") is { } owner ? $" && ! find {A("path")} ! -user {owner} | grep -q ." : "") + (Or("group") is { } group ? $" && ! find {A("path")} ! -group {group} | grep -q ." : "");
            // The same files, or the same file, here and on another machine, with their times when asked.
            case "rhcsa_mock_same_on":
            {
                string List(string place) => $"p={place}; if test -d $p; then cd $p; find . -type f | sort | while read -r f; do echo \"$f $(sha256sum < \"$f\"){(Or("times") == "yes" ? " $(stat -c %Y \"$f\")" : "")}\"; done; else sha256sum < $p; fi\n";
                return $"here=$(echo {Packed(List(A("here")))} | base64 -d | bash 2>/dev/null); there=$(echo {Packed(List(A("there")))} | base64 -d | ssh -o BatchMode=yes root@{A("host")} bash 2>/dev/null); "
                    + "test -n \"$here\" && test \"$here\" = \"$there\"";
            }
            case "rhcsa_mock_mount_option":
                return $"ls {A("folder")}/. >/dev/null 2>&1; findmnt -n -o FSTYPE,OPTIONS {A("folder")} | grep -v ^autofs | sed \"s/^[^ ]* *//\" | tr , \"\\n\" | grep -qx {A("option")}";
            // A start does not wait for this mount: fstab says so, or a unit that waits to be used mounts it.
            case "rhcsa_mock_mount_no_wait":
                return $"if findmnt --fstab -n {A("folder")} >/dev/null; then findmnt --fstab -n -o OPTIONS {A("folder")} | tr , \"\\n\" | grep -Eqx \"nofail|x-systemd.automount\"; "
                    + $"else systemctl is-enabled -q $(systemd-escape -p --suffix=automount {A("folder")}) || systemctl show -p Before --value $(systemd-escape -p --suffix=mount {A("folder")}) | grep -vqw remote-fs.target; fi";
            case "rhcsa_mock_repos_on":
                return $"test \"$(dnf -q repolist --enabled | sed 1d | cut -d\" \" -f1 | sort | xargs)\" = \"{string.Join(' ', A("ids").Split(',').Order(StringComparer.Ordinal))}\"";
            // Known to dnf with signatures checked, and off until somebody asks for it.
            case "rhcsa_mock_repo_off":
                return $$"""
                    python3 - {{A("url")}} <<"PY"
                    import sys, dnf
                    base = dnf.Base()
                    base.conf.read()
                    base.conf.substitutions.update_from_etc("/")
                    base.read_all_repos()
                    here = [r for r in base.repos.values() if any(u.rstrip("/") == sys.argv[1].rstrip("/") for u in r.baseurl)]
                    sys.exit(0 if here and not any(r.enabled for r in here) and all(r.gpgcheck for r in here) else 1)
                    PY
                    test $? = 0
                    """;
            // The full name rpm shows for a package, with or without the architecture.
            case "rhcsa_mock_rpm_answer":
                return $"n=$(rpm -q {A("name")}) && a=$(tr -d \" \" < {A("path")}) && {{ test \"$a\" = \"$n\" || test \"$a\" = \"${{n%.*}}\"; }}";
            // An account here gets a session on another machine, with nothing asked. "target" may be a name of its own making,
            // and "key" the key pair in ~/.ssh that the settings have to name for it.
            case "rhcsa_mock_ssh":
                return (Or("key") is { } pair ? $"runuser -l {A("user")} -c \"ssh -G {A("target")}\" | grep -qxE \"identityfile (~|%d|/home/{A("user")})/[.]ssh/{pair}\" && " : "") + $"test \"$(runuser -l {A("user")} -c \"ssh -o BatchMode=yes -o StrictHostKeyChecking=no {A("target")} {Quoted("id -un; uname -n")}\" 2>/dev/null | cut -d. -f1 | xargs)\" = \"{A("as")} {A("host")}\"";
            case "rhcsa_mock_ssh_keys_only":
                return $"( for u in {A("user").Replace(',', ' ')}; do m=$(ssh -o StrictHostKeyChecking=no -o PubkeyAuthentication=no -o PreferredAuthentications=none $u@{A("host")} true 2>&1); "
                    + "echo \"$m\" | grep -q \"Permission denied\" && ! echo \"$m\" | grep -Eq \"password|keyboard-interactive\" || exit 1; done )";
            // Nothing of an old volume group is left: no LVM partition of its size, and no physical volume without a group.
            case "rhcsa_mock_no_lvm_left":
                return $"! lsblk -nrbo SIZE,PARTTYPENAME /dev/{A("disk")} | grep -q \"^{long.Parse(A("mib")) * 1048576} .*LVM\" && ! pvs --noheadings -o vg_name,pv_name | grep -q \"^ */dev/\"";
            // Some of the swap in use is a logical volume of this group.
            case "rhcsa_mock_swap_in":
                return $"lsblk -nro NAME,MOUNTPOINTS | grep \"^{A("group")}-\" | grep -Fq \"[SWAP]\"";
            // A saved list of units: these are active in it, and those are not.
            case "rhcsa_mock_units_saved":
            {
                string Active(string unit) => $"grep -Eq \"^[^a-z]*{unit.Replace(".", "[.]")} +loaded +active\" {A("path")}";
                return string.Join(" && ", [.. A("has").Split(',').Select(Active), .. A("lacks").Split(',').Select(u => "! " + Active(u))]);
            }
            case "rhcsa_mock_masked":
                return $"test \"$(systemctl is-enabled {A("unit")} 2>/dev/null)\" = masked";
            case "rhcsa_mock_autoconnect":
                return $"test \"$(nmcli -g connection.autoconnect connection show {A("name")})\" = {A("value")}";
            // Only what the learner set counts: a router on that network may announce an IPv6 route by itself (proto ra).
            case "rhcsa_mock_no_default_route":
                return $"ip link show {A("device")} >/dev/null && ! {{ ip route; ip -6 route; }} | grep ^default | grep -v \"proto ra\" | grep -qw \"dev {A("device")}\"";
            // A folder everybody can put a file in, that only a group can look into, where nobody touches another's file.
            case "rhcsa_mock_dropbox":
            {
                var (path, member, other) = (A("path"), A("member"), A("other"));
                return $"o={path}/.veyra-other; m={path}/.veyra-member; rm -f $o $m; runuser -u {other} -- touch $o && ! runuser -u {other} -- ls {path} >/dev/null 2>&1 "
                    + $"&& runuser -u {member} -- ls {path} >/dev/null 2>&1 && runuser -u {member} -- touch $m && test \"$(stat -c %G $o)\" = {A("group")} && test \"$(stat -c %G $m)\" = {A("group")} "
                    + $"&& {{ runuser -u {member} -- rm -f $o; runuser -u {other} -- rm -f $m; test -e $o && test -e $m; }} 2>/dev/null; r=$?; rm -f $o $m; test $r = 0";
            }
            // Starting the service adds to its file, which belongs to the account it runs as.
            case "rhcsa_mock_service_writes":
                return $"n=$(cat {A("path")} 2>/dev/null | wc -l); systemctl daemon-reload; systemctl restart {A("unit")} >/dev/null 2>&1; "
                    + $"for i in $(seq 30); do s=$(systemctl show {A("unit")} -p SubState --value); test \"$s\" != running && test \"$s\" != start && break; sleep 1; done; "
                    + $"test \"$(systemctl show {A("unit")} -p User --value)\" = {A("owner")} && test \"$(cat {A("path")} 2>/dev/null | wc -l)\" -gt \"$n\" && test \"$(stat -c %U {A("path")})\" = {A("owner")}";
            // Old entries go after this many days. A month is read as 30.44 days, which is near enough to 30.
            case "rhcsa_mock_journal_age":
                return "v=$(systemd-analyze cat-config systemd/journald.conf | sed -n \"s/^MaxRetentionSec=//p\" | tail -n1) && u=$(systemd-analyze timespan \"$v\" | sed -n \"s/^ *[^ ]*s: *//p\" | head -n1) && "
                    + $"test \"$u\" -ge $(({A("days")} * 86400000000)) && test \"$u\" -lt $((({A("days")} + 1) * 86400000000))";
            // These time servers and no others, one of them preferred.
            case "rhcsa_mock_time_servers":
                return "systemctl is-active --quiet chronyd && systemctl is-enabled --quiet chronyd && "
                    + (Or("dhcp") == "no" ? NoTimeFromDhcp + " && " : "")
                    + $"s=$({TimeSources}) && "
                    + $"test \"$(echo \"$s\" | awk \"{{print \\$2}}\" | sort | xargs)\" = \"{string.Join(' ', A("servers").Split(',').Order(StringComparer.Ordinal))}\""
                    + (Or("prefer") is { } first ? $" && test \"$(echo \"$s\" | grep -w prefer | awk \"{{print \\$2}}\")\" = {first}" : "")
                    + (Or("maxpoll") is { } most ? $" && ! echo \"$s\" | grep -qv \"maxpoll\" && ! echo \"$s\" | sed \"s/.*maxpoll  *//; s/ .*//\" | awk -v most={most} \"\\$1 > most\" | grep -q ." : "");
            // systemd starts the service again when its program is killed.
            case "rhcsa_mock_comes_back":
                return $"p() {{ systemctl show -p MainPID --value {A("unit")}; }}; o=$(p); test \"$o\" -gt 0 && kill -KILL $o && for i in 1 2 3 4 5 6 7 8 9 10; do sleep 1; n=$(p); test \"$n\" -gt 0 && test \"$n\" != \"$o\" && break; done; "
                    + $"systemctl is-active --quiet {A("unit")} && test \"$(p)\" != \"$o\"";
            // A script, given a folder and a number of days, moves the older files into "old" there and says how many.
            case "rhcsa_mock_moves_old":
            {
                var path = A("path");
                return $"d=$(mktemp -d) && mkdir $d/keep && touch -d \"40 days ago\" $d/one.txt \"$d/two words.txt\" $d/keep/deep.txt && touch -d \"9 days ago\" $d/new.txt && test -x {path} && "
                    + $"a=$({path} $d 30 2>/dev/null) && b=$({path} $d 5 2>/dev/null) && test \"$a/$b\" = \"2 files moved/1 files moved\" && test \"$(cd $d && find . -type f | sort | xargs -d \"\\n\")\" = \"./keep/deep.txt ./old/new.txt ./old/one.txt ./old/two words.txt\"; r=$?; rm -rf $d; test $r = 0";
            }
            default:
                return null;
        }
    }

    private const string MockProbe = "veyraprobe";

    // Runs a test while an account exists that is in this group and has nothing else.
    private static string AsNewMember(string group, string test) =>
        $"getent group {group} >/dev/null && {{ id {MockProbe} >/dev/null 2>&1 || useradd -M -G {group} {MockProbe}; {test}; r=$?; userdel {MockProbe}; test $r = 0; }}";

    // Inside a line that is already in double quotes.
    private static string Quoted(string command) => $"\\\"{command}\\\"";
}
