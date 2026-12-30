namespace Veyra.Labs.Environments;

// The accounts area: users, groups, password aging, sudo and umask. Operations and checks named rhcsa_accounts_*, as
// scripts for a real Rocky machine. A "+" in an argument stands for a space, which an argument may not hold.
public static partial class RhcsaCatalog
{
    private static string Spaced(string value) => value.Replace('+', ' ');

    private static string? AccountsScript(string op, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        string? Or(string key) => args.GetValueOrDefault(key);
        switch (op)
        {
            case "rhcsa_accounts_group":
                return $"getent group {A("name")} >/dev/null || groupadd {(Or("gid") is { } gid ? $"-g {gid} " : "")}{A("name")}";
            case "rhcsa_accounts_user":
                return $"getent passwd {A("name")} >/dev/null || useradd {(Or("uid") is { } uid ? $"-u {uid} " : "")}"
                    + $"{(Or("groups") is { } groups ? $"-G {groups} " : "")}{(Or("shell") is { } shell ? $"-s {shell} " : "")}"
                    + $"{(Or("comment") is { } comment ? $"-c \"{Spaced(comment)}\" " : "")}{A("name")}"
                    + (Or("password") is { } password ? $" && echo \"{A("name")}:{password}\" | chpasswd" : "");
            case "rhcsa_accounts_homefile":
                return $"install -o {A("user")} -g {A("user")} -m 644 /dev/null /home/{A("user")}/{A("file")}";
            // An account nobody can get into: expired, locked and with no shell to work in.
            case "rhcsa_accounts_broken":
                return $"echo \"{A("user")}:{A("password")}\" | chpasswd && usermod -L -e 1 -s /sbin/nologin {A("user")}";
            default:
                return null;
        }
    }

    // Whether the last rule that names this command, or ALL, was given with NOPASSWD. In the list that sudo prints,
    // a tag holds for the commands after it on the same line.
    private static string NoPassword(string user, string command) =>
        $"sudo -l -U {user} | awk -v cmd=\"{command}\" -v usr=/usr \"/^    [(]/ {{ sub(/^    [(][^)]*[)] /, x); free=0; n=split(\\$0, a, /, /); "
        + "for (i=1;i<=n;i++) { c=a[i]; while (match(c, /^[A-Z_]+: /)) { t=substr(c,1,RLENGTH); if (t ~ /^NOPASSWD/) free=1; else if (t ~ /^PASSWD/) free=0; c=substr(c,RLENGTH+1) } "
        + "no=sub(/^!/, x, c); if (c ~ /^\\/s?bin\\//) c=usr c; if (c==cmd || c ~ /^ALL$/) { last=free; denied=no; hit=1 } } } "
        // A default for this user can switch the question off as well.
        + "/!authenticate/ { open=1 } END { exit !(hit && (last || open) && !denied) }\"";

    // Whether the stored hash is that of the password, asked of the system's own crypt.
    private static string HasPassword(string user, string password) =>
        $"python3 -W ignore -c \"import crypt,spwd,sys; h=spwd.getspnam(sys.argv[1]).sp_pwdp; sys.exit(crypt.crypt(sys.argv[2],h)!=h)\" {user} {password}";

    // An account without a shell of its own gets /bin/sh. One that is not in /etc/shells, such as nologin, lets nobody work.
    private static string HasLoginShell(string user) =>
        $"{{ s=$(getent passwd {user} | cut -d: -f7); grep -qxF -- \"${{s:-/bin/sh}}\" /etc/shells; }}";

    private static string? AccountsCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        string? Or(string key) => args.GetValueOrDefault(key);
        string Passwd(string user, int field) => $"\"$(getent passwd {user} | cut -d: -f{field})\"";
        string Shadow(string user, int field) => $"\"$(getent shadow {user} | cut -d: -f{field})\"";
        switch (type)
        {
            case "rhcsa_accounts_group":
                return Or("gid") is { } gid ? $"test \"$(getent group {A("name")} | cut -d: -f3)\" = {gid}" : $"getent group {A("name")} >/dev/null";
            case "rhcsa_accounts_account":
            {
                var tests = new List<string> { $"getent passwd {A("name")} >/dev/null" };
                if (Or("uid") is { } uid) tests.Add($"test {Passwd(A("name"), 3)} = {uid}");
                if (Or("comment") is { } comment) tests.Add($"test {Passwd(A("name"), 5)} = \"{Spaced(comment)}\"");
                if (Or("home") is { } home) tests.Add($"test {Passwd(A("name"), 6)} = {home} && test \"$(stat -c %U {home})\" = {A("name")}");
                if (Or("shell") == "nologin") tests.Add($"getent passwd {A("name")} | grep -Eq \":(/usr)?(/sbin/nologin|/bin/false)$\"");
                // "login": all that a login needs besides a password: a shell and a home folder of its own, wherever that is.
                else if (Or("shell") == "login") tests.Add($"{HasLoginShell(A("name"))} && test -d {Passwd(A("name"), 6)} && test \"$(stat -c %U {Passwd(A("name"), 6)})\" = {A("name")}");
                else if (Or("shell") is { } shell) tests.Add($"test {Passwd(A("name"), 7)} = {shell}");
                return string.Join(" && ", tests);
            }
            case "rhcsa_accounts_member":
                return $"id {A("user")} >/dev/null && {(Or("member") == "no" ? "! " : "")}id -nG {A("user")} | tr \" \" \"\\n\" | grep -qx {A("group")}";
            case "rhcsa_accounts_password":
                return HasPassword(A("user"), A("password"));
            case "rhcsa_accounts_absent":
                return $"! getent passwd {A("user")} >/dev/null && test ! -e /home/{A("user")}";
            case "rhcsa_accounts_aging":
                return $"test {Shadow(A("user"), A("field") switch { "min" => 4, "max" => 5, "warn" => 6, _ => 7 })} = {A("value")}";
            case "rhcsa_accounts_expires":
                // chage counts from midnight in the server's own time zone, so east of UTC it stores the day before. That is taken too.
                return $"{{ test {Shadow(A("user"), 8)} = \"$(( $(date -u -d {A("date")} +%s) / 86400 ))\" || test {Shadow(A("user"), 8)} = \"$(( $(date -d {A("date")} +%s) / 86400 ))\" ; }}";
            case "rhcsa_accounts_mustchange":
                return $"test {Shadow(A("user"), 3)} = 0";
            case "rhcsa_accounts_locked":
                // "whole": a locked password alone still lets somebody in with an SSH key.
                if (Or("whole") == "yes")
                    return $"getent passwd {A("user")} >/dev/null && {{ getent passwd {A("user")} | grep -qE \"(nologin|/false)$\" || "
                        + $"{{ test -n {Shadow(A("user"), 8)} && test {Shadow(A("user"), 8)} -le \"$(( $(date +%s) / 86400 ))\" ; }} ; }}";
                return $"getent passwd {A("user")} >/dev/null && {{ getent shadow {A("user")} | cut -d: -f2 | grep -q \"^!\" || getent passwd {A("user")} | grep -qE \"(nologin|/false)$\" || "
                    + $"{{ test -n {Shadow(A("user"), 8)} && test {Shadow(A("user"), 8)} -le \"$(( $(date +%s) / 86400 ))\" ; }} ; }}";
            case "rhcsa_accounts_login":
                // A last change of 0 would make them choose another password first.
                return $"{HasPassword(A("user"), A("password"))} && {HasLoginShell(A("user"))} && test {Shadow(A("user"), 3)} != 0 && "
                    + $"{{ test -z {Shadow(A("user"), 8)} || test {Shadow(A("user"), 8)} -gt \"$(( $(date +%s) / 86400 ))\" ; }}";
            case "rhcsa_accounts_logindefs":
                return $"test \"$(awk -v k={A("key")} \"\\$1==k{{print \\$2; exit}}\" /etc/login.defs)\" = {A("value")}";
            case "rhcsa_accounts_file":
                return Or("owner") is { } owner ? $"test -f {A("path")} && test \"$(stat -c %U {A("path")})\" = {owner}" : $"test -f {A("path")}";
            case "rhcsa_accounts_sudo":
            {
                // Without a command: no rights at all.
                if (Or("command") is null) return $"id {A("user")} >/dev/null && sudo -l -U {A("user")} | grep -q \"is not allowed to run sudo\"";
                var list = $"sudo -l -U {A("user")}";
                var allowed = $"{list} {Spaced(A("command"))} >/dev/null 2>&1";
                // "ALL" stands for every command, so sudo cannot be asked about it by name.
                if (A("command") == "ALL") return NoPassword(A("user"), "ALL");
                return Or("allowed") == "no" ? $"id {A("user")} >/dev/null && ! {allowed}"
                    : allowed + Or("nopasswd") switch { "yes" => $" && {NoPassword(A("user"), Spaced(A("command")))}", "no" => $" && ! {NoPassword(A("user"), Spaced(A("command")))}", _ => "" };
            }
            // Every command sudo lists for the user is one of these, with or without arguments after it, or with "exact" as it stands.
            case "rhcsa_accounts_sudo_only":
                return $"! sudo -l -U {A("user")} | sed -n \"s/^    ([^)]*) //p\" | tr \",\" \"\\n\" | sed -E \"s/^ *//; s/^([A-Z_]+: *)+//; s#^/(s?bin)/#/usr/\\1/#\" "
                    + $"| grep -v \"^!\" | grep -Evq \"^({Spaced(A("commands")).Replace(".", "[.]").Replace(',', '|')}){(Or("exact") == "yes" ? "" : "( .*)?")}$\"";
            case "rhcsa_accounts_sudo_group":
            {
                const string probe = "veyraprobe";
                return $"getent group {A("group")} >/dev/null && {{ id {probe} >/dev/null 2>&1 || useradd -M -G {A("group")} {probe}; "
                    + $"sudo -l -U {probe} {Spaced(A("command"))} >/dev/null 2>&1 && {(Or("nopasswd") == "no" ? "! " : "")}{NoPassword(probe, Spaced(A("command")))}; r=$?; userdel {probe}; test $r = 0; }}";
            }
            case "rhcsa_accounts_sudoers":
                // sudo refuses a rules file that others may change. Plain 0644 works, though visudo -c would rather see 0440.
                return "! visudo -c 2>&1 | grep -v \"bad permissions\" | grep -qv \"parsed OK\" && test -z \"$(find /etc/sudoers /etc/sudoers.d -type f \\( -perm /022 -o ! -user root \\))\"" + (Or("main") == "unchanged" ? " && ! rpm -V sudo 2>/dev/null | grep -Eq \"^..5.* /etc/sudoers$\"" : "");
            // "plain": a shell that is no login shell, which reads other files. A command or an upload over ssh gets such a one.
            case "rhcsa_accounts_umask":
                return Or("shell") == "plain" ? $"test \"$(su {A("user")} -c \"bash -ic umask\" 2>/dev/null)\" = {A("value")}"
                    : $"test \"$(su - {A("user")} -c umask)\" = {A("value")}";
            // An account made after the work was done, so a setting in each existing home does not pass.
            case "rhcsa_accounts_umask_new":
                return $"useradd -m veyraprobe && u=$(su - veyraprobe -c umask); userdel -r veyraprobe 2>/dev/null; test \"$u\" = {A("value")}";
            default:
                return null;
        }
    }
}
