using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Looking things up on the practice server, as in the exam: man, man -k, man -f, apropos, whatis, --help, the shell's
/// help, and less for reading all of them.
/// </summary>
public sealed partial class SimCommands
{
    /// <summary>A page that a command wants shown full screen. The terminal takes it and runs the pager.</summary>
    internal sealed record PagerPage(string Text, string File, string? Manual);

    internal PagerPage? WantedPage { get; private set; }

    internal PagerPage? TakePage()
    {
        var page = WantedPage;
        WantedPage = null;
        return page;
    }

    // As man does, the lowest section wins, with administration commands right after user commands.
    private const string SectionOrder = "1 8 2 3 4 5 6 7 9";

    private static readonly Dictionary<string, string> ShortWords = new(StringComparer.Ordinal)
    {
        ["c"] = "connection", ["con"] = "connection", ["conn"] = "connection", ["mod"] = "modify", ["a"] = "address",
        ["addr"] = "address", ["r"] = "route", ["l"] = "link", ["dev"] = "device", ["d"] = "device",
    };

    /// <summary>The practice server's answer to a command about reading documentation. Null leaves it to the others.</summary>
    private Result? RhcsaManuals(string command, List<string> args, string stdin, string user)
    {
        if (Help(command, args) is { } help) return Read(help, command + " --help", null);
        return command switch
        {
            "man" => ManPage(args),
            "info" => machine.IsInstalled("info") ? InfoPage(args) : Fail("bash: info: command not found", 127),
            "apropos" => Apropos(args, "apropos"),
            "whatis" => Whatis(args, "whatis"),
            "mandb" => user == "root" ? new Result("") : Fail("mandb: can't write to /var/cache/man: Permission denied"),
            "help" when args is [var name] && RhcsaManualPages.Entry("builtin/" + name) is { } text => new Result(text),
            // With nothing to show full screen (a pipe), less passes its input on, which the ordinary shell does.
            "less" or "more" when _toTerminal => Less(command, args, stdin, user),
            _ => null,
        };
    }

    // Text goes through the pager when it would reach the screen, and straight through into a pipe or a file.
    private Result Read(string text, string file, string? manual)
    {
        var page = new PagerPage(text, file, manual);
        if (!_toTerminal || manual is null) return new Result(Plain(text));
        WantedPage = page;
        return new Result("");
    }

    /// <summary>A page without its marks for bold and underline, as a pipe or a file gets it.</summary>
    internal static string Plain(string text) => text.Replace("\x01", "").Replace("\x02", "").Replace("\x03", "");

    // "useradd --help", "semanage fcontext --help", "nmcli con add help": the real program's own words.
    private static string? Help(string command, List<string> args)
    {
        var dashed = args.Contains("--help");
        if (!dashed && !(command is "nmcli" or "ip" && args.Count > 0 && args[^1] == "help")) return null;
        var words = args.TakeWhile(a => a != "--help" && a != "help").Where(a => !a.StartsWith('-'))
            .Select(a => ShortWords.GetValueOrDefault(a, a)).ToList();
        // The longest heading that has a text of its own: "nmcli connection add", then "nmcli connection", then "nmcli".
        for (var count = Math.Min(2, words.Count); count >= 0; count--)
            if (RhcsaManualPages.Entry("help/" + string.Join(' ', words.Take(count).Prepend(command))) is { } text) return text;
        return null;
    }

    private Result ManPage(List<string> args)
    {
        if (args.Count == 0) return Fail("What manual page do you want?\nFor example, try 'man man'.");
        switch (args[0])
        {
            case "-k" or "--apropos": return Apropos(args.Skip(1).ToList(), "man");
            case "-f" or "--whatis": return Whatis(args.Skip(1).ToList(), "man");
            case "-K" or "--global-apropos": return Fail("man: searching inside every page (-K) is not simulated here. Use man -k, then / inside the page.");
        }
        var where = args.Remove("-w") | args.Remove("--where") | args.Remove("--path");
        var all = args.Remove("-a") | args.Remove("--all");
        if (args.FirstOrDefault(a => a.StartsWith('-') && a is not ("-s" or "--sections")) is { } option)
            return Fail($"man: invalid option -- '{option.TrimStart('-')}'");
        string? section = null;
        if (args is ["-s" or "--sections", var chosen, ..]) (section, args) = (chosen, args.Skip(2).ToList());
        else if (args.Count > 1 && IsSection(args[0])) (section, args) = (args[0], args.Skip(1).ToList());

        var said = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        foreach (var name in args)
        {
            var found = Pages(name, section);
            // "man passwd.5" works too.
            if (found.Count == 0 && section is null && name.LastIndexOf('.') is var dot && dot > 0 && IsSection(name[(dot + 1)..]))
                found = Pages(name[..dot], name[(dot + 1)..]);
            if (found.Count == 0)
            {
                errors.Append($"No manual entry for {name}{(section is null ? "" : $" in section {section}")}\n");
                code = 16;
                continue;
            }
            foreach (var each in all ? found : found.Take(1))
            {
                if (where) said.Append(PathOf(each) + "\n");
                else if (args.Count == 1 && !all) return Read(RhcsaManualPages.Entry("man/" + each.Page) ?? "", PathOf(each), $"{each.Word}({each.Section})");
                else said.Append(Plain(RhcsaManualPages.Entry("man/" + each.Page) ?? ""));
            }
        }
        return new Result(said.ToString(), code, errors.ToString());
    }

    // The programs that come in coreutils, whose info pages are nodes of one manual.
    private static readonly HashSet<string> Coreutils = new(StringComparer.Ordinal)
    {
        "basename", "cat", "chcon", "chgrp", "chmod", "chown", "cp", "cut", "date", "dd", "df", "dirname", "du", "echo", "env", "head", "id", "ln", "ls",
        "md5sum", "mkdir", "mv", "nproc", "pwd", "readlink", "rm", "rmdir", "sort", "stat", "tail", "tee", "touch", "tr", "uname", "uniq", "wc", "whoami",
    };

    // info, for one program. The words under its heading are the manual page's: the practice server has no info files.
    private Result InfoPage(List<string> args)
    {
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (names.Count == 0)
            return new Result("File: dir,  Node: Top,  This is the top of the INFO tree.\n\nType info NAME for one program, such as info ls or info tar.\n");
        if (names[0] == "coreutils" && names.Count > 1) names.RemoveAt(0);
        var name = names[0];
        var found = Pages(name, null);
        if (found.Count == 0) return Fail($"info: No menu item '{name}' in node '(dir)Top'", 1);
        var head = Coreutils.Contains(name) ? $"File: coreutils.info,  Node: {name} invocation,  Up: Top" : $"File: *manpages*,  Node: {name},  Up: (dir)";
        return Read($"{head}\n\n{RhcsaManualPages.Entry("man/" + found[0].Page)}", $"/usr/share/info/{(Coreutils.Contains(name) ? "coreutils" : name)}.info.gz", $"info {name}");
    }

    private static bool IsSection(string word) => word.Length is 1 or 2 && char.IsAsciiDigit(word[0]);

    private static string PathOf(RhcsaManualPages.Name name)
    {
        var dot = name.Page.LastIndexOf('.');
        return $"/usr/share/man/man{name.Page[(dot + 1)..]}/{name.Page}.gz";
    }

    private static List<RhcsaManualPages.Name> Pages(string name, string? section) => RhcsaManualPages.Names
        .Where(n => n.Word == name && (section is null || n.Section == section))
        .OrderBy(n => SectionOrder.IndexOf(n.Section[..1], StringComparison.Ordinal))
        .ToList();

    private static string Listed(RhcsaManualPages.Name n) => $"{$"{n.Word} ({n.Section})",-20} - {n.Summary}\n";

    // "man -k word": every name whose name or summary holds one of the words, which may be patterns.
    private static Result Apropos(List<string> words, string program)
    {
        if (words.Count == 0) return Fail($"{program}: apropos what?");
        var lines = new SortedSet<string>(StringComparer.Ordinal);
        var errors = new StringBuilder();
        foreach (var word in words)
        {
            var found = false;
            var pattern = Pattern(word, ignoreCase: true);
            foreach (var name in RhcsaManualPages.Names)
            {
                if (!Matches(pattern, name.Word) && !Matches(pattern, name.Summary)) continue;
                lines.Add(Listed(name));
                found = true;
            }
            if (!found) errors.Append($"{word}: nothing appropriate.\n");
        }
        return new Result(string.Concat(lines), lines.Count == 0 ? 16 : 0, errors.ToString());
    }

    private static Result Whatis(List<string> words, string program)
    {
        if (words.Count == 0) return Fail($"{program}: whatis what?");
        var said = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var word in words)
        {
            var found = Pages(word, null);
            foreach (var name in found) said.Append(Listed(name));
            if (found.Count == 0) errors.Append($"{word}: nothing appropriate.\n");
        }
        return new Result(said.ToString(), said.Length == 0 ? 16 : 0, errors.ToString());
    }

    /// <summary>What was typed as a pattern, or as plain text when it is not a valid one.</summary>
    internal static Regex Pattern(string typed, bool ignoreCase)
    {
        var options = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        try { return new Regex(typed, options, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { return new Regex(Regex.Escape(typed), options, TimeSpan.FromMilliseconds(200)); }
    }

    private static bool Matches(Regex pattern, string text)
    {
        try { return pattern.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private Result? Less(string command, List<string> args, string stdin, string user)
    {
        var files = args.Where(a => !a.StartsWith('-')).ToList();
        if (files.Count > 1) return null;
        var text = stdin;
        if (files is [var file])
        {
            var (content, error) = Read(Full(file), user);
            if (content is null) return Fail($"{file}: {error}");
            text = content;
        }
        else if (stdin.Length == 0) return Fail(command == "less" ? "Missing filename (\"less --help\" for help)" : "more: bad usage");
        WantedPage = new PagerPage(text, files.FirstOrDefault() ?? "", null);
        return new Result("");
    }
}
