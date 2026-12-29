using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// systemd-tmpfiles: the lines in tmpfiles.d that make folders, files and links again at every start. A line is a type,
/// a path, a mode, a user, a group, an age and an argument. Only what makes and removes things is here: nothing is aged.
/// </summary>
public sealed partial class SimMachine
{
    private static readonly string[] TmpfilesFolders = ["/etc/tmpfiles.d/", "/run/tmpfiles.d/", "/usr/lib/tmpfiles.d/"];

    private void SetUpTmpfiles()
    {
        MakeFolder("/etc/tmpfiles.d");
        Put("/usr/lib/tmpfiles.d/tmp.conf", "# Clear tmp directories separately, to make them easier to override\nq /tmp 1777 root root 10d\nq /var/tmp 1777 root root 30d\n");
    }

    /// <summary>The files read, one for each name: /etc before /run before /usr/lib.</summary>
    internal List<string> TmpfilesConfigs() => [.. TmpfilesFolders
        .SelectMany(folder => Files.Keys.Where(p => p.StartsWith(folder, StringComparison.Ordinal) && p.EndsWith(".conf", StringComparison.Ordinal) && p.IndexOf('/', folder.Length) < 0))
        .GroupBy(p => p[(p.LastIndexOf('/') + 1)..]).Select(g => g.First()).OrderBy(p => p[(p.LastIndexOf('/') + 1)..], StringComparer.Ordinal)];

    /// <summary>Does what the lines of these files say, and gives back what it had to complain of.</summary>
    internal List<string> ApplyTmpfiles(IEnumerable<string> configs, bool create, bool remove, bool boot)
    {
        var complaints = new List<string>();
        foreach (var config in configs)
        {
            var lines = Text(config).Split('\n');
            for (var n = 0; n < lines.Length; n++)
            {
                var words = lines[n].Split((char[])[' ', '\t'], 7, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0 || words[0][0] == '#') continue;
                void Complain(string why) => complaints.Add($"{config}:{n + 1}: {why}");
                string Field(int at, string otherwise) => words.Length > at && words[at] is not "-" ? words[at] : otherwise;
                var (type, flags) = (words[0][0], words[0][1..]);
                if (!"dDeqQfFwLrRzZvxXpmbcCtThHaA".Contains(type)) { Complain($"Unknown command type '{type}'."); continue; }
                if (words.Length < 2 || !words[1].StartsWith('/')) { Complain($"Path '{(words.Length < 2 ? "" : words[1])}' not absolute."); continue; }
                if (flags.Contains('!') && !boot) continue;
                var path = words[1].TrimEnd('/');
                var mode = Field(2, type is 'f' or 'F' ? "0644" : "0755").TrimStart('~', ':');
                if (!System.Text.RegularExpressions.Regex.IsMatch(mode, @"\A[0-7]{3,4}\z")) { Complain($"Invalid mode '{mode}'."); continue; }
                var (user, group) = (Field(3, "root"), Field(4, "root"));
                if (!UserExists(user)) { Complain($"Failed to resolve user '{user}': Unknown user"); continue; }
                if (FindGroup(group) is null) { Complain($"Failed to resolve group '{group}': Unknown group"); continue; }

                if (remove && type is 'r' or 'R' or 'D')
                    foreach (var old in Files.Keys.Where(p => (type != 'D' && p == path) || (type != 'r' && p.StartsWith(path + "/", StringComparison.Ordinal))).ToList()) Files.Remove(old);
                if (!create) continue;
                var argument = Field(6, "");
                switch (type)
                {
                    case 'd' or 'D' or 'q' or 'Q' or 'v' or 'e' or 'z' or 'Z':
                        if (!Files.ContainsKey(path))
                        {
                            if (type is 'e' or 'z' or 'Z') continue;
                            MakeFolder(path);
                        }
                        Settle(Files[path]);
                        if (type == 'Z') foreach (var file in Files.Where(f => f.Key.StartsWith(path + "/", StringComparison.Ordinal)).Select(f => f.Value).ToList()) Settle(file);
                        break;
                    case 'f' or 'F' or 'w':
                        var there = Files.ContainsKey(path);
                        if (type == 'w' && !there) continue;
                        if (type == 'w') Files[path].Content = (flags.Contains('+') ? Files[path].Content : "") + argument;
                        else
                        {
                            if (!there || type == 'F' || flags.Contains('+')) Put(path, argument);
                            Settle(Files[path]);
                        }
                        break;
                    case 'L':
                        if (Files.ContainsKey(path) && !flags.Contains('+')) continue;
                        Put(path, "");
                        Files[path].Link = argument;
                        break;
                }

                void Settle(SimFile file)
                {
                    (file.Owner, file.Group) = (user, group);
                    if (words.Length > 2 && words[2] != "-" || type is not ('e' or 'z' or 'Z')) file.Mode = Octal(mode);
                }
            }
        }
        return complaints;
    }

    private void BootTmpfiles()
    {
        foreach (var why in ApplyTmpfiles(TmpfilesConfigs(), create: true, remove: true, boot: true)) Log("systemd-tmpfiles", why);
    }
}

public sealed partial class SimCommands
{
    private Result SystemdTmpfiles(List<string> args, string user)
    {
        var named = args.Where(a => !a.StartsWith('-')).ToList();
        if (args.Contains("--cat-config") || args.Contains("--tldr"))
            return new Result(string.Join('\n', machine.TmpfilesConfigs().Where(p => named.Count == 0 || named.Any(n => p == n || p.EndsWith("/" + n, StringComparison.Ordinal))).Select(p => $"# {p}\n{machine.Text(p)}")));
        if (args.FirstOrDefault(a => a.StartsWith('-') && a is not ("--create" or "--remove" or "--clean" or "--boot")) is { } unknown)
            return Fail($"systemd-tmpfiles: unrecognized option '{unknown}'");
        if (!args.Any(a => a is "--create" or "--remove" or "--clean")) return Fail("You need to specify at least one of --clean, --create, --remove, or --purge.");
        if (user != "root") return Fail("Failed to open file system: Permission denied");
        var configs = new List<string>();
        foreach (var name in named)
        {
            var path = name.Contains('/') ? Full(name) : machine.TmpfilesConfigs().FirstOrDefault(p => p.EndsWith("/" + name, StringComparison.Ordinal));
            if (path is null || !machine.Files.ContainsKey(path)) return Fail($"Failed to open '{name}': No such file or directory");
            configs.Add(path);
        }
        var complaints = machine.ApplyTmpfiles(named.Count > 0 ? configs : machine.TmpfilesConfigs(), args.Contains("--create"), args.Contains("--remove"), args.Contains("--boot"));
        return new Result("", complaints.Count > 0 ? 65 : 0, Join(complaints));
    }
}
