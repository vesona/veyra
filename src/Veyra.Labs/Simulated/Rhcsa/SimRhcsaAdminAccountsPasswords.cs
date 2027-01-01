using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>passwd, chpasswd, chage and chsh, and how a command asks a question.</summary>
public sealed partial class SimCommands
{
    /// <summary>A question a command is waiting at. What is typed next answers it, unseen when it is a secret.</summary>
    internal sealed record Asking(string Prompt, bool Secret, Func<string, Result> Answer);

    /// <summary>A file a command wants edited, such as visudo. "Save" says why it refuses, or null.</summary>
    internal sealed record Editing(string Path, string Content, Func<string, string?> Save)
    {
        /// <summary>Opened in nano even where vi is the editor, as systemctl edit does.</summary>
        public bool Nano { get; init; }

        /// <summary>The line the cursor starts on, counted from 1. Zero leaves it at the top.</summary>
        public int Line { get; init; }
    }

    internal Asking? Pending { get; set; }

    internal Editing? PendingEdit { get; set; }

    /// <summary>
    /// Asks. With something piped in, the lines of it are the answers; at a terminal the question stays open.
    /// </summary>
    private Result Ask(string said, string prompt, bool secret, string stdin, Func<string, Result> answer)
    {
        Pending = new(prompt, secret, answer);
        if (stdin.Length == 0) return new Result("", 0, said);
        var output = new StringBuilder();
        var errors = new StringBuilder(said);
        var code = 0;
        var lines = Lines(stdin);
        for (var i = 0; Pending is { } asking; i++)
        {
            Pending = null;
            if (i >= lines.Count) return new Result(output.ToString(), 1, errors.Append("Authentication token manipulation error\n").ToString());
            var result = asking.Answer(lines[i]);
            output.Append(result.Output);
            errors.Append(result.Error);
            code = result.Code;
        }
        return new Result(output.ToString(), code, errors.ToString());
    }

    // What pam_pwquality would say, or null. Root is only warned.
    private string? BadPassword(string password)
    {
        var minimum = (machine.Files.GetValueOrDefault("/etc/security/pwquality.conf")?.Content ?? "").Split('\n')
            .Select(l => l.Split('=', 2)).Where(w => w.Length == 2 && w[0].Trim() == "minlen").Select(w => int.TryParse(w[1].Trim(), out var n) ? n : 8).LastOrDefault(8);
        if (password.Length == 0) return "BAD PASSWORD: No password supplied";
        if (password.Length < minimum) return $"BAD PASSWORD: The password is shorter than {minimum} characters";
        if (password.ToLowerInvariant().TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '!') is "password" or "sunshine" or "welcome" or "iloveyou" or "football" or "letmein" or "princess" or "")
            return "BAD PASSWORD: The password fails the dictionary check - it is based on a dictionary word";
        if (password.Distinct().Count() < 4) return "BAD PASSWORD: The password fails the dictionary check - it is too simplistic/systematic";
        return null;
    }

    private const string Unchanged = "passwd: Authentication token manipulation error\npasswd: password unchanged";

    // "New password:" twice over. "after" runs once the two agree.
    private Result NewPassword(string said, string name, string user, string stdin, Func<Result>? after = null) =>
        Ask(said, "New password: ", true, stdin, first =>
        {
            var bad = BadPassword(first);
            if (bad is not null && (user != "root" || first.Length == 0)) return Fail(bad + "\n" + Unchanged, 10);
            return Ask(bad is null ? "" : bad + "\n", "Retype new password: ", true, "", second =>
            {
                if (second != first) return Fail("Sorry, passwords do not match.\n" + Unchanged, 10);
                machine.SetPassword(name, first);
                var done = new Result("passwd: password updated successfully\n");
                if (after is null) return done;
                var then = after();
                return then with { Output = then.Output };
            });
        });

    private Result RhPasswd(List<string> args, string stdin, string user)
    {
        const string usage = "passwd [options] [LOGIN]";
        var (options, operands, error) = GetOpts(args, "adeklqSus", "inxw", ("all", 'a'), ("delete", 'd'), ("expire", 'e'), ("keep-tokens", 'k'), ("inactive", 'i'), ("lock", 'l'),
            ("mindays", 'n'), ("quiet", 'q'), ("status", 'S'), ("unlock", 'u'), ("warndays", 'w'), ("maxdays", 'x'), ("stdin", 's'));
        if (error is not null) return BadUsage("passwd", error, usage);
        if (operands.Count > 1) return Fail($"Usage: {usage}", 2);
        Pending = null;
        var given = options.Where(o => o.Option != 'q').ToList();
        if (given.Any(o => o.Option == 'a') && given.Any(o => o.Option == 'S'))
            return user != "root" ? Fail("passwd: Permission denied.") : new Result(string.Concat(machine.RhcsaUsers().Select(u => PasswordStatus(u.Name) + "\n")));
        var name = operands.FirstOrDefault() ?? user;
        if (user != "root" && name != user) return Fail(machine.FindUser(name) is null ? $"passwd: user '{name}' does not exist" : $"passwd: You may not view or modify password information for {name}.");
        if (machine.FindUser(name) is null) return Fail($"passwd: user '{name}' does not exist");
        var entry = machine.FindShadow(name) ?? machine.NewShadow(name, "!");

        if (given.Count == 0)
        {
            if (user == "root") return NewPassword("", name, user, stdin);
            return Ask("", "Current password: ", true, stdin, current =>
            {
                if (!machine.PasswordMatches(name, current)) return Fail(Unchanged, 10);
                if (entry is { Changed: { } since and > 0, Min: { } min } && machine.Today < since + min)
                    return Fail("You must wait longer to change your password.\n" + Unchanged, 10);
                return NewPassword("", name, user, "");
            });
        }
        if (given is [{ Option: 'S' }]) return new Result(PasswordStatus(name) + "\n");
        if (user != "root") return Fail("passwd: Permission denied.");
        if (given is [{ Option: 's' }])
        {
            var line = Lines(stdin).FirstOrDefault() ?? "";
            if (line.Length == 0) return Fail(Unchanged, 10);
            machine.SetPassword(name, line);
            return new Result("", 0, BadPassword(line) is { } bad ? bad + "\n" : "");
        }
        foreach (var (option, value) in given)
        {
            int Days() => int.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (option is 'n' or 'x' or 'w' or 'i' && !int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                return Fail($"passwd: invalid numeric argument '{value}'", 3);
            switch (option)
            {
                case 'l': entry = entry.Hash.StartsWith('!') ? entry : entry with { Hash = "!" + entry.Hash }; break;
                case 'u':
                    if (entry.Hash.StartsWith('!') && entry.Hash.TrimStart('!').Length == 0)
                        return Fail("passwd: unlocking the password would result in a passwordless account.\nYou should set a password with usermod -p to unlock the password of this account.", 3);
                    entry = entry with { Hash = entry.Hash.StartsWith('!') ? entry.Hash[1..] : entry.Hash };
                    break;
                case 'd': entry = entry with { Hash = "" }; break;
                case 'e': entry = entry with { Changed = 0 }; break;
                case 'n': entry = entry with { Min = Days() < 0 ? null : Days() }; break;
                case 'x': entry = entry with { Max = Days() < 0 ? null : Days() }; break;
                case 'w': entry = entry with { Warn = Days() < 0 ? null : Days() }; break;
                case 'i': entry = entry with { Inactive = Days() < 0 ? null : Days() }; break;
                default: return Fail($"passwd: the simulated server does not have -{option}");
            }
        }
        machine.SaveShadow(entry);
        return new Result("passwd: password changed.\n");
    }

    private string PasswordStatus(string name)
    {
        var entry = machine.FindShadow(name) ?? machine.NewShadow(name, "!");
        var status = entry.Hash.Length == 0 ? "NP" : entry.Hash[0] is '!' or '*' ? "L" : "P";
        var changed = entry.Changed is { } day ? DateTime.UnixEpoch.AddDays(day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "never";
        return $"{name} {status} {changed} {entry.Min ?? -1} {entry.Max ?? -1} {entry.Warn ?? -1} {entry.Inactive ?? -1}";
    }

    private Result RhChpasswd(List<string> args, string stdin, string user)
    {
        var (options, operands, error) = GetOpts(args, "em", "cs", ("encrypted", 'e'), ("md5", 'm'), ("crypt-method", 'c'), ("sha-rounds", 's'));
        if (error is not null || operands.Count > 0) return BadUsage("chpasswd", error ?? "it reads USER:PASSWORD lines, it takes no names", "chpasswd [options]");
        if (user != "root") return Fail("chpasswd: Permission denied.\nchpasswd: cannot lock /etc/passwd; try again later.");
        var changes = new List<(string Name, string Password)>();
        var errors = new StringBuilder();
        var lines = Lines(stdin);
        for (var i = 0; i < lines.Count; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon < 0) errors.Append($"chpasswd: line {i + 1}: missing new password\n");
            else if (machine.FindUser(lines[i][..colon]) is null) errors.Append($"chpasswd: line {i + 1}: user '{lines[i][..colon]}' does not exist\n");
            else changes.Add((lines[i][..colon], lines[i][(colon + 1)..]));
        }
        // One bad line and nothing is changed.
        if (errors.Length > 0) return new Result("", 1, errors + "chpasswd: error detected, changes ignored\n");
        foreach (var (name, password) in changes)
            if (options.Any(o => o.Option == 'e'))
                machine.SaveShadow((machine.FindShadow(name) ?? machine.NewShadow(name, "!")) with { Hash = password, Changed = machine.Today });
            else machine.SetPassword(name, password);
        return new Result("");
    }

    private Result RhChage(List<string> args, string stdin, string user)
    {
        const string usage = "chage [options] LOGIN";
        const string help = "Usage: " + usage + "\n\nOptions:\n  -d, --lastday LAST_DAY        set date of last password change to LAST_DAY\n  -E, --expiredate EXPIRE_DATE  set account expiration date to EXPIRE_DATE\n"
            + "  -h, --help                    display this help message and exit\n  -i, --iso8601                 use YYYY-MM-DD when printing dates\n"
            + "  -I, --inactive INACTIVE       set password inactive after expiration\n                                to INACTIVE\n  -l, --list                    show account aging information\n"
            + "  -m, --mindays MIN_DAYS        set minimum number of days before password\n                                change to MIN_DAYS\n"
            + "  -M, --maxdays MAX_DAYS        set maximum number of days before password\n                                change to MAX_DAYS\n  -R, --root CHROOT_DIR         directory to chroot into\n"
            + "  -P, --prefix PREFIX_DIR       directory prefix\n  -W, --warndays WARN_DAYS      set expiration warning days to WARN_DAYS\n";
        var (options, operands, error) = GetOpts(args, "li", "dEImMW", ("lastday", 'd'), ("expiredate", 'E'), ("inactive", 'I'), ("list", 'l'), ("iso8601", 'i'),
            ("mindays", 'm'), ("maxdays", 'M'), ("warndays", 'W'));
        if (error is not null) return BadUsage("chage", error, usage);
        if (operands is not [var name]) return Fail(help, 2);
        Pending = null;
        var iso = options.Any(o => o.Option == 'i');
        var list = options.Any(o => o.Option == 'l');
        var changes = options.Where(o => o.Option is not ('l' or 'i')).ToList();
        if (user != "root" && (!list || changes.Count > 0 || name != user)) return Fail("chage: Permission denied.");
        if (machine.FindUser(name) is null) return Fail($"chage: user '{name}' does not exist in /etc/passwd");
        var entry = machine.FindShadow(name) ?? machine.NewShadow(name, "!");
        if (list && changes.Count > 0) return Fail($"chage: do not include \"l\" with other flags\n{help}", 2);
        if (list) return new Result(AgingList(entry, iso));
        if (changes.Count == 0) return AskAging(entry, stdin);
        foreach (var (option, value) in changes)
        {
            if (option is 'd' or 'E')
            {
                if (!ReadDay(value, out var day)) return Fail($"chage: invalid date '{value}'\n{help}", 2);
                entry = option == 'd' ? entry with { Changed = day } : entry with { Expire = day };
                continue;
            }
            if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return Fail($"chage: invalid numeric argument '{value}'\n{help}", 2);
            int? kept = n < 0 ? null : n;
            entry = option switch { 'm' => entry with { Min = kept }, 'M' => entry with { Max = kept }, 'W' => entry with { Warn = kept }, _ => entry with { Inactive = kept } };
        }
        machine.SaveShadow(entry);
        return new Result("");
    }

    private static string AgingList(RhcsaShadow entry, bool iso)
    {
        string Date(int? day) => day is { } d ? DateTime.UnixEpoch.AddDays(Math.Min(d, 2_000_000)).ToString(iso ? "yyyy-MM-dd" : "MMM dd, yyyy", CultureInfo.InvariantCulture) : "never";
        var forced = entry.Changed == 0;
        var lasts = entry.Max is { } max && max < 10000;
        var expires = forced ? "password must be changed" : lasts && entry.Changed is { } since ? Date(since + entry.Max) : "never";
        var inactive = forced ? "password must be changed" : lasts && entry.Changed is { } from && entry.Inactive is { } grace ? Date(from + entry.Max + grace) : "never";
        return $"Last password change\t\t\t\t\t: {(forced ? "password must be changed" : Date(entry.Changed))}\nPassword expires\t\t\t\t\t: {expires}\n"
            + $"Password inactive\t\t\t\t\t: {inactive}\nAccount expires\t\t\t\t\t\t: {Date(entry.Expire)}\n"
            + $"Minimum number of days between password change\t\t: {entry.Min ?? -1}\nMaximum number of days between password change\t\t: {entry.Max ?? -1}\n"
            + $"Number of days of warning before password expires\t: {entry.Warn ?? -1}\n";
    }

    private Result AskAging(RhcsaShadow entry, string stdin)
    {
        static string Day(int? day) => day is { } d ? DateTime.UnixEpoch.AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "-1";
        static int? Count(string text) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : null;
        var questions = new (string Label, Func<string> Now, Func<string, bool> Set)[]
        {
            ("Minimum Password Age", () => $"{entry.Min ?? -1}", a => { entry = entry with { Min = Count(a) }; return true; }),
            ("Maximum Password Age", () => $"{entry.Max ?? -1}", a => { entry = entry with { Max = Count(a) }; return true; }),
            ("Last Password Change (YYYY-MM-DD)", () => Day(entry.Changed), a => { if (!ReadDay(a, out var d)) return false; entry = entry with { Changed = d }; return true; }),
            ("Password Expiration Warning", () => $"{entry.Warn ?? -1}", a => { entry = entry with { Warn = Count(a) }; return true; }),
            ("Password Inactive", () => $"{entry.Inactive ?? -1}", a => { entry = entry with { Inactive = Count(a) }; return true; }),
            ("Account Expiration Date (YYYY-MM-DD)", () => Day(entry.Expire), a => { if (!ReadDay(a, out var d)) return false; entry = entry with { Expire = d }; return true; }),
        };
        Result Question(int at, string said, string piped) => Ask(said, $"\t{questions[at].Label} [{questions[at].Now()}]: ", false, piped, answer =>
        {
            if (answer.Length > 0 && !questions[at].Set(answer)) return Fail("chage: error changing fields");
            if (at + 1 < questions.Length) return Question(at + 1, "", "");
            machine.SaveShadow(entry);
            return new Result("");
        });
        return Question(0, $"Changing the aging information for {entry.Name}\nEnter the new value, or press ENTER for the default\n\n", stdin);
    }

    private Result RhChsh(List<string> args, string stdin, string user)
    {
        const string usage = "chsh [options] [username]";
        var (options, operands, error) = GetOpts(args, "l", "s", ("list-shells", 'l'), ("shell", 's'));
        if (error is not null || operands.Count > 1) return BadUsage("chsh", error ?? "too many arguments", usage);
        Pending = null;
        var shells = Lines(machine.Files.GetValueOrDefault("/etc/shells")?.Content ?? "");
        if (options.Any(o => o.Option == 'l')) return new Result(Join(shells));
        var name = operands.FirstOrDefault() ?? user;
        if (machine.FindUser(name) is not { } account) return Fail($"chsh: user \"{name}\" does not exist.");
        if (user != "root" && user != name) return Fail($"chsh: you (user {machine.RhcsaId(user)}) don't have permission to change the shell of {name}");
        Result Change(string shell)
        {
            var said = $"Changing shell for {name}.\n";
            if (shell.Length == 0 || shell == account.Shell) return new Result(said + "chsh: Shell not changed.\n");
            if (!shell.StartsWith('/')) return Fail("chsh: shell must be a full path name");
            if (!shells.Contains(shell))
            {
                if (user != "root" || !SimMachine.IsNoLoginShell(shell)) return new Result(said, 1, $"chsh: \"{shell}\" does not exist\n");
                said += $"chsh: Warning: \"{shell}\" is not listed in /etc/shells.\n";
            }
            machine.SaveUser(account with { Shell = shell });
            return new Result(said + "Shell changed.\n");
        }
        var given = options.LastOrDefault(o => o.Option == 's').Value;
        Result Go() => given is not null ? Change(given) : Ask("", $"New shell [{account.Shell}]: ", false, "", Change);
        return user == "root" ? Go() : Ask("", "Password: ", true, stdin, password =>
            machine.PasswordMatches(user, password) ? Go() : Fail("chsh: PAM authentication failed: Authentication failure"));
    }
}
