using System.Globalization;
using System.Text;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>userdel on the Ubuntu server.</summary>
public sealed partial class SimCommands
{
    private Result UserDel(List<string> args, string user)
    {
        var removeHome = false;
        var names = new List<string>();
        foreach (var arg in args)
        {
            if (arg.Length < 2 || arg[0] != '-') names.Add(arg);
            else if (arg == "--remove") removeHome = true;
            else if (arg == "--force") { }
            else if (arg[1..].All(letter => letter is 'r' or 'f')) removeHome |= arg.Contains('r', StringComparison.Ordinal);
            else return Fail($"userdel: invalid option -- '{arg.TrimStart('-')}'\nUsage: userdel [options] LOGIN", 2);
        }
        if (names is not [var name]) return Fail("Usage: userdel [options] LOGIN", 2);
        if (user != "root") return Fail("userdel: Permission denied.\nuserdel: cannot lock /etc/passwd; try again later.");
        if (!machine.UserExists(name)) return Fail($"userdel: user '{name}' does not exist", 6);
        if (Processes("root").FirstOrDefault(p => p.User == name) is { } running)
            return Fail($"userdel: user {name} is currently used by process {running.Pid}", 8);
        if (name is "nobody" or LabService.User or BackupJob.User) return Fail($"userdel: the simulated server keeps the account {name}");

        var said = new StringBuilder();
        lock (machine.Gate)
        {
            var uid = Id(name).ToString(CultureInfo.InvariantCulture);
            var home = HomeFor(name);
            var primary = machine.PrimaryGroup(name);
            var held = machine.Groups.GetValueOrDefault(name)?.ToList() ?? [];
            // The group made with the user goes too, unless it is not theirs alone.
            var others = machine.Groups.Any(g => g.Key != name && g.Value.Contains(name)) || machine.PrimaryGroups.Any(g => g.Key != name && g.Value == name);
            var keepOwn = primary != name || others;
            if (primary != name) said.Append($"userdel: group {name} not removed because it is not the primary group of user {name}.\n");
            else if (others) said.Append($"userdel: group {name} not removed because it has other members.\n");

            machine.Groups.Remove(name);
            machine.PrimaryGroups.Remove(name);
            machine.UserShells.Remove(name);
            machine.LockedUsers.Remove(name);
            machine.ExpiredUsers.Remove(name);
            machine.AccountExpiry.Remove(name);
            if (keepOwn) machine.NamedGroups.Add(name);
            else machine.NamedGroups.Remove(name);
            foreach (var group in held.Where(g => g != name && !machine.GroupExists(g))) machine.NamedGroups.Add(group);

            if (removeHome)
            {
                said.Append($"userdel: {name} mail spool (/var/mail/{name}) not found\n");
                if (!machine.Files.ContainsKey(home)) said.Append($"userdel: {name} home directory ({home}) not found\n");
                else
                    foreach (var path in machine.Files.Keys.Where(k => k == home || k.StartsWith(home + "/", StringComparison.Ordinal)).ToList())
                        machine.Files.Remove(path);
            }
            // What the user still owns is left with a bare number, as nothing gives it a name any more.
            foreach (var file in machine.Files.Values)
            {
                if (file.Owner == name) file.Owner = uid;
                if (!keepOwn && file.Group == name) file.Group = uid;
            }
        }
        return new Result("", 0, said.ToString());
    }
}
