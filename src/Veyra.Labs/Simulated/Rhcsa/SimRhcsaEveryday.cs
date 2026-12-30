using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Everyday commands a Rocky learner types that no other practice area owns.</summary>
public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaEverydayNames = ["alias", "cal", "clear", "history", "md5sum", "sha1sum", "sha384sum", "sha512sum", "sync", "unalias", "whereis"];

    // What a fresh Rocky account has, from /etc/profile.d and its .bashrc.
    private static readonly Dictionary<string, string> CommonAliases = new(StringComparer.Ordinal)
    {
        ["l."] = "ls -d .* --color=auto",
        ["ll"] = "ls -l --color=auto",
        ["ls"] = "ls --color=auto",
        ["grep"] = "grep --color=auto",
        ["egrep"] = "egrep --color=auto",
        ["fgrep"] = "fgrep --color=auto",
    };
    private SortedDictionary<string, string> _aliases = new(CommonAliases, StringComparer.Ordinal);

    /// <summary>The variables Tab can fill in after a "$".</summary>
    internal IEnumerable<string> VariableNames() => Environment(User).Select(v => v.Name).Concat(["HOSTNAME", "HOSTTYPE"]).Concat(_variables.Keys).Distinct().Order(StringComparer.Ordinal);

    // What the shell itself says about a name it cannot run starts with "bash: ", and a path says the file is not there.
    private Result AsLoginShell(List<string> args, Result result)
    {
        var name = args[0];
        if (Nesting > 0 || result.Code is not (1 or 127)) return result;
        if (args is ["sudo", var asked, ..] && result.Error == $"{asked}: command not found\n") return result with { Error = $"sudo: {asked}: command not found\n" };
        if (result.Error != $"{name}: command not found\n") return result;
        var why = name.Contains('/') && !machine.Files.ContainsKey(Follow(Full(name))) ? "No such file or directory" : "command not found";
        return result with { Error = $"bash: {name}: {why}\n" };
    }

    // Puts an alias in place of the command's name. bash does this only for what is typed, not in scripts.
    private void ExpandAlias(List<string> args)
    {
        if (Nesting > 0 || args.Count == 0 || !_aliases.TryGetValue(args[0], out var value)) return;
        // Colour is the terminal's business here, so an alias that only adds it changes nothing.
        var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w != "--color=auto").ToList();
        if (words.Count == 0) return;
        args.RemoveAt(0);
        args.InsertRange(0, words);
    }

    private Result? RhcsaEveryday(string command, List<string> args, string stdin, string user) => command switch
    {
        "rm" or "cp" or "mv" => AskFirst(command, args, stdin, user),
        "history" => HistoryCommand(args),
        "alias" => AliasCommand(args),
        "unalias" => Unalias(args),
        "cal" => Calendar(args),
        "md5sum" => Md5(args, stdin, user),
        "sha1sum" => Checksums(command, args, stdin, user, bytes => Convert.ToHexStringLower(SHA1.HashData(bytes))),
        "sha384sum" => Checksums(command, args, stdin, user, bytes => Convert.ToHexStringLower(SHA384.HashData(bytes))),
        "sha512sum" => Checksums(command, args, stdin, user, bytes => Convert.ToHexStringLower(SHA512.HashData(bytes))),
        "whereis" => WhereIs(args),
        "clear" => new Result("\x1b[H\x1b[2J\x1b[3J"),
        // What is written is on the disk at once here.
        "sync" => args.FirstOrDefault(a => !a.StartsWith('-') && !machine.Files.ContainsKey(Full(a))) is { } missing
            ? Fail($"sync: error opening '{missing}': No such file or directory") : new Result(""),
        "touch" when args is ["-t" or "-d", _, _, ..] => TouchAt(args, user),
        _ => null,
    };

    private Result AliasCommand(List<string> args)
    {
        static string Line(string name, string value) => $"alias {name}='{value}'\n";
        if (args is [] or ["-p"]) return new Result(string.Concat(_aliases.Select(a => Line(a.Key, a.Value))));
        var output = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var arg in args)
        {
            var split = arg.IndexOf('=');
            if (split > 0) _aliases[arg[..split]] = arg[(split + 1)..];
            else if (_aliases.TryGetValue(arg, out var value)) output.Append(Line(arg, value));
            else errors.Append(CultureInfo.InvariantCulture, $"bash: alias: {arg}: not found\n");
        }
        return new Result(output.ToString(), errors.Length > 0 ? 1 : 0, errors.ToString());
    }

    private Result Unalias(List<string> args)
    {
        if (args is ["-a"]) { _aliases.Clear(); return new Result(""); }
        if (args.Count == 0) return Fail("unalias: usage: unalias [-a] name [name ...]", 2);
        var missing = args.Where(a => !_aliases.Remove(a)).Select(a => $"bash: unalias: {a}: not found\n").ToList();
        return new Result("", missing.Count > 0 ? 1 : 0, string.Concat(missing));
    }

    // "cal", "cal 2026" and "cal 12 2026", laid out as util-linux does.
    private Result Calendar(List<string> args)
    {
        var numbers = args.Select(a => int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1).ToArray();
        var today = machine.Now;
        var (month, year) = numbers switch
        {
            [] => (today.Month, today.Year),
            [var y] => (0, y),
            [var m, var y] => (m, y),
            _ => (-1, -1),
        };
        if (year is < 1 or > 9999 || month is < 0 or > 12) return Fail("cal: usage: cal [[month] year]", 1);
        if (month > 0) return new Result(string.Concat(Month(year, month, withYear: true).Select(l => l + "\n")));

        var text = new StringBuilder().Append(Centre(year.ToString(CultureInfo.InvariantCulture), 66).TrimEnd()).Append("\n\n");
        for (var first = 1; first <= 10; first += 3)
        {
            var months = new[] { Month(year, first, false), Month(year, first + 1, false), Month(year, first + 2, false) };
            for (var row = 0; row < months[0].Count; row++) text.Append(string.Join("   ", months.Select(m => m[row]))).Append('\n');
        }
        return new Result(text.ToString());
    }

    private static string Centre(string text, int width) => (new string(' ', Math.Max(0, (width - text.Length + 1) / 2)) + text).PadRight(width);

    private static List<string> Month(int year, int month, bool withYear)
    {
        var name = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month);
        List<string> lines = [Centre(withYear ? $"{name} {year}" : name, 20), "Su Mo Tu We Th Fr Sa"];
        var cells = Enumerable.Repeat("  ", (int)new DateTime(year, month, 1).DayOfWeek)
            .Concat(Enumerable.Range(1, DateTime.DaysInMonth(year, month)).Select(d => d.ToString(CultureInfo.InvariantCulture).PadLeft(2)))
            .ToList();
        for (var i = 0; i < 42; i += 7) lines.Add(string.Join(' ', cells.Skip(i).Take(7)).PadRight(20));
        return lines;
    }

#pragma warning disable CA5351 // It is what md5sum computes; nothing is protected by it.
    private Result Md5(List<string> args, string stdin, string user) =>
        Checksums("md5sum", args, stdin, user, bytes => Convert.ToHexStringLower(MD5.HashData(bytes)));
#pragma warning restore CA5351

    private Result WhereIs(List<string> args)
    {
        if (args.Count == 0) return Fail("whereis: bad usage", 1);
        var output = new StringBuilder();
        foreach (var name in args.Where(a => !a.StartsWith('-')))
        {
            output.Append(name).Append(':');
            if (Has(machine, name)) output.Append(" /usr/bin/").Append(name);
            if (machine.Files.ContainsKey("/etc/" + name)) output.Append(" /etc/").Append(name);
            foreach (var section in InstalledNames().Where(p => p.Word == name).Select(p => p.Section).Distinct())
                output.Append(CultureInfo.InvariantCulture, $" /usr/share/man/man{section[0]}/{name}.{section}.gz");
            output.Append('\n');
        }
        return new Result(output.ToString());
    }

    // "touch -t 202601010000 file" and "touch -d '2026-01-01' file" set the time they name.
    private Result TouchAt(List<string> args, string user)
    {
        var (option, stamp) = (args[0], args[1]);
        DateTime time;
        if (option == "-t")
        {
            var dot = stamp.IndexOf('.');
            var seconds = dot >= 0 ? stamp[(dot + 1)..] : "00";
            var digits = dot >= 0 ? stamp[..dot] : stamp;
            if (digits.Length == 8) digits = machine.Now.Year.ToString(CultureInfo.InvariantCulture) + digits;
            else if (digits.Length == 10) digits = "20" + digits;
            if (!DateTime.TryParseExact(digits + seconds, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
                return Fail($"touch: invalid date format ‘{stamp}’");
        }
        else if (ReadTime(stamp) is { } read) time = read;
        else return Fail($"touch: invalid date format ‘{stamp}’");

        var names = args.Skip(2).ToList();
        var result = Touch(names, user, create: true);
        foreach (var name in names)
            if (result.Code == 0 && machine.Files.TryGetValue(Follow(Full(name)), out var file)) file.Modified = time;
        return result;
    }
}

public sealed partial class SimMachine
{
    /// <summary>The files a fresh Rocky install has that the everyday tasks and lessons read.</summary>
    private void SetUpEveryday()
    {
        Files.TryAdd("/etc/services", new SimFile { Content = Services });
        MakeFolder("/etc/sysconfig");
    }

    private const string Services = """
        # /etc/services:
        # service-name  port/protocol  [aliases ...]   [# comment]
        ftp             21/tcp
        ssh             22/tcp                          # The Secure Shell (SSH) Protocol
        ssh             22/udp                          # The Secure Shell (SSH) Protocol
        telnet          23/tcp
        smtp            25/tcp          mail
        domain          53/tcp                          # name-domain server
        domain          53/udp
        bootps          67/udp                          # BOOTP server
        http            80/tcp          www www-http    # WorldWideWeb HTTP
        kerberos        88/tcp          kerberos5 krb5  # Kerberos v5
        ntp             123/udp
        imap            143/tcp         imap2           # Interim Mail Access Proto v2
        ldap            389/tcp
        https           443/tcp                         # http protocol over TLS/SSL
        microsoft-ds    445/tcp
        nfs             2049/tcp        nfsd shilp      # Network File System
        cockpit         9090/tcp        websm           # Cockpit web console

        """;
}
