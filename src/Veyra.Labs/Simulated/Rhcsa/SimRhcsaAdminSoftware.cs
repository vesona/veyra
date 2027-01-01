using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// dnf, rpm and flatpak: what the machine holds. The package database, the history and the flatpak installations are files.
public sealed partial class SimMachine
{
    internal const string RpmDatabase = "/usr/lib/sysimage/rpm/rpmdb.sqlite";
    internal const string DnfHistory = "/var/lib/dnf/history.sqlite";
    internal const string DnfGroups = "/var/lib/dnf/groups";
    internal const string DnfCache = "/var/cache/dnf/";
    /// <summary>Present when the Rocky mirrors on the internet cannot be reached.</summary>
    internal const string Offline = "/var/lib/veyralab/offline";
    /// <summary>What the lab's web server publishes, by path.</summary>
    internal const string LabWeb = "/var/lib/veyralab/web";
    internal const string LabHost = "repo.lab.example.com";
    internal const string RockyKey = "/etc/pki/rpm-gpg/RPM-GPG-KEY-Rocky-10";
    internal const string RockyKeyText = "-----BEGIN PGP PUBLIC KEY BLOCK-----\nComment: Rocky Linux 10 (simulated)\nveyra-key: rocky\n-----END PGP PUBLIC KEY BLOCK-----\n";

    private void SetUpSoftware()
    {
        var rows = Catalog.Values.Where(p => p.Base).ToList();
        SavePackages(rows.Select(p => new Installed(p.Name, p.Evr, p.Arch, p.Repo, "base", Now.AddDays(-40))));
        Put(DnfHistory, $"1\t--config anaconda.conf install @core\t{Now.AddDays(-40):yyyy-MM-dd HH:mm}\tInstall\t\n");
        Put(RockyKey, RockyKeyText);
        Put("/etc/dnf/dnf.conf", "[main]\ngpgcheck=1\ninstallonly_limit=3\nclean_requirements_on_remove=True\nbest=True\nskip_if_unavailable=False\n");
        Put("/etc/yum.repos.d/rocky.repo", "# rocky.repo\n" + Stanza("baseos", "BaseOS", "BaseOS", true) + Stanza("appstream", "AppStream", "AppStream", true)
            + Stanza("crb", "CRB", "CRB", false));
        Put("/etc/yum.repos.d/rocky-extras.repo", "# rocky-extras.repo\n" + Stanza("extras", "Extras", "extras", true));

        static string Stanza(string id, string title, string mirror, bool enabled) =>
            $"[{id}]\nname=Rocky Linux $releasever - {title}\nmirrorlist=https://mirrors.rockylinux.org/mirrorlist?arch=$basearch&repo={mirror}-$releasever$rltype\n"
            + $"#baseurl=http://dl.rockylinux.org/$contentdir/$releasever/{mirror}/$basearch/os/\ngpgcheck=1\nenabled={(enabled ? 1 : 0)}\ncountme=1\n"
            + $"metadata_expire=6h\ngpgkey=file://{RockyKey}\n\n";
    }

    private void BootSoftware() { }
    private string? StartingSoftware(string unit) => null;
    private void StoppedSoftware(string unit) { }

    // ---- the catalogue and the database ----------------------------------------------------

    internal sealed record Package(string Name, string Evr, string Arch, string Repo, long Size, long Download, string License,
        string Summary, string Url, string[] Requires, string[] Files, bool Base, string Newer)
    {
        /// <summary>The newest version a mirror has.</summary>
        public string Latest => Newer.Length > 0 ? Newer : Evr;
    }

    internal sealed record Installed(string Name, string Evr, string Arch, string Repo, string Reason, DateTime At)
    {
        /// <summary>The name in full as rpm prints it, without the epoch.</summary>
        public string Nvra => $"{Name}-{WithoutEpoch(Evr)}.{Arch}";
    }

    internal static string WithoutEpoch(string evr) => evr[(evr.IndexOf(':') + 1)..];

    private static Dictionary<string, Package>? _catalog;

    internal static IReadOnlyDictionary<string, Package> Catalog => _catalog ??= PackageTable
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('|')).ToDictionary(f => f[0], f => new Package(
            f[0], f[1], f[2], f[3], long.Parse(f[4], System.Globalization.CultureInfo.InvariantCulture),
            f[5].Length > 0 ? long.Parse(f[5], System.Globalization.CultureInfo.InvariantCulture) : 0, f[6], f[7], f[8],
            f[9].Split(' ', StringSplitOptions.RemoveEmptyEntries), f[10].Split(' ', StringSplitOptions.RemoveEmptyEntries), f[11] == "i", f[12]), StringComparer.Ordinal);

    internal static string[] ConfigFilesOf(string name) => ConfigTable.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Trim().Split('|')).FirstOrDefault(f => f[0] == name)?[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
        ?? (Catalog.TryGetValue(name, out var p) && !p.Base ? p.Files.Where(f => f.StartsWith("/etc/", StringComparison.Ordinal) && !IsFolderIn(f, p.Files)).ToArray() : []);

    internal static bool IsFolderIn(string path, IEnumerable<string> files) =>
        path.EndsWith(".d", StringComparison.Ordinal) || files.Any(f => f.StartsWith(path + "/", StringComparison.Ordinal))
        || path is "/etc/flatpak" or "/etc/firewalld/helpers" or "/etc/firewalld/icmptypes" or "/etc/firewalld/ipsets" or "/etc/firewalld/policies" or "/etc/firewalld/services" or "/etc/firewalld/zones";

    internal List<Installed> InstalledPackages() => [.. (Files.GetValueOrDefault(RpmDatabase)?.Content ?? "")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('|')).Where(f => f.Length == 6)
        .Select(f => new Installed(f[0], f[1], f[2], f[3], f[4], DateTime.Parse(f[5], System.Globalization.CultureInfo.InvariantCulture)))];

    internal void SavePackages(IEnumerable<Installed> packages) => Put(RpmDatabase, string.Concat(packages.OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Evr, StringComparer.Ordinal)
        .Select(p => $"{p.Name}|{p.Evr}|{p.Arch}|{p.Repo}|{p.Reason}|{p.At.ToString("s", System.Globalization.CultureInfo.InvariantCulture)}\n")));

    /// <summary>Whether a package is installed, for the areas whose commands or units come with one.</summary>
    internal bool IsInstalled(string name) => InstalledPackages().Any(p => p.Name == name);

    private static readonly Dictionary<string, string> UnitDescriptions = new(StringComparer.Ordinal)
    {
        ["httpd.service"] = "The Apache HTTP Server",
        ["nginx.service"] = "The nginx HTTP and reverse proxy server",
        ["mariadb.service"] = "MariaDB 10.11 database server",
        ["postfix.service"] = "Postfix Mail Transport Agent",
        ["autofs.service"] = "Automounts filesystems on demand",
        ["nfs-server.service"] = "NFS server and services",
        ["firewalld.service"] = "firewalld - dynamic firewall daemon",
    };

    /// <summary>The installed package a command comes with, when its file is only a placeholder.</summary>
    internal string? InstalledOnly(string command) =>
        Files.GetValueOrDefault("/usr/bin/" + command)?.Content is { } a && a.StartsWith(Stub, StringComparison.Ordinal) ? a[Stub.Length..].TrimEnd('\n')
        : Files.GetValueOrDefault("/usr/sbin/" + command)?.Content is { } b && b.StartsWith(Stub, StringComparison.Ordinal) ? b[Stub.Length..].TrimEnd('\n') : null;

    private const string Stub = "veyra-package-file: ";

    // What a settings file says that the simulation does not read. Programs and services read some of these folders, so it is a comment.
    private const string UnusedSettings = "# This file comes with a package. The practice server does not use it. Package: ";

    // What stands in the settings files that the simulation reads. Every other file of a package only names its package.
    private static readonly Dictionary<string, string> PackageTexts = new(StringComparer.Ordinal)
    {
        [WebConf] = "ServerRoot \"/etc/httpd\"\n\nListen 80\n\nUser apache\nGroup apache\nServerAdmin root@localhost\n\nDocumentRoot \"/var/www/html\"\n\n"
            + "<Directory \"/var/www/html\">\n    Options Indexes FollowSymLinks\n    AllowOverride None\n    Require all granted\n</Directory>\n\n"
            + "ErrorLog \"logs/error_log\"\nIncludeOptional conf.d/*.conf\n",
        ["/etc/httpd/conf.d/welcome.conf"] = "# The page shown while the web server has none of its own.\n",
        ["/etc/auto.master"] = "# The master map: a mount point, and the map that fills it.\n/misc\t/etc/auto.misc\n+dir:/etc/auto.master.d\n+auto.master\n",
        ["/etc/auto.misc"] = "# Entries here are relative to /misc.\ncd\t-fstype=iso9660,ro,nosuid,nodev\t:/dev/cdrom\n",
    };

    /// <summary>What a file of a package holds when it is unpacked. rpm -V compares with this.</summary>
    internal static string PackagedText(string package, string path)
    {
        if (path.StartsWith(VendorUnits, StringComparison.Ordinal))
        {
            var unit = path[VendorUnits.Length..];
            return UnitText(unit, UnitDescriptions.GetValueOrDefault(unit, unit));
        }
        return PackageTexts.GetValueOrDefault(path) ?? $"{(path.StartsWith("/etc/", StringComparison.Ordinal) ? UnusedSettings : Stub)}{package}\n";
    }

    internal static bool IsProgramPath(string path) => path.Contains("/bin/", StringComparison.Ordinal) || path.Contains("/sbin/", StringComparison.Ordinal);

    // A server nobody has touched, to tell what a file was like when it arrived.
    private static readonly Lazy<SimMachine> Untouched = new(() =>
    {
        var machine = new SimMachine();
        machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        return machine;
    });

    /// <summary>A package's file as it was shipped, or null when the practice server never had it.</summary>
    internal static (string Content, int Mode, string Owner, string Group)? Shipped(Package package, string path)
    {
        if (Untouched.Value.Files.TryGetValue(path, out var file))
            return file.IsDirectory || file.Link is not null ? null : (file.Content, file.Mode, file.Owner, file.Group);
        return package.Base || IsFolderIn(path, package.Files) || path.StartsWith("/etc/yum", StringComparison.Ordinal) || path.StartsWith("/etc/pki/", StringComparison.Ordinal)
            ? null : (PackagedText(package.Name, path), Octal(IsProgramPath(path) ? "755" : "644"), "root", "root");
    }

    /// <summary>
    /// What "dnf reinstall" puts right: every file gets its mode and owner back, a missing one returns, and one that is
    /// not a setting gets its content back. An edited setting keeps what was written in it.
    /// </summary>
    internal void RestoreFiles(Package package)
    {
        var settings = ConfigFilesOf(package.Name);
        foreach (var path in package.Files.Concat(settings).Distinct().Where(f => !f.StartsWith("/usr/share/", StringComparison.Ordinal)))
        {
            if (Shipped(package, path) is not { } shipped) continue;
            if (!Files.TryGetValue(path, out var file)) Put(path, shipped.Content, shipped.Owner, shipped.Group, Convert.ToString(shipped.Mode, 8));
            else if (!file.IsDirectory && file.Link is null)
            {
                (file.Mode, file.Owner, file.Group) = (shipped.Mode, shipped.Owner, shipped.Group);
                if (!settings.Contains(path)) file.Content = shipped.Content;
            }
        }
    }

    /// <summary>Puts a package's files where they belong. A file that is already there is left as it is.</summary>
    internal void UnpackFiles(Package package)
    {
        foreach (var path in package.Files.Concat(ConfigFilesOf(package.Name)).Distinct())
        {
            // The repository files and keys are the setup's own: a package never brings them back.
            if (path.StartsWith("/usr/share/", StringComparison.Ordinal) || path.StartsWith("/etc/yum", StringComparison.Ordinal)
                || path.StartsWith("/etc/pki/", StringComparison.Ordinal) || Files.ContainsKey(path)) continue;
            if (IsFolderIn(path, package.Files))
            {
                Put(path + "/.keep", "");
                Files.Remove(path + "/.keep");
            }
            else if (!path.StartsWith(VendorUnits, StringComparison.Ordinal) || UnitFileOf(path[VendorUnits.Length..]) is null)
                Put(path, PackagedText(package.Name, path), mode: IsProgramPath(path) ? "755" : "644");
        }
        // The web server has an empty folder for its pages, which a list of files cannot show.
        if (package.Name == "httpd") InstallHttpd();
    }

    /// <summary>Takes a package's files away. An edited settings file is kept under another name, as rpm does, and named in the answer.</summary>
    internal string RemoveFiles(Package package)
    {
        var warnings = "";
        var settings = ConfigFilesOf(package.Name);
        foreach (var path in package.Files.Concat(settings).Distinct())
        {
            if (!Files.TryGetValue(path, out var file) || file.IsDirectory) continue;
            var edited = file.Content != PackagedText(package.Name, path) && !file.Content.StartsWith(ProgramStart, StringComparison.Ordinal) && file.Link is null;
            // What a fresh server came with is its own setup, which other parts of it may still read.
            if (edited && package.Base) continue;
            if (edited && settings.Contains(path))
            {
                Files[path + ".rpmsave"] = file;
                warnings += $"warning: {path} saved as {path}.rpmsave\n";
            }
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (path.StartsWith(VendorUnits, StringComparison.Ordinal))
            {
                StopUnit(name);
                EnableUnit(name, false);
            }
            Files.Remove(path);
        }
        return warnings;
    }
}
