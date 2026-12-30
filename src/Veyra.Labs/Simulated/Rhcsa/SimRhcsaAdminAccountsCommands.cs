using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>useradd, usermod, userdel and the group commands of the practice server.</summary>
public sealed partial class SimCommands
{
    // A property, so that the order in which static fields are set up does not matter.
    internal static string[] RhcsaAccountsNames => ["adduser", "chage", "chpasswd", "chsh", "getent", "gpasswd", "groupadd", "groupdel", "groupmems", "groupmod", "groups",
        "id", "passwd", "runuser", "su", "sudo", "umask", "useradd", "userdel", "usermod", "vigr", "vipw", "visudo"];

    private Result? RhcsaAccounts(string command, List<string> args, string stdin, string user) => command switch
    {
        "useradd" or "adduser" => RhUserAdd(args, user),
        "runuser" => RunUser(args, stdin, user),
        "usermod" => RhUserMod(args, user),
        "userdel" => RhUserDel(args, user),
        "groupadd" => RhGroupAdd(args, user),
        "groupmod" => RhGroupMod(args, user),
        "groupdel" => RhGroupDel(args, user),
        "gpasswd" => RhGpasswd(args, user),
        "groupmems" => RhGroupMems(args, user),
        "passwd" => RhPasswd(args, stdin, user),
        "chpasswd" => RhChpasswd(args, stdin, user),
        "chage" => RhChage(args, stdin, user),
        "chsh" => RhChsh(args, stdin, user),
        "id" => RhId(args, user),
        "groups" => RhGroups(args, user),
        "getent" => RhGetent(args, user),
        "umask" => RhUmask(args, user),
        "source" or "." => RhSource(args, user),
        "visudo" => RhVisudo(args, stdin, user),
        "vipw" or "vigr" => RhVipw(command, args, user),
        "newgrp" or "pwck" or "grpck" or "chfn" or "lastlog" => Fail($"{command}: the simulated server does not have this command"),
        _ => null,
    };

    /// <summary>
    /// Options as getopt reads them: short ones alone or written together, a value against the letter or after it, and
    /// long ones with "=" or a space. Each long name stands for a letter; a letter in "valued" takes a value.
    /// </summary>
    private static (List<(char Option, string Value)> Options, List<string> Operands, string? Error) GetOpts(
        List<string> args, string flags, string valued, params (string Name, char Letter)[] longs)
    {
        var options = new List<(char, string)>();
        var operands = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--") { operands.AddRange(args.Skip(i + 1)); break; }
            if (a.Length < 2 || a[0] != '-' || char.IsAsciiDigit(a[1])) { operands.Add(a); continue; }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = a.IndexOf('=');
                var name = equals < 0 ? a[2..] : a[2..equals];
                var letter = longs.FirstOrDefault(l => l.Name == name).Letter;
                if (letter == default) return (options, operands, $"unrecognized option '{a}'");
                if (!valued.Contains(letter)) options.Add((letter, ""));
                else if (equals >= 0) options.Add((letter, a[(equals + 1)..]));
                else if (i + 1 < args.Count) options.Add((letter, args[++i]));
                else return (options, operands, $"option '--{name}' requires an argument");
                continue;
            }
            for (var j = 1; j < a.Length; j++)
            {
                var letter = a[j];
                if (valued.Contains(letter))
                {
                    if (j + 1 < a.Length) options.Add((letter, a[(j + 1)..]));
                    else if (i + 1 < args.Count) options.Add((letter, args[++i]));
                    else return (options, operands, $"option requires an argument -- '{letter}'");
                    break;
                }
                if (!flags.Contains(letter)) return (options, operands, $"invalid option -- '{letter}'");
                options.Add((letter, ""));
            }
        }
        return (options, operands, null);
    }

    private static Result BadUsage(string command, string error, string usage) => Fail($"{command}: {error}\nUsage: {usage}", 2);

    // Only root can change the account files.
    private static Result? NotRoot(string command, string user, string file = "/etc/passwd") => user == "root" ? null
        : Fail($"{command}: Permission denied.\n{command}: cannot lock {file}; try again later.", file == "/etc/group" ? 10 : 1);

    private static bool ValidName(string name) => name is not ("." or "..") && AccountNamePattern().IsMatch(name) && !name.All(char.IsAsciiDigit);

    /// <summary>A date as chage and useradd -e take it, in days since 1970. -1 and nothing mean none (null).</summary>
    private bool ReadDay(string given, out int? day)
    {
        day = null;
        var text = given.Trim().ToLowerInvariant();
        if (text is "" or "-1" or "never") return true;
        // A date with "UTC" behind it is that very day. Without it, the day starts in the server's own time zone.
        var exact = text.EndsWith(" utc", StringComparison.Ordinal);
        if (exact) text = text[..^4].TrimEnd();
        int Day(DateTime date) => exact ? (int)(date - DateTime.UnixEpoch).TotalDays : machine.StoredDay(date);
        var today = machine.Today;
        if (text is "today" or "now") day = today;
        else if (text == "tomorrow") day = today + 1;
        else if (text == "yesterday") day = today - 1;
        else if (text.All(char.IsAsciiDigit) && text.Length <= 6) day = int.Parse(text, CultureInfo.InvariantCulture);
        else if (IsoDate().Match(text) is { Success: true } iso)
        {
            // As the real tools, a day or month that does not exist runs on into the next one.
            var (year, month, d) = (int.Parse(iso.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(iso.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(iso.Groups[3].Value, CultureInfo.InvariantCulture));
            if (year is < 1970 or > 9000 || month > 99 || d > 99) return false;
            day = Day(new DateTime(year, 1, 1).AddMonths(month - 1).AddDays(d - 1));
        }
        else if (SlashDate().Match(text) is { Success: true } slashes)
        {
            // Read as month/day/year, or year/month/day: 31/12/2030 is taken for the 31st month and ends up in July 2032.
            var parts = slashes.Groups.Cast<Group>().Skip(1).Select(g => int.Parse(g.Value, CultureInfo.InvariantCulture)).ToArray();
            var (year, month, d) = parts[0] > 999 ? (parts[0], parts[1], parts[2]) : (parts[2], parts[0], parts[1]);
            if (year is < 1970 or > 9000 || month > 99 || d > 99) return false;
            day = Day(new DateTime(year, 1, 1).AddMonths(month - 1).AddDays(d - 1));
        }
        else if (DateTime.TryParseExact(text, ["d MMM yyyy", "MMM d yyyy", "d MMMM yyyy", "MMMM d yyyy", "MMMM d, yyyy", "MMM d, yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var named))
            day = Day(named);
        else if (RelativeDate().Match(text) is { Success: true } relative && int.TryParse(relative.Groups[1].Value, out var count) && Math.Abs(count) < 10000)
        {
            var date = machine.Now.Date;
            date = relative.Groups[2].Value switch { "day" => date.AddDays(count), "week" => date.AddDays(7 * count), "month" => date.AddMonths(count), _ => date.AddYears(Math.Clamp(count, -100, 100)) };
            day = (int)(date - DateTime.UnixEpoch).TotalDays;
        }
        else return false;
        return true;
    }

    private Dictionary<string, string> UseraddDefaults()
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GROUP"] = "100", ["HOME"] = "/home", ["INACTIVE"] = "-1", ["EXPIRE"] = "", ["SHELL"] = "/bin/bash", ["SKEL"] = "/etc/skel", ["CREATE_MAIL_SPOOL"] = "yes",
        };
        foreach (var line in (machine.Files.GetValueOrDefault(SimMachine.UseraddDefaultsPath)?.Content ?? "").Split('\n'))
            if (!line.StartsWith('#') && line.IndexOf('=') is var at and > 0)
                found[line[..at].Trim()] = line[(at + 1)..].Trim().Trim('"');
        return found;
    }

    private Result RhUserAdd(List<string> args, string user)
    {
        const string usage = "useradd [options] LOGIN";
        var (options, operands, error) = GetOpts(args, "lmMNorUD", "cbdefgGkKpsu",
            ("comment", 'c'), ("base-dir", 'b'), ("home-dir", 'd'), ("home", 'd'), ("expiredate", 'e'), ("inactive", 'f'), ("gid", 'g'), ("groups", 'G'), ("skel", 'k'),
            ("key", 'K'), ("password", 'p'), ("shell", 's'), ("uid", 'u'), ("create-home", 'm'), ("no-create-home", 'M'), ("no-user-group", 'N'), ("non-unique", 'o'),
            ("system", 'r'), ("user-group", 'U'), ("defaults", 'D'), ("no-log-init", 'l'));
        if (error is not null) return BadUsage("useradd", error, usage);
        var given = new Dictionary<char, string>();
        foreach (var (option, value) in options) given[option] = value;
        var defaults = UseraddDefaults();
        if (given.ContainsKey('D')) return ShowDefaults(defaults, given, operands, user);
        if (operands is not [var name]) return Fail($"Usage: {usage}", 2);
        if (NotRoot("useradd", user) is { } no) return no;
        if (!ValidName(name) && !options.Any(o => o.Option == '-')) return Fail($"useradd: invalid user name '{name}': use --badname to ignore", 3);
        if (machine.FindUser(name) is not null) return Fail($"useradd: user '{name}' already exists", 9);
        var system = given.ContainsKey('r');
        var users = machine.RhcsaUsers();
        var said = new StringBuilder();

        int uid;
        if (given.TryGetValue('u', out var asked))
        {
            if (!int.TryParse(asked, NumberStyles.None, CultureInfo.InvariantCulture, out uid)) return Fail($"useradd: invalid user ID '{asked}'", 3);
            if (users.Any(u => u.Uid == uid) && !given.ContainsKey('o')) return Fail($"useradd: UID {uid} is not unique", 4);
            if (!system && (uid < machine.LoginDefNumber("UID_MIN", 1000) || uid > machine.LoginDefNumber("UID_MAX", 60000)))
                said.Append($"useradd warning: {name}'s uid {uid} outside of the UID_MIN {machine.LoginDefNumber("UID_MIN", 1000)} and UID_MAX {machine.LoginDefNumber("UID_MAX", 60000)} range.\n");
        }
        else if (given.ContainsKey('o')) return Fail("useradd: -o flag is only allowed with the -u flag", 2);
        else uid = machine.NextId(system, [.. users.Select(u => u.Uid)]);

        var joined = new List<string>();
        foreach (var part in (given.GetValueOrDefault('G') ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (machine.FindGroupOrId(part) is not { } group) return Fail($"useradd: group '{part}' does not exist", 6);
            joined.Add(group.Name);
        }

        int gid;
        var ownGroup = false;
        if (given.TryGetValue('g', out var primary))
        {
            if (machine.FindGroupOrId(primary) is not { } group) return Fail($"useradd: group '{primary}' does not exist", 6);
            gid = group.Gid;
        }
        else if (given.ContainsKey('N') || machine.LoginDef("USERGROUPS_ENAB") == "no")
        {
            gid = machine.FindGroupOrId(defaults["GROUP"])?.Gid ?? 100;
        }
        else
        {
            if (machine.FindGroup(name) is not null)
                return Fail($"useradd: group {name} exists - if you want to add this user to that group, use -g.", 9);
            var groups = machine.RhcsaGroups();
            gid = groups.All(g => g.Gid != uid) ? uid : machine.NextId(system, [.. groups.Select(g => g.Gid)], "GID");
            ownGroup = true;
        }

        if (!ReadDay(given.GetValueOrDefault('e') ?? defaults["EXPIRE"], out var expire)) return Fail($"useradd: invalid date '{given.GetValueOrDefault('e')}'", 3);
        if (!int.TryParse(given.GetValueOrDefault('f') ?? defaults["INACTIVE"], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var inactive))
            return Fail($"useradd: invalid numeric argument '{given.GetValueOrDefault('f')}'", 3);

        var home = given.TryGetValue('d', out var d) ? d : (given.GetValueOrDefault('b') ?? defaults["HOME"]).TrimEnd('/') + "/" + name;
        if (!home.StartsWith('/')) return Fail($"useradd: invalid home directory '{home}'", 3);
        var shell = given.TryGetValue('s', out var s) ? s : defaults["SHELL"];
        var comment = given.GetValueOrDefault('c') ?? "";
        if (comment.Contains(':') || comment.Contains('\n')) return Fail($"useradd: invalid comment '{comment}'", 3);
        if (shell.Length > 0 && !HasProgram(shell))
            said.Append($"useradd: Warning: missing or non-executable shell '{shell}'\n");

        if (ownGroup) machine.SaveGroup(new(name, gid, []));
        var account = new RhcsaUser(name, uid, gid, comment, home, shell);
        machine.SaveUser(account);
        var hash = given.GetValueOrDefault('p') ?? "!";
        var entry = machine.NewShadow(name, hash, system) with { Expire = expire, Inactive = inactive < 0 ? null : inactive };
        foreach (var (option, value) in options)
            if (option == 'K' && value.Split('=', 2) is [var key, var set] && int.TryParse(set, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                entry = key switch { "PASS_MAX_DAYS" => entry with { Max = number }, "PASS_MIN_DAYS" => entry with { Min = number }, "PASS_WARN_AGE" => entry with { Warn = number }, _ => entry };
        machine.SaveShadow(entry);
        foreach (var each in joined)
            if (machine.FindGroup(each) is { } group && !group.Members.Contains(name)) machine.SaveGroup(group with { Members = [.. group.Members, name] });
        // Files left behind by an account that had this number belong to the new one.
        Reown(uid.ToString(CultureInfo.InvariantCulture), name);

        var create = given.ContainsKey('m') || !system && !given.ContainsKey('M') && machine.LoginDef("CREATE_HOME") != "no";
        if (create && !machine.MakeHome(account, given.GetValueOrDefault('k') ?? defaults["SKEL"]))
            said.Append($"useradd: warning: the home directory {home} already exists.\nuseradd: Not copying any file from skel directory into it.\n");
        if (!system && defaults["CREATE_MAIL_SPOOL"] == "yes") machine.MakeMailSpool(name);
        return new Result("", 0, said.ToString());
    }

    private Result ShowDefaults(Dictionary<string, string> defaults, Dictionary<char, string> given, List<string> operands, string user)
    {
        if (operands.Count > 0) return Fail("Usage: useradd [options] LOGIN", 2);
        var changes = new List<(string Key, string Value)>();
        foreach (var (letter, key) in new[] { ('b', "HOME"), ('g', "GROUP"), ('s', "SHELL"), ('f', "INACTIVE"), ('e', "EXPIRE") })
            if (given.TryGetValue(letter, out var value)) changes.Add((key, value));
        if (changes.Count == 0)
            return new Result($"GROUP={defaults["GROUP"]}\nGROUPS=\nHOME={defaults["HOME"]}\nINACTIVE={defaults["INACTIVE"]}\nEXPIRE={defaults["EXPIRE"]}\n"
                + $"SHELL={defaults["SHELL"]}\nSKEL={defaults["SKEL"]}\nUSRSKEL=/usr/etc/skel\nCREATE_MAIL_SPOOL={defaults["CREATE_MAIL_SPOOL"]}\nLOG_INIT=yes\n");
        if (NotRoot("useradd", user, "/etc/default/useradd") is { } no) return no;
        var lines = (machine.Files.GetValueOrDefault(SimMachine.UseraddDefaultsPath)?.Content ?? "").TrimEnd('\n').Split('\n').ToList();
        foreach (var (key, value) in changes)
        {
            var at = lines.FindIndex(l => l.StartsWith(key + "=", StringComparison.Ordinal));
            if (at >= 0) lines[at] = $"{key}={value}";
            else lines.Add($"{key}={value}");
        }
        machine.Put(SimMachine.UseraddDefaultsPath, string.Join('\n', lines) + "\n");
        return new Result("");
    }

    // Files are owned by name here, so a number or a new name is written into them.
    private void Reown(string from, string to)
    {
        foreach (var file in machine.Files.Values)
            if (file.Owner == from) file.Owner = to;
    }

    // The files of an account outside its home folder go back to the bare number the account had.
    private void LeaveFiles(string owner, int uid, string home)
    {
        foreach (var (path, file) in machine.Files)
            if (file.Owner == owner && path != home && path != $"/var/spool/mail/{owner}" && !path.StartsWith(home + "/", StringComparison.Ordinal)) file.Owner = uid.ToString(CultureInfo.InvariantCulture);
    }

    private void Regroup(string from, string to)
    {
        foreach (var file in machine.Files.Values)
            if (file.Group == from) file.Group = to;
    }

    // Whether someone is logged in as this user, in the sessions below the one typing.
    private bool HasSession(string name) => name == User || name == SimMachine.Learner || _logins.Any(l => ReferenceEquals(l.Machine, machine) && (l.User ?? SimMachine.Learner) == name);

    private Result RhUserMod(List<string> args, string user)
    {
        const string usage = "usermod [options] LOGIN";
        var (options, operands, error) = GetOpts(args, "abmoLUr", "cdefgGlpsu",
            ("append", 'a'), ("comment", 'c'), ("home", 'd'), ("move-home", 'm'), ("expiredate", 'e'), ("inactive", 'f'), ("gid", 'g'), ("groups", 'G'), ("login", 'l'),
            ("password", 'p'), ("shell", 's'), ("uid", 'u'), ("lock", 'L'), ("unlock", 'U'), ("non-unique", 'o'), ("remove", 'r'));
        if (error is not null) return BadUsage("usermod", error, usage);
        if (operands is not [var name]) return Fail($"Usage: {usage}", 2);
        if (machine.FindUser(name) is not { } account) return Fail($"usermod: user '{name}' does not exist", 6);
        if (options.Count == 0) return Fail($"usermod: no options\nUsage: {usage}", 2);
        var given = new Dictionary<char, string>();
        foreach (var (option, value) in options) given[option] = value;
        if ((given.ContainsKey('a') || given.ContainsKey('r')) && !given.ContainsKey('G'))
            return Fail($"usermod: -{(given.ContainsKey('a') ? 'a' : 'r')} flag is only allowed with the -G flag\nUsage: {usage}", 2);
        if (given.ContainsKey('m') && !given.ContainsKey('d')) return Fail($"usermod: -m flag is only allowed with the -d flag\nUsage: {usage}", 2);
        if (NotRoot("usermod", user) is { } no) return no;
        var entry = machine.FindShadow(name) ?? machine.NewShadow(name, "!");
        var (next, shadow) = (account, entry);
        var said = new StringBuilder();

        var groups = new List<string>();
        foreach (var part in (given.GetValueOrDefault('G') ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (machine.FindGroupOrId(part) is not { } found) return Fail($"usermod: group '{part}' does not exist", 6);
            groups.Add(found.Name);
        }
        if (given.TryGetValue('g', out var primary))
        {
            if (machine.FindGroupOrId(primary) is not { } found) return Fail($"usermod: group '{primary}' does not exist", 6);
            next = next with { Gid = found.Gid };
        }
        if (given.TryGetValue('l', out var login))
        {
            if (!ValidName(login)) return Fail($"usermod: invalid user name '{login}': use --badname to ignore", 3);
            if (machine.FindUser(login) is not null) return Fail($"usermod: user '{login}' already exists", 9);
            (next, shadow) = (next with { Name = login }, shadow with { Name = login });
        }
        if (given.TryGetValue('u', out var number))
        {
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var uid)) return Fail($"usermod: invalid user ID '{number}'", 3);
            if (uid != account.Uid && !given.ContainsKey('o') && machine.RhcsaUsers().Any(u => u.Uid == uid)) return Fail($"usermod: UID '{uid}' already exists", 4);
            next = next with { Uid = uid };
        }
        if (given.TryGetValue('e', out var expires))
        {
            if (!ReadDay(expires, out var day)) return Fail($"usermod: invalid date '{expires}'", 3);
            shadow = shadow with { Expire = day };
        }
        if (given.TryGetValue('f', out var inactive))
        {
            if (!int.TryParse(inactive, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var days)) return Fail($"usermod: invalid numeric argument '{inactive}'", 3);
            shadow = shadow with { Inactive = days < 0 ? null : days };
        }
        if (given.TryGetValue('s', out var shell))
        {
            next = next with { Shell = shell };
            if (shell.Length > 0 && !HasProgram(shell))
                said.Append($"usermod: Warning: missing or non-executable shell '{shell}'\n");
        }
        if (given.TryGetValue('c', out var comment))
        {
            if (comment.Contains(':') || comment.Contains('\n')) return Fail($"usermod: invalid comment '{comment}'", 3);
            next = next with { Gecos = comment };
        }
        if (given.TryGetValue('d', out var home))
        {
            if (!home.StartsWith('/')) return Fail($"usermod: invalid home directory '{home}'", 3);
            next = next with { Home = home };
        }
        if (given.TryGetValue('p', out var hash)) shadow = shadow with { Hash = hash, Changed = machine.Today };
        if (given.ContainsKey('L') && !shadow.Hash.StartsWith('!')) shadow = shadow with { Hash = "!" + shadow.Hash };
        if (given.ContainsKey('U') && shadow.Hash.StartsWith('!'))
        {
            if (shadow.Hash.TrimStart('!').Length == 0)
                return new Result("", 0, "usermod: unlocking the user's password would result in a passwordless account.\nYou should set a password with usermod -p to unlock this user's password.\n");
            shadow = shadow with { Hash = shadow.Hash[1..] };
        }
        if ((given.ContainsKey('l') || given.ContainsKey('u') || given.ContainsKey('d')) && HasSession(name))
            return Fail($"usermod: user {name} is currently used by process 1204", 8);
        if (next == account && shadow == entry && !given.ContainsKey('G') && !given.ContainsKey('L')) return new Result("usermod: no changes\n", 0, said.ToString());

        if (next != account) machine.SaveUser(next, name);
        if (shadow != entry) machine.SaveShadow(shadow, name);
        if (next.Name != name)
        {
            foreach (var group in machine.RhcsaGroups().Where(g => g.Members.Contains(name)).ToList())
                machine.SaveGroup(group with { Members = [.. group.Members.Select(m => m == name ? next.Name : m)] });
            Reown(name, next.Name);
            // The mailbox takes the new name too. The home folder does not.
            if (machine.Files.Remove("/var/spool/mail/" + name, out var box)) machine.Files["/var/spool/mail/" + next.Name] = box;
        }
        if (next.Uid != account.Uid)
        {
            // Only the home folder and the mailbox follow to the new number. Files elsewhere keep the old one, until chown.
            LeaveFiles(next.Name, account.Uid, account.Home);
            Reown(next.Uid.ToString(CultureInfo.InvariantCulture), next.Name);
        }
        if (given.ContainsKey('G'))
            foreach (var group in machine.RhcsaGroups())
            {
                var member = group.Members.Contains(next.Name);
                var named = groups.Contains(group.Name);
                // -a adds, -r takes away, and -G alone leaves the user in the named groups and no others.
                var wanted = given.ContainsKey('a') ? member || named : given.ContainsKey('r') ? member && !named : named;
                if (wanted == member) continue;
                machine.SaveGroup(group with { Members = wanted ? [.. group.Members, next.Name] : [.. group.Members.Where(m => m != next.Name)] });
            }
        if (given.ContainsKey('d') && given.ContainsKey('m') && account.Home != next.Home && machine.Files.ContainsKey(account.Home) && !machine.Files.ContainsKey(next.Home))
        {
            machine.MakeFolders(Parent(next.Home.TrimEnd('/')));
            foreach (var path in machine.Files.Keys.Where(k => k == account.Home || k.StartsWith(account.Home + "/", StringComparison.Ordinal)).ToList())
            {
                var moved = machine.Files[path];
                machine.Files.Remove(path);
                machine.Files[next.Home.TrimEnd('/') + path[account.Home.Length..]] = moved;
            }
        }
        if (next.Gid != account.Gid && machine.RhcsaGroups() is var all)
        {
            var (from, to) = (all.FirstOrDefault(g => g.Gid == account.Gid)?.Name, all.FirstOrDefault(g => g.Gid == next.Gid)?.Name);
            foreach (var (path, file) in machine.Files)
                if (to is not null && file.Group == from && file.Owner == next.Name && path.StartsWith(next.Home + "/", StringComparison.Ordinal) || path == next.Home && to is not null)
                    file.Group = to;
        }
        return new Result("", 0, said.ToString());
    }

    private Result RhUserDel(List<string> args, string user)
    {
        const string usage = "userdel [options] LOGIN";
        var (options, operands, error) = GetOpts(args, "rfZ", "", ("remove", 'r'), ("force", 'f'));
        if (error is not null) return BadUsage("userdel", error, usage);
        if (operands is not [var name]) return Fail($"Usage: {usage}", 2);
        if (NotRoot("userdel", user) is { } no) return no;
        if (machine.FindUser(name) is not { } account) return Fail($"userdel: user '{name}' does not exist", 6);
        var force = options.Any(o => o.Option == 'f');
        if (HasSession(name) && !force) return Fail($"userdel: user {name} is currently used by process 1204", 8);
        var said = new StringBuilder();
        var code = 0;

        machine.RemoveUserLines(name);
        foreach (var group in machine.RhcsaGroups().Where(g => g.Members.Contains(name)).ToList())
            machine.SaveGroup(group with { Members = [.. group.Members.Where(m => m != name)] });
        var gone = "";
        if (machine.FindGroup(name) is { } own && own.Gid == account.Gid)
        {
            if (own.Members.Count > 0 || machine.RhcsaUsers().Any(u => u.Gid == own.Gid))
                said.Append($"userdel: group {name} not removed because it has other members.\n");
            else
            {
                machine.RemoveGroupLines(name);
                gone = name;
            }
        }
        if (options.Any(o => o.Option == 'r'))
        {
            var spool = "/var/spool/mail/" + name;
            if (!machine.Files.Remove(spool)) said.Append($"userdel: {name} mail spool ({spool}) not found\n");
            if (!machine.Files.TryGetValue(account.Home, out var home)) said.Append($"userdel: {name} home directory ({account.Home}) not found\n");
            else if (home.Owner != name && !force)
            {
                said.Append($"userdel: {account.Home} not owned by {name}, not removing\n");
                code = 12;
            }
            else
                foreach (var path in machine.Files.Keys.Where(k => k == account.Home || k.StartsWith(account.Home + "/", StringComparison.Ordinal)).ToList())
                    machine.Files.Remove(path);
        }
        Reown(name, account.Uid.ToString(CultureInfo.InvariantCulture));
        if (gone.Length > 0) Regroup(gone, account.Gid.ToString(CultureInfo.InvariantCulture));
        return new Result("", code, said.ToString());
    }

    private Result RhGroupAdd(List<string> args, string user)
    {
        const string usage = "groupadd [options] GROUP";
        var (options, operands, error) = GetOpts(args, "forF", "gKpU", ("force", 'f'), ("gid", 'g'), ("non-unique", 'o'), ("system", 'r'), ("users", 'U'));
        if (error is not null) return BadUsage("groupadd", error, usage);
        if (operands is not [var name]) return Fail($"Usage: {usage}", 2);
        if (NotRoot("groupadd", user, "/etc/group") is { } no) return no;
        var given = new Dictionary<char, string>();
        foreach (var (option, value) in options) given[option] = value;
        if (!ValidName(name)) return Fail($"groupadd: '{name}' is not a valid group name", 3);
        if (machine.FindGroup(name) is not null) return given.ContainsKey('f') ? new Result("") : Fail($"groupadd: group '{name}' already exists", 9);
        var taken = machine.RhcsaGroups().Select(g => g.Gid).ToList();
        int gid;
        if (given.TryGetValue('g', out var asked))
        {
            if (!int.TryParse(asked, NumberStyles.None, CultureInfo.InvariantCulture, out gid)) return Fail($"groupadd: invalid group ID '{asked}'", 3);
            if (taken.Contains(gid) && !given.ContainsKey('o'))
            {
                if (!given.ContainsKey('f')) return Fail($"groupadd: GID '{gid}' already exists", 4);
                gid = machine.NextId(given.ContainsKey('r'), taken, "GID");
            }
        }
        else gid = machine.NextId(given.ContainsKey('r'), taken, "GID");
        var members = (given.GetValueOrDefault('U') ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (members.FirstOrDefault(m => machine.FindUser(m) is null) is { } unknown) return Fail($"groupadd: user '{unknown}' does not exist", 6);
        machine.SaveGroup(new(name, gid, members));
        Regroup(gid.ToString(CultureInfo.InvariantCulture), name);
        return new Result("");
    }

    private Result RhGroupMod(List<string> args, string user)
    {
        const string usage = "groupmod [options] GROUP";
        var (options, operands, error) = GetOpts(args, "ao", "gnpU", ("append", 'a'), ("gid", 'g'), ("new-name", 'n'), ("non-unique", 'o'), ("users", 'U'));
        if (error is not null) return BadUsage("groupmod", error, usage);
        if (operands is not [var name] || options.Count == 0) return Fail($"Usage: {usage}", 2);
        if (NotRoot("groupmod", user, "/etc/group") is { } no) return no;
        var given = new Dictionary<char, string>();
        foreach (var (option, value) in options) given[option] = value;
        if (machine.FindGroup(name) is not { } group) return Fail($"groupmod: group '{name}' does not exist", 6);
        var next = group;
        if (given.TryGetValue('g', out var asked))
        {
            if (!int.TryParse(asked, NumberStyles.None, CultureInfo.InvariantCulture, out var gid)) return Fail($"groupmod: invalid group ID '{asked}'", 3);
            if (gid != group.Gid && !given.ContainsKey('o') && machine.RhcsaGroups().Any(g => g.Gid == gid)) return Fail($"groupmod: GID '{gid}' already exists", 4);
            next = next with { Gid = gid };
        }
        if (given.TryGetValue('n', out var renamed) && renamed != name)
        {
            if (!ValidName(renamed)) return Fail($"groupmod: invalid group name '{renamed}'", 3);
            if (machine.FindGroup(renamed) is not null) return Fail($"groupmod: group '{renamed}' already exists", 9);
            next = next with { Name = renamed };
        }
        if (given.TryGetValue('U', out var list))
        {
            var members = list.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (members.FirstOrDefault(m => machine.FindUser(m) is null) is { } unknown) return Fail($"groupmod: user '{unknown}' does not exist", 6);
            next = next with { Members = given.ContainsKey('a') ? [.. group.Members.Union(members)] : members };
        }
        machine.SaveGroup(next, name);
        if (next.Gid != group.Gid)
            foreach (var account in machine.RhcsaUsers().Where(u => u.Gid == group.Gid).ToList()) machine.SaveUser(account with { Gid = next.Gid });
        if (next.Name != name) Regroup(name, next.Name);
        if (next.Gid != group.Gid)
        {
            // A group's files are not looked for at all: each keeps the old number.
            Regroup(next.Name, group.Gid.ToString(CultureInfo.InvariantCulture));
            Regroup(next.Gid.ToString(CultureInfo.InvariantCulture), next.Name);
        }
        return new Result("");
    }

    private Result RhGroupDel(List<string> args, string user)
    {
        var (options, operands, error) = GetOpts(args, "f", "", ("force", 'f'));
        if (error is not null) return BadUsage("groupdel", error, "groupdel [options] GROUP");
        if (operands is not [var name]) return Fail("Usage: groupdel [options] GROUP", 2);
        if (NotRoot("groupdel", user, "/etc/group") is { } no) return no;
        if (machine.FindGroup(name) is not { } group) return Fail($"groupdel: group '{name}' does not exist", 6);
        if (options.Count == 0 && machine.RhcsaUsers().FirstOrDefault(u => u.Gid == group.Gid) is { } owner)
            return Fail($"groupdel: cannot remove the primary group of user '{owner.Name}'", 8);
        machine.RemoveGroupLines(name);
        Regroup(name, group.Gid.ToString(CultureInfo.InvariantCulture));
        return new Result("");
    }

    private Result RhGpasswd(List<string> args, string user)
    {
        const string usage = "gpasswd [option] GROUP";
        var (options, operands, error) = GetOpts(args, "rR", "adMA", ("add", 'a'), ("delete", 'd'), ("members", 'M'), ("administrators", 'A'), ("delete-password", 'r'), ("restrict", 'R'));
        if (error is not null) return BadUsage("gpasswd", error, usage);
        if (operands is not [var name] || options.Count == 0 || options.Count > 1 && options.Any(o => o.Option is not ('M' or 'A')))
            return Fail($"Usage: {usage}\n(to set a group password is not something the simulated server does)", 2);
        if (user != "root") return Fail("gpasswd: Permission denied.");
        if (machine.FindGroup(name) is not { } group) return Fail($"gpasswd: group '{name}' does not exist in /etc/group", 3);
        var said = new StringBuilder();
        foreach (var (option, value) in options)
        {
            group = machine.FindGroup(name)!;
            var list = value.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (option is 'r' or 'R') return Fail("gpasswd: the simulated server does not have group passwords");
            if (list.FirstOrDefault(m => machine.FindUser(m) is null) is { } unknown) return Fail($"gpasswd: user '{unknown}' does not exist", 3);
            if (option == 'a')
            {
                said.Append($"Adding user {value} to group {name}\n");
                if (!group.Members.Contains(value)) machine.SaveGroup(group with { Members = [.. group.Members, value] });
            }
            else if (option == 'd')
            {
                said.Append($"Removing user {value} from group {name}\n");
                if (!group.Members.Contains(value)) return new Result(said.ToString(), 3, $"gpasswd: user '{value}' is not a member of '{name}'\n");
                machine.SaveGroup(group with { Members = [.. group.Members.Where(m => m != value)] });
            }
            else if (option == 'M') machine.SaveGroup(group with { Members = list });
        }
        return new Result(said.ToString());
    }

    private Result RhGroupMems(List<string> args, string user)
    {
        const string usage = "groupmems [options] [action]";
        var (options, operands, error) = GetOpts(args, "lp", "adg", ("add", 'a'), ("delete", 'd'), ("group", 'g'), ("list", 'l'), ("purge", 'p'));
        if (error is not null) return BadUsage("groupmems", error, usage);
        var target = options.LastOrDefault(o => o.Option == 'g').Value;
        var action = options.FirstOrDefault(o => o.Option != 'g');
        if (operands.Count > 0 || action == default || target is null) return Fail($"Usage: {usage}", 2);
        if (machine.FindGroup(target) is not { } group) return Fail($"groupmems: group '{target}' does not exist in /etc/group", 6);
        if (action.Option == 'l') return new Result(group.Members.Count == 0 ? "" : string.Concat(group.Members.Select(m => m + " ")) + "\n");
        if (user != "root") return Fail("groupmems: Permission denied.");
        if (action.Option == 'p') machine.SaveGroup(group with { Members = [] });
        else if (action.Option == 'a')
        {
            if (machine.FindUser(action.Value) is null) return Fail($"groupmems: user '{action.Value}' does not exist", 6);
            if (group.Members.Contains(action.Value)) return Fail($"groupmems: user '{action.Value}' is already a member of '{target}'", 7);
            machine.SaveGroup(group with { Members = [.. group.Members, action.Value] });
        }
        else
        {
            if (!group.Members.Contains(action.Value)) return Fail($"groupmems: user '{action.Value}' is not a member of '{target}'", 8);
            machine.SaveGroup(group with { Members = [.. group.Members.Where(m => m != action.Value)] });
        }
        return new Result("");
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_.][A-Za-z0-9_.-]{0,31}\$?\z")] private static partial Regex AccountNamePattern();
    [GeneratedRegex(@"\A(\d{4})-(\d{1,2})-(\d{1,2})\z")] private static partial Regex IsoDate();
    [GeneratedRegex(@"\A(\d{1,4})/(\d{1,2})/(\d{1,4})\z")] private static partial Regex SlashDate();
    [GeneratedRegex(@"\A([+-]?\d+)\s*(day|week|month|year)s?\z")] private static partial Regex RelativeDate();
}
