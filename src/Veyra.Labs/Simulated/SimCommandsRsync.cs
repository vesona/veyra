using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>rsync between folders on this server, as backup scripts use it. Nothing goes over the network.</summary>
public sealed partial class SimCommands
{
    private sealed class Sync
    {
        public bool Recursive, Links, Perms, Times, Owners, Delete, DeleteExcluded, Dry, Verbose, Update, MakePath;
        public readonly List<(Regex Pattern, bool FoldersOnly)> Excluded = [];
        public readonly List<string> Sent = [], Skipped = [];
        public readonly StringBuilder Errors = new();
        public long Total;

        public bool Leaves(string relative, bool folder) => Excluded.Any(e => (folder || !e.FoldersOnly) && e.Pattern.IsMatch(relative));
    }

    private Result Rsync(List<string> args, string user)
    {
        var how = new Sync();
        var operands = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] != '-') { operands.Add(a); continue; }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var (name, value) = a.IndexOf('=') is var at and > 0 ? (a[..at], a[(at + 1)..]) : (a, null);
                if (name == "--exclude" && (value ?? (i + 1 < args.Count ? args[++i] : null)) is { Length: > 0 } pattern) how.Excluded.Add(Excluding(pattern));
                else if (name is "--delete" or "--del") how.Delete = true;
                else if (name == "--delete-excluded") how.Delete = how.DeleteExcluded = true;
                else if (name == "--dry-run") how.Dry = true;
                else if (name == "--verbose") how.Verbose = true;
                else if (name == "--update") how.Update = true;
                else if (name == "--mkpath") how.MakePath = true;
                else if (name == "--recursive") how.Recursive = true;
                else if (name == "--archive") how.Recursive = how.Links = how.Perms = how.Times = how.Owners = true;
                else if (name is not ("--compress" or "--human-readable" or "--progress" or "--quiet")) return NoRsync(name);
                continue;
            }
            foreach (var letter in a[1..])
            {
                if (letter == 'a') how.Recursive = how.Links = how.Perms = how.Times = how.Owners = true;
                else if (letter == 'r') how.Recursive = true;
                else if (letter == 'l') how.Links = true;
                else if (letter == 'p') how.Perms = true;
                else if (letter == 't') how.Times = true;
                else if (letter is 'o' or 'g') how.Owners = true;
                else if (letter == 'n') how.Dry = true;
                else if (letter == 'v') how.Verbose = true;
                else if (letter == 'u') how.Update = true;
                else if (letter is not ('z' or 'h' or 'q' or 'D')) return NoRsync($"-{letter}");
            }
        }
        if (operands.Count < 2) return Fail("rsync: the simulated server needs a source and a destination: rsync -a SOURCE/ DESTINATION", 1);
        if (operands.FirstOrDefault(o => Regex.IsMatch(o, "^[^/]*:")) is not null)
            return Fail("rsync: the simulated server copies between its own folders only, not to another computer", 1);
        if (how.Delete && !how.Recursive) return Fail("rsync: --delete does not work without --recursive (-r)\nrsync error: syntax or usage error (code 1)", 1);

        var target = operands[^1];
        var sources = operands[..^1];
        var into = Follow(Full(target));
        var there = machine.Files.TryGetValue(into, out var existing);
        // One file may be given a new name. Anything else goes into a folder, which is made if it is not there.
        var oneFile = sources.Count == 1 && !target.EndsWith('/') && !(there && existing!.IsDirectory)
            && machine.Files.TryGetValue(Full(sources[0]), out var single) && !single.IsDirectory;
        if (!oneFile)
        {
            if (there && !existing!.IsDirectory) return Fail($"rsync: [Receiver] mkdir \"{into}\" failed: File exists (17)\nrsync error: error in file IO (code 11)", 11);
            if (!there)
            {
                if (!how.MakePath && !machine.Files.ContainsKey(Parent(into)))
                    return Fail($"rsync: [Receiver] mkdir \"{into}\" failed: No such file or directory (2)\nrsync error: error in file IO (code 11)", 11);
                if (!how.Dry && MakeDirectory(["-p", into], user) is { Code: not 0 })
                    return Fail($"rsync: [Receiver] mkdir \"{into}\" failed: Permission denied (13)\nrsync error: error in file IO (code 11)", 11);
            }
        }

        var deletions = new List<(string From, string To)>();
        foreach (var name in sources)
        {
            var from = Follow(Full(name));
            if (!machine.Files.TryGetValue(from, out var source) || !Reachable(from, user))
            {
                how.Errors.Append($"rsync: [sender] link_stat \"{from}\" failed: No such file or directory (2)\n");
                continue;
            }
            // "folder/" sends what the folder holds, and "folder" sends the folder.
            var contents = name.EndsWith('/') || name is "." || name.EndsWith("/.", StringComparison.Ordinal);
            if (!source.IsDirectory) Send(Full(name), oneFile ? into : into.TrimEnd('/') + "/" + LastPart(Full(name)), LastPart(Full(name)), how, user);
            else if (!how.Recursive) how.Skipped.Add($"skipping directory {(contents ? "." : LastPart(from))}");
            else if (contents) SendFolder(from, into, "", how, user, deletions);
            else SendFolder(from, into.TrimEnd('/') + "/" + LastPart(from), LastPart(from) + "/", how, user, deletions);
        }

        // As rsync does, nothing is deleted when something could not be read.
        var deleted = new List<string>();
        if (how.Delete && how.Errors.Length == 0)
            foreach (var (from, to) in deletions) Prune(from, to, to.Length, how, user, deleted);
        else if (how.Delete) how.Errors.Append("IO error encountered -- skipping file deletion\n");

        var output = new StringBuilder();
        foreach (var line in how.Skipped) output.Append(line).Append('\n');
        if (how.Verbose)
        {
            output.Append("sending incremental file list\n");
            foreach (var line in deleted) output.Append("deleting ").Append(line).Append('\n');
            foreach (var line in how.Sent) output.Append(line).Append('\n');
            output.Append(CultureInfo.InvariantCulture, $"\ntotal size is {how.Total}{(how.Dry ? " (DRY RUN)" : "")}\n");
        }
        if (how.Errors.Length == 0) return new Result(output.ToString());
        how.Errors.Append("rsync error: some files/attrs were not transferred (see previous errors) (code 23)\n");
        return new Result(output.ToString(), 23, how.Errors.ToString());
    }

    private static Result NoRsync(string option) => Fail($"rsync: the simulated server does not have {option}. It has -a, -r, -v, -n, -u, -z, --delete and --exclude.", 1);

    // A pattern with no "/" in it matches a name anywhere. A leading "/" ties it to the top of what is sent.
    private static (Regex, bool) Excluding(string pattern)
    {
        var foldersOnly = pattern.EndsWith('/');
        var trimmed = pattern.TrimEnd('/');
        var anchored = trimmed.StartsWith('/');
        var body = Regex.Escape(trimmed.TrimStart('/')).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return (new Regex((anchored ? "^" : "(^|/)") + body + "$", RegexOptions.None, TimeSpan.FromMilliseconds(100)), foldersOnly);
    }

    private void SendFolder(string from, string to, string relative, Sync how, string user, List<(string, string)> deletions)
    {
        var source = machine.Files[from];
        if (!machine.Allows(source, user, 4) || !machine.Allows(source, user, 1))
        {
            how.Errors.Append($"rsync: [sender] opendir \"{from}\" failed: Permission denied (13)\n");
            return;
        }
        // Listed before anything is made, so that a copy into its own source ends.
        var children = Children(from).ToList();
        deletions.Add((from, to));
        var made = !machine.Files.ContainsKey(to);
        if (made) how.Sent.Add(relative.Length == 0 ? "./" : relative);
        if (made && !how.Dry && MakeDirectory(["-p", to], user) is { Code: not 0 })
        {
            how.Errors.Append($"rsync: [Receiver] mkdir \"{to}\" failed: Permission denied (13)\n");
            return;
        }
        foreach (var child in children)
        {
            var name = LastPart(child);
            var folder = machine.Files.TryGetValue(child, out var file) && file is { IsDirectory: true, Link: null };
            if (file is null || how.Leaves(relative + name, folder)) continue;
            if (folder) SendFolder(child, to.TrimEnd('/') + "/" + name, relative + name + "/", how, user, deletions);
            else Send(child, to.TrimEnd('/') + "/" + name, relative + name, how, user);
        }
        // Last, so that copying into it does not move its time again, and a folder without write access can be filled.
        if (!how.Dry) Attributes(source, to, how, user, made);
    }

    private void Send(string from, string to, string shown, Sync how, string user)
    {
        var source = machine.Files[from];
        if (source.Link is { } link)
        {
            if (!how.Links) { how.Skipped.Add($"skipping non-regular file \"{shown}\""); return; }
            if (machine.Files.TryGetValue(to, out var old) && old.Link == link) return;
            how.Sent.Add($"{shown} -> {link}");
            if (!how.Dry) machine.Files[to] = new SimFile { Link = link, Owner = user, Group = user, Mode = source.Mode, Modified = source.Modified };
            return;
        }
        var (content, error) = Read(from, user);
        if (error is not null) { how.Errors.Append($"rsync: [sender] send_files failed to open \"{from}\": {error} (13)\n"); return; }
        how.Total += Encoding.UTF8.GetByteCount(content!);
        var fresh = !machine.Files.TryGetValue(to, out var target);
        if (!fresh && how.Update && target!.Modified > source.Modified) return;
        if (!fresh && target!.Link is null && !target.IsDirectory && target.Content == content)
        {
            if (!how.Dry) Attributes(source, to, how, user, made: false);
            return;
        }
        how.Sent.Add(shown);
        if (how.Dry) return;
        if (Write(to, content!, user) is { } why) { how.Errors.Append($"rsync: [receiver] mkstemp \"{to}\" failed: {why}\n"); return; }
        Attributes(source, to, how, user, fresh);
    }

    private void Attributes(SimFile source, string to, Sync how, string user, bool made)
    {
        if (!machine.Files.TryGetValue(to, out var target) || (user != "root" && target.Owner != user)) return;
        // A new file takes the source's mode even without -p.
        if (how.Perms || made) target.Mode = source.Mode;
        if (how.Times) target.Modified = source.Modified;
        if (!how.Owners || user != "root") return;
        target.Owner = source.Owner;
        target.Group = source.Group;
    }

    // What the destination holds and the source does not. What is excluded stays, unless --delete-excluded.
    private void Prune(string from, string to, int top, Sync how, string user, List<string> deleted)
    {
        if (!machine.Files.ContainsKey(to)) return;
        foreach (var child in Children(to).ToList())
        {
            var name = LastPart(child);
            var folder = machine.Files.TryGetValue(child, out var file) && file is { IsDirectory: true, Link: null };
            var relative = child[top..].TrimStart('/');
            var excluded = how.Leaves(relative, folder);
            if (excluded && !how.DeleteExcluded) continue;
            if (!excluded && machine.Files.ContainsKey(from.TrimEnd('/') + "/" + name)) continue;
            deleted.Add(relative + (folder ? "/" : ""));
            if (!how.Dry && Remove([child], user, true, true) is { Code: not 0 } failed) how.Errors.Append(failed.Error);
        }
    }
}
