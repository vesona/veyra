using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>What Tab also fills in on the practice server, as bash-completion does on Rocky.</summary>
public sealed partial class SimTerminal
{
    private static readonly string[] DnfVerbs = ["check-update", "clean", "group", "history", "info", "install", "list", "makecache",
        "provides", "reinstall", "remove", "repoinfo", "repolist", "repoquery", "search", "update", "upgrade"];
    private static readonly string[] MoreVerbs = ["get-default", "isolate", "list-unit-files", "mask", "poweroff", "reboot", "set-default", "unmask"];

    /// <summary>Everything the word could become, or null to complete it as on the other servers.</summary>
    private IEnumerable<string>? PracticeCompletions(List<string> words, string word, bool sudo)
    {
        if (word.StartsWith('$')) return _commands.VariableNames().Select(n => "$" + n);
        if (words.Count == 0) return null;
        var command = words[0];
        // Long options are read out of the command's own --help, which the manual pages carry.
        if (word.StartsWith("--", StringComparison.Ordinal))
            return LongOption().Matches(RhcsaManualPages.Entry("help/" + command) ?? "").Select(m => m.Value).Distinct().Order(StringComparer.Ordinal);
        if (word.StartsWith('-')) return null;
        var installed = _machine.Files.Keys.Where(k => k.StartsWith("/usr/lib/systemd/system/", StringComparison.Ordinal)).Select(k => k[(k.LastIndexOf('/') + 1)..]);
        return command switch
        {
            "man" or "whatis" or "whereis" when !word.Contains('/') => RhcsaManualPages.Names.Select(n => n.Word).Distinct().Order(StringComparer.Ordinal),
            "dnf" or "yum" when words.Count == 1 => DnfVerbs,
            "systemctl" when words.Count == 1 => Verbs.Concat(MoreVerbs).Order(StringComparer.Ordinal),
            "systemctl" => UnitNames().Concat(installed).Distinct().Order(StringComparer.Ordinal),
            "su" or "passwd" or "id" or "userdel" or "usermod" or "chage" => _machine.RhcsaUsers().Select(u => u.Name).Order(StringComparer.Ordinal),
            _ => null,
        };
    }

    [GeneratedRegex(@"(?<![\w-])--[a-z][\w-]+=?")]
    private static partial Regex LongOption();
}
