using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>What the SELinux tasks set up on the practice server, and how their checks read it.</summary>
public sealed partial class SimMachine
{
    private const string SshPortConfig = "/etc/ssh/sshd_config.d/10-veyra-port.conf";

    private bool ApplySelinuxTask(StepSpec step)
    {
        string Arg(string name) => step.Args[name];
        switch (step.Op)
        {
            case "rhcsa_selinux_web":
                InstallWebServer(Arg("root"), int.Parse(Arg("port")));
                break;
            case "rhcsa_selinux_moved":
                var moved = $"{Arg("root")}/{Arg("page")}";
                Put(moved, "veyra-ok\n");
                Files[moved].Label = "admin_home_t";
                break;
            case "rhcsa_selinux_label":
                foreach (var (_, file) in Under(Arg("path"))) file.Label = Arg("type");
                break;
            case "rhcsa_selinux_mode":
                Put(SelinuxConfig, SelinuxConfigText(Arg("boot")));
                if (Arg("now") == "permissive") Put(Permissive, "");
                else Files.Remove(Permissive);
                break;
            case "rhcsa_selinux_sshport":
                Put(SshPortConfig, $"Port 22\nPort {Arg("port")}\n", "root", "root", "600");
                StopUnit("sshd.service");
                StartUnit("sshd.service");
                break;
            case "rhcsa_selinux_private":
                Files[Arg("path")].Mode = Octal("600");
                break;
            case "rhcsa_selinux_off":
                EnableUnit(Arg("unit") + ".service", false);
                StopUnit(Arg("unit") + ".service");
                break;
            default:
                return false;
        }
        return true;
    }

    private bool? SelinuxHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        if (!type.StartsWith("rhcsa_selinux_", StringComparison.Ordinal)) return null;
        string Arg(string name) => args[name];
        switch (type)
        {
            case "rhcsa_selinux_mode":
                return SelinuxEnforcing == (Arg("mode") == "enforcing") && SelinuxConfigMode == Arg("mode")
                    && (args.GetValueOrDefault("kernel") != "yes" || !Text(KernelCmdline).Contains("enforcing=0", StringComparison.Ordinal)
                        && !GrubValue("GRUB_CMDLINE_LINUX").Contains("enforcing=0", StringComparison.Ordinal) && EntryPaths().All(p => !HasArg(p, "enforcing=0")));
            case "rhcsa_selinux_page":
                // As it is now, and after a relabel: chcon alone does not survive one. Both on a copy, since a check only reads.
                var copy = new SimMachine(Clock);
                copy.Import(Export());
                // The page is changed on the copy first, so that a second copy of the site kept somewhere else does not pass.
                const string mark = "veyra-ok, served from its own folder";
                var page = args.GetValueOrDefault("page", "");
                if (!copy.Files.TryGetValue($"{Arg("root")}/{(page.Length > 0 ? page : "index.html")}", out var source)) return false;
                source.Content = mark + "\n";
                bool Served() => new SimCommands(copy).Run($"curl -s http://localhost:{Arg("port")}/{page}")
                    .Output.Contains(mark, StringComparison.Ordinal);
                if (!Served()) return false;
                foreach (var (path, _) in copy.Under(Arg("root")).ToList()) copy.Restore(path);
                return Served() && PortType(int.Parse(Arg("port"))) is "http_port_t" or "http_cache_port_t";
            case "rhcsa_selinux_type":
                return Files.ContainsKey(Arg("path")) && TypeOf(Arg("path")) == Arg("type") && ExpectedType(Arg("path")) == Arg("type");
            case "rhcsa_selinux_port":
                return Arg("type").Split(',').Contains(PortType(int.Parse(Arg("port")), Arg("proto")));
            case "rhcsa_selinux_sshd":
                return Listens("sshd", int.Parse(Arg("port"))) && PortType(int.Parse(Arg("port"))) == "ssh_port_t";
            case "rhcsa_selinux_unit":
                return IsUnitEnabled(Arg("unit") + ".service") && IsUnitActive(Arg("unit") + ".service");
            case "rhcsa_selinux_boolean":
                return BooleanOn(Arg("name")) == (Arg("value") == "on")
                    && (args.GetValueOrDefault("only") != "yes" || Booleans.Where(b => !b.Value.Default && b.Key != Arg("name")).All(b => !SavedBoolean(b.Key)));
            case "rhcsa_selinux_firewall":
                return IsUnitActive("firewalld.service") && FirewallLets("172.25.250.11", int.Parse(Arg("port"))) && FirewallGuards;
            case "rhcsa_selinux_answer":
                var wanted = args.ContainsKey("process") ? Arg("process") + "_t" : TypeOf(Arg("of"));
                return Files.GetValueOrDefault(Arg("file"))?.Content.Trim() == wanted;
            case "rhcsa_selinux_closed":
                return !Under(Arg("root")).Any(f => f.Value.Link is null && (f.Value.Mode & 0b010) != 0);
            default:
                return false;
        }
    }

    /// <summary>A running web server whose site is in the given folder, as an administrator would have left it.</summary>
    private void InstallWebServer(string root, int port)
    {
        const string main = "/etc/httpd/conf/httpd.conf";
        Give("httpd");
        Put(root + "/index.html", "veyra-ok\n");
        // A folder of its own is named in the configuration.
        if (root != "/var/www/html")
            Put("/etc/httpd/conf.d/veyra-site.conf", $"DocumentRoot \"{root}\"\n<Directory \"{root}\">\n    Require all granted\n</Directory>\n");
        if (Files.TryGetValue(main, out var config))
            config.Content = System.Text.RegularExpressions.Regex.Replace(config.Content, @"(?m)^Listen .*$", $"Listen {port}");
        EnableUnit("httpd.service", true);
        StartUnit("httpd.service");
    }
}
