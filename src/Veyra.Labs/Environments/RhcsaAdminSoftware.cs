namespace Veyra.Labs.Environments;

public static partial class RhcsaCatalog
{
    private const string FlatpakWeb = "/srv/veyra-web/flatpak";

    // The lab's own web server, for repositories that are reached by http.
    private const string LabServer = """
        mkdir -p /srv/veyra-web
        grep -q repo.lab.example.com /etc/hosts || echo "127.0.0.1 repo.lab.example.com" >> /etc/hosts
        printf "[Unit]\nDescription=Lab package server\nAfter=network.target\n[Service]\nExecStart=/usr/bin/python3 -m http.server 80 --bind 127.0.0.1 --directory /srv/veyra-web\nRestart=always\n[Install]\nWantedBy=multi-user.target\n" > /etc/systemd/system/veyra-web.service
        systemctl daemon-reload
        systemctl enable --now veyra-web.service
        """;

    // Operations and checks named rhcsa_software_*, as scripts for a real Rocky machine.
    private const string PackageVersions = "rpm -qa --qf \"%{NAME} %{VERSION}-%{RELEASE}\\n\" | sort";

    private static string? SoftwareScript(string op, IReadOnlyDictionary<string, string> args)
    {
        string Listed(string key) => args.GetValueOrDefault(key, "").Replace(',', ' ');
        switch (op)
        {
            case "rhcsa_software_lab":
                var web = args["at"] == "web";
                var root = web ? "/srv/veyra-web/rocky" : args["at"];
                return $"""
                    set -e
                    dnf -y -q install dnf-plugins-core createrepo_c
                    for repo in BaseOS AppStream; do mkdir -p {root}/$repo/Packages; done
                    dnf -q download --resolve --destdir {root}/BaseOS/Packages {Listed("baseos")}
                    dnf -q download --resolve --destdir {root}/AppStream/Packages {Listed("appstream")}
                    createrepo_c -q {root}/BaseOS
                    createrepo_c -q {root}/AppStream
                    dnf -y -q remove createrepo_c
                    rpm -e --allmatches gpg-pubkey || true
                    """ + (web ? "\n" + LabServer + "\ncp /etc/pki/rpm-gpg/RPM-GPG-KEY-Rocky-10 /srv/veyra-web/" : "");
            case "rhcsa_software_offline":
                return """
                    for f in /etc/yum.repos.d/rocky*.repo; do sed -i "s/^enabled=1/enabled=0/" "$f"; done
                    dnf -q clean all
                    """;
            case "rhcsa_software_package":
                return args["state"] == "present" ? $"dnf -y -q install {args["name"]}"
                    : $"if rpm -q {args["name"]} > /dev/null; then dnf -y -q remove {args["name"]}; fi";
            case "rhcsa_software_older":
                // The other packages' versions are noted, to see afterwards that they were left alone.
                return $"dnf -y -q downgrade {args["name"]} || true; mkdir -p /var/lib/veyralab; {PackageVersions} > /var/lib/veyralab/packages";
            case "rhcsa_software_broken_repo":
                var disc = "file://" + args["at"];
                return $$"""
                    printf "[lab-baseos]\nname=Lab BaseOS\nbaseurl={{disc}}/baseos\nenabled=1\ngpgcheck=1\ngpgkey=file:///etc/pki/rpm-gpg/RPM-GPG-KEY-Rocky-10\n\n[lab-appstream]\nname=Lab AppStream\nbaseURL={{disc}}/AppStream\nenabled=0\ngpgcheck=1\ngpgkey=file:///etc/pki/rpm-gpg/RPM-GPG-KEY-Rocky-10-lab\n" > /etc/yum.repos.d/lab.repo
                    """;
            case "rhcsa_software_rpms":
                return $"set -e\ndnf -y -q install dnf-plugins-core\nmkdir -p {args["at"]}\ndnf -q download --resolve --destdir {args["at"]} {Listed("packages")}";
            case "rhcsa_software_flatpak_lab":
                return $$"""
                    set -e
                    had=$(rpm -q flatpak > /dev/null && echo yes || true)
                    dnf -y -q install flatpak
                    work=$(mktemp -d)
                    mkdir -p {{FlatpakWeb}} $work/runtime/files $work/runtime/usr
                    printf "[Runtime]\nname=org.example.Platform\nruntime=org.example.Platform/x86_64/1\nsdk=org.example.Platform/x86_64/1\n" > $work/runtime/metadata
                    flatpak build-export --disable-sandbox --runtime {{FlatpakWeb}} $work/runtime 1 > /dev/null
                    for app in Calculator Notes Timer; do
                      mkdir -p $work/$app/files/bin $work/$app/export
                      printf "#!/bin/sh\necho $app\n" > $work/$app/files/bin/$app
                      chmod +x $work/$app/files/bin/$app
                      printf "[Application]\nname=org.example.$app\nruntime=org.example.Platform/x86_64/1\nsdk=org.example.Platform/x86_64/1\ncommand=$app\n" > $work/$app/metadata
                      flatpak build-export --disable-sandbox {{FlatpakWeb}} $work/$app stable > /dev/null
                    done
                    rm -rf $work
                    printf "[Flatpak Repo]\nTitle=Lab Apps\nUrl=http://repo.lab.example.com/flatpak\nComment=Apps published by the lab\n" > {{FlatpakWeb}}/lab.flatpakrepo
                    [ -n "$had" ] || dnf -y -q remove flatpak
                    """ + "\n" + LabServer;
            case "rhcsa_software_flatpak_app":
                return $"set -e\nflatpak remote-add --if-not-exists --no-gpg-verify {args["remote"]} http://repo.lab.example.com/flatpak\nflatpak install -y {args["remote"]} {args["app"]} > /dev/null";
            default: return null;
        }
    }

    private static string? SoftwareCheck(string type, IReadOnlyDictionary<string, string> args)
    {
        var name = args.GetValueOrDefault("name");
        var app = args.GetValueOrDefault("app");
        var user = args.GetValueOrDefault("user", "student");
        var mine = args.GetValueOrDefault("scope") == "user";
        string As(string command) => mine ? $"su - {user} -c \"{command}\"" : command;
        var scope = mine ? "--user" : "--system";
        return type switch
        {
            "rhcsa_software_installed" => $"rpm -q {name} > /dev/null",
            "rhcsa_software_absent" => $"! rpm -q {name} > /dev/null",
            "rhcsa_software_current" => $"rpm -q {name} > /dev/null && "
                // "newer" than when the task began: with no repository there is no update to be found either.
                + (args.ContainsKey("newer") ? $"! {PackageVersions} | grep \"^{name} \" | grep -qxFf - /var/lib/veyralab/packages && " : "") + $"dnf -q check-update {name} > /dev/null",
            "rhcsa_software_others_kept" => $"test -s /var/lib/veyralab/packages && ! {PackageVersions} | comm -13 - /var/lib/veyralab/packages | grep -v \"^{name} \" | grep -q .",
            "rhcsa_software_group" => $"dnf -q group list --installed | grep -qx \" *{name!.Replace('-', ' ')}\"",
            "rhcsa_software_gpg_global" => "grep -Eiq \"^ *gpgcheck *= *(1|true|yes) *$\" /etc/dnf/dnf.conf"
                + " && ! grep -Eiqs \"^ *(pkg_)?gpgcheck *= *(0|false|no) *$\" /etc/dnf/dnf.conf /etc/yum.repos.d/*.repo",
            "rhcsa_software_saved" => args["query"] == "config"
                ? $"test -f {args["path"]} && diff <(grep -v \"^ *$\" {args["path"]} | sort -u) <(rpm -qc {name} | sort -u) > /dev/null"
                : $"grep -Eq \"^ *{name}(-[0-9].*)? *$\" {args["path"]} && test $(grep -vc \"^ *$\" {args["path"]}) = 1",
            "rhcsa_software_repo" => $$"""
                python3 - {{args["url"]}} {{args["gpg"]}} <<"PY"
                import subprocess, sys, dnf
                url, gpg = sys.argv[1:3]
                def norm(u):
                    u = u.rstrip("/")
                    return u[7:] if u.startswith("file://") else u
                base = dnf.Base()
                base.conf.read()
                base.conf.substitutions.update_from_etc("/")
                base.read_all_repos()
                imported = subprocess.run(["rpm", "-q", "gpg-pubkey"], capture_output=True).returncode == 0
                for repo in base.repos.iter_enabled():
                    if not any(norm(u) == norm(url) for u in repo.baseurl):
                        continue
                    if gpg != "any" and bool(repo.gpgcheck) != (gpg == "yes"):
                        continue
                    # A key that is named must be there. Without one, a key imported before has to do.
                    keys = [subprocess.run(["curl", "-sfo", "/dev/null", k]).returncode == 0 for k in repo.gpgkey] or [imported]
                    if gpg == "yes" and not all(keys):
                        continue
                    if subprocess.run(["dnf", "-q", "--disablerepo=*", "--enablerepo=" + repo.id, "makecache", "--refresh"], capture_output=True).returncode == 0:
                        sys.exit(0)
                sys.exit(1)
                PY
                test $? = 0
                """ + (args.ContainsKey("whole") ? " && dnf -q makecache --refresh > /dev/null 2>&1" : ""),
            "rhcsa_software_flatpak_remote" => As($"flatpak remotes {scope} --columns=name,url,options")
                + $" | sed \"s|/\\t|\\t|\" | grep -qP \"^{name}\\t{args["url"].TrimEnd('/')}\\t.*no-gpg-verify\"",
            "rhcsa_software_flatpak_no_remote" => $"command -v flatpak > /dev/null && ! {As($"flatpak remotes {scope} --show-disabled --columns=name")} | grep -qx {name}",
            // "remote" is where it has to come from.
            "rhcsa_software_flatpak_app" => args.TryGetValue("remote", out var origin)
                ? As($"flatpak list {scope} --app --columns=application,origin") + $" | grep -qE \"^{app}[[:space:]]+{origin}$\""
                : As($"flatpak list {scope} --app --columns=application") + $" | grep -qx {app}",
            "rhcsa_software_flatpak_absent" => $"command -v flatpak > /dev/null && ! {As($"flatpak list {scope} --all --columns=application")} | grep -qx {app}",
            _ => null,
        };
    }
}
