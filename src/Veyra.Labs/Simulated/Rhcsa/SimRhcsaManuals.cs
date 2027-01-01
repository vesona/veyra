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
        return command switch
        {
            "man" => ManPage(args),
            "info" => InfoPage(args, user),
            "apropos" => Apropos(args, "apropos"),
            "whatis" => Whatis(args),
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

    // Packages that are not there at first, and whose pages arrive with them: "man auto.master" finds nothing until
    // autofs is installed.
    private static readonly HashSet<string> BringTheirPages = new(StringComparer.Ordinal)
    {
        "autofs", "bc", "createrepo_c", "flatpak", "httpd", "nano", "tree",
    };

    // Commands that run another one, whose --help belongs to that one: "sudo dnf --help".
    private static readonly HashSet<string> RunOthers = new(StringComparer.Ordinal)
    {
        "bash", "chroot", "env", "find", "nice", "nohup", "runuser", "script", "sh", "ssh", "su", "sudo", "timeout", "watch", "xargs",
    };

    /// <summary>
    /// What a command answers to --help. It is asked before the command itself, so that asking never does anything:
    /// "sudo reboot --help" must not restart the server.
    /// </summary>
    private Result? RhcsaHelp(string command, List<string> args)
    {
        // The shell answers for its own commands, and echo and test take the word as it is.
        if (command is "echo" or "test" or "true" or "false") return null;
        if (RhcsaManualPages.Entry("builtin/" + command) is { } builtin) return args is ["--help"] ? new Result(builtin, 2) : null;
        if (RunOthers.Contains(command) && args is not ["--help"]) return null;
        if (Help(command, args) is not { } help) return null;
        var missing = RhcsaManualPages.Names.Any(n => n.Word == command) && !InstalledNames().Any(n => n.Word == command);
        return missing ? null : new Result(help);
    }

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
        // The section may come before -k: "man -s 5 -k passwd".
        if (args is ["-s" or "--sections", var searched, "-k" or "--apropos", ..]) args = ["-k", "-s", searched, .. args.Skip(3)];
        switch (args[0])
        {
            case "-k" or "--apropos": return Apropos(args.Skip(1).ToList(), "man");
            case "-f" or "--whatis": return Whatis(args.Skip(1).ToList());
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

    // info, for one program. The practice server has no info files: a core utility's node is its manual page set out as info
    // sets it out, and for another program info shows the manual page, as the real one does.
    private Result InfoPage(List<string> args, string user)
    {
        // "-o FILE" writes the page into a file.
        var at = args.FindIndex(a => a is "-o" or "--output" || a.StartsWith("--output=", StringComparison.Ordinal));
        string? into = null;
        if (at >= 0)
        {
            var joined = args[at].Contains('=');
            if (!joined && at + 1 >= args.Count) return Fail($"info: option requires an argument -- 'o'");
            into = joined ? args[at]["--output=".Length..] : args[at + 1];
            args = [.. args[..at], .. args[(at + (joined ? 1 : 2))..]];
        }
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        if (names.Count == 0)
            return new Result("File: dir,  Node: Top,  This is the top of the INFO tree.\n\nType info NAME for one program, such as info ls or info tar.\n");
        if (names[0] == "coreutils" && names.Count > 1) names.RemoveAt(0);
        // A node may be named in full too: info coreutils 'ls invocation'.
        var name = names[0].Replace(" invocation", "", StringComparison.Ordinal);
        var found = Pages(name, null);
        if (found.Count == 0) return Fail($"info: No menu item '{name}' in node '(dir)Top'", 1);
        var head = Coreutils.Contains(name) ? $"File: coreutils.info,  Node: {name} invocation,  Up: Top" : $"File: *manpages*,  Node: {name},  Up: (dir)";
        var page = RhcsaManualPages.Entry("man/" + found[0].Page) ?? "";
        var text = $"{head}\n\n{(Coreutils.Contains(name) ? AsInfo(name, Plain(page)) : page)}";
        // Into a file with -o goes this one node. What its menu leads to comes along only with --subnodes, or with ">".
        if (into is not null && name == "ls" && !args.Contains("--subnodes"))
            text = $"{head}\n\nThe 'ls' program lists information about files (of any type, including directories).\n\n* Menu:\n\n* Which files are listed::\n* What information is listed::\n* Sorting the output::\n* Formatting the file names::\n";
        if (into is not null) return Write(Full(into), Plain(text), user) is { } why ? Fail($"info: {into}: {why}") : new Result("");
        return Read(text, $"/usr/share/info/{(Coreutils.Contains(name) ? "coreutils" : name)}.info.gz", $"info {name}");
    }

    // A manual page set out as an info node: a heading with a line under it, and each option quoted on a line of its own
    // above what it does.
    private static string AsInfo(string name, string page)
    {
        // Info neither splits a word at the end of a line nor pads a line to fill it.
        var lines = Regex.Replace(page, "\u2010\n +", "").Split('\n');
        static string Tight(string words) => Regex.Replace(words.Trim(), " {2,}", " ");
        var title = lines.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(name + " - ", StringComparison.Ordinal));
        var heading = $"'{name}': {(title is null ? name : title[(name.Length + 3)..])}";
        var text = new StringBuilder().Append(heading).Append('\n').Append('=', heading.Length).Append("\n\n");
        var at = Array.FindIndex(lines, l => l == "SYNOPSIS");
        if (at < 0) return page;
        var section = "SYNOPSIS";
        // The last line of a manual page is its footer.
        foreach (var line in lines[(at + 1)..].Reverse().SkipWhile(l => l.Length == 0).Skip(1).Reverse())
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0])) section = line;
            else if (section == "SYNOPSIS" && line.Length > 0) text.Append("Synopsis:  ").Append(line.Trim()).Append('\n');
            else if (line.StartsWith("       -", StringComparison.Ordinal))
            {
                var option = line.Trim();
                var gap = option.IndexOf("  ", StringComparison.Ordinal);
                foreach (var spelled in (gap < 0 ? option : option[..gap]).Split(", ")) text.Append('\'').Append(spelled).Append("'\n");
                if (gap >= 0) text.Append("     ").Append(Tight(option[gap..])).Append('\n');
            }
            else if (line.StartsWith("              ", StringComparison.Ordinal)) text.Append("     ").Append(Tight(line)).Append('\n');
            else text.Append(Tight(line)).Append('\n');
        }
        return text.ToString();
    }

    private static bool IsSection(string word) => word.Length is 1 or 2 && char.IsAsciiDigit(word[0]);

    private static string PathOf(RhcsaManualPages.Name name)
    {
        var dot = name.Page.LastIndexOf('.');
        return $"/usr/share/man/man{name.Page[(dot + 1)..]}/{name.Page}.gz";
    }

    private IEnumerable<RhcsaManualPages.Name> InstalledNames()
    {
        var absent = BringTheirPages.Where(p => !machine.IsInstalled(p)).ToHashSet(StringComparer.Ordinal);
        return RhcsaManualPages.Names.Where(n => !absent.Contains(n.Package));
    }

    private List<RhcsaManualPages.Name> Pages(string name, string? section) => InstalledNames()
        .Where(n => n.Word == name && (section is null || n.Section == section))
        .OrderBy(n => SectionOrder.IndexOf(n.Section[..1], StringComparison.Ordinal))
        .ToList();

    private static string Listed(RhcsaManualPages.Name n) => $"{$"{n.Word} ({n.Section})",-20} - {n.Summary}\n";

    // "man -k word": every name whose name or summary holds one of the words, which may be patterns.
    // -s keeps to some sections, -a wants every word, -e whole words only.
    private Result Apropos(List<string> args, string program)
    {
        HashSet<string>? sections = null;
        bool every = false, whole = false;
        List<string> words = [];
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case ['-', 's', _, ..] joined: sections = [.. joined[2..].Split(',', ':')]; break;
                case "-s" or "--sections" or "--section":
                    if (++i == args.Count) return Fail($"{program}: option requires an argument -- 's'\n{TryHelp(program)}");
                    sections = [.. args[i].Split(',', ':')];
                    break;
                // To man itself, -a means something else, so there it does not narrow the list.
                case "-a" or "--and": every = program != "man"; break;
                case "-e" or "--exact": whole = true; break;
                case "-r" or "--regex" or "-l" or "--long": break;
                case var word when word.StartsWith('-') && word.Length > 1:
                    return Fail($"{program}: invalid option -- '{word.TrimStart('-')}'\n{TryHelp(program)}");
                case var word: words.Add(word); break;
            }
        }
        if (words.Count == 0) return Fail("apropos what?");

        var names = InstalledNames().Where(n => sections is null || sections.Contains(n.Section)).ToList();
        var found = words.Select(word =>
        {
            var pattern = Pattern(whole ? $@"\b(?:{word})\b" : word, ignoreCase: true);
            return names.Where(n => Matches(pattern, n.Word) || Matches(pattern, n.Summary)).ToHashSet();
        }).ToList();
        var listed = every ? found.Aggregate((a, b) => [.. a.Intersect(b)]) : found.SelectMany(f => f).ToHashSet();
        var errors = string.Concat(words.Where((_, i) => found[i].Count == 0).Select(word => $"{word}: nothing appropriate.\n"));
        var lines = new SortedSet<string>(listed.Select(Listed), StringComparer.Ordinal);
        return new Result(string.Concat(lines), found.All(f => f.Count == 0) ? 16 : 0, errors);
    }

    private static string TryHelp(string program) => $"Try '{program} --help' or '{program} --usage' for more information.";

    private Result Whatis(List<string> words)
    {
        string? section = null;
        if (words is ["-s" or "--sections", var chosen, ..]) (section, words) = (chosen, words.Skip(2).ToList());
        if (words.Count == 0) return Fail("whatis what?");
        var said = new StringBuilder();
        var errors = new StringBuilder();
        foreach (var word in words)
        {
            var found = Pages(word, section);
            foreach (var name in found) said.Append(Listed(name));
            if (found.Count == 0) errors.Append($"{word}: nothing appropriate.\n");
        }
        return new Result(said.ToString(), said.Length == 0 ? 16 : 0, errors.ToString());
    }

    /// <summary>What was typed as a pattern, or as plain text when it is not a valid one.</summary>
    internal static Regex Pattern(string typed, bool ignoreCase)
    {
        var options = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        try { return new Regex(typed, options, SimMachine.LongestMatch); }
        catch (ArgumentException) { return new Regex(Regex.Escape(typed), options, SimMachine.LongestMatch); }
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
