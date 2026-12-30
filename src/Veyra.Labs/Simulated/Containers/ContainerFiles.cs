using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The files a container sees: the layers of its image, then what it changed itself, then what is mounted over them.
/// All of it lies in files of the simulated server under /var/lib/docker, so it is saved with the server.
/// </summary>
public sealed partial class SimCommands
{
    private const string LayerFolder = DockerFolder + "overlay2/", VolumeFolder = DockerFolder + "volumes/";
    // Stands in a layer for a file of a layer below that was deleted, as in a real image.
    private const string Whiteout = ".wh.";

    private static string DiffOf(string layer) => LayerFolder + layer + "/diff";
    private static string AccountsOf(string layer) => LayerFolder + layer + "/accounts";

    /// <summary>The inside of one container, open for a moment. Keep puts what changed back where it lies.</summary>
    private sealed class OpenBox(SimCommands server, SimMachine inside, string layer)
    {
        private readonly Dictionary<string, SimFile> _before = inside.Files.ToDictionary(f => f.Key, f => CopyOf(f.Value), StringComparer.Ordinal);

        public ContainerInside Inside => inside.Inside!;
        public SimMachine Machine => inside;

        /// <summary>A shell in the container, with these settings.</summary>
        public SimCommands Shell(string workDir, IEnumerable<string> env)
        {
            var shell = new SimCommands(inside) { Interactive = false, Cwd = workDir, Spent = server.Spent, Nesting = 1, Server = server };
            var pairs = env.Select(e => e.Split('=', 2)).Where(e => e.Length == 2).Select(e => KeyValuePair.Create(e[0], e[1])).ToList();
            shell.SetVariables(pairs, pairs.Select(p => p.Key));
            return shell;
        }

        /// <summary>Keeps what was changed: in the volume or folder it lies in, or else in the container's own layer.</summary>
        public void Keep()
        {
            foreach (var (path, file) in inside.Files)
                if (!_before.TryGetValue(path, out var old) || !Same(old, file)) server.KeepFromBox(Inside, inside, layer, path, file);
            // Of a folder that is gone, only the folder itself is noted, unless it lies on a mount.
            foreach (var path in _before.Keys.Where(p => !inside.Files.ContainsKey(p) && (Inside.MountOf(p) is not null || inside.Files.ContainsKey(Parent(p))))) server.KeepFromBox(Inside, inside, layer, path, null);
            server.KeepAccounts(Inside, layer);
        }

        private static bool Same(SimFile a, SimFile b) => a.Content == b.Content && a.Owner == b.Owner && a.Group == b.Group && a.Mode == b.Mode
            && a.IsDirectory == b.IsDirectory && a.Link == b.Link && a.Size == b.Size;
    }

    /// <summary>For a shell inside a container: the server's own shell, which knows the networks and the other containers.</summary>
    private SimCommands? Server { get; init; }

    private static SimFile CopyOf(SimFile f) => new()
        { Content = f.Content, Owner = f.Owner, Group = f.Group, Mode = f.Mode, IsDirectory = f.IsDirectory, Link = f.Link, Modified = f.Modified, Size = f.Size };

    private OpenBox Open(Container c, bool mayServe = false)
    {
        var image = ImageOf(c);
        var inside = InsideMachine(new() { Image = image, Container = c, Mounts = c.Mounts, MayServe = mayServe }, c.Short, [.. image.Layers, c.Id]);
        foreach (var mount in c.Mounts.OrderBy(m => m.Target.Length)) MountInto(inside, mount);
        return new(this, inside, c.Id);
    }

    /// <summary>Opens an image that is being built. What changes becomes its next layer.</summary>
    private OpenBox Open(ContainerImage image, string nextLayer) => new(this, InsideMachine(new() { Image = image }, "buildkitsandbox", image.Layers), nextLayer);

    private SimMachine InsideMachine(ContainerInside place, string name, IEnumerable<string> layers)
    {
        var inside = new SimMachine(machine.Clock) { Inside = place };
        inside.NameContainer(name);
        inside.Files.Clear();
        inside.Groups.Clear();
        StartWith(inside, place);
        foreach (var layer in layers)
        {
            var from = DiffOf(layer);
            foreach (var (path, file) in machine.Files.Where(f => f.Key.StartsWith(from + "/", StringComparison.Ordinal)).OrderBy(f => f.Key.Length).ToList())
            {
                var at = path[from.Length..];
                if (NameOf(at).StartsWith(Whiteout, StringComparison.Ordinal)) RemoveTree(inside, Parent(at).TrimEnd('/') + "/" + NameOf(at)[Whiteout.Length..]);
                else inside.Files[at] = CopyOf(file);
            }
            if (machine.Files.TryGetValue(AccountsOf(layer), out var accounts)) ReadAccounts(place, accounts.Content);
        }
        WriteAccountFiles(inside);
        inside.Put("/etc/hostname", name + "\n");
        inside.Put("/etc/hosts", "127.0.0.1\tlocalhost\n");
        return inside;
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static void RemoveTree(SimMachine at, string path)
    {
        foreach (var inside in at.Files.Keys.Where(k => ContainerInside.Under(k, path)).ToList()) at.Files.Remove(inside);
    }

    private static readonly string[] FirstFolders =
    [
        "/", "/bin", "/dev", "/etc", "/home", "/lib", "/media", "/mnt", "/opt", "/proc", "/root", "/run", "/sbin", "/srv", "/sys", "/tmp", "/usr", "/usr/bin", "/usr/local",
        "/usr/local/bin", "/usr/local/lib", "/usr/sbin", "/usr/share", "/var", "/var/cache", "/var/lib", "/var/log", "/var/tmp",
    ];

    // The files and accounts an image of this kind starts with. Only what somebody may look for is there.
    private static void StartWith(SimMachine inside, ContainerInside place)
    {
        var image = place.Image;
        // An image from the registry is a few weeks old.
        var made = image.Created == default ? inside.Now.AddDays(-21) : image.Created;
        foreach (var folder in FirstFolders) Folder(folder, "root", folder is "/tmp" or "/var/tmp" ? "1777" : folder == "/root" ? "700" : "755");
        Account("root", 0, "/root");
        Account("www-data", image.Alpine ? 82 : 33, "/var/www");
        place.GroupIds["nogroup"] = image.Alpine ? 65533 : 65534;
        place.Users["nobody"] = new(65534, 65534, image.Alpine ? "/" : "/nonexistent");
        inside.Put("/etc/os-release", image.Alpine
            ? "NAME=\"Alpine Linux\"\nID=alpine\nVERSION_ID=3.25.1\nPRETTY_NAME=\"Alpine Linux v3.25\"\nHOME_URL=\"https://alpinelinux.org/\"\n"
            : "PRETTY_NAME=\"Debian GNU/Linux 13 (trixie)\"\nNAME=\"Debian GNU/Linux\"\nVERSION_ID=\"13\"\nVERSION=\"13 (trixie)\"\nID=debian\n");
        if (image.Kind == "python") Folder(PythonFolder(image, "/usr/local"), "root", "755");
        else if (image.Kind == "nginx")
        {
            Account("nginx", 101, "/nonexistent");
            inside.Put("/etc/nginx/nginx.conf", NginxMain);
            inside.Put(NginxConfig, NginxDefault);
            inside.Put(NginxRoot + "/index.html", NginxWelcome);
            inside.Put(NginxRoot + "/50x.html", "<h1>An error occurred.</h1>\n");
        }
        else if (image.Kind == "postgres")
        {
            Account("postgres", image.Alpine ? 70 : 999, "/var/lib/postgresql");
            foreach (var folder in image.Volumes.Append("/var/lib/postgresql")) Folder(folder, "postgres", "1777");
            Folder("/docker-entrypoint-initdb.d", "root", "755");
        }

        void Folder(string path, string owner, string mode)
        {
            for (var at = path; at != "/" && !inside.Files.ContainsKey(at); at = Parent(at))
                inside.Files[at] = new SimFile { IsDirectory = true, Mode = SimMachine.Octal("755"), Modified = made };
            inside.Files[path] = new SimFile { IsDirectory = true, Owner = owner, Group = owner, Mode = SimMachine.Octal(mode), Modified = made };
        }

        void Account(string name, int id, string home)
        {
            place.Users[name] = new(id, id, home);
            place.GroupIds[name] = id;
        }
    }

    // ---- mounts ------------------------------------------------------------------------------

    private string SourceOf(ContainerMount mount) => mount.Kind == "volume" ? $"{VolumeFolder}{mount.Source}/_data" : Resolve(mount.Source, followLast: true);

    private static string TargetOf(ContainerMount mount) => mount.Target.Length > 1 ? mount.Target.TrimEnd('/') : mount.Target;

    private void MountInto(SimMachine inside, ContainerMount mount)
    {
        var (source, target) = (SourceOf(mount), TargetOf(mount));
        RemoveTree(inside, target);
        for (var at = Parent(target); at != "/"; at = Parent(at))
            if (!inside.Files.ContainsKey(at)) inside.Files[at] = new SimFile { IsDirectory = true, Mode = SimMachine.Octal("755"), Modified = machine.Now };
        foreach (var (path, file) in machine.Files.Where(f => ContainerInside.Under(f.Key, source)).ToList())
        {
            // Owners are numbers underneath. The same number may have one name on the server and another in the container.
            var seen = CopyOf(file);
            (seen.Owner, seen.Group) = (inside.Inside!.UserName(Id(file.Owner)), inside.Inside.GroupName(Id(file.Group)));
            inside.Files[target + path[source.Length..]] = seen;
        }
    }

    private string AccountWith(int id, IEnumerable<string> names) => names.FirstOrDefault(n => Id(n) == id) ?? id.ToString(CultureInfo.InvariantCulture);

    private void KeepFromBox(ContainerInside place, SimMachine inside, string layer, string path, SimFile? file)
    {
        // Docker writes these itself, for each container anew.
        if (path is "/etc/hostname" or "/etc/hosts" or "/etc/passwd" or "/etc/group") return;
        if (place.MountOf(path) is { } mount)
        {
            if (mount.ReadOnly) return;
            var at = SourceOf(mount) + path[TargetOf(mount).Length..];
            if (file is null) { machine.Files.Remove(at); return; }
            var kept = machine.Files[at] = CopyOf(file);
            (kept.Owner, kept.Group) = (AccountWith(place.UserId(file.Owner), AllAccounts()), AccountWith(place.GroupId(file.Group), AllGroups()));
        }
        else if (file is not null)
        {
            KeepParents(inside, layer, path);
            machine.Put(DiffOf(layer) + path, "");
            machine.Files[DiffOf(layer) + path] = CopyOf(file);
            machine.Files.Remove(DiffOf(layer) + Parent(path).TrimEnd('/') + "/" + Whiteout + NameOf(path));
        }
        else
        {
            KeepParents(inside, layer, path);
            RemoveTree(machine, DiffOf(layer) + path);
            machine.Put(DiffOf(layer) + Parent(path).TrimEnd('/') + "/" + Whiteout + NameOf(path), "");
        }
    }

    // The folders above a change come along with it, as they are.
    private void KeepParents(SimMachine inside, string layer, string path)
    {
        for (var at = Parent(path); at != "/"; at = Parent(at))
            if (!machine.Files.ContainsKey(DiffOf(layer) + at) && inside.Files.TryGetValue(at, out var folder)) machine.Files[DiffOf(layer) + at] = CopyOf(folder);
    }

    // ---- accounts ------------------------------------------------------------------------------

    private void KeepAccounts(ContainerInside place, string layer)
    {
        var text = string.Concat(place.GroupIds.Select(g => $"group {g.Key} {g.Value}\n"))
            + string.Concat(place.Users.Select(u => $"user {u.Key} {u.Value.Id} {u.Value.Group} {u.Value.Home}\n"))
            + string.Concat(place.MoreGroups.SelectMany(m => m.Value.Select(g => $"member {m.Key} {g}\n")));
        if (machine.Files.GetValueOrDefault(AccountsOf(layer))?.Content != text) machine.Put(AccountsOf(layer), text, "root", "root", "600");
    }

    private static void ReadAccounts(ContainerInside place, string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = line.Split(' ');
            if (part[0] == "group") place.GroupIds[part[1]] = int.Parse(part[2], CultureInfo.InvariantCulture);
            else if (part[0] == "user") place.Users[part[1]] = new(int.Parse(part[2], CultureInfo.InvariantCulture), int.Parse(part[3], CultureInfo.InvariantCulture), part[4]);
            else (place.MoreGroups.TryGetValue(part[1], out var more) ? more : place.MoreGroups[part[1]] = []).Add(part[2]);
        }
    }

    private static void WriteAccountFiles(SimMachine inside)
    {
        var place = inside.Inside!;
        inside.Put("/etc/passwd", string.Concat(place.Users.Select(u => $"{u.Key}:x:{u.Value.Id}:{u.Value.Group}::{u.Value.Home}:{(u.Value.Id is 0 or >= 1000 and < 65000 ? "/bin/sh" : place.Image.Alpine ? "/sbin/nologin" : "/usr/sbin/nologin")}\n")));
        inside.Put("/etc/group", string.Concat(place.GroupIds.Select(g => $"{g.Key}:x:{g.Value}:{string.Join(',', place.MoreGroups.Where(m => m.Value.Contains(g.Key)).Select(m => m.Key))}\n")));
    }
}
