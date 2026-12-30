using System.Text;
using FlatRef = Veyra.Labs.Simulated.SimMachine.FlatRef;
using Remote = Veyra.Labs.Simulated.SimMachine.Remote;

namespace Veyra.Labs.Simulated;

public sealed partial class SimCommands
{
    private sealed class FlatOptions
    {
        public bool User, System, Yes, NoVerify, IfNotExists, Force, Disabled, Details, App, Runtime, Unused, All, ShowLocation, From, Disable, Enable, Updates, ShowCommit, Reinstall;
        public string? Title, Url, Columns;
        public readonly List<string> Words = [];
    }

    private Result Flatpak(List<string> args, string stdin, string user)
    {
        var o = new FlatOptions();
        foreach (var a in args)
        {
            var at = a.IndexOf('=');
            var (name, value) = a.StartsWith("--", StringComparison.Ordinal) && at > 0 ? (a[..at], a[(at + 1)..]) : (a, "");
            switch (name)
            {
                case "--user" or "-u": o.User = true; break;
                case "--system": o.System = true; break;
                case "-y" or "--assumeyes" or "--noninteractive": o.Yes = true; break;
                case "--no-gpg-verify": o.NoVerify = true; break;
                case "--if-not-exists": o.IfNotExists = true; break;
                case "--force": o.Force = true; break;
                case "--reinstall": o.Reinstall = true; break;
                case "--show-disabled": o.Disabled = true; break;
                case "-d" or "--show-details": o.Details = true; break;
                case "--app": o.App = true; break;
                case "--runtime": o.Runtime = true; break;
                case "--unused": o.Unused = true; break;
                case "--updates": o.Updates = true; break;
                case "-c" or "--show-commit": o.ShowCommit = true; break;
                case "--all": o.All = true; break;
                case "-l" or "--show-location": o.ShowLocation = true; break;
                case "--from": o.From = true; break;
                case "--disable": o.Disable = true; break;
                case "--enable": o.Enable = true; break;
                case "--title": o.Title = value; break;
                case "--url": o.Url = value; break;
                case "--columns": o.Columns = value; break;
                case "--version": return new Result("Flatpak 1.18.0\n");
                default:
                    if (a.StartsWith('-')) return Fail($"error: Unknown option {a} (the simulated server may not have it)");
                    o.Words.Add(a);
                    break;
            }
        }
        if (o.Words.Count == 0) return Fail("error: No command specified\n\nSee 'flatpak --help'");
        var verb = o.Words[0];
        o.Words.RemoveAt(0);
        return verb switch
        {
            "remotes" or "remote-list" => FlatRemotes(o, user),
            "remote-add" => RemoteAdd(o, user),
            "remote-delete" => RemoteDelete(o, stdin, user),
            "remote-modify" => RemoteModify(o, user),
            "remote-ls" => RemoteLs(o, user),
            "remote-info" => RemoteInfo(o, user),
            "install" => FlatInstall(o, stdin, user),
            "uninstall" or "remove" => FlatUninstall(o, stdin, user),
            "list" => FlatList(o, user),
            "info" => FlatInfo(o, user),
            "search" => FlatSearch(o, user),
            "update" => FlatUpdate(o, stdin, user),
            "run" => Fail("error: the simulated server cannot run Flatpak applications"),
            _ => Fail($"error: '{verb}' is not a flatpak command the simulated server has"),
        };
    }

    // The installations a command looks at: both unless one is named. Null stands for the system's.
    private static List<string?> Scopes(FlatOptions o, string user) => o.User ? [user] : o.System ? [null] : [null, user];

    private List<Remote> VisibleRemotes(FlatOptions o, string user) => [.. Scopes(o, user).SelectMany(machine.Remotes)];

    private static string Where(string? scope) => scope is null ? "system" : "user";

    private static Result NotAllowed(string operation) => Fail($"error: Flatpak system operation {operation} not allowed for user");

    private static Result NoRemote(string name) => Fail($"error: Remote \"{name}\" not found\nHint: Use flatpak remote-add to add a remote");

    private string Columns(List<string[]> rows, string[] titles)
    {
        if (!_toTerminal) return string.Concat(rows.Select(r => string.Join('\t', r) + "\n"));
        if (rows.Count == 0) return "";
        var all = rows.Prepend(titles).ToList();
        var widths = titles.Select((_, i) => all.Max(r => r[i].Length)).ToArray();
        return string.Concat(all.Select(r => string.Join(" ", r.Select((c, i) => c.PadRight(widths[i]))).TrimEnd() + "\n"));
    }

    private Result FlatRemotes(FlatOptions o, string user)
    {
        var rows = VisibleRemotes(o, user).Where(r => o.Disabled || !r.Disabled).Select(r =>
        {
            var options = string.Join(',', new[] { r.User ? "user" : "system", r.Disabled ? "disabled" : "", r.Verify ? "" : "no-gpg-verify" }.Where(x => x.Length > 0));
            return o.Details ? new[] { r.Name, r.Title.Length > 0 ? r.Title : "-", r.Url, "-", "-", "-", "1", options } : [r.Name, options];
        }).ToList();
        return new Result(Columns(rows, o.Details ? ["Name", "Title", "URL", "Collection ID", "Subset", "Filter", "Priority", "Options"] : ["Name", "Options"]));
    }

    private Result RemoteAdd(FlatOptions o, string user)
    {
        if (o.Words.Count != 2) return Fail("error: NAME and LOCATION must be specified");
        var (name, location) = (o.Words[0], o.Words[1]);
        var scope = o.User ? user : null;
        if (scope is null && user != "root") return NotAllowed("ConfigureRemote");
        var remotes = machine.Remotes(scope);
        if (remotes.Any(r => r.Name == name)) return o.IfNotExists ? new Result("") : Fail($"error: Remote {name} already exists");
        var (url, title, verify) = (location, o.Title ?? "", !o.NoVerify);
        if (o.From || location.EndsWith(".flatpakrepo", StringComparison.Ordinal))
        {
            var content = location.Contains("://", StringComparison.Ordinal) ? machine.Fetch(location) : Read(Full(location), user).Content;
            if (content is null)
                return Fail(location.Contains("flathub.org", StringComparison.Ordinal)
                    ? "error: Can't load uri " + location + ": the simulated server has no route to Flathub"
                    : location.Contains("://", StringComparison.Ordinal) ? $"error: Can't load uri {location}: Server returned status 404: Not Found"
                    : $"error: Can't load file {location}: Error opening file “{Full(location)}”: No such file or directory");
            var values = SimMachine.KeyValues(content);
            if (!content.Contains("[Flatpak Repo]", StringComparison.Ordinal) || !values.TryGetValue("Url", out var found)) return Fail("error: Invalid file format");
            (url, title, verify) = (found, o.Title ?? values.GetValueOrDefault("Title", ""), values.ContainsKey("GPGKey") && !o.NoVerify);
        }
        else if (!location.Contains("://", StringComparison.Ordinal)) url = "file://" + Full(location);
        var remote = new Remote(name, url, title, verify, false, scope is not null);
        machine.SaveRemotes(scope, remotes.Append(remote));
        return new Result("", 0, verify ? "error: GPG verification enabled, but no summary signatures found (use gpg-verify-summary=false in remote config to disable)\n" : "");
    }

    // The installation that has a remote of this name, the system's first.
    private (string? Scope, Remote? Remote) FindRemote(FlatOptions o, string name, string user)
    {
        foreach (var scope in Scopes(o, user))
            if (machine.Remotes(scope).FirstOrDefault(r => r.Name == name) is { } remote) return (scope, remote);
        return (null, null);
    }

    private Result RemoteDelete(FlatOptions o, string stdin, string user)
    {
        if (o.Words.Count != 1) return Fail("error: NAME must be specified");
        var name = o.Words[0];
        var (scope, remote) = FindRemote(o, name, user);
        if (remote is null) return NoRemote(name);
        if (scope is null && user != "root") return NotAllowed("ConfigureRemote");
        var used = machine.FlatRefs(scope).Where(r => r.Origin == name).ToList();
        Result Delete()
        {
            machine.Files.Remove($"/etc/flatpak/remotes.d/{name}.flatpakrepo");
            machine.SaveRemotes(scope, machine.Remotes(scope).Where(r => r.Name != name));
            return new Result("");
        }
        if (used.Count == 0 || o.Force) return Delete();
        var list = $"The following refs are installed from remote '{name}':\n" + string.Concat(used.Select((r, i) => $"   {i + 1}) {r.Full}\n"));
        return Ask(list, "Remove them? [y/n]: ", stdin, answer =>
        {
            if (answer.ToLowerInvariant() is not ("y" or "yes")) return Fail($"error: Can't remove remote '{name}' with installed refs");
            foreach (var item in used) machine.RemoveRef(scope, item);
            return Delete();
        });
    }

    private Result RemoteModify(FlatOptions o, string user)
    {
        if (o.Words.Count != 1) return Fail("error: Remote NAME must be specified");
        var (scope, remote) = FindRemote(o, o.Words[0], user);
        if (remote is null) return NoRemote(o.Words[0]);
        if (scope is null && user != "root") return NotAllowed("ConfigureRemote");
        var changed = remote with
        {
            Disabled = o.Disable || (!o.Enable && remote.Disabled),
            Url = o.Url ?? remote.Url,
            Title = o.Title ?? remote.Title,
            Verify = !o.NoVerify && remote.Verify,
        };
        machine.SaveRemotes(scope, machine.Remotes(scope).Select(r => r.Name == remote.Name ? changed : r));
        return new Result("");
    }

    private Result Unreadable(Remote remote) => Fail($"error: Remote listing for {remote.Name} not available; server has no summary file. Check the URL passed to remote-add was valid.");

    // A signed remote whose summary has no signature cannot be used.
    private (List<FlatRef>? Refs, Result? Failed) Offers(Remote remote)
    {
        if (machine.RemoteRefs(remote) is not { } refs) return (null, Unreadable(remote));
        return remote.Verify ? (null, Fail($"error: Unable to load summary from remote {remote.Name}: GPG verification enabled, but no summary signatures found (use gpg-verify-summary=false in remote config to disable)"))
            : (refs, null);
    }

    private Result RemoteLs(FlatOptions o, string user)
    {
        var remotes = VisibleRemotes(o, user).Where(r => !r.Disabled && (o.Words.Count == 0 || r.Name == o.Words[0])).ToList();
        if (o.Words.Count > 0 && remotes.Count == 0) return NoRemote(o.Words[0]);
        var rows = new List<string[]>();
        foreach (var remote in remotes)
        {
            var (refs, failed) = Offers(remote);
            if (failed is not null) return failed;
            rows.AddRange(refs!.Where(r => (!o.App || r.Kind == "app") && (!o.Runtime || r.Kind == "runtime")
                && (!o.Updates || Outdated(remote.User ? user : null, r))).Select(r => new[] { r.Name, r.Id, "", r.Branch }));
        }
        return new Result(Columns(rows, ["Name", "Application ID", "Version", "Branch"]));
    }

    private Result RemoteInfo(FlatOptions o, string user)
    {
        if (o.Words.Count != 2) return Fail("error: REMOTE and REF must be specified");
        var (_, remote) = FindRemote(o, o.Words[0], user);
        if (remote is null) return NoRemote(o.Words[0]);
        var (refs, failed) = Offers(remote);
        if (failed is not null) return failed;
        return refs!.FirstOrDefault(r => r.Id == o.Words[1] || r.Full == o.Words[1]) is { } item
            ? new Result(o.ShowCommit ? item.Commit + "\n" : $"\n{item.Name}\n\n        ID: {item.Id}\n       Ref: {item.Full}\n      Arch: x86_64\n    Branch: {item.Branch}\n" + (item.Runtime.Length > 0 ? $"   Runtime: {item.Runtime}\n" : "") + $"    Commit: {item.Commit}\n")
            : Fail($"error: Nothing matches {o.Words[1]} in remote {remote.Name}");
    }

    private static bool Refers(string spec, FlatRef item) => item.Id == spec || item.Full == spec || $"{item.Id}//{item.Branch}" == spec || $"{item.Id}/x86_64/{item.Branch}" == spec;

    private static string RefTable(List<(FlatRef Ref, string Op, string Remote)> rows, bool download) =>
        $"\n        {"ID",-26} {"Branch",-9} {"Op",-6}{(download ? " Remote     Download" : "")}\n"
        + string.Concat(rows.Select((r, i) => $" {i + 1}.     {r.Ref.Id,-26} {r.Ref.Branch,-9} {r.Op,-6}{(download ? $" {r.Remote,-10} < 1.2 kB" : "")}\n")) + "\n";

    private Result FlatInstall(FlatOptions o, string stdin, string user)
    {
        var words = o.Words.ToList();
        if (words.Count == 0) return Fail("error: At least one REF must be specified");
        // The first word names a remote when there is more than one and a remote goes by it.
        var named = words.Count > 1 && Scopes(o, user).SelectMany(machine.Remotes).Any(r => r.Name == words[0]) ? words[0] : null;
        if (named is not null) words.RemoveAt(0);
        else if (words.Count > 1 && !words[0].Contains('.')) return NoRemote(words[0]);
        var scopes = Scopes(o, user);
        var scope = o.User ? user : named is null ? scopes.FirstOrDefault(s => machine.Remotes(s).Count > 0) : FindRemote(o, named, user).Scope;
        var remotes = machine.Remotes(scope).Where(r => !r.Disabled && (named is null || r.Name == named)).ToList();
        if (remotes.Count == 0) return named is not null ? NoRemote(named) : Fail("error: No remote refs found for ‘" + words[0] + "’");
        var installed = machine.FlatRefs(scope);
        var plan = new List<(FlatRef Ref, string Op, string Remote)>();
        var head = new StringBuilder("Looking for matches…\n");
        var offered = new List<FlatRef>();
        foreach (var remote in remotes)
        {
            var (refs, failed) = Offers(remote);
            if (failed is not null) return failed;
            offered.AddRange(refs!);
        }
        foreach (var word in words)
        {
            var found = offered.Where(r => Refers(word, r)).ToList();
            var partial = false;
            if (found.Count == 0)
            {
                found = [.. offered.Where(r => r.Kind == "app" && (r.Id.EndsWith("." + word, StringComparison.OrdinalIgnoreCase) || r.Name.Equals(word, StringComparison.OrdinalIgnoreCase)))];
                partial = found.Count > 0;
            }
            if (found.Count == 0)
                return Fail(word.Contains('.') ? $"error: Nothing matches {word} in remote {named ?? remotes[0].Name}"
                    : char.IsUpper(word[0]) ? $"error: Invalid id {word}: Names must contain at least 2 periods" : $"error: No remote refs found similar to ‘{word}’");
            var item = found[0];
            if (!o.Reinstall && installed.Any(r => r.Full == item.Full)) { head.Append($"Skipping: {item.Id}/x86_64/{item.Branch} is already installed\n"); continue; }
            if (partial) head.Append($"Found ref ‘{item.Full}’ in remote ‘{item.Origin}’ ({Where(scope)}).\n");
            // The runtime may be there from a remote that was taken away by force. flatpak asks that remote for updates and stops.
            if (installed.FirstOrDefault(r => r.Full == "runtime/" + item.Runtime) is { } present && !machine.Remotes(scope).Any(r => r.Name == present.Origin))
                return new Result(head.ToString(), 1, $"error: Remote \"{present.Origin}\" not found\n");
            if (item.Runtime.Length > 0 && !installed.Any(r => r.Full == "runtime/" + item.Runtime) && !plan.Any(p => p.Ref.Full == "runtime/" + item.Runtime))
            {
                var runtime = offered.FirstOrDefault(r => r.Full == "runtime/" + item.Runtime);
                if (runtime is null) return Fail($"error: The application {item.Id} requires the runtime {item.Runtime} which was not found");
                head.Append($"Required runtime for {item.Id}/x86_64/{item.Branch} (runtime/{item.Runtime}) found in remote {runtime.Origin}\n");
                plan.Add((runtime, "i", runtime.Origin));
            }
            if (!plan.Any(p => p.Ref.Full == item.Full)) plan.Add((item, "i", item.Origin));
        }
        if (plan.Count == 0) return new Result(head.ToString());
        if (scope is null && user != "root") return Fail($"error: Failed to install {plan[0].Ref.Id}: Flatpak system operation Deploy not allowed for user");
        Result Deploy()
        {
            foreach (var item in plan) machine.InstallRef(scope, item.Ref with { User = scope is not null });
            return new Result($"Installing {plan.Count}/{plan.Count}…\nInstallation complete.\n");
        }
        head.Append(RefTable(plan, download: true));
        return o.Yes ? Before(head.ToString(), Deploy()) : Ask(head.ToString(), $"Proceed with these changes to the {Where(scope)} installation? [Y/n]: ", stdin,
            answer => answer.ToLowerInvariant() is "" or "y" or "yes" ? Deploy() : Fail("error: Aborted"));
    }

    // Installed from the same place, but not the build that is offered there now.
    private bool Outdated(string? scope, FlatRef offered) =>
        machine.FlatRefs(scope).Any(r => r.Full == offered.Full && r.Origin == offered.Origin && r.Release != offered.Release);

    private Result FlatUpdate(FlatOptions o, string stdin, string user)
    {
        var scopes = Scopes(o, user);
        var orphans = scopes.SelectMany(scope => machine.FlatRefs(scope).Where(r => !machine.Remotes(scope).Any(m => m.Name == r.Origin)))
            .Where(r => o.Words.Count == 0 || o.Words.Any(w => Refers(w, r)));
        string Looking = "Looking for updates…\n" + string.Concat(orphans.Select(r => $"Unable to update {r.Full}: Remote \"{r.Origin}\" not found\n"));
        foreach (var word in o.Words)
            if (!scopes.SelectMany(machine.FlatRefs).Any(r => Refers(word, r))) return new Result(Looking, 1, $"error: {word} not installed\n");
        var plan = scopes.SelectMany(scope => machine.Remotes(scope).Where(r => !r.Disabled).SelectMany(r => Offers(r).Refs ?? [])
            .Where(r => Outdated(scope, r) && (o.Words.Count == 0 || o.Words.Any(w => Refers(w, r)))).Select(r => (Scope: scope, Ref: r))).ToList();
        if (plan.Count == 0) return new Result(Looking + "\nNothing to update.\n");
        var head = Looking + RefTable([.. plan.Select(p => (p.Ref, "u", p.Ref.Origin))], download: true);
        Result Deploy()
        {
            if (user != "root" && plan.Any(p => p.Scope is null))
                return new Result("Updating…\n", 1, "Error: Can't pull from untrusted non-gpg verified remote\nerror: There were one or more errors\n");
            foreach (var (scope, item) in plan) machine.InstallRef(scope, item);
            return new Result("Updating…\nUpdates complete.\n");
        }
        return o.Yes ? Before(head, Deploy()) : Ask(head, $"Proceed with these changes to the {Where(plan[0].Scope)} installation? [Y/n]: ", stdin,
            answer => answer.ToLowerInvariant() is "" or "y" or "yes" ? Deploy() : Fail("error: Aborted"));
    }

    private Result FlatUninstall(FlatOptions o, string stdin, string user)
    {
        var all = Scopes(o, user).SelectMany(s => machine.FlatRefs(s).Select(r => (Scope: s, Ref: r))).ToList();
        List<(string? Scope, FlatRef Ref)> chosen;
        if (o.All) chosen = all;
        else if (o.Unused)
            // A runtime whose remote is gone is left alone, as flatpak leaves it.
            chosen = [.. all.Where(x => x.Ref.Kind == "runtime" && machine.Remotes(x.Scope).Any(r => r.Name == x.Ref.Origin) && !all.Any(a => a.Scope == x.Scope && a.Ref.Kind == "app" && "runtime/" + a.Ref.Runtime == x.Ref.Full))];
        else
        {
            if (o.Words.Count == 0) return Fail("error: Must specify at least one REF, --unused, --all or --delete-data");
            chosen = [];
            foreach (var word in o.Words)
            {
                var found = all.Where(x => Refers(word, x.Ref)).ToList();
                if (found.Count == 0) return Fail($"error: No installed refs found for ‘{word}’");
                chosen.AddRange(found);
            }
        }
        if (chosen.Count == 0) return new Result("Nothing unused to uninstall\n");
        if (user != "root" && chosen.Any(c => c.Scope is null)) return NotAllowed("Uninstall");
        Result Gone()
        {
            foreach (var (scope, item) in chosen) machine.RemoveRef(scope, item);
            return new Result("Uninstalling…\nUninstall complete.\n");
        }
        var table = RefTable([.. chosen.Select(c => (c.Ref, "r", c.Ref.Origin))], download: false);
        return o.Yes ? Before(table, Gone()) : Ask(table, $"Proceed with these changes to the {Where(chosen[0].Scope)} installation? [Y/n]: ", stdin,
            answer => answer.ToLowerInvariant() is "" or "y" or "yes" ? Gone() : Fail("error: Aborted"));
    }

    private Result FlatList(FlatOptions o, string user)
    {
        var refs = Scopes(o, user).SelectMany(machine.FlatRefs).Where(r => (!o.App || r.Kind == "app") && (!o.Runtime || r.Kind == "runtime")).ToList();
        if (o.Columns is { } columns)
        {
            var wanted = columns.Split(',');
            string Cell(FlatRef r, string column) => column switch
            {
                "application" => r.Id, "name" => r.Name, "branch" => r.Branch, "origin" => r.Origin, "installation" => r.User ? "user" : "system",
                "ref" => r.Full[(r.Full.IndexOf('/') + 1)..], "arch" => "x86_64", "version" => "", _ => "?",
            };
            if (refs.Count > 0 && wanted.Any(c => Cell(refs[0], c) == "?")) return Fail($"error: Unknown column: {columns}");
            return new Result(Columns([.. refs.Select(r => wanted.Select(c => Cell(r, c)).ToArray())], wanted));
        }
        var one = o.User || o.System;
        return new Result(Columns([.. refs.Select(r => one ? new[] { r.Name, r.Id, "", r.Branch } : [r.Name, r.Id, "", r.Branch, r.User ? "user" : "system"])],
            one ? ["Name", "Application ID", "Version", "Branch"] : ["Name", "Application ID", "Version", "Branch", "Installation"]));
    }

    private Result FlatInfo(FlatOptions o, string user)
    {
        if (o.Words.Count != 1) return Fail("error: NAME must be specified");
        var word = o.Words[0];
        if (Scopes(o, user).SelectMany(machine.FlatRefs).FirstOrDefault(r => Refers(word, r)) is not { } item)
            return Fail($"error: {word}/*unspecified*/*unspecified* not installed");
        var where = SimMachine.FlatpakRoot(item.User ? user : null);
        if (o.ShowCommit) return new Result(item.Commit + "\n");
        return o.ShowLocation ? new Result($"{where}/{item.Full}/active\n") : new Result($"\n{item.Name}\n\n          ID: {item.Id}\n         Ref: {item.Full}\n        Arch: x86_64\n      Branch: {item.Branch}\n      Origin: {item.Origin}\n"
            + $"Installation: {(item.User ? "user" : "system")}\n" + (item.Runtime.Length > 0 ? $"     Runtime: {item.Runtime}\n" : "") + $"      Commit: {item.Commit}\n");
    }

    private Result FlatSearch(FlatOptions o, string user)
    {
        if (o.Words.Count != 1) return Fail("error: TEXT must be specified");
        var rows = VisibleRemotes(o, user).Where(r => !r.Disabled).SelectMany(r => (machine.RemoteRefs(r) ?? []).Where(x => x.Kind == "app"
            && (x.Id + " " + x.Name).Contains(o.Words[0], StringComparison.OrdinalIgnoreCase))).Select(x => new[] { x.Name, x.Id, "", x.Branch, x.Origin }).ToList();
        return rows.Count == 0 ? new Result("No matches found\n") : new Result(Columns(rows, ["Name", "Application ID", "Version", "Branch", "Remotes"]));
    }
}
