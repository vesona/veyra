using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Each login is a shell of its own on the practice server: it starts from the login files, so an alias, variable or
/// path added there is there, and what is set in one shell is gone in the next.
/// </summary>
public sealed partial class SimCommands
{
    private const string SudoPath = "/sbin:/bin:/usr/sbin:/usr/bin";

    /// <summary>The folders a cron job is looked for in, unless its table sets PATH.</summary>
    internal const string CronPath = "/usr/bin:/bin";

    /// <summary>The folders systemd looks in for the programs a service starts.</summary>
    internal const string ServicePath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin";

    // What the shells under this one had set, which is back when this one ends.
    private sealed record ShellState(Dictionary<string, string> Variables, HashSet<string> Exported, SortedDictionary<string, string> Aliases, string Functions, string Declarations);
    private readonly Stack<ShellState> _outerShells = new();

    // The restart and the user the first shell of this terminal read its files for.
    private (int Boots, string User)? _firstShell;

    // While a command given to sudo runs, which gets sudo's own path and none of the caller's variables.
    private bool _underSudo;
    // What was set in front of that command, as in "sudo NAME=value command".
    private List<(string Name, string Value)> _sudoGiven = [];

    // Not a login: a job of cron or systemd looks for programs here.
    private string? JobPath { get; init; }

    /// <summary>The variables a crontab sets for its jobs.</summary>
    internal SimCommands With(Dictionary<string, string> settings)
    {
        SetVariables(settings, settings.Keys);
        return this;
    }

    private void PushShell() =>
        _outerShells.Push(new(new(_variables, StringComparer.Ordinal), new(_exported, StringComparer.Ordinal), _aliases, _functions, _declarations));

    private void PopShell()
    {
        if (!_outerShells.TryPop(out var outer)) return;
        SetVariables(outer.Variables, outer.Exported);
        (_aliases, _functions, _declarations) = (outer.Aliases, outer.Functions, outer.Declarations);
    }

    private void SetVariables(IEnumerable<KeyValuePair<string, string>> variables, IEnumerable<string> exported)
    {
        var (values, names) = (variables.ToList(), exported.ToList());
        _variables.Clear();
        _exported.Clear();
        foreach (var (name, value) in values) _variables[name] = value;
        _exported.UnionWith(names);
    }

    /// <summary>The first shell of a terminal, and the one after a restart, read the login files before the first line.</summary>
    private Result? FirstShell()
    {
        if (_logins.Count > 0 || _firstShell == (machine.Boots, User)) return null;
        // A shell somebody has already used without a restart in between keeps what they set.
        var again = _firstShell is { } last && last.Boots == machine.Boots;
        _firstShell = (machine.Boots, User);
        return StartShell(User, again ? "keep" : "login");
    }

    /// <summary>
    /// Sets up a new shell: a "login" reads every login file, "su NAME" keeps what was exported, and "sudo -s" drops it.
    /// Returns what the files printed.
    /// </summary>
    private Result? StartShell(string user, string kind)
    {
        if (kind != "keep") SetVariables(kind == "su" ? _variables.Where(v => _exported.Contains(v.Key)).ToList() : [], kind == "su" ? _exported.ToList() : []);
        (_aliases, _functions, _declarations, _options, _parameters) = (new(CommonAliases, StringComparer.Ordinal), "", "", "", "");
        if (kind == "sudo") (_variables["PATH"], _) = (SudoPath, _exported.Add("PATH"));
        if (!machine.IsRhcsa) return null;
        var login = kind is "login" or "keep";
        if (machine.LoginFilesAsShipped(user, login))
        {
            if (user == "root")
                foreach (var name in new[] { "rm", "cp", "mv" }) _aliases[name] = name + " -i";
            return null;
        }

        // The files begin with the plain path and add to it.
        if (!_variables.ContainsKey("PATH")) (_variables["PATH"], _) = (user == "root" ? "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin" : "/usr/local/bin:/usr/bin:/usr/local/sbin:/usr/sbin", _exported.Add("PATH"));
        var home = HomeOf(user).TrimEnd('/');
        var own = new[] { ".bash_profile", ".bash_login", ".profile" }.Select(n => $"{home}/{n}").FirstOrDefault(machine.Files.ContainsKey);
        // Without a login, /etc/bashrc is what reads /etc/profile.d.
        var read = login ? "[ -r /etc/profile ] && . /etc/profile\n" + (own is null ? "" : $". {ShellQuote(own)}\n")
            : $"for i in /etc/profile.d/*.sh; do [ -r \"$i\" ] && . \"$i\"; done; unset i\n[ -r {ShellQuote(home + "/.bashrc")} ] && . {ShellQuote(home + "/.bashrc")}\n";
        var mask = Umask(user);
        var (cwd, previous) = (Cwd, _previous);
        var said = AtPrompt("PS1='[\\u@\\h \\W]\\$ '\n" + read, user);
        KeepMask(user, mask);
        (Cwd, _previous, _status) = (cwd, previous, 0);
        return said.Output.Length + said.Error.Length > 0 ? said with { Code = 0 } : null;
    }

    /// <summary>The folders a bare command name is looked for in.</summary>
    private string[] SearchPath(string user) => Value("PATH", user).Split(':', StringSplitOptions.RemoveEmptyEntries);

    // A program of the server that a changed PATH no longer leads to.
    private bool OffPath(string command, string user)
    {
        if (!machine.IsRhcsa || command.Contains('/') || JobPath is null && !_underSudo && !_variables.ContainsKey("PATH")) return false;
        if (ShellBuiltins.Contains(command) || Builtins.Contains(command) || command is "[" or "test" or "sudo" or "su" && JobPath is not null || !AllNames.Contains(command) && !PracticeServerNames.Contains(command)) return false;
        if (PartOfBash.Contains(command)) return false;
        return !SearchPath(user).Any(folder => IsProgramIn(folder, command));
    }

    private Result PracticeWhich(List<string> names, string user)
    {
        var (output, errors) = (new StringBuilder(), new StringBuilder());
        foreach (var name in names)
        {
            // The login files hand "which" the aliases, so it names one before the program behind it.
            if (Nesting == 0 && user == User && _aliases.TryGetValue(name, out var alias)) output.Append($"alias {name}='{alias}'\n\t");
            var folder = FoundIn(name, user);
            if (folder is null) errors.Append($"/usr/bin/which: no {name} in ({Value("PATH", user)})\n");
            else output.Append(user != "root" && folder.StartsWith(HomeOf(user) + "/", StringComparison.Ordinal) && Nesting == 0 ? "~" + folder[HomeOf(user).Length..] : folder).Append($"/{name}\n");
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    /// <summary>Whether the practice server has a program of this name.</summary>
    internal static bool IsProgram(string name) => name is "bash" or "sh" || AllNames.Contains(name) || PracticeServerNames.Contains(name);

    /// <summary>Whether something can be run under this whole name, such as "/bin/bash".</summary>
    private bool HasProgram(string path) => machine.Files.ContainsKey(Follow(path)) || SimMachine.IsNoLoginShell(path)
        || path[..(path.LastIndexOf('/') + 1)] is "/bin/" or "/usr/bin/" or "/sbin/" or "/usr/sbin/" && (path.EndsWith("/env", StringComparison.Ordinal) || IsProgram(path[(path.LastIndexOf('/') + 1)..]));

    /// <summary>The first folder of the path that holds this program, or null.</summary>
    internal string? FoundIn(string name, string user)
    {
        var known = !LacksPackage(name) && !PartOfBash.Contains(name) && !Builtins.Contains(name) && IsProgram(name);
        foreach (var folder in SearchPath(user))
        {
            if (known && IsProgramIn(folder, name)) return folder;
            if (machine.Files.TryGetValue(Follow(folder + "/" + name), out var file) && !file.IsDirectory && (file.Mode & 0b001_001_001) != 0 && Reachable(folder + "/" + name, user) && machine.Allows(file, user, 1)) return folder;
        }
        return null;
    }

    /// <summary>Whether a script with these variables finds the name on its path.</summary>
    internal bool CanFind(string name, string user, IEnumerable<(string Name, string Value)> environment)
    {
        TakeEnvironment(environment);
        return FoundIn(name, user) is not null;
    }

    // Every program of the packages, with its folder.
    private static readonly Lazy<HashSet<string>> PackagePrograms = new(() => SimMachine.Catalog.Values.SelectMany(p => p.Files)
        .Where(f => f.StartsWith("/usr/bin/", StringComparison.Ordinal) || f.StartsWith("/usr/sbin/", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal));

    /// <summary>Whether a program of the server is in this folder. One that no package here has is taken to be in /usr/bin.</summary>
    private static bool IsProgramIn(string folder, string name)
    {
        // On Rocky /bin and /sbin are links.
        if (folder is "/bin" or "/sbin") folder = "/usr" + folder;
        return folder switch
        {
            "/usr/sbin" => PackagePrograms.Value.Contains("/usr/sbin/" + name),
            "/usr/bin" => PackagePrograms.Value.Contains("/usr/bin/" + name) || !PackagePrograms.Value.Contains("/usr/sbin/" + name),
            _ => false,
        };
    }

    // "/usr/bin/id" is id. A script somebody put in one of these folders stays a file to run.
    private string WithoutFolder(string command)
    {
        if (!command.StartsWith('/')) return command;
        var name = command[(command.LastIndexOf('/') + 1)..];
        var folder = command[..^(name.Length + 1)];
        if (PartOfBash.Contains(name) || !AllNames.Contains(name) && !PracticeServerNames.Contains(name) && name is not ("bash" or "sh")) return command;
        if (!IsProgramIn(folder, name)) return command;
        return machine.Files.TryGetValue(Follow(command), out var file) && file.Content.StartsWith("#!", StringComparison.Ordinal) ? command : name;
    }

    private static readonly HashSet<string> PartOfBash = new(StringComparer.Ordinal)
        { ":", "alias", "bg", "break", "continue", "declare", "dirs", "disown", "eval", "exec", "export", "fg", "jobs", "let", "logout", "popd", "pushd", "read", "return", "set", "shift", "source", ".", "trap", "ulimit", "umask", "unalias", "unset", "wait" };
}

public sealed partial class SimMachine
{
    private const string ProfileText = "# /etc/profile\n\n# System wide environment and startup programs, for login setup\n# Functions and aliases go in /etc/bashrc\n\nfor i in /etc/profile.d/*.sh /etc/profile.d/sh.local ; do\n    if [ -r \"$i\" ]; then\n        . \"$i\"\n    fi\ndone\n";
    private const string BashrcText = "# /etc/bashrc\n\n# System wide functions and aliases\n# Environment stuff goes in /etc/profile\n\n# Set default umask for non-login shell only if it is set to 0\n[ `umask` -eq 0 ] && umask 022\n";
    private const string LocalProfileText = "#Add any required envvar overrides to this file, it is sourced from /etc/profile\n";
    private const string HomeProfileText = "# .bash_profile\n\n# Get the aliases and functions\nif [ -f ~/.bashrc ]; then\n    . ~/.bashrc\nfi\n\n# User specific environment and startup programs\n";
    private const string HomeBashrcStart = "# .bashrc\n\n# Source global definitions\nif [ -f /etc/bashrc ]; then\n    . /etc/bashrc\nfi\n\n# User specific environment\nif ! [[ \"$PATH\" =~ \"$HOME/.local/bin:$HOME/bin:\" ]]; then\n    PATH=\"$HOME/.local/bin:$HOME/bin:$PATH\"\nfi\nexport PATH\n\n# User specific aliases and functions\n";
    private const string HomeBashrcText = HomeBashrcStart + "if [ -d ~/.bashrc.d ]; then\n    for rc in ~/.bashrc.d/*; do\n        if [ -f \"$rc\" ]; then\n            . \"$rc\"\n        fi\n    done\nfi\nunset rc\n";
    private const string RootBashrcText = HomeBashrcStart + "\nalias rm='rm -i'\nalias cp='cp -i'\nalias mv='mv -i'\n";
    private const string HomeLogoutText = "# ~/.bash_logout\n";

    private void PutLoginFiles()
    {
        Put("/etc/skel/.bash_logout", HomeLogoutText);
        Put("/etc/skel/.bash_profile", HomeProfileText);
        Put("/etc/skel/.bashrc", HomeBashrcText);
        Put("/etc/profile", ProfileText);
        Put("/etc/bashrc", BashrcText);
        Put("/etc/profile.d/sh.local", LocalProfileText);
        Put("/root/.bash_logout", HomeLogoutText);
        Put("/root/.bash_profile", HomeProfileText);
        Put("/root/.bashrc", RootBashrcText);
    }

    /// <summary>Whether a user's shell would read only what the server came with, so that there is nothing to work out.</summary>
    internal bool LoginFilesAsShipped(string user, bool login)
    {
        var home = HomeDirOf(user).TrimEnd('/');
        return Text("/etc/bashrc") == BashrcText && Text(home + "/.bashrc") == (user == "root" ? RootBashrcText : HomeBashrcText)
            && (!login || Text("/etc/profile") == ProfileText && Text(home + "/.bash_profile") == HomeProfileText)
            && Files.All(f => !(f.Key.StartsWith("/etc/profile.d/", StringComparison.Ordinal) || f.Key.StartsWith(home + "/.bashrc.d/", StringComparison.Ordinal))
                || f.Key == "/etc/profile.d/sh.local" && f.Value.Content == LocalProfileText || f.Value.IsDirectory
                || f.Value.Content.StartsWith(UnusedSettings, StringComparison.Ordinal) && f.Value.Content.Count(c => c == '\n') == 1 || f.Key.EndsWith(".csh", StringComparison.Ordinal));
    }
}
