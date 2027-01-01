using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

// dnf's history, groups and config-manager.
public sealed partial class SimCommands
{
    // The words of the dnf command that is running, for the history.
    private List<string> _dnfLine = [];

    private sealed record Past(int Id, string Line, string When, string Action, List<Step> Steps);

    private List<Past> Pasts() => [.. (machine.Files.GetValueOrDefault(SimMachine.DnfHistory)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Split('\t')).Where(f => f.Length == 5).Select(f => new Past(int.Parse(f[0], CultureInfo.InvariantCulture), f[1], f[2], f[3],
            [.. f[4].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Split(',')).Select(s => new Step(Enum.Parse<Act>(s[0]), s[1], s[2], s[3], s[4], "", s[5], s[6]))]))];

    private void Record(string line, List<Step> steps)
    {
        var pasts = Pasts();
        var action = string.Join(", ", steps.Select(s => s.Act).Distinct().Select(a => a switch { Act.Remove => "Removed", Act.Upgrade => "Upgrade", Act.Reinstall => "Reinstall", Act.Downgrade => "Downgrade", _ => "Install" }));
        var items = string.Join(';', steps.Select(s => $"{s.Act},{s.Name},{s.Evr},{s.Arch},{s.Repo},{s.Old},{s.Reason}"));
        var text = machine.Files.GetValueOrDefault(SimMachine.DnfHistory)?.Content ?? "";
        machine.Put(SimMachine.DnfHistory, text + $"{(pasts.Count > 0 ? pasts[^1].Id : 0) + 1}\t{line.Replace('\t', ' ')}\t{machine.Now:yyyy-MM-dd HH:mm}\t{action}\t{items}\n");
    }

    private Result History(DnfOptions o, List<string> args, string stdin, string user)
    {
        var pasts = Pasts();
        var verb = args.FirstOrDefault() ?? "list";
        Past? Find(string? which) => which is null or "last" ? pasts.LastOrDefault() : int.TryParse(which, out var id) ? pasts.FirstOrDefault(p => p.Id == id)
            : pasts.LastOrDefault(p => p.Steps.Any(s => s.Name == which));
        Result NoSuch() => Fail($"Error: Transaction ID \"{args.ElementAtOrDefault(1)}\" not found.");
        switch (verb)
        {
            case "list":
                var listed = args.Count > 1 ? pasts.Where(p => p.Steps.Any(s => args.Skip(1).Contains(s.Name))) : pasts;
                return new Result("ID     | Command line             | Date and time    | Action(s)      | Altered\n" + new string('-', 79) + "\n"
                    + string.Concat(listed.Reverse().Select(p => $"{p.Id,6} | {(p.Line.Length > 24 ? p.Line[..24] : p.Line),-24} | {p.When,-16} | {(p.Action.Length > 14 ? "I, U" : p.Action),-14} | {Math.Max(p.Steps.Count, p.Id == 1 ? machine.InstalledPackages().Count : 0),4}\n")));
            case "info":
                if (Find(args.ElementAtOrDefault(1)) is not { } shown) return NoSuch();
                // As dnf writes it: the epoch in front of the version, and the columns as wide as their longest entry.
                var altered = shown.Steps.OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => (Verb: s.Act == Act.Remove ? "Removed" : s.Act.ToString(), Package: $"{s.Name}-{s.Evr}.{s.Arch}", Repo: s.Act == Act.Remove ? "@System" : s.Repo)).ToList();
                var verbWidth = altered.Max(a => a.Verb.Length);
                var packageWidth = altered.Max(a => a.Package.Length);
                return new Result($"Transaction ID : {shown.Id}\nBegin time     : {shown.When}\nUser           : Super User <root>\nReturn-Code    : Success\nReleasever     : 10\nCommand Line   : {shown.Line}\nPersistence    : Persist\nComment        : \nPackages Altered:\n"
                    + string.Concat(altered.Select(a => $"    {a.Verb.PadRight(verbWidth)} {a.Package.PadRight(packageWidth)} @{a.Repo}\n")));
            case "userinstalled":
                return new Result("Packages installed by user\n" + string.Concat(machine.InstalledPackages().Where(p => p.Reason is "user" or "base" && p.Name != "gpg-pubkey").Select(p => p.Nvra + "\n")));
            case "undo" or "redo":
                if (user != "root") return Fail("Error: This command has to be run with superuser privileges (under the root user on most systems).");
                if (Find(args.ElementAtOrDefault(1)) is not { } past) return NoSuch();
                var steps = verb == "redo" ? past.Steps : [.. past.Steps.Select(s => s.Act switch
                {
                    Act.Install => s with { Act = Act.Remove },
                    Act.Remove => s with { Act = Act.Install },
                    Act.Upgrade => s with { Act = Act.Downgrade, Evr = s.Old, Old = s.Evr },
                    Act.Downgrade => s with { Act = Act.Upgrade, Evr = s.Old, Old = s.Evr },
                    _ => s,
                })];
                var have = machine.InstalledPackages();
                steps = [.. steps.Where(s => s.Act switch { Act.Remove => have.Any(p => p.Name == s.Name && p.Evr == s.Evr), Act.Install => !have.Any(p => p.Name == s.Name), _ => true })
                    .Select(s => s with { Section = s.Act switch { Act.Remove => "Removing", Act.Install => "Installing", Act.Upgrade => "Upgrading", Act.Downgrade => "Downgrading", _ => "Reinstalling" } })];
                // A group that came or went with the packages goes the same way.
                var groups = PackageGroups.Where(g => past.Line.Contains("group ", StringComparison.Ordinal) && (past.Line.Contains(g.Name, StringComparison.OrdinalIgnoreCase)
                    || past.Line.Contains(g.Id, StringComparison.OrdinalIgnoreCase))).Select(g => g.Name).ToList();
                var bringsBack = past.Line.Contains("group remove", StringComparison.Ordinal) == (verb == "undo");
                return Transaction(o, steps, stdin, "", "", [.. Chosen(o).Repos.Where(r => r.Enabled)], bringsBack ? groups : [], bringsBack ? [] : groups);
            default: return Fail($"dnf: the simulated server does not have dnf history {verb}");
        }
    }

    private Result Mark(List<string> args)
    {
        if (args is not [var how, .. var names] || how is not ("install" or "remove") || names.Count == 0) return Fail("dnf: use dnf mark install|remove PACKAGE");
        var installed = machine.InstalledPackages();
        var text = new StringBuilder();
        foreach (var name in names)
        {
            var at = installed.FindIndex(p => p.Name == name);
            if (at < 0) return Fail($"Error:\nPackage {name} is not installed.");
            installed[at] = installed[at] with { Reason = how == "install" ? "user" : "dep" };
            text.Append($"{installed[at].Nvra} {(how == "install" ? "marked" : "unmarked")} as user installed.\n");
        }
        machine.SavePackages(installed);
        return new Result(text.ToString());
    }

    // ---- groups -----------------------------------------------------------------------------

    private sealed record PackageGroup(string Id, string Name, string Description, string[] Mandatory, string[] Default, string[] Optional);

    private static PackageGroup Def(string id, string name, string description, string mandatory, string standard = "", string optional = "") =>
        new(id, name, description, mandatory.Split(' ', StringSplitOptions.RemoveEmptyEntries), standard.Split(' ', StringSplitOptions.RemoveEmptyEntries), optional.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static PackageGroup[] PackageGroups =>
    [
        Def("legacy-unix", "Legacy UNIX Compatibility", "Compatibility programs for migration from or working with legacy UNIX environments.", "", "", "mksh"),
        Def("console-internet", "Console Internet Tools", "Console internet access tools, often used by administrators.", "", "", "fetchmail ftp irssi lftp mutt procmail whois"),
        Def("development", "Development Tools", "A basic development environment.", "autoconf automake binutils bison flex gcc gcc-c++ gdb glibc-devel libtool make pkgconf pkgconf-m4 pkgconf-pkg-config redhat-rpm-config rpm-build rpm-sign strace",
            "asciidoc byacc diffstat git intltool jna ltrace patchutils perl-Fedora-VSP perl-generators pesign source-highlight systemtap valgrind valgrind-devel", "cmake expect rpmdevtools"),
        Def("network-server", "Network Servers", "These packages include network-based servers such as DHCP, Kerberos and NIS.", "", "", "dnsmasq freeradius frr idn2 kea krb5-server libreswan radvd rsyslog-gnutls rsyslog-gssapi rsyslog-mysql rsyslog-pgsql rsyslog-relp syslinux tang"),
        Def("security-tools", "Security Tools", "Security tools for integrity and trust verification.", "", "scap-security-guide", "aide hmaccalc openscap openscap-engine-sce openscap-utils scap-security-guide-doc tpm2-tools tss2 udica"),
        Def("system-tools", "System Tools", "This group is a collection of various tools for the system, such as the client for connecting to SMB shares and tools to monitor network traffic.", "",
            "NetworkManager-libreswan chrony cifs-utils libreswan nmap openldap-clients samba-client setserial tmux zsh", "aide autofs createrepo_c mc sysstat wireshark"),
    ];

    private static PackageGroup? Group(string name) => PackageGroups.FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || g.Id.Equals(name, StringComparison.OrdinalIgnoreCase));

    private HashSet<string> MarkedGroups() => [.. (machine.Files.GetValueOrDefault(SimMachine.DnfGroups)?.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    private Result GroupList(DnfOptions o)
    {
        var sources = LoadSources(o);
        if (sources.Failed is { } failed) return failed;
        var marked = MarkedGroups();
        var text = new StringBuilder(sources.Said);
        if (!o.Flags.Contains("--installed"))
            text.Append("Available Environment Groups:\n   Server with GUI\n   Server\n   Minimal Install\n   Workstation\n   Custom Operating System\n   Virtualization Host\n");
        if (marked.Count > 0 && !o.Flags.Contains("--available"))
            text.Append("Installed Groups:\n").Append(string.Concat(PackageGroups.Where(g => marked.Contains(g.Name)).Select(g => $"   {g.Name}\n")));
        if (!o.Flags.Contains("--installed"))
            text.Append("Available Groups:\n").Append(string.Concat(PackageGroups.Where(g => !marked.Contains(g.Name)).Select(g => $"   {g.Name}\n")))
                .Append("   Container Management\n   .NET Development\n   Graphical Administration Tools\n   Headless Management\n   RPM Development Tools\n   Scientific Support\n   Smart Card Support\n");
        return new Result(text.ToString(), 0, sources.Warnings);
    }

    private Result GroupInfo(List<string> names)
    {
        if (names.Count == 0) return Fail("Error: a group name is needed: dnf group info \"Security Tools\"");
        var text = new StringBuilder();
        foreach (var name in names)
        {
            if (Group(name) is not { } g) return Fail($"Warning: Group {name} does not exist.\nThe simulated server knows only some groups.");
            text.Append($"Group: {g.Name}\n Description: {g.Description}\n");
            foreach (var (title, list) in new[] { ("Mandatory", g.Mandatory), ("Default", g.Default), ("Optional", g.Optional) })
                if (list.Length > 0) text.Append($" {title} Packages:\n").Append(string.Concat(list.Select(p => $"   {p}\n")));
        }
        return new Result(text.ToString());
    }

    private Result GroupInstall(DnfOptions o, List<string> names, string stdin)
    {
        if (names.Count == 0) return Fail("Error: a group name is needed: dnf group install \"Security Tools\"");
        foreach (var name in names)
            if (Group(name) is not { } g) return Fail($"Warning: Group {name} does not exist.\nError: Nothing to do.");
        return Install(o, [.. names.Select(n => "@" + n)], stdin);
    }

    private Result GroupRemove(DnfOptions o, List<string> names, string stdin)
    {
        if (names.Count == 0 || names.FirstOrDefault(n => Group(n) is null || !MarkedGroups().Contains(Group(n)!.Name)) is not null)
            return Fail($"Warning: Group {names.FirstOrDefault()} is not installed.\nError: No groups marked for removal.");
        return Remove(o, [.. names.Select(n => "@" + n)], stdin);
    }

    // ---- config-manager ---------------------------------------------------------------------

    private Result ConfigManager(DnfOptions o, List<string> ids, string user)
    {
        if (!machine.IsInstalled("dnf-plugins-core")) return NoPlugin("config-manager");
        var (repos, warnings) = machine.Repositories();
        if (o.Flags.Contains("--dump"))
            return new Result(string.Concat(repos.Where(r => ids.Count == 0 || ids.Any(i => Glob(i, r.Id)))
                .Select(r => $"======== {r.Id} ========\n[{r.Id}]\n" + string.Concat(r.Options.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key} = {k.Value}\n")) + "\n")), 0, warnings);
        if (user != "root") return Fail("Error: This command has to be run with superuser privileges (under the root user on most systems).");
        var said = new StringBuilder();
        var done = false;
        if (o.Flags.Contains("--add-repo"))
        {
            if (ids.Count == 0) return Fail("dnf config-manager: error: argument --add-repo: expected one argument", 2);
            foreach (var url in ids)
            {
                var at = url.IndexOf("://", StringComparison.Ordinal);
                var id = (at < 0 ? url : url[(at + 3)..]).Trim('/').Replace('/', '_').Replace(':', '_');
                machine.Put($"/etc/yum.repos.d/{id}.repo", $"[{id}]\nname=created by dnf config-manager from {url}\nbaseurl={url}\nenabled=1\n");
                said.Append($"Adding repo from: {url}\n");
            }
            return new Result(said.ToString(), 0, warnings);
        }
        foreach (var (flag, value) in new[] { ("--set-enabled", "1"), ("--enable", "1"), ("--set-disabled", "0"), ("--disable", "0") })
        {
            if (!o.Flags.Contains(flag)) continue;
            done = true;
            var chosen = repos.Where(r => ids.Any(i => Glob(i, r.Id))).ToList();
            if (chosen.Count == 0) return Fail($"Error: No matching repo to modify: {string.Join(", ", ids)}.");
            foreach (var repo in chosen) SetRepoOption(repo.File, repo.Id, "enabled", value);
        }
        if (o.Flags.Contains("--save") && o.Set.Count > 0)
        {
            done = true;
            foreach (var (key, value) in o.Set)
            {
                if (key.LastIndexOf('.') is var dot and > 0)
                {
                    var chosen = repos.Where(r => Glob(key[..dot], r.Id)).ToList();
                    if (chosen.Count == 0) return Fail($"Error: No matching repo to modify: {key[..dot]}.");
                    foreach (var repo in chosen) SetRepoOption(repo.File, repo.Id, key[(dot + 1)..], value);
                }
                else SetRepoOption("/etc/dnf/dnf.conf", "main", key, value);
            }
        }
        return done ? new Result("", 0, warnings) : Fail("dnf config-manager: the simulated server has --add-repo, --set-enabled, --set-disabled, --setopt=ID.key=value --save and --dump");
    }

    private void SetRepoOption(string path, string section, string key, string value)
    {
        var lines = machine.Files[path].Content.TrimEnd('\n').Split('\n').ToList();
        var start = lines.FindIndex(l => l.Trim() == $"[{section}]");
        if (start < 0) return;
        var end = lines.FindIndex(start + 1, l => l.Trim().StartsWith('['));
        if (end < 0) end = lines.Count;
        var at = lines.FindIndex(start + 1, end - start - 1, l => l.Split('=')[0].Trim() == key);
        if (at >= 0) lines[at] = $"{key}={value}";
        else
        {
            while (end > start + 1 && lines[end - 1].Trim().Length == 0) end--;
            lines.Insert(end, $"{key}={value}");
        }
        machine.Files[path].Content = string.Join('\n', lines) + "\n";
    }
}
