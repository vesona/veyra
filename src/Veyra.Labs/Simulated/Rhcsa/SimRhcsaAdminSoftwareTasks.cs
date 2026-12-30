using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// The software tasks: how each one sets the machine up, and what its checks read.
public sealed partial class SimMachine
{
    private bool ApplySoftwareTask(StepSpec step)
    {
        var a = step.Args;
        string[] Listed(string key) => a.GetValueOrDefault(key, "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        switch (step.Op)
        {
            case "rhcsa_software_lab":
                var web = a["at"] == "web";
                var root = web ? LabWeb + "/rocky" : a["at"];
                Publish(root + "/BaseOS", Listed("baseos"));
                Publish(root + "/AppStream", Listed("appstream"));
                if (web) Put(LabWeb + "/RPM-GPG-KEY-Rocky-10", RockyKeyText);
                return true;
            case "rhcsa_software_offline":
                Put(Offline, "");
                foreach (var path in Files.Keys.Where(k => k.StartsWith("/etc/yum.repos.d/rocky", StringComparison.Ordinal)).ToList())
                    Files[path].Content = Files[path].Content.Replace("enabled=1", "enabled=0", StringComparison.Ordinal);
                return true;
            case "rhcsa_software_package":
                if (a["state"] == "present") Give(a["name"]);
                else Take(a["name"]);
                return true;
            case "rhcsa_software_older":
                // A fresh server is already behind the mirrors on these packages.
                if (Catalog[a["name"]].Newer.Length == 0) throw new InvalidDataException($"{a["name"]} has no newer version to update to.");
                return true;
            case "rhcsa_software_broken_repo":
                var disc = "file://" + a["at"];
                Put("/etc/yum.repos.d/lab.repo", $"[lab-baseos]\nname=Lab BaseOS\nbaseurl={disc}/baseos\nenabled=1\ngpgcheck=1\ngpgkey=file://{RockyKey}\n\n"
                    + $"[lab-appstream]\nname=Lab AppStream\nbaseURL={disc}/AppStream\nenabled=0\ngpgcheck=1\ngpgkey=file://{RockyKey}-lab\n");
                return true;
            case "rhcsa_software_rpms":
                // As "dnf download --resolve" leaves a folder: without what the server already has.
                foreach (var package in Closure(Listed("packages")).Where(p => Listed("packages").Contains(p.Name) || !IsInstalled(p.Name)))
                    Put($"{a["at"]}/{RpmFileName(package.Name, package.Latest, package.Arch)}", RpmFile(package.Name, package.Latest, package.Arch));
                return true;
            case "rhcsa_software_flatpak_lab":
                Put(LabWeb + "/flatpak/summary", "app/org.example.Calculator/x86_64/stable|Calculator|org.example.Platform/x86_64/1|\n"
                    + "app/org.example.Notes/x86_64/stable|Notes|org.example.Platform/x86_64/1|\n"
                    + "app/org.example.Timer/x86_64/stable|Timer|org.example.Platform/x86_64/1|\n"
                    + "runtime/org.example.Platform/x86_64/1|Platform||\n");
                Put(LabWeb + "/flatpak/lab.flatpakrepo", $"[Flatpak Repo]\nTitle=Lab Apps\nUrl=http://{LabHost}/flatpak\nComment=Apps published by the lab\n");
                return true;
            case "rhcsa_software_flatpak_app":
                var remotes = Remotes(null);
                if (!remotes.Any(r => r.Name == a["remote"]))
                    SaveRemotes(null, remotes.Append(new(a["remote"], $"http://{LabHost}/flatpak", "Lab Apps", false, false, false)));
                InstallRef(null, new("runtime", "org.example.Platform", "1", "Platform", "", a["remote"], false));
                var id = a["app"];
                InstallRef(null, new("app", id, "stable", id[(id.LastIndexOf('.') + 1)..], "org.example.Platform/x86_64/1", a["remote"], false));
                return true;
            default:
                return false;
        }
    }

    // The packages named and everything they need that a fresh server does not have.
    private static List<Package> Closure(IEnumerable<string> names)
    {
        var all = names.Select(n => Catalog[n]).ToList();
        for (var i = 0; i < all.Count; i++)
            foreach (var requirement in all[i].Requires)
                if (Catalog.TryGetValue(requirement.TrimStart('?'), out var needed) && !all.Contains(needed)) all.Add(needed);
        return all;
    }

    private void Publish(string folder, string[] names)
    {
        var packages = Closure(names);
        foreach (var p in packages) Put($"{folder}/Packages/{RpmFileName(p.Name, p.Latest, p.Arch)}", RpmFile(p.Name, p.Latest, p.Arch));
        Put($"{folder}/repodata/repomd.xml", Repodata(packages.Select(p => new Offer(p.Name, p.Latest, p.Arch, ""))));
    }

    private void Give(string name)
    {
        var installed = InstalledPackages();
        foreach (var package in Closure([name]).Where(p => !installed.Any(i => i.Name == p.Name)))
        {
            installed.Add(new(package.Name, package.Evr, package.Arch, package.Repo, package.Name == name ? "user" : "dep", Now.AddDays(-3)));
            UnpackFiles(package);
        }
        SavePackages(installed);
    }

    private void Take(string name)
    {
        var installed = InstalledPackages();
        if (installed.RemoveAll(p => p.Name == name) == 0) return;
        SavePackages(installed);
        RemoveFiles(Catalog[name]);
    }

    private bool? SoftwareHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        string? Arg(string key) => args.GetValueOrDefault(key);
        var user = Arg("scope") == "user" ? Arg("user") ?? Learner : null;
        switch (type)
        {
            case "rhcsa_software_installed": return IsInstalled(args["name"]);
            case "rhcsa_software_absent": return !IsInstalled(args["name"]);
            case "rhcsa_software_current":
                var have = InstalledPackages().Where(p => p.Name == args["name"]).ToList();
                return have.Count > 0 && have.Any(p => CompareVersions(p.Evr, Catalog[p.Name].Latest) >= 0);
            case "rhcsa_software_others_kept":
                return InstalledPackages().All(p => p.Name == args["name"] || Catalog.GetValueOrDefault(p.Name) is not { Base: true, Newer.Length: > 0 } known || p.Evr == known.Evr);
            case "rhcsa_software_repo": return RepoServes(args["url"], args["gpg"]) && (!args.ContainsKey("whole") || Repositories().Repos.Where(r => r.Enabled).All(r => Metadata(r).Error is null));
            case "rhcsa_software_gpg_global": 
                return DnfMain().GetValueOrDefault("gpgcheck")?.ToLowerInvariant() is "1" or "true" or "yes" && Repositories().Repos.All(r => r.Flag("gpgcheck") != false);
            case "rhcsa_software_group":
                return (Files.GetValueOrDefault(DnfGroups)?.Content ?? "").Split('\n').Contains(args["name"].Replace('-', ' '));
            case "rhcsa_software_saved":
                if (!Files.TryGetValue(args["path"], out var saved)) return false;
                var lines = saved.Content.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                if (args["query"] == "config") return lines.ToHashSet().SetEquals(ConfigFilesOf(args["name"]));
                var name = args["name"];
                return lines.Count == 1 && (lines[0] == name || (lines[0].StartsWith(name + "-", StringComparison.Ordinal) && char.IsAsciiDigit(lines[0][name.Length + 1])));
            case "rhcsa_software_flatpak_remote":
                return Remotes(user).Any(r => r.Name == args["name"] && r.Url.TrimEnd('/') == args["url"].TrimEnd('/') && !r.Disabled && RemoteRefs(r) is not null && !r.Verify);
            case "rhcsa_software_flatpak_no_remote": return InstalledPackages().Any(p => p.Name == "flatpak") && !Remotes(user).Any(r => r.Name == args["name"]);
            case "rhcsa_software_flatpak_app": return FlatRefs(user).Any(r => r.Id == args["app"] && (Arg("remote") is null || r.Origin == Arg("remote")));
            case "rhcsa_software_flatpak_absent": return InstalledPackages().Any(p => p.Name == "flatpak") && !FlatRefs(user).Any(r => r.Id == args["app"]);
            default: return null;
        }
    }

    // An enabled repository for this address whose packages can be had, checked or not as asked.
    private bool RepoServes(string url, string gpg)
    {
        string Norm(string address) => LocalPath(address) ?? address.TrimEnd('/');
        var main = DnfMain().GetValueOrDefault("gpgcheck")?.ToLowerInvariant() is "1" or "true" or "yes";
        return Repositories().Repos.Any(r => r.Enabled && r.BaseUrl.Length > 0 && Norm(r.BaseUrl) == Norm(url) && Metadata(r).Error is null
            && (gpg == "any" || (r.Flag("gpgcheck") ?? main) == (gpg == "yes"))
            && (gpg != "yes" || (r.Keys.Any() ? r.Keys.All(k => Fetch(k)?.Contains("veyra-key: rocky", StringComparison.Ordinal) == true) : InstalledPackages().Any(p => p.Name == "gpg-pubkey"))));
    }
}
