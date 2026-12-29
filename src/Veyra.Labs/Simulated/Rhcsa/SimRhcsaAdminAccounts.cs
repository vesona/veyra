using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>One line of /etc/passwd.</summary>
internal sealed record RhcsaUser(string Name, int Uid, int Gid, string Gecos, string Home, string Shell)
{
    public string Line => $"{Name}:x:{Uid}:{Gid}:{Gecos}:{Home}:{Shell}";
}

/// <summary>One line of /etc/shadow. A missing number is an empty field.</summary>
internal sealed record RhcsaShadow(string Name, string Hash, int? Changed, int? Min, int? Max, int? Warn, int? Inactive, int? Expire)
{
    public string Line => $"{Name}:{Hash}:{Changed}:{Min}:{Max}:{Warn}:{Inactive}:{Expire}:";
}

/// <summary>One line of /etc/group.</summary>
internal sealed record RhcsaGroup(string Name, int Gid, List<string> Members)
{
    public string Line => $"{Name}:x:{Gid}:{string.Join(',', Members)}";
}

// Users, groups, password aging and sudo. /etc/passwd, /etc/shadow, /etc/group and /etc/gshadow are the accounts:
// nothing about them is kept anywhere else, so an editor, a command and a check all see the same.
public sealed partial class SimMachine
{
    internal const string PasswdPath = "/etc/passwd", ShadowPath = "/etc/shadow", GroupPath = "/etc/group", GshadowPath = "/etc/gshadow";
    internal const string LoginDefsPath = "/etc/login.defs", UseraddDefaultsPath = "/etc/default/useradd";

    /// <summary>Root's password on the practice server, and the learner's.</summary>
    internal const string RhcsaRootPassword = "redhat", RhcsaLearnerPassword = "student";

    internal string Text(string path) => Files.GetValueOrDefault(path)?.Content ?? "";

    private static IEnumerable<string[]> Fields(string text) =>
        text.Split('\n').Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(':'));

    private static int? Number(string text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;

    internal List<RhcsaUser> RhcsaUsers() => [.. Fields(Text(PasswdPath)).Where(f => f.Length == 7 && Number(f[2]) is not null && Number(f[3]) is not null)
        .Select(f => new RhcsaUser(f[0], Number(f[2])!.Value, Number(f[3])!.Value, f[4], f[5], f[6]))];

    internal List<RhcsaGroup> RhcsaGroups() => [.. Fields(Text(GroupPath)).Where(f => f.Length == 4 && Number(f[2]) is not null)
        .Select(f => new RhcsaGroup(f[0], Number(f[2])!.Value, [.. f[3].Split(',', StringSplitOptions.RemoveEmptyEntries)]))];

    internal RhcsaUser? FindUser(string name) => RhcsaUsers().FirstOrDefault(u => u.Name == name);

    internal RhcsaGroup? FindGroup(string name) => RhcsaGroups().FirstOrDefault(g => g.Name == name);

    /// <summary>A group given by name or by number, as -g takes it.</summary>
    internal RhcsaGroup? FindGroupOrId(string given) => FindGroup(given) ?? (Number(given) is { } gid ? RhcsaGroups().FirstOrDefault(g => g.Gid == gid) : null);

    internal RhcsaShadow? FindShadow(string name) => Fields(Text(ShadowPath)).Where(f => f.Length >= 8 && f[0] == name)
        .Select(f => new RhcsaShadow(f[0], f[1], Number(f[2]), Number(f[3]), Number(f[4]), Number(f[5]), Number(f[6]), Number(f[7]))).FirstOrDefault();

    // Replaces, adds or (with null) removes the line that starts with a name, and leaves the rest as it was written.
    private void SetLine(string path, string name, string? line, string mode)
    {
        var lines = Text(path).Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var at = lines.FindIndex(l => l.StartsWith(name + ":", StringComparison.Ordinal));
        if (at < 0) { if (line is null) return; lines.Add(line); }
        else if (line is null) lines.RemoveAt(at);
        else lines[at] = line;
        var content = string.Concat(lines.Select(l => l + "\n"));
        if (Files.TryGetValue(path, out var file)) (file.Content, file.Modified) = (content, Now);
        else Put(path, content, "root", "root", mode);
    }

    internal void SaveUser(RhcsaUser user, string? oldName = null) => SetLine(PasswdPath, oldName ?? user.Name, user.Line, "644");
    internal void SaveShadow(RhcsaShadow entry, string? oldName = null) => SetLine(ShadowPath, oldName ?? entry.Name, entry.Line, "0");

    internal void SaveGroup(RhcsaGroup group, string? oldName = null)
    {
        SetLine(GroupPath, oldName ?? group.Name, group.Line, "644");
        var kept = Fields(Text(GshadowPath)).FirstOrDefault(f => f[0] == (oldName ?? group.Name));
        SetLine(GshadowPath, oldName ?? group.Name,
            $"{group.Name}:{(kept is { Length: 4 } ? kept[1] : "!")}:{(kept is { Length: 4 } ? kept[2] : "")}:{string.Join(',', group.Members)}", "0");
    }

    internal void RemoveUserLines(string name)
    {
        SetLine(PasswdPath, name, null, "644");
        SetLine(ShadowPath, name, null, "0");
    }

    internal void RemoveGroupLines(string name)
    {
        SetLine(GroupPath, name, null, "644");
        SetLine(GshadowPath, name, null, "0");
    }

    // ---- what the rest of the machine asks --------------------------------------------------

    private bool RhcsaUserExists(string name) => FindUser(name) is not null;

    private bool RhcsaGroupExists(string name) => FindGroup(name) is not null;

    /// <summary>The primary group first, then the others in the order /etc/group lists them, as id shows them.</summary>
    internal IEnumerable<string> RhcsaGroupsOf(string user)
    {
        var groups = RhcsaGroups();
        var primary = FindUser(user) is { } account ? groups.FirstOrDefault(g => g.Gid == account.Gid)?.Name ?? account.Gid.ToString(CultureInfo.InvariantCulture) : user;
        return new[] { primary }.Concat(groups.Where(g => g.Name != primary && g.Members.Contains(user)).Select(g => g.Name));
    }

    /// <summary>The number of an account, or failing that of a group. A name that is a number stands for itself.</summary>
    internal int RhcsaId(string name) => FindUser(name)?.Uid ?? FindGroup(name)?.Gid ?? Number(name) ?? 65534;

    internal int RhcsaGid(string group) => FindGroup(group)?.Gid ?? Number(group) ?? 65534;

    internal string PrimaryGroupOf(string user) => RhcsaGroupsOf(user).First();

    internal string HomeDirOf(string user) => FindUser(user)?.Home is { Length: > 0 } home ? home : user == "root" ? "/root" : $"/home/{user}";

    // ---- passwords ------------------------------------------------------------------------------

    /// <summary>The days since 1970, which is how /etc/shadow writes a date.</summary>
    internal int Today => (int)(Now.Date - DateTime.UnixEpoch).TotalDays;

    // Not the real yescrypt, but shaped like it, and it can be told apart from a password written in by hand.
    internal static string HashPassword(string name, string password)
    {
        var salt = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("salt|" + name + "|" + password)))[..22];
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(salt + "|" + password))).TrimEnd('=').Replace('+', '.');
        return $"$y$j9T${salt}${hash}";
    }

    internal static bool HashMatches(string stored, string password)
    {
        if (stored.Length == 0) return true;
        var parts = stored.Split('$');
        return parts is ["", "y", "j9T", var salt, var hash]
            && Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(salt + "|" + password))).TrimEnd('=').Replace('+', '.') == hash;
    }

    /// <summary>Whether this is the user's password. A locked or never set one matches nothing.</summary>
    internal bool PasswordMatches(string user, string password) => FindShadow(user) is { } entry && HashMatches(entry.Hash, password);

    internal void SetPassword(string user, string password)
    {
        var entry = FindShadow(user) ?? new RhcsaShadow(user, "!", null, 0, 99999, 7, null, null);
        SaveShadow(entry with { Hash = HashPassword(user, password), Changed = Today });
    }

    /// <summary>Why a password login is turned away even with the right password, or null.</summary>
    internal string? AccountRefusal(string user)
    {
        if (FindShadow(user) is not { } entry) return null;
        if (entry.Expire is { } day && day <= Today) return "Your account has expired; please contact your system administrator.";
        if (entry is { Changed: > 0, Max: { } max, Inactive: { } grace } && max < 10000 && grace >= 0 && Today > entry.Changed + max + grace)
            return "Your account has expired; please contact your system administrator.";
        return null;
    }

    /// <summary>Why the password must be changed before anything else, or null.</summary>
    internal string? PasswordDue(string user)
    {
        if (FindShadow(user) is not { } entry) return null;
        if (entry.Changed == 0) return "You are required to change your password immediately (administrator enforced).";
        if (entry is { Changed: { } since, Max: { } max } && max < 10000 && Today > since + max)
            return "You are required to change your password immediately (password expired).";
        return null;
    }

    internal static bool IsNoLoginShell(string shell) => shell.EndsWith("/nologin", StringComparison.Ordinal) || shell is "/bin/false" or "/usr/bin/false";

    /// <summary>Whether the user could log in with this password today. For another area's ssh.</summary>
    internal bool CanLogIn(string user, string password) => FindUser(user) is { } account && !IsNoLoginShell(account.Shell)
        && PasswordMatches(user, password) && AccountRefusal(user) is null;

    // ---- making accounts --------------------------------------------------------------------

    /// <summary>A setting of /etc/login.defs, or null when it is not set there.</summary>
    internal string? LoginDef(string key) => Text(LoginDefsPath).Split('\n')
        .Select(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        .LastOrDefault(w => w.Length > 1 && w[0] == key)?[1].Trim('"');

    internal int LoginDefNumber(string key, int otherwise) => Number(LoginDef(key) ?? "") ?? otherwise;

    /// <summary>The next free number: one past the highest in the range, or for a system account the highest free.</summary>
    internal int NextId(bool system, IReadOnlyCollection<int> taken, string kind = "UID")
    {
        if (system)
        {
            var at = LoginDefNumber($"SYS_{kind}_MAX", 999);
            while (at > 1 && taken.Contains(at)) at--;
            return at;
        }
        int min = LoginDefNumber($"{kind}_MIN", 1000), max = LoginDefNumber($"{kind}_MAX", 60000);
        var next = taken.Where(n => n >= min && n <= max).DefaultIfEmpty(min - 1).Max() + 1;
        while (next <= max && taken.Contains(next)) next++;
        return next;
    }

    /// <summary>Makes a system account with its own group, as installing a package does. Nothing happens when it exists.</summary>
    internal void AddSystemUser(string name, string home, string shell = "/sbin/nologin", string gecos = "")
    {
        if (FindUser(name) is not null) return;
        var groups = RhcsaGroups();
        var uid = NextId(true, [.. RhcsaUsers().Select(u => u.Uid)]);
        var gid = FindGroup(name)?.Gid ?? (groups.All(g => g.Gid != uid) ? uid : NextId(true, [.. groups.Select(g => g.Gid)], "GID"));
        if (FindGroup(name) is null) SaveGroup(new(name, gid, []));
        SaveUser(new(name, uid, gid, gecos, home, shell));
        SaveShadow(new(name, "!", Today, null, null, null, null, null));
    }

    /// <summary>Makes an ordinary account the way "useradd NAME" does, with its home folder.</summary>
    internal void AddRhcsaUser(string name, int? uid = null, string gecos = "", string? home = null, string shell = "/bin/bash")
    {
        if (FindUser(name) is not null) return;
        var number = uid ?? NextId(false, [.. RhcsaUsers().Select(u => u.Uid)]);
        var gid = FindGroup(name)?.Gid ?? (RhcsaGroups().All(g => g.Gid != number) ? number : NextId(false, [.. RhcsaGroups().Select(g => g.Gid)], "GID"));
        if (FindGroup(name) is null) SaveGroup(new(name, gid, []));
        var account = new RhcsaUser(name, number, gid, gecos, home ?? $"/home/{name}", shell);
        SaveUser(account);
        SaveShadow(NewShadow(name, "!"));
        MakeHome(account, "/etc/skel");
        MakeMailSpool(name);
    }

    internal RhcsaShadow NewShadow(string name, string hash, bool system = false) => system
        ? new(name, hash, Today, null, null, null, null, null)
        : new(name, hash, Today, LoginDefNumber("PASS_MIN_DAYS", 0), LoginDefNumber("PASS_MAX_DAYS", 99999), LoginDefNumber("PASS_WARN_AGE", 7), null, null);

    internal int NewHomeMode()
    {
        if (LoginDef("HOME_MODE") is { } mode && mode.All(c => c is >= '0' and <= '7')) return Octal(mode);
        var mask = LoginDef("UMASK") is { } umask && umask.All(c => c is >= '0' and <= '7') ? Octal(umask) : Octal("022");
        return Octal("777") & ~mask;
    }

    /// <summary>Creates a home folder from the skeleton. False when it was already there, and is left alone.</summary>
    internal bool MakeHome(RhcsaUser user, string skeleton)
    {
        var home = user.Home.TrimEnd('/');
        if (home.Length == 0 || Files.ContainsKey(home)) return false;
        var group = RhcsaGroups().FirstOrDefault(g => g.Gid == user.Gid)?.Name ?? user.Gid.ToString(CultureInfo.InvariantCulture);
        MakeFolders(home[..Math.Max(1, home.LastIndexOf('/'))]);
        Files[home] = new SimFile { IsDirectory = true, Owner = user.Name, Group = group, Mode = NewHomeMode(), Modified = Now };
        var from = skeleton.TrimEnd('/') + "/";
        foreach (var (path, file) in Files.Where(f => f.Key.StartsWith(from, StringComparison.Ordinal)).OrderBy(f => f.Key, StringComparer.Ordinal).ToList())
            Files[home + "/" + path[from.Length..]] = new SimFile
            {
                Content = file.Content, IsDirectory = file.IsDirectory, Link = file.Link, Mode = file.Mode,
                Owner = user.Name, Group = group, Modified = Now,
            };
        return true;
    }

    internal void MakeFolders(string path)
    {
        if (path.Length <= 1 || Files.ContainsKey(path)) return;
        MakeFolders(path[..Math.Max(1, path.LastIndexOf('/'))]);
        Files[path] = new SimFile { IsDirectory = true, Mode = Octal("755"), Modified = Now };
    }

    internal void MakeMailSpool(string name)
    {
        var path = "/var/spool/mail/" + name;
        if (!Files.ContainsKey(path)) Put(path, "", name, "mail", "660");
    }

    // ---- the machine as it is handed over ----------------------------------------------------

    private void SetUpAccounts()
    {
        // name, uid, gid, comment, home, shell: the accounts a new Rocky Linux 10 has.
        const string accounts = "root:0:0:Super User:/root:/bin/bash\nbin:1:1:bin:/bin:/usr/sbin/nologin\ndaemon:2:2:daemon:/sbin:/usr/sbin/nologin\n"
            + "adm:3:4:adm:/var/adm:/usr/sbin/nologin\nlp:4:7:lp:/var/spool/lpd:/usr/sbin/nologin\nsync:5:0:sync:/sbin:/bin/sync\n"
            + "shutdown:6:0:shutdown:/sbin:/sbin/shutdown\nhalt:7:0:halt:/sbin:/sbin/halt\nmail:8:12:mail:/var/spool/mail:/usr/sbin/nologin\n"
            + "operator:11:0:operator:/root:/usr/sbin/nologin\ngames:12:100:games:/usr/games:/usr/sbin/nologin\nftp:14:50:FTP User:/var/ftp:/usr/sbin/nologin\n"
            + "nobody:65534:65534:Kernel Overflow User:/:/usr/sbin/nologin\ntss:59:59:Account used for TPM access:/:/usr/sbin/nologin\n"
            + "systemd-oom:999:999:systemd Userspace OOM Killer:/:/sbin/nologin\ndbus:81:81:System Message Bus:/:/usr/sbin/nologin\n"
            + "polkitd:114:114:User for polkitd:/:/sbin/nologin\nsshd:74:74:Privilege-separated SSH:/usr/share/empty.sshd:/usr/sbin/nologin\n"
            + "chrony:998:998:chrony system user:/var/lib/chrony:/sbin/nologin\nstudent:1000:1000:Student:/home/student:/bin/bash\n";
        const string groups = "root:0 bin:1 daemon:2 sys:3 adm:4 tty:5 disk:6 lp:7 mem:8 kmem:9 wheel:10:student cdrom:11 mail:12 man:15 dialout:18 "
            + "floppy:19 games:20 utmp:22 utempter:35 kvm:36 tape:33 video:39 ftp:50 lock:54 tss:59 audio:63 sshd:74 dbus:81 users:100 clock:103 "
            + "input:104 render:105 sgx:106 polkitd:114 systemd-journal:190 chrony:998 systemd-oom:999 student:1000 nobody:65534";
        var passwd = new StringBuilder();
        var shadow = new StringBuilder();
        foreach (var f in Fields(accounts))
        {
            passwd.Append(CultureInfo.InvariantCulture, $"{f[0]}:x:{f[1]}:{f[2]}:{f[3]}:{f[4]}:{f[5]}\n");
            var password = f[0] == "root" ? HashPassword("root", RhcsaRootPassword) : f[0] == Learner ? HashPassword(Learner, RhcsaLearnerPassword) : f[0] is "bin" or "daemon" ? "*" : "!*";
            shadow.Append(CultureInfo.InvariantCulture, $"{f[0]}:{password}:{Today - 30}:0:99999:7:::\n");
        }
        Put(PasswdPath, passwd.ToString(), "root", "root", "644");
        Put(ShadowPath, shadow.ToString(), "root", "root", "0");
        var listed = groups.Split(' ').Select(g => g.Split(':')).ToList();
        Put(GroupPath, string.Concat(listed.Select(g => $"{g[0]}:x:{g[1]}:{(g.Length > 2 ? g[2] : "")}\n")), "root", "root", "644");
        Put(GshadowPath, string.Concat(listed.Select(g => $"{g[0]}:::{(g.Length > 2 ? g[2] : "")}\n")), "root", "root", "0");

        Put(LoginDefsPath, "#\n# Please note that the parameters in this configuration file control the\n# behavior of the tools from the shadow-utils component. None of these\n# tools uses the PAM mechanism.\n#\n\n"
            + "# Delivery of mail to new accounts.\nMAIL_DIR\t/var/spool/mail\n\n# Default umask, used by pam_umask and useradd.\nUMASK\t\t022\n\n# HOME_MODE is used by useradd to set the mode of new home folders.\nHOME_MODE\t0700\n\n"
            + "# Password aging controls:\n#\tPASS_MAX_DAYS\tMaximum number of days a password may be used.\n#\tPASS_MIN_DAYS\tMinimum number of days allowed between password changes.\n#\tPASS_MIN_LEN\tMinimum acceptable password length.\n#\tPASS_WARN_AGE\tNumber of days warning given before a password expires.\n#\n"
            + "PASS_MAX_DAYS\t99999\nPASS_MIN_DAYS\t0\nPASS_MIN_LEN\t8\nPASS_WARN_AGE\t7\n\nUID_MIN                  1000\nUID_MAX                 60000\nSYS_UID_MIN               201\nSYS_UID_MAX               999\n\n"
            + "GID_MIN                  1000\nGID_MAX                 60000\nSYS_GID_MIN               201\nSYS_GID_MAX               999\n\nENCRYPT_METHOD YESCRYPT\nUSERGROUPS_ENAB yes\nCREATE_HOME\tyes\n");
        Put(UseraddDefaultsPath, "# useradd defaults file\nGROUP=100\nHOME=/home\nINACTIVE=-1\nEXPIRE=\nSHELL=/bin/bash\nSKEL=/etc/skel\nCREATE_MAIL_SPOOL=yes\n");
        Put("/etc/shells", "/bin/sh\n/bin/bash\n/usr/bin/sh\n/usr/bin/bash\n");
        Put("/etc/skel/.bash_logout", "# ~/.bash_logout\n");
        Put("/etc/skel/.bash_profile", "# .bash_profile\n\n# Get the aliases and functions\nif [ -f ~/.bashrc ]; then\n    . ~/.bashrc\nfi\n\n# User specific environment and startup programs\n");
        Put("/etc/skel/.bashrc", "# .bashrc\n\n# Source global definitions\nif [ -f /etc/bashrc ]; then\n    . /etc/bashrc\nfi\n\n# User specific environment\nPATH=\"$HOME/.local/bin:$HOME/bin:$PATH\"\nexport PATH\n\n# User specific aliases and functions\n");
        Put("/etc/profile", "# /etc/profile\n\n# System wide environment and startup programs, for login setup\n# Functions and aliases go in /etc/bashrc\n\nfor i in /etc/profile.d/*.sh /etc/profile.d/sh.local ; do\n    if [ -r \"$i\" ]; then\n        . \"$i\"\n    fi\ndone\n");
        Put("/etc/bashrc", "# /etc/bashrc\n\n# System wide functions and aliases\n# Environment stuff goes in /etc/profile\n\n# Set default umask for non-login shell only if it is set to 0\n[ `umask` -eq 0 ] && umask 022\n");
        Put("/etc/profile.d/sh.local", "#Add any required envvar overrides to this file, it is sourced from /etc/profile\n");
        SetUpSudoers();
        MakeFolders("/var/spool/mail");
        MakeMailSpool(Learner);

        // The home the machine came with gets the ownership and mode Rocky gives one.
        Files[$"/home/{Learner}"].Mode = Octal("700");
        foreach (var name in new[] { ".bash_logout", ".bash_profile", ".bashrc" })
            Put($"/home/{Learner}/{name}", Text("/etc/skel/" + name), Learner, Learner);
    }

    private void BootAccounts() { }
    private string? StartingAccounts(string unit) => null;
    private void StoppedAccounts(string unit) { }
}
