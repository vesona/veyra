using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>An account inside a container. It is not an account of the server, though a number may belong to both.</summary>
internal sealed record ContainerUser(int Id, int Group, string Home);

/// <summary>
/// What a machine has when it stands for the inside of a container: the files, accounts and programs of its image, and
/// nothing of the server around it.
/// </summary>
internal sealed class ContainerInside
{
    public required ContainerImage Image { get; init; }
    /// <summary>The container itself, or nothing while an image is being built.</summary>
    public Container? Container { get; init; }
    public Dictionary<string, ContainerUser> Users { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> GroupIds { get; } = new(StringComparer.Ordinal);
    /// <summary>The further groups of an account, besides its first one.</summary>
    public Dictionary<string, HashSet<string>> MoreGroups { get; } = new(StringComparer.Ordinal);
    public List<ContainerMount> Mounts { get; init; } = [];
    /// <summary>Set by a program that goes on running, such as a web server: what it serves.</summary>
    public string Serves { get; set; } = "";
    /// <summary>Whether such a program may start here. It may not while an image is built, or beside the main one.</summary>
    public bool MayServe { get; init; }

    // ---- accounts ----------------------------------------------------------------------------

    // A number that belongs to nobody is a user too: "USER 1000" needs no account.
    public bool HasUser(string name) => Users.ContainsKey(name) || IsNumber(name);
    public bool HasGroup(string name) => GroupIds.ContainsKey(name) || IsNumber(name);
    public int UserId(string name) => Users.TryGetValue(name, out var user) ? user.Id : Number(name);
    public int GroupId(string name) => GroupIds.TryGetValue(name, out var id) ? id : Number(name);
    public string UserName(int id) => Users.FirstOrDefault(u => u.Value.Id == id).Key ?? id.ToString(CultureInfo.InvariantCulture);
    public string GroupName(int id) => GroupIds.FirstOrDefault(g => g.Value == id).Key ?? id.ToString(CultureInfo.InvariantCulture);
    /// <summary>A name or a number, as the name that has it.</summary>
    public string UserNamed(string given) => IsNumber(given) ? UserName(Number(given)) : given;
    public string GroupNamed(string given) => IsNumber(given) ? GroupName(Number(given)) : given;
    public string FirstGroup(string user) => _group is { } asked && asked.User == user ? asked.Group : Users.TryGetValue(user, out var known) ? GroupName(known.Group) : "root";
    public IEnumerable<string> GroupsOf(string user) => new[] { FirstGroup(user) }.Concat(MoreGroups.GetValueOrDefault(user)?.Where(g => g != FirstGroup(user)) ?? []);
    public string HomeOf(string user) => Users.TryGetValue(user, out var known) ? known.Home : "/";

    // "USER name:group" gives the program another first group than the account has.
    private (string User, string Group)? _group;
    public void RunAs(string user, string group) => _group = (user, group);

    private static bool IsNumber(string name) => name.Length > 0 && name.All(char.IsAsciiDigit);
    private static int Number(string name) => int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 65534;

    // ---- folders and programs ------------------------------------------------------------------

    public static bool Under(string path, string folder) => path == folder || folder == "/" || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    public ContainerMount? MountOf(string path) => Mounts.Where(m => Under(path, m.Target)).MaxBy(m => m.Target.Length);
    public bool ReadOnly(string path) => MountOf(path) is { ReadOnly: true };

    /// <summary>What the shell says about a command the image has not. Debian's sh and Alpine's say it differently.</summary>
    public string NotFound(string name) => $"sh: {(Image.Alpine ? "line 0" : "1")}: {name}: not found\n";

    public bool HasProgram(SimMachine inside, string name)
    {
        name = name[(name.LastIndexOf('/') + 1)..];
        return Everywhere.Contains(name) || (Image.Alpine ? OnlyAlpine : OnlyDebian).Contains(name)
            || Image.Kind switch
            {
                "python" => name is "python" or "python3" or "pip" or "pip3" || !Image.Alpine && !Image.Slim && name is "curl" or "wget" or "git" or "ps",
                "nginx" => name is "nginx" or "curl" or "docker-entrypoint.sh",
                "postgres" => name is "postgres" or "gosu" or "docker-entrypoint.sh" || Postgres.Contains(name),
                "hello" => name is "hello",
                _ => false,
            }
            || ProgramFolders.Any(f => inside.Files.TryGetValue(f + name, out var file) && !file.IsDirectory && (file.Mode & 0b001_001_001) != 0);
    }

    /// <summary>A name that some virtual environment has. Whether PATH leads there is seen when it is run.</summary>
    public static bool InSomeVenv(SimMachine inside, string name) =>
        inside.Files.Keys.Any(f => f.EndsWith("/pyvenv.cfg", StringComparison.Ordinal) && inside.Files.ContainsKey($"{f[..^"/pyvenv.cfg".Length]}/bin/{name}"));

    public static readonly string[] ProgramFolders = ["/usr/local/bin/", "/usr/bin/", "/bin/", "/usr/local/sbin/", "/usr/sbin/", "/sbin/"];

    public static readonly HashSet<string> Postgres = new(StringComparer.Ordinal) { "psql", "pg_dump", "pg_restore", "pg_isready", "createdb", "dropdb" };

    private static readonly HashSet<string> Everywhere = new(StringComparer.Ordinal)
    {
        "[", ":", "addgroup", "adduser", "awk", "basename", "break", "cat", "cd", "chgrp", "chmod", "chown", "cmp", "command", "continue", "cp", "cut", "date", "df", "diff", "dirname",
        "du", "echo", "env", "exit", "export", "expr", "false", "find", "getent", "grep", "groups", "gunzip", "gzip", "head", "hostname", "id", "install", "kill", "ln", "ls", "md5sum", "mkdir",
        "mktemp", "mv", "nl", "paste", "printenv", "printf", "pwd", "read", "readlink", "realpath", "rm", "rmdir", "sed", "seq", "set", "sh", "sha256sum", "sleep", "sort", "stat", "su", "tac",
        "tail", "tar", "tee", "test", "touch", "tr", "true", "truncate", "type", "uname", "uniq", "unset", "wc", "whoami", "xargs",
    };
    private static readonly HashSet<string> OnlyDebian = new(StringComparer.Ordinal) { "apt", "apt-get", "bash", "groupadd", "useradd", "userdel", "usermod", "gpasswd" };
    private static readonly HashSet<string> OnlyAlpine = new(StringComparer.Ordinal) { "apk", "ash", "less", "nc", "ping", "ps", "vi", "wget" };
}

public sealed partial class SimMachine
{
    /// <summary>Set when this machine is the inside of a container.</summary>
    internal ContainerInside? Inside { get; init; }
}
