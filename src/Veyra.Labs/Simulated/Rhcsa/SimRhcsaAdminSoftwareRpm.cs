using System.Globalization;
using System.Text;
using Installed = Veyra.Labs.Simulated.SimMachine.Installed;
using Offer = Veyra.Labs.Simulated.SimMachine.Offer;

namespace Veyra.Labs.Simulated;

// rpm, createrepo_c and tree.
public sealed partial class SimCommands
{
    private Result Rpm(List<string> args, string user)
    {
        var flags = new StringBuilder();
        var mode = "";
        var longs = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>();
        string? format = null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "--qf" or "--queryformat") { if (++i < args.Count) format = args[i]; }
            else if (a.StartsWith("--queryformat=", StringComparison.Ordinal)) format = a[14..];
            else if (a.StartsWith("--", StringComparison.Ordinal))
                switch (a)
                {
                    case "--query": mode = "q"; break;
                    case "--install": mode = "i"; break;
                    case "--upgrade": mode = "U"; break;
                    case "--erase": mode = "e"; break;
                    case "--verify": mode = "V"; break;
                    case "--checksig": mode = "K"; break;
                    case "--import": mode = "import"; break;
                    case "--all": flags.Append('a'); break;
                    case "--info": flags.Append('i'); break;
                    case "--list": flags.Append('l'); break;
                    case "--configfiles": flags.Append('c'); break;
                    case "--docfiles": flags.Append('d'); break;
                    case "--file": flags.Append('f'); break;
                    case "--package": flags.Append('p'); break;
                    case "--requires": flags.Append('R'); break;
                    case "--whatprovides" or "--whatrequires" or "--last" or "--scripts" or "--nodeps" or "--force" or "--replacepkgs" or "--test": longs.Add(a); break;
                    default: return Fail($"rpm: {a}: the simulated server does not have this option");
                }
            else if (a.Length > 1 && a[0] == '-')
                foreach (var letter in a[1..])
                    if (mode.Length == 0 && letter is 'q' or 'i' or 'U' or 'F' or 'e' or 'V' or 'K') mode = letter.ToString();
                    else flags.Append(letter);
            else names.Add(a);
        }
        var known = mode switch { "q" => "ailcdfpRv", "i" or "U" or "F" => "vh", "e" or "V" or "K" or "import" => "va", _ => "" };
        if (mode.Length == 0) return Fail("rpm: no operation given. Use rpm -q, -i, -U, -e, -V, -K or --import", 1);
        if (flags.ToString().FirstOrDefault(f => !known.Contains(f)) is var odd and not '\0') return Fail($"rpm: -{odd}: unknown option");
        const string Lock = "error: can't create transaction lock on /usr/lib/sysimage/rpm/.rpm.lock (Permission denied)";
        var installed = machine.InstalledPackages();
        switch (mode)
        {
            case "q": return RpmQuery(flags.ToString(), longs, format, names, installed, user);
            case "import":
                if (user != "root") return Fail(Lock);
                foreach (var name in names)
                {
                    var content = machine.Fetch(name) ?? (name.Contains("://", StringComparison.Ordinal) ? null : Read(Full(name), user).Content);
                    if (content is null) return Fail($"curl: (37) Couldn't open file {name}\nerror: {name}: import read failed(2).");
                    if (!content.Contains("veyra-key: rocky", StringComparison.Ordinal)) return Fail($"error: {name}: not an armored public key.");
                    ImportRockyKey();
                }
                return names.Count > 0 ? new Result("") : Fail("rpm: no arguments given for import");
            case "e":
                if (names.Count == 0) return Fail("rpm: no packages given for erase");
                if (user != "root") return Fail(Lock);
                var gone = new List<Installed>();
                var errors = new StringBuilder();
                foreach (var name in names)
                {
                    var found = installed.Where(p => Matches(name, p.Name, p.Evr, p.Arch) || (p.Name == "gpg-pubkey" && $"{p.Name}-{p.Evr}" == name)).ToList();
                    if (found.Count == 0) errors.Append($"error: package {name} is not installed\n");
                    gone.AddRange(found);
                }
                if (errors.Length > 0) return Fail(errors.ToString().TrimEnd('\n'));
                var leaving = gone.Select(g => g.Name).ToHashSet();
                if (!longs.Contains("--nodeps"))
                {
                    var broken = installed.Where(p => !leaving.Contains(p.Name) && SimMachine.Catalog.TryGetValue(p.Name, out var c))
                        .SelectMany(p => SimMachine.Catalog[p.Name].Requires.Where(r => leaving.Contains(r)).Select(r => $"\t{r} is needed by (installed) {p.Nvra}\n")).ToList();
                    broken.AddRange(leaving.Where(Protected.Contains).Select(n => $"\t{n} is needed by (installed) the system\n"));
                    if (broken.Count > 0) return Fail($"error: Failed dependencies:\n{string.Concat(broken)}".TrimEnd('\n'));
                }
                if (longs.Contains("--test")) return new Result("");
                return new Result("", 0, Perform([.. gone.Select(g => new Step(Act.Remove, g.Name, g.Evr, g.Arch, g.Repo, ""))]));
            case "V":
                var checkedNames = flags.ToString().Contains('a') ? installed.Select(p => p.Name).ToList() : names;
                var report = new StringBuilder();
                foreach (var name in checkedNames)
                {
                    if (!installed.Any(p => p.Name == name)) { report.Append($"package {name} is not installed\n"); continue; }
                    if (SimMachine.Catalog.TryGetValue(name, out var package)) report.Append(Changed(package));
                }
                return new Result(report.ToString(), report.Length > 0 ? 1 : 0);
            case "K":
                var lines = new StringBuilder();
                foreach (var name in names)
                {
                    if (RpmAt(name, user) is null) return Fail($"error: open of {name} failed: No such file or directory");
                    var keyed = installed.Any(p => p.Name == "gpg-pubkey" && p.Evr.StartsWith("6fedfc85", StringComparison.Ordinal));
                    lines.Append($"{name}: digests {(keyed ? "signatures OK" : "SIGNATURES NOT OK")}\n");
                }
                return new Result(lines.ToString(), lines.ToString().Contains("NOT OK", StringComparison.Ordinal) ? 1 : 0);
            default:
                return RpmInstall(mode, flags.ToString(), longs, names, installed, user);
        }
    }

    // The lines of rpm -V: what is different from the package. The letters stand for size, mode, digest and time.
    private string Changed(SimMachine.Package package)
    {
        // The files of a fresh server are its setup's own, not the package's.
        if (package.Base) return "";
        var report = new StringBuilder();
        var settings = SimMachine.ConfigFilesOf(package.Name);
        foreach (var path in package.Files.Where(f => !f.StartsWith("/usr/share/", StringComparison.Ordinal)))
        {
            var kind = settings.Contains(path) ? 'c' : ' ';
            if (!machine.Files.TryGetValue(path, out var file)) { report.Append($"missing    {kind} {path}\n"); continue; }
            if (file.IsDirectory) continue;
            var text = SimMachine.PackagedText(package.Name, path);
            var size = file.Content.Length == text.Length ? '.' : 'S';
            var mode = file.Mode == SimMachine.Octal(SimMachine.IsProgramPath(path) ? "755" : "644") ? '.' : 'M';
            var (digest, time) = file.Content == text ? ('.', '.') : ('5', 'T');
            var letters = $"{size}{mode}{digest}....{time}.";
            if (letters.Any(l => l != '.')) report.Append($"{letters}  {kind} {path}\n");
        }
        return report.ToString();
    }

    private Offer? RpmAt(string name, string user) =>
        (name.Contains("://", StringComparison.Ordinal) ? machine.Fetch(name) : Read(Full(name), user).Content) is { } content ? SimMachine.ReadRpm(content) : null;

    private Result RpmInstall(string mode, string flags, HashSet<string> longs, List<string> names, List<Installed> installed, string user)
    {
        if (names.Count == 0) return Fail("rpm: no packages given for install");
        var coming = new List<Offer>();
        foreach (var name in names)
            if (RpmAt(name, user) is { } rpm) coming.Add(rpm);
            else return Fail($"error: open of {name} failed: No such file or directory");
        if (user != "root") return Fail("error: can't create transaction lock on /usr/lib/sysimage/rpm/.rpm.lock (Permission denied)");
        var steps = new List<Step>();
        foreach (var rpm in coming)
        {
            var have = installed.FirstOrDefault(p => p.Name == rpm.Name);
            if (mode == "F" && have is null) continue;
            if (have is not null && have.Evr == rpm.Evr && !longs.Contains("--replacepkgs") && !longs.Contains("--force"))
                return Fail($"\tpackage {Nvra(rpm)} is already installed", mode == "i" ? 1 : 2);
            steps.Add(new(have is null ? Act.Install : Act.Upgrade, rpm.Name, rpm.Evr, rpm.Arch, "@commandline", ""));
        }
        if (!longs.Contains("--nodeps"))
        {
            var missing = steps.SelectMany(s => SimMachine.Catalog[s.Name].Requires.Where(r => r[0] != '?' && !installed.Any(p => p.Name == r) && !steps.Any(x => x.Name == r))
                .Select(r => $"\t{r} is needed by {Nvra(s)}\n")).ToList();
            if (missing.Count > 0) return Fail($"error: Failed dependencies:\n{string.Concat(missing)}".TrimEnd('\n'));
        }
        if (!longs.Contains("--test")) Perform(steps);
        var text = new StringBuilder();
        var bar = flags.Contains('h') ? "########################################" : "";
        if (flags.Contains('v') || flags.Contains('h'))
        {
            text.Append($"{"Verifying...",-38}{bar}\n{"Preparing...",-38}{bar}\nUpdating / installing...\n");
            foreach (var s in steps) text.Append($"{$"{s.Name}-{SimMachine.WithoutEpoch(s.Evr)}",-38}{bar}\n");
        }
        return new Result(text.ToString());
    }

    private Result RpmQuery(string flags, HashSet<string> longs, string? format, List<string> names, List<Installed> installed, string user)
    {
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var chosen = new List<(string Name, string Evr, string Arch, DateTime? At)>();
        var failed = 0;
        void Add(Installed p) => chosen.Add((p.Name, p.Evr, p.Arch, p.At));
        if (flags.Contains('a'))
            foreach (var p in installed.Where(p => names.Count == 0 || names.Any(n => Matches(n, p.Name, p.Evr, p.Arch)))) Add(p);
        else if (names.Count == 0) return Fail("rpm: no arguments given for query");
        else
            foreach (var name in names)
            {
                var before = chosen.Count;
                if (flags.Contains('p'))
                {
                    if (RpmAt(name, user) is { } rpm) chosen.Add((rpm.Name, rpm.Evr, rpm.Arch, null));
                    else errors.Append($"error: open of {name} failed: No such file or directory\n");
                }
                else if (flags.Contains('f') || longs.Contains("--whatprovides"))
                {
                    var path = longs.Contains("--whatprovides") ? name : Follow(Full(name));
                    // A fresh server's programs are in the database without a file of their own here.
                    if (flags.Contains('f') && !machine.Files.ContainsKey(path) && !Holding(path).Any(x => installed.Any(p => p.Name == x.Name))) errors.Append($"error: file {Full(name)}: No such file or directory\n");
                    else
                    {
                        var owners = (path.StartsWith('/') ? Holding(path).Select(x => x.Name) : [path]).ToHashSet();
                        foreach (var p in installed.Where(p => owners.Contains(p.Name))) Add(p);
                        if (chosen.Count == before) errors.Append(flags.Contains('f') ? $"file {path} is not owned by any package\n" : $"no package provides {name}\n");
                    }
                }
                else if (longs.Contains("--whatrequires"))
                {
                    foreach (var p in installed.Where(p => SimMachine.Catalog.TryGetValue(p.Name, out var c) && c.Requires.Contains(name))) Add(p);
                    if (chosen.Count == before) errors.Append($"no package requires {name}\n");
                }
                else
                {
                    foreach (var p in installed.Where(p => Matches(name, p.Name, p.Evr, p.Arch) && !(name.Contains('*')))) Add(p);
                    if (chosen.Count == before) errors.Append($"package {name} is not installed\n");
                }
                if (chosen.Count == before) failed++;
            }
        if (longs.Contains("--last")) chosen = [.. chosen.OrderByDescending(c => c.At)];
        foreach (var (name, evr, arch, at) in chosen)
        {
            var bare = SimMachine.WithoutEpoch(evr);
            var full = arch == "(none)" ? $"{name}-{bare}" : $"{name}-{bare}.{arch}";
            var package = SimMachine.Catalog.GetValueOrDefault(name);
            var files = package?.Files ?? [];
            var dash = bare.IndexOf('-');
            string Lines(IEnumerable<string> list) => string.Concat(list.Order(StringComparer.Ordinal).Select(l => l + "\n"));
            if (flags.Contains('i'))
            {
                output.Append($"Name        : {name}\nVersion     : {bare[..dash]}\nRelease     : {bare[(dash + 1)..]}\nArchitecture: {arch}\n"
                    + $"Install Date: {(at is { } when ? when.ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture) : "(not installed)")}\nGroup       : Unspecified\n"
                    + $"Size        : {package?.Size ?? 0}\nLicense     : {package?.License ?? "pubkey"}\nSignature   : RSA/SHA256, Key ID 5b106c736fedfc85\nSource RPM  : {name}-{bare}.src.rpm\n"
                    + "Packager    : Rocky Linux Build System (Peridot) <releng@rockylinux.org>\nVendor      : Rocky Enterprise Software Foundation\n"
                    + $"URL         : {package?.Url}\nSummary     : {package?.Summary ?? "gpg public key"}\nDescription :\n{package?.Summary ?? "gpg public key"}.\n");
            }
            if (flags.Contains('l')) output.Append(files.Length > 0 ? Lines(files) : "(contains no files)\n");
            if (flags.Contains('c')) output.Append(Lines(SimMachine.ConfigFilesOf(name)));
            if (flags.Contains('d')) output.Append(Lines(files.Where(f => f.StartsWith("/usr/share/man/", StringComparison.Ordinal) || f.StartsWith("/usr/share/doc/", StringComparison.Ordinal))));
            if (flags.Contains('R')) output.Append(Lines((package?.Requires ?? []).Where(r => r[0] != '?')));
            if (longs.Contains("--scripts")) errors.Append("rpm: the simulated server does not keep package scripts\n");
            if (flags.IndexOfAny(['i', 'l', 'c', 'd', 'R']) >= 0) continue;
            if (format is not null)
            {
                var line = format.Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\t", "\t", StringComparison.Ordinal);
                foreach (var (tag, value) in new[] { ("name", name), ("version", bare[..dash]), ("release", bare[(dash + 1)..]), ("arch", arch), ("summary", package?.Summary ?? ""), ("license", package?.License ?? "") })
                    line = line.Replace($"%{{{tag}}}", value, StringComparison.OrdinalIgnoreCase);
                output.Append(line);
            }
            else output.Append(longs.Contains("--last") ? $"{full,-45} {at?.ToString("ddd dd MMM yyyy hh:mm:ss tt", CultureInfo.InvariantCulture)} UTC\n" : full + "\n");
        }
        return new Result(output.ToString(), Math.Min(failed, 255), errors.ToString());
    }

    // ---- createrepo_c and tree -------------------------------------------------------------

    private Result CreateRepo(List<string> args, string user)
    {
        var folders = args.Where(a => !a.StartsWith('-')).ToList();
        if (args.FirstOrDefault(a => a.StartsWith('-') && a is not ("--update" or "-q" or "--quiet" or "-v" or "--verbose")) is { } odd)
            return Fail($"createrepo_c: the simulated server does not have {odd}");
        if (folders.Count != 1) return Fail("Must specify exactly one directory to index.\nUsage: createrepo_c [options] <directory_to_index>");
        var folder = Follow(Full(folders[0])).TrimEnd('/');
        if (!machine.Files.TryGetValue(folder, out var dir) || !dir.IsDirectory) return Fail($"Critical: Directory {folders[0]} must exist");
        if (!machine.Allows(dir, user, 2)) return Fail($"Critical: Cannot create directory {folder}/.repodata/: Permission denied");
        var offers = machine.Files.Where(f => f.Key.StartsWith(folder + "/", StringComparison.Ordinal) && f.Key.EndsWith(".rpm", StringComparison.Ordinal))
            .Select(f => SimMachine.ReadRpm(f.Value.Content)).OfType<Offer>().ToList();
        machine.Put($"{folder}/repodata/repomd.xml", SimMachine.Repodata(offers));
        return new Result(args.Contains("-q") || args.Contains("--quiet") ? "" : $"Directory walk started\nDirectory walk done - {offers.Count} packages\nTemporary output repo path: {folder}/.repodata/\nPool started (with 5 workers)\nPool finished\n");
    }

    private Result Tree(List<string> args, string user)
    {
        var foldersOnly = args.Contains("-d");
        var hidden = args.Contains("-a");
        if (args.FirstOrDefault(a => a.StartsWith('-') && a is not ("-d" or "-a")) is { } odd) return Fail($"tree: Invalid argument `{odd}'. The simulated server has -a and -d.");
        var root = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
        var output = new StringBuilder(root + "\n");
        int folders = 0, files = 0, shown = 0;
        void Walk(string path, string indent)
        {
            var children = Children(path).Where(c => (hidden || !c[(c.LastIndexOf('/') + 1)..].StartsWith('.'))
                && (!foldersOnly || machine.Files[c].IsDirectory)).ToList();
            for (var i = 0; i < children.Count && shown < 2000; i++, shown++)
            {
                var item = machine.Files[children[i]];
                var last = i == children.Count - 1;
                output.Append(indent + (last ? "└── " : "├── ") + children[i][(children[i].LastIndexOf('/') + 1)..] + (item.Link is { } link ? " -> " + link : "") + "\n");
                if (item.IsDirectory) { folders++; if (machine.Allows(item, user, 4)) Walk(children[i], indent + (last ? "    " : "│   ")); }
                else files++;
            }
        }
        var start = Follow(Full(root));
        if (!machine.Files.TryGetValue(start, out var top) || !top.IsDirectory) return new Result($"{root}  [error opening dir]\n\n0 directories, 0 files\n", 2);
        Walk(start, "");
        output.Append($"\n{folders} director{(folders == 1 ? "y" : "ies")}" + (foldersOnly ? "\n" : $", {files} file{(files == 1 ? "" : "s")}\n"));
        return new Result(output.ToString());
    }
}
