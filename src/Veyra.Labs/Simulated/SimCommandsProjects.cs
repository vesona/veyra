using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>Making folders, accounts and units, which building a project needs.</summary>
public sealed partial class SimCommands
{
    private Result MakeDirectory(List<string> args, string user)
    {
        var parents = args.Remove("-p");
        var mode = SimMachine.Octal("777") & ~_mask;
        var m = args.IndexOf("-m");
        if (m >= 0 && m + 1 < args.Count)
        {
            if (!OctalMode().IsMatch(args[m + 1])) return Fail($"mkdir: invalid mode ‘{args[m + 1]}’");
            mode = SimMachine.Octal(args[m + 1]) & 0xFFF;
            args.RemoveRange(m, 2);
        }
        if (args.Count == 0) return Missing("mkdir", "missing operand");
        foreach (var name in args)
        {
            if (name.Length > SimMachine.LongestPath || Full(name).Length > SimMachine.LongestPath)
                return Fail($"mkdir: cannot create directory ‘{name}’: File name too long");
            var path = Full(name);
            if (machine.Files.TryGetValue(path, out var existing))
            {
                if (parents && existing.IsDirectory) continue;
                return Fail($"mkdir: cannot create directory ‘{name}’: File exists");
            }
            if (path.Length > 4095) return Fail($"mkdir: cannot create directory ‘{name}’: File name too long");
            var missing = new Stack<string>();
            for (var at = path; !machine.Files.ContainsKey(at); at = Parent(at)) missing.Push(at);
            if (!parents && missing.Count > 1) return Fail($"mkdir: cannot create directory ‘{name}’: No such file or directory");
            while (missing.TryPop(out var next))
            {
                var above = machine.Files[Parent(next)];
                if (!above.IsDirectory || !Reachable(next, user) || !machine.Allows(above, user, 2))
                    return Fail($"mkdir: cannot create directory ‘{name}’: Permission denied");
                var inherits = above.Mode & SimMachine.SetGroupId;
                machine.Files[next] = new SimFile
                {
                    Modified = machine.Now,
                    IsDirectory = true, Owner = user == "root" && machine.OnShare(next) ? "nobody" : user,
                    Group = user == "root" && machine.OnShare(next) ? "nobody" : inherits != 0 ? above.Group : machine.IsRhcsa ? machine.PrimaryGroupOf(user) : user,
                    Mode = (next == path && (m >= 0 || !machine.IsRhcsa) ? mode : machine.IsRhcsa ? NewMode(user, folder: true) : SimMachine.Octal("777") & ~_mask) | inherits,
                };
                Inherit(above, machine.Files[next], next == path && m >= 0 ? mode : SimMachine.Octal("777"));
            }
        }
        return new Result("");
    }

    /// <summary>"install": folders with -d, or files copied and given their owner, group and mode at once.</summary>
    private Result Install(List<string> args, string user)
    {
        string? owner = null, group = null;
        var mode = "755";
        bool folders = false, parents = false, preserve = false, verbose = false;
        var said = new System.Text.StringBuilder();
        var operands = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] != '-') { operands.Add(a); continue; }
            // Short options may be written together, the last of them taking a value: -dm 750.
            for (var j = 1; j < a.Length; j++)
            {
                if (a[j] == 'd') folders = true;
                else if (a[j] == 'D') parents = true;
                else if (a[j] is 'm' or 'o' or 'g')
                {
                    var value = j + 1 < a.Length ? a[(j + 1)..] : i + 1 < args.Count ? args[++i] : null;
                    if (value is null) return Missing("install", $"option requires an argument -- '{a[j]}'");
                    if (a[j] == 'm') mode = value;
                    else if (a[j] == 'o') owner = value;
                    else group = value;
                    break;
                }
                else if (a[j] == 'v') verbose = true;
                else if (a[j] == 'p') preserve = true;
                else if (a[j] is not ('c' or 'C' or 's' or 'Z')) return Missing("install", $"invalid option -- '{a[j]}'");
            }
        }
        if (operands.Count < (folders ? 1 : 2)) return Missing("install", "missing file operand");
        if ((owner ?? group) is not null && user != "root") return Fail("install: cannot change ownership: Operation not permitted");
        if (owner is not null && !machine.UserExists(owner)) return Fail($"install: invalid user ‘{owner}’");
        if (group is not null && !machine.GroupExists(group)) return Fail($"install: invalid group ‘{group}’");

        var made = new List<string>();
        if (folders)
            foreach (var name in operands)
            {
                if (verbose && !machine.Files.ContainsKey(Full(name))) said.Append($"install: creating directory '{name}'\n");
                if (MakeDirectory(["-p", name], user) is { Code: not 0 } no) return no;
                made.Add(name);
            }
        else
        {
            var into = operands[^1];
            var isFolder = machine.Files.TryGetValue(Follow(Full(into)), out var at) && at.IsDirectory;
            if (operands.Count > 2 && !isFolder) return Fail($"install: target '{into}' is not a directory");
            if (parents && !isFolder && MakeDirectory(["-p", Parent(Full(into))], user) is { Code: not 0 } no) return no;
            foreach (var source in operands.Take(operands.Count - 1))
            {
                if (Copy([source, into], user, new CopyHow(false, preserve, false, new Replacing(Replace.Yes, false))) is { Code: not 0 } failed)
                    return Fail(failed.Error.TrimEnd().Replace("cp:", "install:", StringComparison.Ordinal));
                var placed = isFolder ? into.TrimEnd('/') + "/" + LastPart(source) : into;
                made.Add(placed);
                if (verbose) said.Append($"'{source}' -> '{placed}'{BackupNote(placed)}\n");
            }
        }
        foreach (var name in made)
        {
            if (owner is not null && Execute(["chown", owner, name], "", user) is { Code: not 0 } unowned) return unowned;
            if (group is not null && Execute(["chgrp", group, name], "", user) is { Code: not 0 } ungrouped) return ungrouped;
            if (Execute(["chmod", mode, name], "", user) is { Code: not 0 } unset) return unset;
        }
        return new Result(said.ToString());
    }

    // The path a copy went to, as it follows from what was typed: a file in a folder that was named, or the name itself.
    private string Shown(string target, string given) => Follow(Full(given)) == Parent(target) ? given.TrimEnd('/') + "/" + LastPart(target) : given;

    // Link: 'l' or 's' for the hard or symbolic link that -l and -s put where the copy would be.
    private sealed record CopyHow(bool Recursive, bool Preserve, bool KeepLinks, Replacing Replacing, char? Link = null, bool Force = false);

    // "cp -t FOLDER FILE...": the same words with the folder at the end, or null when -t is not given.
    private static List<string>? FolderFirst(List<string> args)
    {
        var at = args.FindIndex(a => a is "-t" or "--target-directory" || a.StartsWith("--target-directory=", StringComparison.Ordinal));
        if (at < 0) return null;
        var joined = args[at].Contains('=');
        if (!joined && at + 1 >= args.Count) return null;
        var folder = joined ? args[at][(args[at].IndexOf('=') + 1)..] : args[at + 1];
        return [.. args[..at], .. args[(at + (joined ? 1 : 2))..], folder.TrimEnd('/') + "/"];
    }

    private Result Copy(List<string> operands, string user, CopyHow how)
    {
        if (operands.Count == 0) return Missing("cp", "missing file operand");
        if (operands.Count == 1) return Missing("cp", $"missing destination file operand after '{operands[0]}'");
        if (operands.Count > 2)
        {
            if (!machine.Files.TryGetValue(Follow(Full(operands[^1])), out var folder) || !folder.IsDirectory)
                return Fail($"cp: target '{operands[^1]}': {(folder is null ? "No such file or directory" : "Not a directory")}");
            var each = operands.Take(operands.Count - 1).Select(o => Copy([o, operands[^1]], user, how)).ToList();
            return new Result("", each.Max(r => r.Code), string.Concat(each.Select(r => r.Error)));
        }
        // With -r, -a, -d and -P a link is copied as a link.
        if (how.KeepLinks && !operands[0].EndsWith('/') && machine.Files.TryGetValue(Full(operands[0]), out var asLink) && asLink.Link is not null)
        {
            var place = Follow(Full(operands[1]));
            var name = machine.Files.TryGetValue(place, out var within) && within.IsDirectory ? $"{operands[1].TrimEnd('/')}/{operands[0].Split('/')[^1]}" : operands[1];
            return Execute(["ln", "-sfn", asLink.Link, name], "", user) is { Code: not 0 } unlinked ? unlinked with { Error = unlinked.Error.Replace("ln: ", "cp: ", StringComparison.Ordinal) } : new Result("");
        }
        var source = Follow(Full(operands[0]));
        if (machine.Files.TryGetValue(source, out var folderSource) && folderSource.IsDirectory)
        {
            if (!how.Recursive) return Fail($"cp: -r not specified; omitting directory '{operands[0]}'");
            var into = Follow(Full(operands[1]));
            // "cp -r folder/. there" copies what the folder holds, not the folder.
            var contents = operands[0] is "." || operands[0].EndsWith("/.", StringComparison.Ordinal);
            if (!contents && machine.Files.TryGetValue(into, out var existing) && existing.IsDirectory) into = into.TrimEnd('/') + "/" + source.Split('/')[^1];
            if (into == source || into.StartsWith(source + "/", StringComparison.Ordinal))
                return Fail($"cp: cannot copy a directory, '{operands[0]}', into itself, '{operands[1]}'");
            var fresh = !machine.Files.ContainsKey(into);
            if (MakeDirectory(["-p", into], user) is { Code: not 0 } made) return Fail($"cp: cannot create directory '{operands[1]}': {made.Error.Split(": ")[^1].Trim()}");
            var errors = new StringBuilder();
            foreach (var child in Children(source).ToList())
            {
                // A folder that is there already is filled, not given a second folder of the same name inside it.
                var from = machine.Files[child] is { IsDirectory: true, Link: null } ? child + "/." : child;
                errors.Append(Copy([from, into + "/" + child.Split('/')[^1]], user, how).Error);
            }
            // Last, so a folder that may not be written to can still be filled.
            if (fresh || how.Preserve) Carry(folderSource, into, user, how.Preserve);
            return new Result("", errors.Length > 0 ? 1 : 0, errors.ToString());
        }
        if (how.Link is { } kind) return LinkInstead(operands[0], operands[1], kind, how.Force, user);
        var (content, error) = Read(source, user);
        if (error == "No such file or directory") return Fail($"cp: cannot stat '{operands[0]}': {error}");
        if (error is not null) return Fail($"cp: cannot open '{operands[0]}' for reading: {error}");
        var target = Full(operands[1]);
        if (machine.Files.TryGetValue(Follow(target), out var at) && at.IsDirectory)
            target = Follow(target).TrimEnd('/') + "/" + source.Split('/')[^1];
        if (Follow(target) == source) return Fail($"cp: '{operands[0]}' and '{operands[1]}' are the same file");
        var there = machine.Files.ContainsKey(Follow(target));
        if (there && how.Replacing.OnlyNewer && machine.Files[Follow(target)].Modified >= machine.Files[source].Modified)
        {
            _spared.Add(operands[0]);
            return new Result("");
        }
        if (there && Keeps(how.Replacing, "cp", operands[0], Shown(target, operands[1]), out var kept)) return kept is null ? new Result("") : Fail(kept);
        // The old file moves aside, so the copy is a new one with the source's permissions.
        if (there && CannotWrite(target, user) is null)
        {
            KeepBackup(Follow(target), Shown(target, operands[1]));
            there = machine.Files.ContainsKey(Follow(target));
        }
        var named = at is { IsDirectory: true } ? $"{operands[1].TrimEnd('/')}/{LastPart(operands[0])}" : operands[1];
        if (Write(target, content!, user) is { } why) return Fail($"cp: cannot create regular file '{named}': {why}");
        if (target == "/dev/null") return new Result("");
        // A file made by dd or fallocate has a length but no kept bytes, so the copy is given its length too.
        machine.Files[Follow(target)].Size = machine.Files[source].Size;
        if (!there || how.Preserve) Carry(machine.Files[source], Follow(target), user, how.Preserve);
        return new Result("");
    }

    // "cp -l" and "cp -s": the file under a second name, or a link to it, in place of a copy.
    private Result LinkInstead(string from, string to, char kind, bool force, string user)
    {
        if (!machine.Files.TryGetValue(Follow(Full(from)), out var source)) return Fail($"cp: cannot stat '{from}': No such file or directory");
        var into = machine.Files.TryGetValue(Follow(Full(to)), out var at) && at.IsDirectory;
        var name = into ? $"{to.TrimEnd('/')}/{LastPart(from)}" : to;
        var path = into ? $"{Follow(Full(to)).TrimEnd('/')}/{LastPart(from)}" : Full(to);
        var called = kind == 's' ? "symbolic" : "hard";
        if (kind == 's' && !from.StartsWith('/') && Parent(path) != Cwd) return Fail($"cp: {name}: can make relative symbolic links only in current directory");
        if (machine.Files.TryGetValue(path, out var there))
        {
            if (kind == 'l' && ReferenceEquals(there, source)) return new Result("");
            if (!force) return Fail($"cp: cannot create {called} link '{name}' to '{from}': File exists");
        }
        var made = MakeLink([kind == 's' ? "-sf" : "-f", from, name], user);
        return made.Code == 0 ? made : Fail($"cp: cannot create {called} link '{name}' to '{from}': {made.Error.Split(": ")[^1].Trim()}", made.Code);
    }

    /// <summary>
    /// Gives a copy what cp gives it: the source's permissions less the umask, or with -p all of them and the time,
    /// and for root the owner and group too.
    /// </summary>
    private void Carry(SimFile from, string to, string user, bool preserve)
    {
        if (!machine.Files.TryGetValue(to, out var copy)) return;
        if (preserve) (copy.Acl, copy.DefaultAcl) = (from.Acl?.Copy(), from.DefaultAcl?.Copy());
        if (!preserve)
        {
            // The default list of the folder takes the place of the umask here too.
            if (machine.Files.GetValueOrDefault(Parent(to)) is { DefaultAcl: not null } above) { Inherit(above, copy, from.Mode & SimMachine.Octal("777")); return; }
            var mask = machine.IsRhcsa ? Umask(user) : _mask;
            copy.Mode = (from.Mode & ~mask & SimMachine.Octal("777")) | (copy.Mode & SimMachine.SetGroupId);
            return;
        }
        if (user != "root" && copy.Owner != user) return;
        copy.Mode = from.Mode;
        copy.Modified = from.Modified;
        if (user == "root") (copy.Owner, copy.Group) = (from.Owner, from.Group);
    }

    private Result GroupAdd(List<string> args, string user)
    {
        if (args.Count == 0 || !AccountName().IsMatch(args[^1])) return Fail("usage: groupadd NAME");
        if (user != "root") return Fail("groupadd: Permission denied.");
        // "-f" asks for nothing to be said when the group is already there.
        if (machine.GroupExists(args[^1])) return args.Contains("-f") || args.Contains("--force") ? new Result("") : Fail($"groupadd: group '{args[^1]}' already exists", 9);
        machine.NamedGroups.Add(args[^1]);
        return new Result("");
    }

    private Result UserAdd(List<string> args, string user)
    {
        // "-m" and "-G" do what they say. The options that only shape a real account are accepted and have nothing to do here.
        var makeHome = false;
        var groups = Array.Empty<string>();
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == "--create-home") makeHome = true;
            // A first group given with -g is one the account belongs to, like those given with -G.
            if (args[i] is "--gid" or "--groups") groups = [.. groups, .. args[i + 1].Split(',', StringSplitOptions.RemoveEmptyEntries)];
            if (args[i].Length < 2 || args[i][0] != '-' || args[i][1] == '-') continue;
            makeHome |= args[i].Contains('m');
            if (args[i][^1] is 'G' or 'g') groups = [.. groups, .. args[i + 1].Split(',', StringSplitOptions.RemoveEmptyEntries)];
        }
        var name = args.Count == 0 ? "" : args[^1];
        if (!AccountName().IsMatch(name)) return Fail("usage: useradd [--system] [--no-create-home] [--shell SHELL] NAME");
        if (user != "root") return Fail("useradd: Permission denied.");
        if (machine.UserExists(name)) return Fail($"useradd: user '{name}' already exists", 9);
        if (groups.FirstOrDefault(g => !machine.GroupExists(g)) is { } missing) return Fail($"useradd: group '{missing}' does not exist", 6);
        machine.Groups[name] = [.. groups];
        if (makeHome && !machine.Files.ContainsKey($"/home/{name}"))
            machine.Files[$"/home/{name}"] = new SimFile { IsDirectory = true, Owner = name, Group = name, Mode = SimMachine.Octal("750"), Modified = machine.Now };
        return new Result("");
    }

    /// <summary>systemd's warning when a unit's file was edited after it was last read, or nothing.</summary>
    private string ChangedOnDisk(List<string> operands)
    {
        if (operands is not [("start" or "stop" or "restart" or "status" or "enable"), var given, ..]) return "";
        var name = given.EndsWith(".service", StringComparison.Ordinal) || given.EndsWith(".timer", StringComparison.Ordinal) ? given : given + ".service";
        return machine.Units.GetValueOrDefault(name) is { Read: { } read }
            && machine.Files.TryGetValue(SimMachine.UnitFolder + name, out var file) && file.Content != read
                ? $"Warning: The unit file, source configuration file or drop-ins of {name} changed on disk. Run 'systemctl daemon-reload' to reload units.\n"
                : "";
    }

    /// <summary>"systemctl status PID" shows the unit the process belongs to. Null when the operand is no number.</summary>
    private Result? StatusOfProcess(List<string> operands, List<string> flags, List<string> args, string user)
    {
        if (operands is not ["status", var given] || !int.TryParse(given, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return null;
        if (Processes("root").FirstOrDefault(p => p.Pid == pid) is not { } process)
            return Fail($"Failed to open PID {pid}: No such process");
        if (process.Unit is { } unit) return Systemctl(["status", unit], flags, args, user);
        var (name, description) = pid switch
        {
            1 => ("init.scope", "System and Service Manager"),
            812 => ("ssh.service", "OpenBSD Secure Shell server"),
            600 => ("systemd-resolved.service", "Network Name Resolution"),
            _ => ("session-1.scope", $"Session 1 of User {process.User}"),
        };
        return new Result($"● {name} - {description}\n     Active: active (running)\n   Main PID: {pid} ({process.Name})\n");
    }

    /// <summary>The main process of a running unit, as status prints it.</summary>
    private string MainProcess(string unit) => Processes("root").FirstOrDefault(p => p.Unit == unit) is { } main
        ? $"   Main PID: {main.Pid} ({main.Name})\n     CGroup: /system.slice/{unit}\n             └─{main.Pid} {main.CommandLine}\n"
        : "";

    /// <summary>The unit a name means: a name with no type is a service.</summary>
    private static string WithSuffix(string name) =>
        new[] { ".service", ".timer", ".socket", ".target", ".mount", ".path" }.Any(s => name.EndsWith(s, StringComparison.Ordinal)) ? name : name + ".service";

    /// <summary>What "systemctl show" says of a unit that does not exist.</summary>
    private static string? MissingProperty(string property) => property switch
    {
        "MainPID" => "MainPID=0",
        "LoadState" => "LoadState=not-found",
        "ActiveState" => "ActiveState=inactive",
        "SubState" => "SubState=dead",
        _ => null,
    };

    /// <summary>systemctl for units the learner wrote, or null when the command is about something else.</summary>
    private Result? OwnUnit(List<string> operands, List<string> flags, List<string> args, string user)
    {
        var verb = operands[0];
        if (verb == "daemon-reload")
        {
            if (user != "root") return Fail("Reload daemon failed: Interactive authentication required.");
            machine.ReloadUnits();
            return new Result("");
        }
        var property = args.IndexOf("-p");
        var signal = args.FindIndex(a => a is "-s" or "--signal");
        var given = operands.Skip(1).FirstOrDefault(o => (property < 0 || o != args[property + 1]) && (signal < 0 || signal + 1 >= args.Count || o != args[signal + 1]));
        if (given is null) return null;
        var name = WithSuffix(given);
        if (!SimMachine.IsOwnUnitName(name)) return null;
        machine.LoadNewUnit(name);
        if (!machine.Units.TryGetValue(name, out var unit))
        {
            return verb switch
            {
                "is-active" => new Result("inactive\n", 4),
                "is-enabled" => new Result("not-found\n", 4),
                "cat" => Fail($"No files found for {name}."),
                "show" when property >= 0 && property + 1 < args.Count => new Result(Join(args[property + 1].Split(',').Select(MissingProperty).OfType<string>())),
                "kill" => Fail($"Failed to kill unit {name}: Unit {name} not loaded."),
                "reset-failed" => Fail($"Failed to reset failed state of unit {name}: Unit {name} not loaded."),
                _ => Fail($"Unit {name} could not be found.", 4),
            };
        }
        if (verb is "start" or "stop" or "restart" or "enable" or "disable" && user != "root")
            return Fail($"Failed to {verb} {name}: Interactive authentication required.");
        if (verb is "kill" or "reset-failed" && user != "root")
            return Fail($"Failed to {(verb == "kill" ? "kill unit" : "reset failed state of unit")} {name}: Interactive authentication required.");
        var path = SimMachine.UnitFolder + name;
        switch (verb)
        {
            case "set-property" when args[^1].StartsWith("CPUQuota=", StringComparison.Ordinal):
                if (user != "root") return Fail($"Failed to set unit properties on {name}: Interactive authentication required.");
                // A drop-in, shown apart by "cat". With --runtime it goes under /run and is gone after a restart.
                var runtime = flags.Contains("--runtime");
                var dropIn = $"{(runtime ? "/run/systemd/system.control/" : SimMachine.ControlFolder)}{name}.d/50-CPUQuota.conf";
                var limit = $"[Service]\n{args[^1]}\n";
                if (!runtime) machine.Put(dropIn, limit);
                machine.Units[name] = unit with { Text = $"{unit.Text.TrimEnd('\n')}\n\n# {dropIn}\n{limit}" };
                return new Result("");
            case "start" or "restart":
                return verb == "start" && unit.Active ? new Result("")
                    : StartUnit(name) ? new Result("")
                    : _needed is { } lacking ? Fail(lacking)
                    : BadSetting(unit, name) ? Fail($"Failed to {verb} {name}: Unit {name} has a bad unit file setting.\nSee system logs and 'systemctl status {name}' for details.")
                    : Fail($"Job for {name} failed. See: journalctl -u {name}");
            case "stop":
                machine.Units[name] = unit with { Active = false, Failed = false };
                return new Result("");
            case "enable" or "disable":
                if (SimMachine.Setting(unit, "WantedBy") is null)
                    return Fail("The unit files have no installation config (WantedBy=). This means they cannot be enabled.");
                var enable = verb == "enable";
                // As systemd does, enable and disable reload the units, so a new WantedBy= counts from here on.
                machine.ReloadUnits();
                if (!machine.Units.TryGetValue(name, out unit)) return Fail($"Failed to {verb} unit: Unit file {name} does not exist.");
                machine.Units[name] = unit with { Enabled = enable };
                if (flags.Contains("--now"))
                {
                    if (!enable) machine.Units[name] = machine.Units[name] with { Active = false, Failed = false };
                    else if (!StartUnit(name)) return Fail(_needed ?? $"Job for {name} failed. See: journalctl -u {name}");
                }
                return new Result(enable ? $"Created symlink /etc/systemd/system/{SimMachine.Setting(unit, "WantedBy")}.wants/{name} → {path}.\n"
                    : $"Removed \"/etc/systemd/system/{SimMachine.Setting(unit, "WantedBy")}.wants/{name}\".\n");
            case "kill": return KillUnit(name, unit, args);
            case "reset-failed":
                machine.Units[name] = unit with { Failed = false };
                return new Result("");
            case "is-active":
                var state = unit.Active ? "active" : unit.Failed ? "failed" : "inactive";
                return new Result(state + "\n", unit.Active ? 0 : 3);
            case "is-enabled": return new Result(unit.Enabled ? "enabled\n" : "disabled\n", unit.Enabled ? 0 : 1);
            case "cat": return new Result($"# {path}\n{unit.Text.TrimEnd('\n')}\n");
            case "show" when property >= 0:
                // A share of one processor, as systemd reports the CPUQuota= setting.
                var value = args[property + 1] == "CPUQuotaPerSecUSec"
                    ? CpuQuota(unit) is { } share ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{share * 10:0.###}ms") : "infinity"
                    : args[property + 1] is "LimitNOFILE" or "LimitNOFILESoft"
                    ? ServiceFiles(unit, args[property + 1] == "LimitNOFILESoft")
                    : SimMachine.Setting(unit, args[property + 1]) ?? args[property + 1] switch
                    {
                        // What systemd reports for a setting the unit leaves out.
                        "Restart" => "no",
                        "RestartUSec" => SimMachine.Setting(unit, "RestartSec") is { } wait ? TimeSpanText(wait) : "100ms",
                        "Type" => "simple",
                        _ => "",
                    };
                return new Result(args.Contains("--value") ? value + "\n" : $"{args[property + 1]}={value}\n");
            case "status":
                var shown = unit.Active ? name.EndsWith(".timer") ? "active (waiting)" : "active (running)"
                    : unit.Failed ? "failed (Result: exit-code)" : "inactive (dead)";
                var about = SimMachine.Setting(unit, "Description") is { Length: > 0 } text ? $" - {text}" : "";
                var loaded = BadSetting(unit, name) ? $"bad-setting (Reason: Unit {name} has a bad unit file setting.)" : $"loaded ({path}; {(unit.Enabled ? "enabled" : "disabled")})";
                return new Result($"{(unit.Active ? "●" : unit.Failed ? "×" : "○")} {name}{about}\n     Loaded: {loaded}\n     Active: {shown}\n{MainProcess(name)}\n"
                    + Join(UnitLines(name).TakeLast(6)), unit.Active ? 0 : 3);
            default: return Fail($"Unknown command verb {verb}.");
        }
    }

    /// <summary>
    /// Sends a signal to a running service, as "systemctl kill" does. TERM, HUP, INT and PIPE count as a clean stop and
    /// others as a failure, and Restart= decides whether systemd starts it again.
    /// </summary>
    private Result KillUnit(string name, SimUnit unit, List<string> args)
    {
        var at = args.FindIndex(a => a is "-s" or "--signal");
        var given = args.FirstOrDefault(a => a.StartsWith("--signal=", StringComparison.Ordinal))?["--signal=".Length..]
            ?? (at >= 0 && at + 1 < args.Count ? args[at + 1] : "TERM");
        var signal = given.StartsWith("SIG", StringComparison.Ordinal) ? given[3..] : given;
        signal = signal switch { "9" => "KILL", "15" => "TERM", "1" => "HUP", "2" => "INT", "13" => "PIPE", _ => signal };
        if (signal is not ("KILL" or "TERM" or "HUP" or "INT" or "PIPE" or "QUIT" or "ABRT" or "USR1" or "USR2" or "SEGV"))
            return Fail($"Failed to parse signal string {given}.");
        // Nothing runs, so there is nothing to signal: systemd says nothing either.
        if (!unit.Active || name.EndsWith(".timer", StringComparison.Ordinal)) return new Result("");
        var clean = signal is "TERM" or "HUP" or "INT" or "PIPE";
        var restart = SimMachine.Setting(unit, "Restart") ?? "no";
        var again = restart == "always" || (clean ? restart == "on-success" : restart is "on-failure" or "on-abnormal" or "on-abort");
        var number = signal switch { "KILL" => 9, "TERM" => 15, "HUP" => 1, "INT" => 2, "PIPE" => 13, "QUIT" => 3, "ABRT" => 6, "SEGV" => 11, "USR1" => 10, _ => 12 };
        machine.Log("systemd[1]", $"{name}: Main process exited, code=killed, status={number}/{signal}");
        if (!clean) machine.Log("systemd[1]", $"{name}: Failed with result 'signal'.");
        if (again)
        {
            machine.Log("systemd[1]", $"{name}: Scheduled restart job, restart counter is at 1.");
            machine.Units[name] = unit with { Active = false, Failed = false };
            if (!StartUnit(name)) return new Result("");
        }
        else machine.Units[name] = unit with { Active = false, Failed = !clean };
        return new Result("");
    }

    /// <summary>A time span as systemctl show prints it: 100ms, 10s, 2.500000s or 1min 30s.</summary>
    private static string TimeSpanText(string span)
    {
        var total = 0.0;
        foreach (Match part in Regex.Matches(span, @"([0-9]+(?:\.[0-9]+)?)\s*([a-z]*)"))
            total += double.Parse(part.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * part.Groups[2].Value switch
            {
                "ms" or "msec" => 0.001, "m" or "min" or "minute" or "minutes" => 60, "h" or "hr" or "hour" or "hours" => 3600, _ => 1,
            };
        if (total < 1) return $"{Math.Round(total * 1000)}ms";
        var minutes = (int)(total / 60);
        var seconds = total - minutes * 60;
        var rest = seconds == Math.Floor(seconds) ? $"{seconds}s" : seconds.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + "s";
        return minutes == 0 ? rest : seconds == 0 ? $"{minutes}min" : $"{minutes}min {rest}";
    }

    // systemd refuses the start, but does not count the unit as failed.
    private const string AssertFailed = "Starting requested but asserts failed.";

    private static bool BadSetting(SimUnit unit, string name) => name.EndsWith(".service", StringComparison.Ordinal)
        && SimMachine.Setting(unit, "Type") != "oneshot" && SimMachine.ExecStarts(unit).Count > 1;

    // What "systemctl start" says when a unit this one requires kept it from starting.
    private string? _needed;

    /// <summary>
    /// Starts what the unit Wants= and Requires=. A wanted unit may fail or be missing. A required one that is missing
    /// stops the start, and so does one that fails when After= makes this unit wait for it.
    /// </summary>
    private bool StartNeeded(string name, SimUnit unit, HashSet<string> starting)
    {
        var after = Named("After").ToHashSet(StringComparer.Ordinal);
        foreach (var (key, needed) in new[] { ("Requires", true), ("Wants", false) })
            foreach (var other in Named(key).Where(SimMachine.IsOwnUnitName))
            {
                machine.LoadNewUnit(other);
                if (!machine.Units.TryGetValue(other, out var found))
                {
                    if (!needed) continue;
                    _needed = $"Failed to start {name}: Unit {other} not found.";
                    return false;
                }
                if (found.Active || StartUnit(other, starting) || !needed || !after.Contains(other)) continue;
                machine.Log("systemd[1]", $"Dependency failed for {name} - {SimMachine.Setting(unit, "Description") ?? name}.");
                machine.Log("systemd[1]", $"{name}: Job {name}/start failed with result 'dependency'.");
                _needed = $"A dependency job for {name} failed. See 'journalctl -xe' for details.";
                return false;
            }
        return true;

        IEnumerable<string> Named(string key) => SimMachine.Values(unit, key).SelectMany(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Starts a loaded unit, and records in the journal why it could not.</summary>
    private bool StartUnit(string name)
    {
        _needed = null;
        return StartUnit(name, new HashSet<string>(StringComparer.Ordinal));
    }

    // "starting" holds the units already on the way, so that two that want each other do not go round for ever.
    private bool StartUnit(string name, HashSet<string> starting)
    {
        if (!starting.Add(name)) return true;
        if (!StartNeeded(name, machine.Units[name], starting)) return false;
        var unit = machine.Units[name];
        var oneShot = SimMachine.Setting(unit, "Type") == "oneshot";
        // A new collector process opens a new file, and the deleted one is gone with the old process.
        if (name == Collector.Unit) machine.Files.Remove(SimMachine.CollectorOutput);
        // systemd does not load a service with several ExecStart= lines unless it is Type=oneshot.
        if (!oneShot && name.EndsWith(".service", StringComparison.Ordinal) && SimMachine.ExecStarts(unit).Count > 1)
        {
            machine.Log("systemd[1]", $"{name}: Service has more than one ExecStart= setting, which is only allowed for Type=oneshot services. Refusing.");
            return false;
        }
        var fault = name == Collector.Unit ? null : name.EndsWith(".timer") ? TimerFault(name, unit) : ServiceFault(name, unit, oneShot);
        machine.Units[name] = unit with { Active = fault is null && !oneShot, Failed = fault is not null and not AssertFailed };
        var label = name.Split('.')[0];
        if (fault is null) machine.Log("systemd[1]", $"{(oneShot ? "Finished" : "Started")} {name}.");
        else
        {
            if (SimMachine.Setting(unit, "StandardError") is { } sink && sink.StartsWith("append:", StringComparison.Ordinal))
            {
                var path = sink["append:".Length..];
                machine.Put(path, (machine.Files.GetValueOrDefault(path)?.Content ?? "") + fault + "\n");
            }
            else machine.Log(label, fault);
            machine.Log("systemd[1]", $"{name}: Failed with result 'exit-code'.");
            machine.Log("systemd[1]", $"Failed to start {name} - {SimMachine.Setting(unit, "Description") ?? name}.");
        }
        return fault is null;
    }

    private string? TimerFault(string name, SimUnit timer)
    {
        string[] whens = ["OnCalendar", "OnBootSec", "OnStartupSec", "OnActiveSec", "OnUnitActiveSec", "OnUnitInactiveSec"];
        if (whens.All(key => SimMachine.Setting(timer, key) is null))
            return $"{name}: Timer unit lacks value setting. Refusing.";
        var service = SimMachine.Setting(timer, "Unit") ?? name[..^".timer".Length] + ".service";
        machine.LoadNewUnit(service);
        return machine.Units.ContainsKey(service) ? null : $"{name}: Refusing to start, unit {service} to trigger not loaded.";
    }

    private string? ServiceFault(string name, SimUnit unit, bool oneShot)
    {
        // Group= and SupplementaryGroups= give the running service those groups, and only while it runs.
        var user = SimMachine.RunsAs(unit);
        var extra = $"{SimMachine.Setting(unit, "Group")} {SimMachine.Setting(unit, "SupplementaryGroups")}".Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (extra.Length == 0 || user == "root") return ServiceRunFault(name, unit, oneShot, user);
        var before = machine.Groups.GetValueOrDefault(user);
        machine.Groups[user] = [.. before ?? [], .. extra];
        try { return ServiceRunFault(name, unit, oneShot, user); }
        finally
        {
            if (before is null) machine.Groups.Remove(user);
            else machine.Groups[user] = before;
        }
    }

    private string? ServiceRunFault(string name, SimUnit unit, bool oneShot, string user)
    {
        if (!machine.UserExists(user) && user != "nobody") return $"Failed at step USER: no user named {user}";
        var commands = SimMachine.ExecStarts(unit);
        if (commands.Count == 0) return "Service lacks an ExecStart= setting.";

        // An Assert...= that is not so makes the start fail.
        if (SimMachine.Setting(unit, "AssertFileNotEmpty") is { Length: > 0 } filled && machine.Files.GetValueOrDefault(filled)?.Content is not { Length: > 0 })
            return AssertFailed;
        MakeUnitFolders(unit, user);
        var printed = new StringBuilder();
        // What has to go well before the program itself starts.
        if (RunProtected(unit, SimMachine.ExecStarts(unit, "ExecStartPre"), user, printed) is { } early) return early;
        if (SimMachine.WebServerOf(unit) is { } server)
        {
            if (oneShot) return "A web server never finishes, so Type=oneshot would wait for it for ever.";
            if (server.Port < 1024 && user != "root") return "PermissionError: [Errno 13] Permission denied (ports below 1024 need root)";
            if (machine.WebServers().Any(s => s.Port == server.Port && s != server) || (machine.Active && machine.ListeningPort == server.Port))
                return "OSError: [Errno 98] Address already in use";
            return machine.Files.TryGetValue(server.Directory.Length == 0 ? "/" : server.Directory, out var folder) && folder.IsDirectory
                && machine.CanReach(server.Directory + "/", user) ? null : $"FileNotFoundError or PermissionError: {server.Directory}";
        }

        var failure = RunProtected(unit, commands, user, printed);
        KeepOutput(name, unit, printed.ToString());
        return failure;
    }

    /// <summary>Runs command lines in order. The first that fails ends the run, but a "-" in front lets a line fail.</summary>
    private string? RunLines(List<string> commands, string user, StringBuilder printed)
    {
        foreach (var line in commands)
        {
            var mayFail = line.StartsWith('-');
            if (ExecFault(line.TrimStart('-'), user, printed) is { } fault && !mayFail) return fault;
        }
        return null;
    }

    /// <summary>
    /// DynamicUser=yes and ProtectSystem=strict show the service a read-only disk, apart from its own folders and what
    /// ReadWritePaths= names. What it wrote anywhere else is put back, and counts as a failed write.
    /// </summary>
    private string? RunProtected(SimUnit unit, List<string> commands, string user, StringBuilder printed)
    {
        var protectedDisk = SimMachine.IsOn(SimMachine.Setting(unit, "DynamicUser")) || SimMachine.Setting(unit, "ProtectSystem") == "strict";
        if (!protectedDisk) return RunLines(commands, user, printed);

        string[] open = ["/tmp", "/var/tmp", .. Named("ReadWritePaths", ""), .. Named("LogsDirectory", "/var/log/"), .. Named("StateDirectory", "/var/lib/")];
        var before = machine.Files.ToDictionary(f => f.Key, f => (File: f.Value, f.Value.Content), StringComparer.Ordinal);
        var failure = RunLines(commands, user, printed);
        string? refused = null;
        foreach (var (path, file) in machine.Files.ToArray())
            if (!Writable(path) && (!before.TryGetValue(path, out var was) || was.File != file || was.Content != file.Content))
            {
                refused ??= path;
                machine.Files.Remove(path);
            }
        foreach (var (path, was) in before)
            if (!Writable(path) && !machine.Files.ContainsKey(path))
            {
                refused ??= path;
                was.File.Content = was.Content;
                machine.Files[path] = was.File;
            }
        return refused is null ? failure : $"{refused}: Read-only file system";

        bool Writable(string path) => open.Any(o => path == o || path.StartsWith(o + "/", StringComparison.Ordinal));
        IEnumerable<string> Named(string key, string root) => (SimMachine.Setting(unit, key) ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => root + p.TrimStart('-', '+').TrimEnd('/'));
    }

    // What a service prints goes to the journal, unless StandardOutput= sends it to a file, which systemd opens as root.
    private void KeepOutput(string name, SimUnit unit, string printed)
    {
        var sink = SimMachine.Setting(unit, "StandardOutput");
        if (sink is null or "journal" or "journal+console") { Journaled(name, unit, printed); return; }
        if (sink.Split(':', 2) is not ["append" or "truncate" or "file", var path]) return;
        var before = SimMachine.Setting(unit, "StandardOutput")!.StartsWith("append", StringComparison.Ordinal) ? machine.Files.GetValueOrDefault(path)?.Content ?? "" : "";
        if (machine.Files.TryGetValue(path, out var file)) file.Content = before + printed;
        else if (machine.Files.TryGetValue(path[..Math.Max(1, path.LastIndexOf('/'))], out var folder) && folder.IsDirectory) machine.Put(path, printed);
    }

    // The journal names the program that printed a line, and keeps the unit it ran in.
    private void Journaled(string name, SimUnit unit, string printed)
    {
        var program = SimMachine.ExecStarts(unit)[0].Split(' ')[0].TrimStart('-', '@', '+', '!');
        var pid = 2200 + name.Aggregate(0, (hash, c) => (hash * 31 + c) % 400);
        foreach (var said in printed.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(20))
        {
            machine.Log($"{program[(program.LastIndexOf('/') + 1)..]}[{pid}]", said);
            machine.PrintedBy[machine.Journal[^1]] = name;
        }
    }

    // systemd starts a program itself, so >, | and && are words like any other to it.
    private static string WithoutShell(string arguments) =>
        Regex.Replace(arguments, @"(?<=\A|\s)[^\s'""]*[<>|;&*?`]+[^\s'""]*(?=\s|\z)", m => $"'{m.Value}'");

    private string? ExecFault(string command, string user, StringBuilder printed)
    {
        if (machine.ServicesInside >= SimMachine.MostServicesInside) return "The simulated server stops services that start one another this deep.";
        machine.ServicesInside++;
        try { return RunExec(command, user, printed); }
        finally { machine.ServicesInside--; }
    }

    private string? RunExec(string command, string user, StringBuilder printed)
    {
        if (command.Contains(Runaway.Loop, StringComparison.Ordinal)) return null;
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var interpreter = words[0] is "/bin/sh" or "/bin/bash" or "/usr/bin/bash";
        if (interpreter && words.Length < 2) return "Nothing for the shell to run.";
        if (interpreter && words[1] == "-c") return words.Length < 3 ? "-c: option requires an argument"
            : RunAs($"sh -c {command[(command.IndexOf(" -c ", StringComparison.Ordinal) + 4)..]}", user, printed);
        if (!interpreter && !words[0].StartsWith('/')) return $"{words[0]}: ExecStart= needs a full path.";
        // The everyday programs, run as the commands they are.
        var program = words[0].StartsWith("/usr/bin/", StringComparison.Ordinal) ? words[0][9..] : words[0].StartsWith("/bin/", StringComparison.Ordinal) ? words[0][5..] : "";
        if (program == "true") return null;
        if (program == "false") return $"{words[0]}: exit status 1";
        if (program is "cp" or "mv" or "rm" or "touch" or "mkdir" or "chmod" or "chown" or "echo" or "sleep" or "rsync" or "install" or "ln"
            or "test" or "curl" or "cat" or "tee" or "tar" or "gzip" or "find" or "date" or "logger" or "docker")
            return RunAs($"{program} {WithoutShell(command[words[0].Length..].Trim())}", user, printed);

        var path = interpreter ? words[1] : words[0];
        if (!machine.Files.TryGetValue(path, out var script) || script.IsDirectory) return $"Failed at step EXEC spawning {path}: No such file or directory";
        if (!machine.CanReach(path, user) || !machine.Allows(script, user, interpreter ? 4 : 5) || (!interpreter && (script.Mode & 0b001_001_001) == 0))
            return $"Failed at step EXEC spawning {path}: Permission denied";
        if (!interpreter && !script.Content.StartsWith("#!")) return $"Failed at step EXEC spawning {path}: Exec format error";

        // The same interpreter as "bash FILE", so a script that works when typed works as a service.
        // systemd starts a service in /, whatever folder "systemctl start" was typed in.
        var shell = Child(user);
        if (machine.IsRhcsa)
        {
            shell.Cwd = "/";
            shell.SetVariables([], []);
            shell._variables["PATH"] = ServicePath;
        }
        var ran = new SimScriptHost(machine, shell, user, "", Spent).Run(script.Content);
        printed.Append(ran.Output);
        return ran.Code == 0 ? null : ran.Error.Trim().Length > 0 ? ran.Error.Trim().Split('\n')[^1] : $"{path}: exit status {ran.Code}";
    }

    // LogsDirectory= and StateDirectory= have systemd make the folder and give it to the service's account.
    private void MakeUnitFolders(SimUnit unit, string user)
    {
        foreach (var (key, root) in new[] { ("LogsDirectory", "/var/log"), ("StateDirectory", "/var/lib") })
            foreach (var name in (SimMachine.Setting(unit, key) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var path = $"{root}/{name}";
                if (name.Contains('/') || name is "." or ".." || !machine.Files.TryGetValue(root, out var above) || !above.IsDirectory) continue;
                if (!machine.Files.TryGetValue(path, out var folder))
                    machine.Files[path] = folder = new SimFile { IsDirectory = true, Mode = SimMachine.Octal("755"), Modified = machine.Now };
                (folder.Owner, folder.Group) = (user, user);
            }
    }

    private string? RunAs(string line, string user, StringBuilder printed)
    {
        var result = new SimCommands(machine).Run(line, user);
        printed.Append(result.Output);
        return result.Code == 0 ? null : result.Error.Length > 0 ? result.Error.Trim() : $"{line}: exit status {result.Code}";
    }

    [GeneratedRegex(@"\A[a-z_][a-z0-9_-]{0,30}\z")] private static partial Regex AccountName();
}
