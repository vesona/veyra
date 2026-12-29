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
            _ => null,
        };
    }

    private static string? CoverCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string name) => args.GetValueOrDefault(name) ?? "";
        return type switch
        {
            // The saved list was made while the server was in the rescue target: rescue is active in it and multi-user is not.
            "rhcsa_cover_rescue_list" => $"grep -Eq \"rescue[.]target +loaded +active\" {A("path")} && ! grep -Eq \"(multi-user|graphical)[.]target +loaded +active\" {A("path")}",
            // In "args" and "says" a "+" stands for a space, and in "says" a "," for the end of a line.
            "rhcsa_cover_script" => $"test -x {A("path")} && out=$(runuser -u student -- {A("path")} {A("args").Replace('+', ' ')}) && test \"$(echo \"$out\" | tr \"\\n\" ,)\" = \"{A("says").Replace('+', ' ')},\"",
            "rhcsa_cover_sshd" => $"systemctl is-active --quiet sshd && sshd -T | grep -qix \"{A("setting")} {A("value")}\"",
            "rhcsa_cover_mode" => $"test \"$(stat -c %U:%G:%a {A("path")})\" = {A("owner")}:{A("group")}:{A("mode")}",
            _ => null,
        };
    }
}
