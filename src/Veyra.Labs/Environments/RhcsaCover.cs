namespace Veyra.Labs.Environments;

// Operations and checks named rhcsa_cover_*, as scripts for a real Rocky machine: the tasks that fill gaps between the exam's objectives and the older tasks.
public static partial class RhcsaCatalog
{
    internal static string JobUnit(string name) => $"[Unit]\nDescription={name}\n\n[Service]\nType=oneshot\nExecStart=/usr/local/bin/{name}\n";

    private static string? CoverScript(string op, IReadOnlyDictionary<string, string> args)
    {
        string A(string name) => args.GetValueOrDefault(name) ?? "";
        return op switch
        {
            // The learner sits at the server's own screen and knows root's password.
            "rhcsa_cover_console" => $"echo \"root:{A("password")}\" | chpasswd\n",
            "rhcsa_cover_job" => WriteFile("/usr/local/bin/" + A("name"), JobScript(A("name")), "755")
                + WriteFile($"/etc/systemd/system/{A("name")}.service", JobUnit(A("name"))) + "systemctl daemon-reload\n",
            "rhcsa_cover_file" => WriteFile(A("path"), A("text").Replace('+', ' ') + "\n", A("mode")) + $"chown {A("owner")}:{A("group")} {A("path")}\n",
            // Errors of yesterday, at three times of the day, and one of now. The clock is set back for them for a moment.
            "rhcsa_cover_journal" => "mkdir -p /var/log/journal\nsystemd-tmpfiles --create --prefix /var/log/journal\njournalctl --flush\nsystemctl stop chronyd\nnow=$(date +%s)\n"
                + string.Concat(JournalErrors(args).Select(e => $"date -s \"$(date -d @$(( now - 86400 )) +%F) {e.At}\" >/dev/null\n{LogError(A("name"), e.Code)}journalctl --sync\n"))
                + $"date -s @$now >/dev/null\nsystemctl start chronyd\n{LogError(A("name"), A("last"))}journalctl --sync\n"
                // The clock went back, so today's older lines stand before yesterday's, and a search by time stops at them. They go.
                + "journalctl -q --vacuum-files=1\n",
            // Somebody planned to switch the server off, five hours from now.
            "rhcsa_cover_power_off_plan" => "shutdown -h +300 2>/dev/null\n",
            "rhcsa_cover_info" => "rpm -q info >/dev/null || dnf -y -q install info\n",
            "rhcsa_cover_peer_account" => $"{OnPeer} \"id {A("user")} >/dev/null 2>&1 || useradd {A("user")}\"\n",
            _ => null,
        };
    }

    /// <summary>What the program wrote yesterday, the earliest first.</summary>
    internal static (string At, string Code)[] JournalErrors(IReadOnlyDictionary<string, string> args) =>
        [("08:12", args["early"]), (args["at"], args["code"]), ("21:47", args["late"])];

    private static string LogError(string name, string code) => $"logger -t {name} -p daemon.info \"starting a run\"\nlogger -t {name} -p daemon.err \"the run failed with error {code}\"\n";

    private static string Word(string word) => word.Contains('%') ? $"\"{word.Replace('%', ' ')}\"" : word;

    private static string? CoverCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string name) => args.GetValueOrDefault(name) ?? "";
        return type switch
        {
            // The saved list was made while the server was in the rescue target: rescue is active in it and multi-user is not.
            "rhcsa_cover_rescue_list" => $"grep -Eq \"rescue[.]target +loaded +active\" {A("path")} && ! grep -Eq \"(multi-user|graphical)[.]target +loaded +active\" {A("path")}",
            // The kernel writes its command line into the journal, so a start in rescue mode from the boot menu can still be seen after a restart.
            "rhcsa_cover_rescue_start" => "journalctl -q -o cat _TRANSPORT=kernel -g \"command line: .*[ ](systemd[.]unit=rescue[.]target|rescue|single|[sS1])( |$)\" | grep -q .",
            // In "args" a "+" stands between two words and a "%" for a space inside one. In "says" both are a space, and a "," is the end of a line.
            "rhcsa_cover_script" => $"test -x {A("path")} && out=$(runuser -u student -- {A("path")} {string.Join(' ', A("args").Split('+').Select(Word))}) && test \"$(echo \"$out\" | tr \"\\n\" ,)\" = \"{A("says").Replace('+', ' ').Replace('%', ' ')},\"",
            // Without this line the kernel cannot start the script; only a shell can.
            "rhcsa_cover_first_line" => $"head -n 1 {A("path")} | grep -Eq \"^#! */(usr/)?bin/(env +)?(ba)?sh( |$)\"",
            // Asked for one user, so that a Match block counts. With only keys as the method, no password is taken either.
            "rhcsa_cover_sshd" => $"systemctl is-active --quiet sshd && sshd -T -C user=student,host=serverb,addr=172.25.250.11 | grep -qixE \"{A("setting")} {A("value")}"
                + (A("setting") == "passwordauthentication" && A("value") == "no" ? "|authenticationmethods publickey" : "") + "\"",
            "rhcsa_cover_answer" => $"test \"$(tr -d \"[:space:]\" < {A("path")})\" = \"{A("text")}\"",
            "rhcsa_cover_restart_plan" => $"grep -Eq \"^Reboot scheduled for .* {A("time")}:00 \" {A("path")}",
            // The page itself was saved: its first line names the node.
            "rhcsa_cover_info_page" => $"head -n 3 {A("path")} | grep -q \"Node: {A("name")} invocation\"" + (args.ContainsKey("has") ? $" && grep -qF -- \"{Spaced(A("has"))}\" {A("path")}" : ""),
            "rhcsa_cover_one_of" => $"echo \" {A("texts").Replace(',', ' ')} \" | grep -qF -- \" $(xargs < {A("path")} | tr \" \" =) \" && grep -q . {A("path")}",
            "rhcsa_cover_peer_no_password" => $"{OnPeer} getent shadow {A("user")} | cut -d: -f2 | grep -Eqx \"[!*]+\"",
            // "reach=yes": the owner can get at the file, so its folder is still open too.
            "rhcsa_cover_mode" => $"test \"$(stat -c %U:%G:%a {A("path")})\" = {A("owner")}:{A("group")}:{A("mode")}" + (args.ContainsKey("reach") ? $" && runuser -u {A("owner")} -- test -r {A("path")}" : ""),
            _ => null,
        };
    }
}
