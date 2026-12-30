using System.Globalization;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>One line of a reflog: where a name pointed before and after, and what moved it.</summary>
internal sealed record GitMove(string From, string To, string Who, long Time, string Zone, string Why);

/// <summary>The names in a repository: branches, tags, what is known of the server's branches, and where each pointed before.</summary>
internal sealed partial class SimGitRepo
{
    private const string NoCommit = "0000000000000000000000000000000000000000";

    public string? RefId(string full) => Get(full)?.Trim();

    /// <summary>"Name &lt;email&gt; seconds +0000", written into the reflog. Set by whoever knows who is typing.</summary>
    public string Stamp { get; set; } = "";

    public void SetRef(string full, string id, string why)
    {
        var was = RefId(full);
        Set(full, id + "\n");
        if (was != id || why.StartsWith("rebase (finish)", StringComparison.Ordinal)) Note(full, was, id, why);
    }

    public void DropRef(string full)
    {
        Drop(full);
        Drop("logs/" + full);
    }

    /// <summary>Adds a line to a reflog. A server keeps none, as Git's own default is for a repository without files.</summary>
    public void Note(string name, string? from, string to, string why)
    {
        if (Bare || Stamp.Length == 0) return;
        Set("logs/" + name, Get("logs/" + name) + $"{from ?? NoCommit} {to} {Stamp}\t{why.Split('\n')[0]}\n");
    }

    /// <summary>A reflog, newest first.</summary>
    public List<GitMove> Moves(string name)
    {
        var moves = new List<GitMove>();
        foreach (var line in (Get("logs/" + name) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            var words = line[..tab].Split(' ');
            moves.Add(new(words[0], words[1], string.Join(' ', words[2..^2]), long.Parse(words[^2], CultureInfo.InvariantCulture), words[^1], line[(tab + 1)..]));
        }
        moves.Reverse();
        return moves;
    }

    public void SetMoves(string name, IEnumerable<GitMove> newestFirst)
    {
        var text = string.Concat(newestFirst.Reverse().Select(m => $"{m.From} {m.To} {m.Who} {m.Time} {m.Zone}\t{m.Why}\n"));
        if (text.Length == 0) Drop("logs/" + name);
        else Set("logs/" + name, text);
    }

    /// <summary>The names under "refs/tags/" and the like, without that start.</summary>
    public List<string> Names(string under) =>
        [.. machine.Files.Keys.Where(k => k.StartsWith($"{Dir}/{under}", StringComparison.Ordinal) && !machine.Files[k].IsDirectory)
            .Select(k => k[(Dir.Length + 1 + under.Length)..]).Order(StringComparer.Ordinal)];

    public List<string> Tags => Names("refs/tags/");
    public List<string> RemoteBranches => Names("refs/remotes/");

    /// <summary>The full name of what was typed, in the order Git tries them, or null.</summary>
    public string? FullName(string name)
    {
        if (name is "HEAD" or "@") return "HEAD";
        foreach (var start in (string[])["", "refs/", "refs/tags/", "refs/heads/", "refs/remotes/"])
            if ((start.Length > 0 || name.StartsWith("refs/", StringComparison.Ordinal) || name is "FETCH_HEAD" or "ORIG_HEAD" or "MERGE_HEAD" or "REVERT_HEAD" or "CHERRY_PICK_HEAD") && Get(start + name) is not null)
                return start + name;
        return name.Length > 0 && Get($"refs/remotes/{name}/HEAD") is not null ? $"refs/remotes/{name}/HEAD" : null;
    }

    private string? FindRef(string name)
    {
        if (BackIn().Match(name) is { Success: true } back)
        {
            var (at, inside) = (back.Groups[1].Value, back.Groups[2].Value);
            if (inside is "u" or "upstream") return Upstream(at.Length == 0 ? Branch ?? "" : at) is { } follows ? RefId(follows.Ref) : null;
            if (inside is "push") return Upstream(at.Length == 0 ? Branch ?? "" : at) is { } sends ? RefId(sends.Ref) : null;
            var full = at.Length == 0 ? Branch is { } branch ? "refs/heads/" + branch : "HEAD" : FullName(at);
            if (full is null || !int.TryParse(inside, out var count)) return null;
            var moves = Moves(full);
            return count < moves.Count ? moves[count].To : count == moves.Count && count > 0 && moves[^1].From != NoCommit ? moves[^1].From : null;
        }
        if (FullName(name) is { } found)
            return found == "HEAD" ? HeadId
                : Get(found)!.Trim() is var text && text.StartsWith("ref: ", StringComparison.Ordinal) ? RefId(text[5..])
                : found == "FETCH_HEAD" ? text[..40] : text;
        if (name.Length < 4 || !name.All(char.IsAsciiHexDigitLower) || name.Length > 40) return null;
        return machine.Files.Keys.Where(k => k.StartsWith($"{Dir}/objects/{name[..2]}/{name[2..]}", StringComparison.Ordinal))
            .Select(k => name[..2] + k[(Dir.Length + 12)..]).FirstOrDefault(id => Commit(id) is not null);
    }

    [GeneratedRegex(@"\A(.*)@\{([A-Za-z]+|\d+)\}\z")]
    private static partial Regex BackIn();

    // ---- which branch follows which --------------------------------------------------------------

    /// <summary>What a branch was set to follow: the remote, the branch there, and the name that is kept of it here.</summary>
    public (string Remote, string Branch, string Ref)? Upstream(string branch)
    {
        var settings = SimCommands.ReadConfig(Get("config"));
        string? Value(string key) => settings.LastOrDefault(v => v.Key == key).Value;
        return Value(SimCommands.Section("branch", branch) + ".remote") is { } remote && Value(SimCommands.Section("branch", branch) + ".merge") is { } merge && merge.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? (remote, merge[11..], remote == "." ? merge : $"refs/remotes/{remote}/{merge[11..]}") : null;
    }

    public void Follow(string branch, string remote, string there)
    {
        var settings = SimCommands.ReadConfig(Get("config"));
        var section = SimCommands.Section("branch", branch);
        settings.RemoveAll(v => v.Key == section + ".remote" || v.Key == section + ".merge");
        settings.Add((section + ".remote", remote));
        settings.Add((section + ".merge", "refs/heads/" + there));
        Set("config", SimCommands.WriteConfig(settings));
    }

    public void Forget(string branch)
    {
        var settings = SimCommands.ReadConfig(Get("config"));
        if (settings.RemoveAll(v => v.Key.StartsWith(SimCommands.Section("branch", branch) + ".", StringComparison.Ordinal)) > 0) Set("config", SimCommands.WriteConfig(settings));
    }

    // ---- between repositories ----------------------------------------------------------------------

    /// <summary>Brings a commit, everything before it and all their files over from another repository.</summary>
    public int Take(SimGitRepo from, string id)
    {
        var objects = 0;
        var waiting = new Stack<string>([id]);
        while (waiting.TryPop(out var next))
        {
            if (Get(ObjectPath(next)) is not null || from.Commit(next) is not { } commit) continue;
            objects += Carry(from, next) + Carry(from, commit.Tree);
            foreach (var file in from.Tree(commit.Tree).Values) objects += Carry(from, file.Blob);
            foreach (var parent in commit.Parents) waiting.Push(parent);
        }
        return objects;
    }

    private int Carry(SimGitRepo from, string id)
    {
        if (Get(ObjectPath(id)) is not null) return 0;
        Set(ObjectPath(id), from.Get(ObjectPath(id)) ?? "");
        return 1;
    }

    /// <summary>Whether everything in one commit is already behind another.</summary>
    public bool Holds(string? within, string id) => within == id || History(within).Any(c => c.Id == id);

    /// <summary>The newest commit two lines have in common.</summary>
    public string? MeetingPoint(string a, string b)
    {
        var there = History(b).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var shared = History(a).Where(c => there.Contains(c.Id)).ToList();
        // One that lies behind another shared commit is not the last of them.
        var older = shared.SelectMany(c => c.Parents).ToHashSet(StringComparer.Ordinal);
        return shared.FirstOrDefault(c => !older.Contains(c.Id))?.Id;
    }

    /// <summary>What one commit has behind it that others do not, newest first.</summary>
    public List<GitCommit> Beyond(string? id, params string?[] without)
    {
        var known = without.SelectMany(History).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return [.. History(id).Where(c => !known.Contains(c.Id))];
    }
}
