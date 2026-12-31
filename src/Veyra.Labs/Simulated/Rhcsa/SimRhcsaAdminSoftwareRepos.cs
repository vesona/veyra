using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

// Where packages come from: dnf.conf, the .repo files, and what is behind each address.
public sealed partial class SimMachine
{
    internal sealed record Repo(string Id, string File, IReadOnlyDictionary<string, string> Options)
    {
        public string Name => Options.GetValueOrDefault("name", Id);
        public bool Enabled => Flag("enabled") ?? true;
        public string BaseUrl => Options.GetValueOrDefault("baseurl", "").Split([' ', ',', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        public string Mirrors => Options.GetValueOrDefault("mirrorlist") ?? Options.GetValueOrDefault("metalink") ?? "";
        public string[] Keys => Options.GetValueOrDefault("gpgkey", "").Split([' ', ',', '\n'], StringSplitOptions.RemoveEmptyEntries);
        public bool? Flag(string key) => !Options.TryGetValue(key, out var v) ? null
            : v.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }

    /// <summary>A package a repository offers.</summary>
    internal sealed record Offer(string Name, string Evr, string Arch, string Repo);

    private static string Variables(string text) => text.Replace("$releasever", "10", StringComparison.Ordinal).Replace("$basearch", "x86_64", StringComparison.Ordinal)
        .Replace("$contentdir", "pub/rocky", StringComparison.Ordinal).Replace("$rltype", "", StringComparison.Ordinal);

    private static (List<(string Id, Dictionary<string, string> Options)> Sections, bool Broken) Ini(string text)
    {
        var sections = new List<(string, Dictionary<string, string>)>();
        Dictionary<string, string>? current = null;
        string? last = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                sections.Add((line[1..^1], current = new(StringComparer.Ordinal)));
                last = null;
            }
            else if (current is null) return (sections, true);
            else if (line.IndexOf('=') is var at and > 0) current[last = line[..at].Trim()] = Variables(line[(at + 1)..].Trim());
            // An indented line carries on the value above it.
            else if (char.IsWhiteSpace(raw[0]) && last is not null) current[last] += " " + Variables(line);
        }
        return (sections, false);
    }

    /// <summary>The packages /etc/dnf/dnf.conf tells dnf not to see.</summary>
    internal string[] DnfExcluded() => $"{DnfMain().GetValueOrDefault("exclude")} {DnfMain().GetValueOrDefault("excludepkgs")}".Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);

    internal IReadOnlyDictionary<string, string> DnfMain() =>
        Ini(Files.GetValueOrDefault("/etc/dnf/dnf.conf")?.Content ?? "").Sections.FirstOrDefault(s => s.Id == "main").Options ?? [];

    /// <summary>The repositories the .repo files describe, and what dnf would complain of while reading them.</summary>
    internal (List<Repo> Repos, string Warnings) Repositories()
    {
        var repos = new List<Repo>();
        var said = new StringBuilder();
        foreach (var folder in new[] { "/etc/yum.repos.d/", "/etc/yum/repos.d/", "/etc/distro.repos.d/" })
            foreach (var path in Files.Keys.Where(k => k.StartsWith(folder, StringComparison.Ordinal) && k.IndexOf('/', folder.Length) < 0
                && k.EndsWith(".repo", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
            {
                var (sections, broken) = Ini(Files[LinkTarget(path)].Content);
                if (broken) { said.Append($"Warning: failed loading '{path}', skipping.\n"); continue; }
                foreach (var (id, options) in sections)
                {
                    if (repos.Any(r => r.Id == id)) { said.Append($"Repository {id} is listed more than once in the configuration\n"); continue; }
                    if (!options.ContainsKey("name")) said.Append($"Repository '{id}' is missing name in configuration, using id.\n");
                    repos.Add(new(id, path, options));
                }
            }
        return (repos, said.ToString());
    }

    private string LinkTarget(string path)
    {
        var at = "";
        var ahead = new Stack<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse());
        for (var hops = 0; ahead.TryPop(out var part);)
        {
            if (part == ".") continue;
            if (part == "..") { at = at.Length == 0 ? "" : at[..at.LastIndexOf('/')]; continue; }
            var next = at + "/" + part;
            if (hops < 40 && Files.TryGetValue(next, out var file) && file.Link is { } target)
            {
                hops++;
                if (target.StartsWith('/')) at = "";
                foreach (var piece in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse()) ahead.Push(piece);
                continue;
            }
            at = next;
        }
        return at.Length == 0 ? "/" : at;
    }

    /// <summary>The machine's own path behind an address, or null for one that leads to the mirrors on the internet.</summary>
    internal string? LocalPath(string url)
    {
        if (url.StartsWith('/')) return url.TrimEnd('/');
        if (url.StartsWith("file:///", StringComparison.Ordinal)) return url[7..].TrimEnd('/');
        var web = WebAddress().Match(url);
        return web.Success && web.Groups[1].Value == LabHost ? LabWeb + "/" + web.Groups[2].Value.Trim('/') : null;
    }

    /// <summary>The text behind a file or web address, or null when nothing is there.</summary>
    internal string? Fetch(string url) => LocalPath(url) is { } path && Files.TryGetValue(LinkTarget(path), out var file) && !file.IsDirectory ? file.Content : null;

    /// <summary>Which Rocky mirror an address on the internet is, or null.</summary>
    private static string? Mirror(string url)
    {
        var listed = Regex.Match(url, @"^https?://mirrors\.rockylinux\.org/mirrorlist\?.*repo=(BaseOS|AppStream|CRB|extras)-10", RegexOptions.IgnoreCase);
        if (listed.Success) return listed.Groups[1].Value.ToLowerInvariant();
        var direct = Regex.Match(url, @"^https?://(?:dl|download)\.rockylinux\.org/pub/rocky/10(?:\.\d+)?/(BaseOS|AppStream|CRB|extras)/x86_64/os/?$");
        return direct.Success ? direct.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>What a repository offers, or the error lines dnf shows for it.</summary>
    internal (List<Offer> Offers, string? Error) Metadata(Repo repo)
    {
        var url = repo.BaseUrl.Length > 0 ? repo.BaseUrl : repo.Mirrors;
        if (url.Length == 0) return ([], $"Error: Cannot find a valid baseurl for repo: {repo.Id}\n");
        var online = Mirror(url);
        if (online is not null && !Files.ContainsKey(Offline))
            return ([.. Catalog.Values
                // "bench" marks what only a machine on the open bench can get from BaseOS.
                .Where(p => p.Repo == online || p.Repo == "bench" && online == "baseos" && Wire is not null).Select(p => new Offer(p.Name, p.Latest, p.Arch, repo.Id))], null);
        var file = url.TrimEnd('/') + "/repodata/repomd.xml";
        string why;
        if (online is not null) why = $"  - Curl error (6): Couldn't resolve host name for {url} [Could not resolve host: {new Uri(url).Host}]\n";
        else if (url.StartsWith("file:", StringComparison.Ordinal) && !url.StartsWith("file:///", StringComparison.Ordinal))
            why = $"  - Curl error (3): URL using bad/illegal format or missing URL for {file} [URL rejected: Bad file:// URL]\n";
        else if (Fetch(file) is { } listing)
            return ([.. RepodataLine().Matches(listing).Select(m => new Offer(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, repo.Id))
                .Where(o => Catalog.ContainsKey(o.Name))], null);
        else if (url.StartsWith('/') || url.StartsWith("file:///", StringComparison.Ordinal))
        {
            var full = url.StartsWith('/') ? "file://" + file : file;
            why = $"  - Curl error (37): Could not read a file:// file for {full} [Couldn't open file {full[7..]}]\n";
        }
        else if (LocalPath(url) is not null) why = $"  - Status code: 404 for {file} (IP: 192.168.56.1)\n";
        else
        {
            var host = WebAddress().Match(url) is { Success: true } m ? m.Groups[1].Value : url;
            why = $"  - Curl error (6): Couldn't resolve host name for {file} [Could not resolve host: {host}]\n";
        }
        var head = repo.Mirrors.Length > 0 && repo.BaseUrl.Length == 0 ? "Cannot prepare internal mirrorlist: Curl error (6): Couldn't resolve host name"
            : "Cannot download repomd.xml: Cannot download repodata/repomd.xml: All mirrors were tried";
        return ([], $"Errors during downloading metadata for repository '{repo.Id}':\n{why}Error: Failed to download metadata for repo '{repo.Id}': {head}\n");
    }

    internal static string Repodata(IEnumerable<Offer> offers) => "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<repomd>\n"
        + string.Concat(offers.OrderBy(o => o.Name, StringComparer.Ordinal).Select(o => $"<package name=\"{o.Name}\" evr=\"{o.Evr}\" arch=\"{o.Arch}\"/>\n")) + "</repomd>\n";

    internal static string RpmFileName(string name, string evr, string arch) => $"{name}-{WithoutEpoch(evr)}.{arch}.rpm";

    internal static string RpmFile(string name, string evr, string arch) => $"VLRPM1\n{name}|{evr}|{arch}\n";

    internal static Offer? ReadRpm(string content)
    {
        if (!content.StartsWith("VLRPM1\n", StringComparison.Ordinal)) return null;
        var f = content.Split('\n')[1].Split('|');
        return f.Length == 3 && Catalog.ContainsKey(f[0]) ? new(f[0], f[1], f[2], "@commandline") : null;
    }

    /// <summary>Compares versions as rpm does: digits as numbers, letters as text, epoch first.</summary>
    internal static int CompareVersions(string a, string b)
    {
        static (long, string) Split(string v) => v.IndexOf(':') is var at and > 0 ? (long.Parse(v[..at], CultureInfo.InvariantCulture), v[(at + 1)..]) : (0, v);
        var (ea, va) = Split(a);
        var (eb, vb) = Split(b);
        if (ea != eb) return ea.CompareTo(eb);
        var x = VersionPart().Matches(va);
        var y = VersionPart().Matches(vb);
        for (var i = 0; i < Math.Min(x.Count, y.Count); i++)
        {
            var (p, q) = (x[i].Value, y[i].Value);
            var (pn, qn) = (char.IsAsciiDigit(p[0]), char.IsAsciiDigit(q[0]));
            if (pn != qn) return pn ? 1 : -1;
            if (pn) (p, q) = (p.TrimStart('0'), q.TrimStart('0'));
            var order = pn && p.Length != q.Length ? p.Length.CompareTo(q.Length) : string.CompareOrdinal(p, q);
            if (order != 0) return Math.Sign(order);
        }
        return x.Count.CompareTo(y.Count);
    }

    [GeneratedRegex(@"^https?://([^/:]+)(?::\d+)?(/.*)?$")] private static partial Regex WebAddress();
    [GeneratedRegex("<package name=\"([^\"]+)\" evr=\"([^\"]+)\" arch=\"([^\"]+)\"/>")] private static partial Regex RepodataLine();
    [GeneratedRegex(@"\d+|[A-Za-z]+")] private static partial Regex VersionPart();
}
