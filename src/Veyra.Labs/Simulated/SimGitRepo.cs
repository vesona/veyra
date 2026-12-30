using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>One file as git records it: "100644", "100755" or "120000" (a link), and the id of its content.</summary>
internal sealed record GitEntry(string Mode, string Blob);

/// <summary>Time and Zone are the author's: a commit that was copied to another place keeps them. Saved is when it was made there.</summary>
internal sealed record GitCommit(string Id, string Tree, List<string> Parents, string Author, long Time, string Zone, string Message, long Saved)
{
    public string Short => Id[..7];
    public string Subject => Message.Split('\n')[0];
}

/// <summary>
/// A repository kept as files under ".git", so it is copied, saved and removed with the folder it is in.
/// Object ids are worked out as git does, so the same commit has the same id as on a real machine.
/// </summary>
/// <param name="bare">A repository to push to, with no files checked out: the folder itself is what ".git" is elsewhere.</param>
internal sealed partial class SimGitRepo(SimMachine machine, string root, string user, bool bare = false)
{
    public string Root { get; } = root;
    public bool Bare { get; } = bare;

    public string Dir { get; } = bare ? root : root + "/.git";

    // ---- files under .git -------------------------------------------------------------------

    public string? Get(string name) => machine.Files.TryGetValue($"{Dir}/{name}", out var file) ? file.Content : null;

    public void Set(string name, string content) => machine.Put($"{Dir}/{name}", content, user, user);

    public void Drop(string name) => machine.Files.Remove($"{Dir}/{name}");

    // ---- ids and objects --------------------------------------------------------------------

    private static byte[] Hash(string kind, byte[] body) =>
#pragma warning disable CA5350 // Git's object ids are SHA-1; nothing here is protected by them.
        SHA1.HashData([.. Encoding.ASCII.GetBytes($"{kind} {body.Length}\0"), .. body]);
#pragma warning restore CA5350

    private static string Hex(byte[] id) => Convert.ToHexStringLower(id);

    public static string BlobId(string content) => Hex(Hash("blob", Encoding.UTF8.GetBytes(content)));

    private static string ObjectPath(string id) => $"objects/{id[..2]}/{id[2..]}";

    public string Blob(string id) => Get(ObjectPath(id)) ?? "";

    public string Store(string content)
    {
        var id = BlobId(content);
        Set(ObjectPath(id), content);
        return id;
    }

    public SortedDictionary<string, GitEntry> Tree(string id) => ReadEntries(Get(ObjectPath(id)) ?? "");

    private string StoreTree(SortedDictionary<string, GitEntry> files)
    {
        var id = TreeId(files.Select(f => (f.Key, f.Value)).ToList());
        Set(ObjectPath(id), WriteEntries(files));
        return id;
    }

    // Folders are trees of their own inside the tree above them.
    private static string TreeId(List<(string Path, GitEntry Entry)> files)
    {
        var body = new List<byte>();
        foreach (var group in files.GroupBy(f => f.Path.Split('/')[0]).OrderBy(g => g.Any(f => f.Path.Contains('/')) ? g.Key + "/" : g.Key, StringComparer.Ordinal))
        {
            var folder = group.First().Path.Contains('/');
            var mode = folder ? "40000" : group.First().Entry.Mode;
            var id = folder ? TreeId(group.Select(f => (f.Path[(group.Key.Length + 1)..], f.Entry)).ToList()) : group.First().Entry.Blob;
            body.AddRange(Encoding.UTF8.GetBytes($"{mode} {group.Key}\0"));
            body.AddRange(Convert.FromHexString(id));
        }
        return Hex(Hash("tree", [.. body]));
    }

    private static SortedDictionary<string, GitEntry> ReadEntries(string text)
    {
        var entries = new SortedDictionary<string, GitEntry>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t', 3);
            entries[parts[2]] = new GitEntry(parts[0], parts[1]);
        }
        return entries;
    }

    private static string WriteEntries(SortedDictionary<string, GitEntry> entries) =>
        string.Concat(entries.Select(e => $"{e.Value.Mode}\t{e.Value.Blob}\t{e.Key}\n"));

    // ---- the index and the last commit ------------------------------------------------------

    public SortedDictionary<string, GitEntry> Index
    {
        get => ReadEntries(Get("index") ?? "");
        set => Set("index", WriteEntries(value));
    }

    /// <summary>The files a merge could not put together.</summary>
    public List<string> Unmerged
    {
        get => [.. (Get("unmerged") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        set
        {
            if (value.Count == 0) Drop("unmerged");
            else Set("unmerged", string.Concat(value.Select(v => v + "\n")));
        }
    }

    /// <summary>The branch HEAD names, or null when a commit is checked out directly.</summary>
    public string? Branch => (Get("HEAD") ?? "").Trim() is var head && head.StartsWith("ref: refs/heads/", StringComparison.Ordinal) ? head[16..] : null;

    public string? HeadId => Branch is { } branch ? BranchId(branch) : Get("HEAD")?.Trim();

    public SortedDictionary<string, GitEntry> HeadTree => HeadId is { } id && Commit(id) is { } commit ? Tree(commit.Tree) : new(StringComparer.Ordinal);

    public string? BranchId(string name) => Get("refs/heads/" + name)?.Trim();

    public List<string> Branches =>
        [.. machine.Files.Keys.Where(k => k.StartsWith(Dir + "/refs/heads/", StringComparison.Ordinal) && !machine.Files[k].IsDirectory)
            .Select(k => k[(Dir.Length + 12)..]).Order(StringComparer.Ordinal)];

    public void Attach(string branch) => Set("HEAD", $"ref: refs/heads/{branch}\n");

    /// <summary>Moves what HEAD stands for to a commit, and notes why in the reflog.</summary>
    public void MoveHead(string id, string why)
    {
        var was = HeadId;
        if (Branch is { } branch) SetRef("refs/heads/" + branch, id, why);
        else Set("HEAD", id + "\n");
        Note("HEAD", was, id, why);
    }

    // ---- commits ----------------------------------------------------------------------------

    public GitCommit? Commit(string id)
    {
        if (id.Length != 40 || Get(ObjectPath(id)) is not { } text || !text.StartsWith("tree ", StringComparison.Ordinal)) return null;
        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        var head = text[..split].Split('\n');
        var author = head.First(l => l.StartsWith("author ", StringComparison.Ordinal))[7..].Split(' ');
        // A shallow copy knows its first commit, and nothing of what came before.
        var cut = Get("shallow")?.Contains(id, StringComparison.Ordinal) == true;
        return new GitCommit(id, head[0][5..], cut ? [] : [.. head.Where(l => l.StartsWith("parent ", StringComparison.Ordinal)).Select(l => l[7..])],
            string.Join(' ', author[..^2]), long.Parse(author[^2], CultureInfo.InvariantCulture), author[^1], text[(split + 2)..].TrimEnd('\n'),
            long.Parse(head.First(l => l.StartsWith("committer ", StringComparison.Ordinal)).Split(' ')[^2], CultureInfo.InvariantCulture));
    }

    /// <param name="from">The commit this one is a copy of: its author and date stay.</param>
    public GitCommit Save(SortedDictionary<string, GitEntry> files, List<string> parents, string who, DateTimeOffset now, string message, GitCommit? from = null)
    {
        var zone = (now.Offset < TimeSpan.Zero ? "-" : "+") + now.Offset.ToString("hhmm", CultureInfo.InvariantCulture);
        var stamp = $"{who} {now.ToUnixTimeSeconds()} {zone}";
        var text = $"tree {StoreTree(files)}\n" + string.Concat(parents.Select(p => $"parent {p}\n")) + $"author {(from is null ? stamp : $"{from.Author} {from.Time} {from.Zone}")}\ncommitter {stamp}\n\n{message}\n";
        var id = Hex(Hash("commit", Encoding.UTF8.GetBytes(text)));
        Set(ObjectPath(id), text);
        return Commit(id)!;
    }

    /// <summary>A commit and all before it, newest first.</summary>
    public List<GitCommit> History(string? from)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<GitCommit>();
        var queue = new PriorityQueue<GitCommit, (long, int)>();
        var order = 0;
        void Add(string? id)
        {
            if (id is not null && seen.Add(id) && Commit(id) is { } commit) queue.Enqueue(commit, (-commit.Saved, order++));
        }
        Add(from);
        while (queue.TryDequeue(out var commit, out _))
        {
            found.Add(commit);
            foreach (var parent in commit.Parents) Add(parent);
        }
        return found;
    }

    /// <summary>The commit a name such as HEAD~2, a branch, origin/main, a tag, HEAD@{1} or a short id stands for.</summary>
    public string? Find(string name)
    {
        var steps = RevisionSteps().Match(name);
        var id = FindRef(steps.Success ? steps.Groups[1].Value : name);
        foreach (Match step in Step().Matches(steps.Success ? steps.Groups[2].Value : ""))
        {
            var count = step.Groups[2].Length == 0 ? 1 : int.TryParse(step.Groups[2].Value, out var n) ? n : 0;
            // "~3" goes three first parents back; "^2" is the second parent of a merge.
            var caret = step.Groups[1].Value == "^";
            for (var i = 0; i < (caret ? Math.Min(count, 1) : Math.Min(count, 10_000)) && id is not null; i++)
                id = Commit(id)?.Parents.ElementAtOrDefault(caret ? count - 1 : 0);
        }
        return id;
    }

    [GeneratedRegex(@"\A(.+?)((?:[~^]\d*)+)\z")]
    private static partial Regex RevisionSteps();

    [GeneratedRegex(@"([~^])(\d*)")]
    private static partial Regex Step();

    // ---- the working tree -------------------------------------------------------------------

    /// <summary>The files in the folder as they are now, without .git and, unless tracked, without ignored ones.</summary>
    public SortedDictionary<string, GitEntry> WorkTree(SortedDictionary<string, GitEntry> tracked)
    {
        var files = new SortedDictionary<string, GitEntry>(StringComparer.Ordinal);
        var ignored = Ignored();
        var prefix = Root + "/";
        foreach (var (path, file) in machine.Files)
        {
            if (file.IsDirectory || !path.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var name = path[prefix.Length..];
            if (name.Split('/').Contains(".git") || (!tracked.ContainsKey(name) && ignored(name))) continue;
            files[name] = file.Link is { } target ? new GitEntry("120000", BlobId(target))
                : new GitEntry((file.Mode & SimMachine.Octal("100")) != 0 ? "100755" : "100644", BlobId(file.Content));
        }
        return files;
    }

    public string Contents(string name) => machine.Files.TryGetValue($"{Root}/{name}", out var file) ? file.Link ?? file.Content : "";

    /// <summary>Makes one file in the folder match what was recorded, or removes it.</summary>
    public void Put(string name, GitEntry? entry)
    {
        var path = $"{Root}/{name}";
        if (entry is null)
        {
            machine.Files.Remove(path);
            // Git does not keep folders, so one left empty goes too.
            for (var folder = path[..path.LastIndexOf('/')]; folder.Length > Root.Length; folder = folder[..folder.LastIndexOf('/')])
            {
                if (machine.Files.Keys.Any(k => k.StartsWith(folder + "/", StringComparison.Ordinal))) break;
                machine.Files.Remove(folder);
            }
            return;
        }
        Write(name, Blob(entry.Blob), entry.Mode);
    }

    public void Write(string name, string content, string mode = "100644")
    {
        var path = $"{Root}/{name}";
        var old = machine.Files.GetValueOrDefault(path);
        var owner = old?.Owner ?? user;
        var group = old?.Group ?? user;
        // What the file was allowed stays, apart from whether it can be run.
        var run = SimMachine.Octal("111");
        var bits = old is null || old.Link is not null ? SimMachine.Octal("664") : old.Mode;
        bits = mode == "100755" ? bits | run : bits & ~run;
        // Folders made on the way belong to whoever works here.
        for (var slash = path.IndexOf('/', Root.Length + 1); slash > 0; slash = path.IndexOf('/', slash + 1))
            machine.Files.TryAdd(path[..slash], new SimFile { IsDirectory = true, Owner = user, Group = user, Mode = SimMachine.Octal("775"), Modified = machine.Now });
        machine.Put(path, content, owner, group);
        var file = machine.Files[path];
        file.Mode = bits;
        if (mode == "120000") (file.Content, file.Link, file.Mode) = ("", content, SimMachine.Octal("777"));
    }

    // ---- .gitignore -------------------------------------------------------------------------

    /// <summary>Whether a path is named by the .gitignore at the top of the repository.</summary>
    public Func<string, bool> Ignored()
    {
        var rules = new List<(Regex Match, bool Keep)>();
        foreach (var raw in (Contents(".gitignore") + "\n" + Get("info/exclude")).Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0 || line[0] == '#') continue;
            var keep = line[0] == '!';
            if (keep) line = line[1..];
            var folder = line.EndsWith('/');
            line = line.TrimEnd('/');
            var anchored = line.Contains('/');
            var pattern = Regex.Escape(line.TrimStart('/')).Replace(@"\*\*", ".*", StringComparison.Ordinal)
                .Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace(@"\?", "[^/]", StringComparison.Ordinal);
            rules.Add((new Regex((anchored ? @"\A" : @"(\A|/)") + pattern + (folder ? "/" : @"(\z|/)"), RegexOptions.None, TimeSpan.FromSeconds(1)), keep));
        }
        return name => rules.Aggregate(false, (ignored, rule) => rule.Match.IsMatch(name) ? !rule.Keep : ignored);
    }
}
