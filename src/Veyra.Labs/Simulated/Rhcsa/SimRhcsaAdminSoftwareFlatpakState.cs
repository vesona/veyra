using System.Text;

namespace Veyra.Labs.Simulated;

// Flatpak remotes and installations, system-wide under /var/lib/flatpak and each user's own under ~/.local/share/flatpak.
public sealed partial class SimMachine
{
    internal const string SystemFlatpak = "/var/lib/flatpak";

    internal static string FlatpakRoot(string? user) => user is null ? SystemFlatpak : $"{(user == "root" ? "/root" : $"/home/{user}")}/.local/share/flatpak";

    internal sealed record Remote(string Name, string Url, string Title, bool Verify, bool Disabled, bool User);

    internal sealed record FlatRef(string Kind, string Id, string Branch, string Name, string Runtime, string Origin, bool User, string Release = "")
    {
        /// <summary>Which build of the app this is. A newer build has another commit.</summary>
        public string Commit => Sha256(Full + Release);

        public string Full => $"{Kind}/{Id}/x86_64/{Branch}";
    }

    internal static Dictionary<string, string> KeyValues(string text) => text.Split('\n').Where(l => l.Contains('=') && !l.StartsWith('#'))
        .Select(l => l.Split('=', 2)).GroupBy(p => p[0].Trim()).ToDictionary(g => g.Key, g => g.Last()[1].Trim(), StringComparer.Ordinal);

    /// <summary>The remotes of one installation: the system's when the user is null.</summary>
    internal List<Remote> Remotes(string? user)
    {
        var remotes = new List<Remote>();
        foreach (var section in (Files.GetValueOrDefault(FlatpakRoot(user) + "/repo/config")?.Content ?? "").Split("[remote \"", StringSplitOptions.None).Skip(1))
        {
            var end = section.IndexOf("\"]", StringComparison.Ordinal);
            if (end < 0) continue;
            var values = KeyValues(section[end..]);
            remotes.Add(new(section[..end], values.GetValueOrDefault("url", ""), values.GetValueOrDefault("xa.title", ""),
                values.GetValueOrDefault("gpg-verify") != "false", values.GetValueOrDefault("xa.disable") == "true", user is not null));
        }
        if (user is null)
            foreach (var path in Files.Keys.Where(k => k.StartsWith("/etc/flatpak/remotes.d/", StringComparison.Ordinal) && k.EndsWith(".flatpakrepo", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                var name = path[(path.LastIndexOf('/') + 1)..^12];
                var values = KeyValues(Files[path].Content);
                if (!remotes.Any(r => r.Name == name))
                    remotes.Add(new(name, values.GetValueOrDefault("Url", ""), values.GetValueOrDefault("Title", ""), values.ContainsKey("GPGKey"), false, false));
            }
        return remotes;
    }

    internal void SaveRemotes(string? user, IEnumerable<Remote> remotes)
    {
        var text = new StringBuilder("[core]\nrepo_version=1\nmode=bare-user-only\n");
        foreach (var r in remotes.Where(r => !Files.ContainsKey($"/etc/flatpak/remotes.d/{r.Name}.flatpakrepo") || r.Disabled))
            text.Append($"\n[remote \"{r.Name}\"]\n" + (r.Verify ? "gpg-verify=true\ngpg-verify-summary=true\n" : "gpg-verify=false\ngpg-verify-summary=false\n")
                + $"url={r.Url}\n" + (r.Title.Length > 0 ? $"xa.title={r.Title}\n" : "") + (r.Disabled ? "xa.disable=true\n" : ""));
        var owner = user ?? "root";
        Put(FlatpakRoot(user) + "/repo/config", text.ToString(), owner, owner);
    }

    internal List<FlatRef> FlatRefs(string? user)
    {
        var root = FlatpakRoot(user) + "/";
        return [.. Files.Keys.Where(k => k.StartsWith(root, StringComparison.Ordinal) && k.EndsWith("/active/metadata", StringComparison.Ordinal))
            .Select(k => (Parts: k[root.Length..].Split('/'), Values: KeyValues(Files[k].Content)))
            .Where(k => k.Parts.Length == 6)
            .Select(k => new FlatRef(k.Parts[0], k.Parts[1], k.Parts[3], k.Values.GetValueOrDefault("name", k.Parts[1]), k.Values.GetValueOrDefault("runtime", ""),
                k.Values.GetValueOrDefault("origin", ""), user is not null, k.Values.GetValueOrDefault("release", "")))
            .OrderBy(r => r.Id, StringComparer.Ordinal)];
    }

    internal void InstallRef(string? user, FlatRef item)
    {
        var owner = user ?? "root";
        Put($"{FlatpakRoot(user)}/{item.Full}/active/metadata", $"[{(item.Kind == "app" ? "Application" : "Runtime")}]\nname={item.Name}\nruntime={item.Runtime}\norigin={item.Origin}\nrelease={item.Release}\n", owner, owner);
    }

    internal void RemoveRef(string? user, FlatRef item)
    {
        var start = $"{FlatpakRoot(user)}/{item.Kind}/{item.Id}";
        foreach (var path in Files.Keys.Where(k => k == start || k.StartsWith(start + "/", StringComparison.Ordinal)).ToList()) Files.Remove(path);
    }

    /// <summary>What a remote offers, or null when its address leads to no repository.</summary>
    internal List<FlatRef>? RemoteRefs(Remote remote)
    {
        if (Fetch(remote.Url.TrimEnd('/') + "/summary") is not { } summary) return null;
        return [.. summary.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('|')).Where(f => f.Length == 4)
            .Select(f => (Ref: f[0].Split('/'), f)).Where(x => x.Ref.Length == 4)
            .Select(x => new FlatRef(x.Ref[0], x.Ref[1], x.Ref[3], x.f[1], x.f[2], remote.Name, remote.User, x.f[3]))];
    }
}
