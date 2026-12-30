using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>One command a sudo rule allows or, written with "!", takes away.</summary>
internal sealed record SudoGrant(string RunAs, string Command, bool NoPassword, bool Denied)
{
    /// <summary>The rule it comes from: "sudo -l" gives each rule a line of its own.</summary>
    public int Rule { get; init; }

    /// <summary>Whether the caller may hand variables to the command, as "sudo NAME=value command" does.</summary>
    public bool SetsVariables { get; init; }
}

/// <summary>What is wrong with a line of a sudo file, as visudo says it.</summary>
internal sealed record SudoMistake(string Path, int Line, int Column, string Reason, string Text)
{
    public override string ToString()
    {
        // The line under it points at the word that is wrong and runs on to its end.
        var from = Math.Max(0, Column - 1);
        var length = 1;
        while (from + length < Text.Length && Text[from + length] is not (' ' or '\t' or ',')) length++;
        return $"{Path}:{Line}:{Column}: {Reason}\n{Text}\n{new string(' ', from)}^{new string('~', length - 1)}";
    }
}

// sudo's rules and the umask a login starts with.
public sealed partial class SimMachine
{
    internal const string SudoersPath = "/etc/sudoers", SudoersFolder = "/etc/sudoers.d";

    private const string ShippedSudoers = "## Sudoers allows particular users to run various commands as\n## the root user, without needing the root password.\n##\n## This file must be edited with the 'visudo' command.\n\n"
            + "Defaults   !visiblepw\nDefaults    always_set_home\nDefaults    env_reset\nDefaults    secure_path = /sbin:/bin:/usr/sbin:/usr/bin\n\n"
            + "## Allow root to run any commands anywhere\nroot\tALL=(ALL) \tALL\n\n## Allows people in group wheel to run all commands\n%wheel\tALL=(ALL)\tALL\n\n"
            + "## Same thing without a password\n# %wheel\tALL=(ALL)\tNOPASSWD: ALL\n\n## Read drop-in files from /etc/sudoers.d (the # here does not mean a comment)\n@includedir /etc/sudoers.d\n";

    private void SetUpSudoers()
    {
        Put(SudoersPath, ShippedSudoers, "root", "root", "440");
        MakeFolders(SudoersFolder);
        Files[SudoersFolder].Mode = Octal("750");
        Put(SudoersFolder + "/student", "student ALL=(ALL) NOPASSWD: ALL\n", "root", "root", "440");
    }

    /// <summary>/etc/sudoers and, where it includes them, the drop-ins sudo would read, in order.</summary>
    internal List<string> SudoFiles()
    {
        var files = new List<string>();
        if (!Files.TryGetValue(SudoersPath, out var main)) return files;
        files.Add(SudoersPath);
        if (!main.Content.Split('\n').Any(l => l.Trim().Split(' ', '\t') is ["@includedir" or "#includedir", ..])) return files;
        var folder = SudoersFolder + "/";
        // A name with a dot in it, or ending in "~", is skipped without a word.
        files.AddRange(Files.Where(f => f.Key.StartsWith(folder, StringComparison.Ordinal) && !f.Value.IsDirectory)
            .Select(f => f.Key).Where(p => p[folder.Length..] is var name && !name.Contains('.') && !name.Contains('/') && !name.EndsWith('~'))
            .Order(StringComparer.Ordinal));
        return files;
    }

    /// <summary>Whether anybody may write this rules file. sudo says so and leaves the file out.</summary>
    internal bool WritableByAll(string path) => (Files[path].Mode & 0b000_000_010) != 0;

    private static List<(int Number, string Text)> SudoLines(string content)
    {
        var lines = new List<(int, string)>();
        var all = content.Split('\n');
        for (var i = 0; i < all.Length; i++)
        {
            var (number, text) = (i + 1, all[i]);
            while (text.EndsWith('\\') && i + 1 < all.Length) text = text[..^1] + all[++i];
            lines.Add((number, text));
        }
        return lines;
    }

    /// <summary>The first mistake of each bad line of one file.</summary>
    internal List<SudoMistake> SudoMistakes(string path, string content)
    {
        var mistakes = new List<SudoMistake>();
        foreach (var (number, raw) in SudoLines(content))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('@') || line.StartsWith("Defaults", StringComparison.Ordinal)
                || SudoAlias().IsMatch(line)) continue;
            var offset = raw.Length - raw.TrimStart().Length;
            var rule = SudoUserRule().Match(line);
            if (!rule.Success)
            {
                mistakes.Add(new(path, number, offset + (SudoSyntaxFault(line) ?? line.Length) + 1, "syntax error", raw));
                continue;
            }
            if (SudoSyntaxFault(line) is { } fault) { mistakes.Add(new(path, number, offset + fault + 1, "syntax error", raw)); continue; }
            foreach (var item in SplitCommands(rule.Groups["commands"].Value))
            {
                var command = SudoTags().Replace(item, "").TrimStart('!').Trim();
                if (command == "ALL" || command.StartsWith('/') || SudoAliasName().IsMatch(command) || command.StartsWith("sudoedit ", StringComparison.Ordinal)) continue;
                var at = offset + Math.Max(0, line.IndexOf(command, rule.Groups["commands"].Index, StringComparison.Ordinal));
                mistakes.Add(new(path, number, at + 1, command.Contains('(') || command.Contains('=') ? "syntax error" : "expected a fully-qualified path name", raw));
                break;
            }
        }
        return mistakes;
    }

    // Where visudo's marker points: the first word it did not expect, or the end of a line that stops too soon.
    private static int? SudoSyntaxFault(string line)
    {
        var at = 0;
        void Space() { while (at < line.Length && line[at] is ' ' or '\t') at++; }
        bool Take(char c) { Space(); if (at >= line.Length || line[at] != c) return false; at++; return true; }
        // A list of names with commas between them.
        bool Names(string ends)
        {
            do
            {
                Space();
                var from = at;
                while (at < line.Length && !(ends + ", \t").Contains(line[at])) at++;
                if (at == from) return false;
            }
            while (Take(','));
            return true;
        }
        if (!Names("=:") || !Names("=:") || !Take('=')) { Space(); return Math.Min(at, line.Length); }
        do
        {
            if (Take('('))
            {
                if (!(Names(":)") | true) || Take(':') && !(Names(")") | true) || !Take(')')) { Space(); return at; }
            }
            Space();
            while (SudoTags().Match(line, at) is { Success: true } tag && tag.Index == at) { at += tag.Length; Space(); }
            while (at < line.Length && line[at] == '!') at++;
            Space();
            var from = at;
            if (at < line.Length && line[at] is not (>= 'A' and <= 'Z'))
            {
                // A command with its arguments runs on to the next comma.
                while (at < line.Length && line[at] != ',') at += line[at] == '\\' ? 2 : 1;
                at = Math.Min(at, line.Length);
            }
            else while (at < line.Length && (char.IsAsciiLetterOrDigit(line[at]) || line[at] == '_')) at++;
            if (at == from) return at;
            Space();
        }
        while (Take(','));
        // After a colon another list of machines would have to come, with its own "=".
        return at >= line.Length ? null : line[at] == ':' ? line.Length : at;
    }

    private static IEnumerable<string> SplitCommands(string list) => list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>What the rules grant this user, in the order they are read, so that the last one to match counts.</summary>
    internal List<SudoGrant> SudoGrants(string user)
    {
        var groups = RhcsaGroupsOf(user).ToHashSet(StringComparer.Ordinal);
        var uid = "#" + RhcsaId(user).ToString(CultureInfo.InvariantCulture);
        var users = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var commands = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var (grants, rules, open) = (new List<SudoGrant>(), 0, false);
        bool Names(string who) => who == "ALL" || who == user || who == uid || who.StartsWith('%') && groups.Contains(who[1..])
            || users.TryGetValue(who, out var members) && members.Any(m => m == user || m.StartsWith('%') && groups.Contains(m[1..]));
        foreach (var path in SudoFiles().Where(p => !WritableByAll(p)))
        {
            var bad = SudoMistakes(path, Text(path)).Select(m => m.Line).ToHashSet();
            foreach (var (number, raw) in SudoLines(Text(path)))
            {
                var line = raw.Trim();
                // A default can switch the password question off, for everybody or for one user.
                if (!bad.Contains(number) && line.StartsWith("Defaults", StringComparison.Ordinal) && line.EndsWith(" !authenticate", StringComparison.Ordinal)
                    && (line[8] != ':' || Names(line[9..^14].Trim()))) open = true;
                if (bad.Contains(number) || line.Length == 0 || line.StartsWith('#') || line.StartsWith('@') || line.StartsWith("Defaults", StringComparison.Ordinal)) continue;
                if (SudoAlias().Match(line) is { Success: true } alias)
                {
                    var members = SplitCommands(alias.Groups["members"].Value).ToArray();
                    if (alias.Groups["kind"].Value == "User") users[alias.Groups["name"].Value] = members;
                    else if (alias.Groups["kind"].Value == "Cmnd") commands[alias.Groups["name"].Value] = members;
                    continue;
                }
                var rule = SudoUserRule().Match(line);
                if (!rule.Success || !SplitCommands(rule.Groups["who"].Value).Any(Names)) continue;
                var runAs = rule.Groups["runas"].Success ? rule.Groups["runas"].Value.Trim() : "root";
                var (free, sets) = (false, false);
                rules++;
                foreach (var item in SplitCommands(rule.Groups["commands"].Value))
                {
                    // A tag stays in force for the commands after it on the same line.
                    foreach (Match tag in SudoTags().Matches(item))
                        if (tag.Value.StartsWith("NOPASSWD", StringComparison.Ordinal)) free = true;
                        else if (tag.Value.StartsWith("PASSWD", StringComparison.Ordinal)) free = false;
                        else if (tag.Value.StartsWith("SETENV", StringComparison.Ordinal)) sets = true;
                        else if (tag.Value.StartsWith("NOSETENV", StringComparison.Ordinal)) sets = false;
                    var command = SudoTags().Replace(item, "").Trim();
                    var denied = command.StartsWith('!');
                    command = command.TrimStart('!').Trim();
                    foreach (var each in commands.TryGetValue(command, out var listed) ? listed : [command])
                        grants.Add(new(runAs, each.TrimStart('!'), free, denied || each.StartsWith('!')) { Rule = rules, SetsVariables = sets || each == "ALL" });
                }
            }
        }
        return open ? [.. grants.Select(g => g with { NoPassword = true })] : grants;
    }

    // /bin and /usr/bin are one folder, and so are /sbin and /usr/sbin.
    internal static string UsrPath(string command) => command.StartsWith("/bin/", StringComparison.Ordinal) || command.StartsWith("/sbin/", StringComparison.Ordinal)
        ? "/usr" + command : command;

    private static bool RunsAs(string runAs, string target)
    {
        var people = runAs.Split(':')[0].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return people.Length == 0 ? target == "root" : people.Any(p => p == "ALL" || p == target);
    }

    /// <summary>The rule that decides about a command line, or null when none names it.</summary>
    internal SudoGrant? SudoDecision(string user, string command, string target = "root") => SudoGrants(user)
        .LastOrDefault(g => RunsAs(g.RunAs, target) && (g.Command == "ALL" || Matches(UsrPath(g.Command), UsrPath(command))));

    private bool RhcsaMaySudo(string user, string command) => user == "root" || SudoDecision(user, command) is { Denied: false };

    // ---- umask ----------------------------------------------------------------------------------

    /// <summary>A umask written as a number or as letters, applied to the one in force. Null when it is neither.</summary>
    internal static int? ParseUmask(string text, int current)
    {
        if (text.Length is > 0 and <= 4 && text.All(c => c is >= '0' and <= '7')) return Octal(text) & 0x1FF;
        var allowed = ~current & 0x1FF;
        foreach (var clause in text.Split(','))
        {
            var match = UmaskClause().Match(clause);
            if (!match.Success) return null;
            var who = match.Groups[1].Value is "" or "a" ? "ugo" : match.Groups[1].Value;
            var bits = match.Groups[3].Value.Sum(c => c == 'r' ? 4 : c == 'w' ? 2 : 1);
            foreach (var each in who)
            {
                var shift = each == 'u' ? 6 : each == 'g' ? 3 : 0;
                allowed = match.Groups[2].Value switch
                {
                    "=" => allowed & ~(7 << shift) | bits << shift,
                    "+" => allowed | bits << shift,
                    _ => allowed & ~(bits << shift),
                };
            }
        }
        return ~allowed & 0x1FF;
    }

    // Rocky's own line in /etc/bashrc, which every shell reads.
    internal const string ShippedUmaskLine = "[ `umask` -eq 0 ] && umask 022";

    /// <summary>The umask after a shell has read a file, starting from the one in force. A shell skips a file that its user may not read, without a word.</summary>
    /// <param name="copied">The file only stands for the copy a new account will get, so who may read it does not count.</param>
    internal int Sourced(string path, int mask, string user, bool copied = false)
    {
        if (!copied && Files.GetValueOrDefault(path) is { } file && !Allows(file, user, 4)) return mask;
        var text = Text(path);
        if (path == "/etc/bashrc" && text.Contains(ShippedUmaskLine, StringComparison.Ordinal)) (text, mask) = (text.Replace(ShippedUmaskLine, "", StringComparison.Ordinal), mask == 0 ? Octal("022") : mask);
        var lines = text.Split('\n').Select(l => l.Split('#')[0].TrimEnd()).ToList();
        if (!lines.Any(l => l.Contains("umask", StringComparison.Ordinal))) return mask;
        if (!UmaskAlways(lines)) return SimCommands.UmaskAfter(this, text, mask, user);
        foreach (var line in lines)
            if (line.Split((char[])[' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries) is ["umask", var value, ..]) mask = ParseUmask(value, mask) ?? mask;
        return mask;
    }

    // Whether every umask line stands on its own, so that each one counts: not in an "if", a loop or a function, nor after a way out.
    private static bool UmaskAlways(List<string> lines)
    {
        var depth = 0;
        foreach (var line in lines)
        {
            var words = line.Split((char[])[' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries);
            if (line.Contains("umask", StringComparison.Ordinal) && (depth > 0 || words is not ["umask", _])) return false;
            if (words.Contains("return") || words.Contains("exit")) return false;
            depth += words.Count(w => w is "if" or "for" or "while" or "until" or "case" or "select" or "{") - words.Count(w => w is "fi" or "done" or "esac" or "}");
        }
        return true;
    }

    /// <summary>The umask PAM gives a login: "umask=077" in the comment of the account, or else the UMASK line in login.defs.</summary>
    internal int PamUmask(string user)
    {
        var own = FindUser(user)?.Gecos.Split(',').FirstOrDefault(w => w.StartsWith("umask=", StringComparison.Ordinal))?[6..];
        return (own ?? LoginDef("UMASK")) is { } set && ParseUmask(set, Octal("022")) is { } mask ? mask : Octal("022");
    }

    /// <summary>The umask of a login shell of this user: what it starts with, then the files the shell reads.</summary>
    /// <param name="start">What the shell starts with, unless PAM sets it.</param>
    /// <param name="from">Another folder to read the user's own files in, such as the one a new account's files come from.</param>
    internal int LoginUmask(string user, int? start = null, string? from = null)
    {
        var mask = Sourced("/etc/profile", start ?? PamUmask(user), user);
        foreach (var path in ProfileParts(".sh", "/sh.local")) mask = Sourced(path, mask, user);
        var home = from ?? HomeDirOf(user).TrimEnd('/');
        // .bash_profile reads .bashrc first, so its own lines come last.
        return Sourced(home + "/.bash_profile", BashrcUmask(home, mask, user, login: true, copied: from is not null), user, copied: from is not null);
    }

    /// <summary>The umask of a shell that is no login shell, such as the one a command over ssh runs in.</summary>
    internal int PlainUmask(string user, int start) => BashrcUmask(HomeDirOf(user).TrimEnd('/'), start, user, login: false);

    // .bashrc and what it reads. Without a login, /etc/bashrc is what reads /etc/profile.d.
    private int BashrcUmask(string home, int mask, string user, bool login, bool copied = false)
    {
        if (Text(home + "/.bashrc").Contains("/etc/bashrc", StringComparison.Ordinal))
        {
            if (!login)
                foreach (var path in ProfileParts(".sh")) mask = Sourced(path, mask, user);
            mask = Sourced("/etc/bashrc", mask, user);
        }
        mask = Sourced(home + "/.bashrc", mask, user, copied);
        foreach (var path in Files.Keys.Where(p => p.StartsWith(home + "/.bashrc.d/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
            mask = Sourced(path, mask, user, copied);
        return mask;
    }

    private List<string> ProfileParts(params string[] endings) =>
        [.. Files.Keys.Where(p => p.StartsWith("/etc/profile.d/", StringComparison.Ordinal) && endings.Any(e => p.EndsWith(e, StringComparison.Ordinal))).Order(StringComparer.Ordinal)];

    [GeneratedRegex(@"\A(?<kind>User|Cmnd|Runas|Host)_Alias\s+(?<name>[A-Z][A-Z0-9_]*)\s*=\s*(?<members>.+)\z")]
    private static partial Regex SudoAlias();

    [GeneratedRegex(@"\A(?<who>[%#]?[\w.-]+\$?(\s*,\s*[%#]?[\w.-]+)*)\s+[\w.-]+(\s*,\s*[\w.-]+)*\s*=\s*(\((?<runas>[^()]*)\))?\s*(?<commands>[^()\s=].*)\z")]
    private static partial Regex SudoUserRule();

    [GeneratedRegex(@"\b(NOPASSWD|PASSWD|NOEXEC|EXEC|SETENV|NOSETENV|LOG_OUTPUT|NOLOG_OUTPUT):\s*")]
    private static partial Regex SudoTags();

    [GeneratedRegex(@"\A[A-Z][A-Z0-9_]*\z")] private static partial Regex SudoAliasName();

    [GeneratedRegex(@"\A([ugo]*|a)([=+\-])([rwx]*)\z")] private static partial Regex UmaskClause();
}
