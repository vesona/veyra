using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>The less common tests of find: by pattern, kind, number and date, and the fields of -printf.</summary>
public sealed partial class SimCommands
{
    private sealed partial class FindRun
    {
        // How -regex reads its patterns: like Emacs unless -regextype says otherwise.
        private string _regexKind = "emacs";

        private const string RegexKinds = "‘findutils-default’, ‘ed’, ‘emacs’, ‘gnu-awk’, ‘grep’, ‘posix-awk’, ‘awk’, ‘posix-basic’, ‘posix-egrep’, ‘egrep’, ‘posix-extended’, ‘posix-minimal-basic’, ‘sed’";

        private Func<Found, bool>? RegexKind(string value)
        {
            if (!RegexKinds.Contains($"‘{value}’", StringComparison.Ordinal)) return Wrong($"find: Unknown regular expression type ‘{value}’; valid types are {RegexKinds}.");
            _regexKind = value;
            return _ => true;
        }

        // -regex has to match the whole path.
        private Func<Found, bool>? RegexTest(string value, bool anyCase)
        {
            var emacs = _regexKind is "emacs" or "findutils-default";
            var extended = emacs || _regexKind is "gnu-awk" or "posix-awk" or "awk" or "posix-egrep" or "egrep" or "posix-extended";
            var translated = PosixPattern.Translate(emacs ? FromEmacs(value) : value, extended, PatternReader.Grep, false, out var problem);
            if (translated is null) return Wrong($"find: failed to compile regular expression '{value}': {problem}");
            var pattern = PosixPattern.Build($@"\A(?:{translated})\z", (anyCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant);
            return f => pattern.IsMatch(f.Shown);
        }

        // Emacs groups with \( \) and \|, and has no { }. The rest reads like an extended pattern.
        private static string FromEmacs(string pattern)
        {
            var text = new StringBuilder();
            for (var i = 0; i < pattern.Length; i++)
            {
                if (pattern[i] == '\\' && i + 1 < pattern.Length)
                    text.Append(pattern[++i] is '(' or ')' or '|' ? pattern[i].ToString() : $"\\{pattern[i]}");
                else if (pattern[i] is '(' or ')' or '|' or '{' or '}') text.Append('\\').Append(pattern[i]);
                else text.Append(pattern[i]);
            }
            return text.ToString();
        }

        private static Func<Found, bool> LinkTest(string option, string value)
        {
            var glob = Glob(value, option == "-ilname");
            return f => f.File.Link is { } to && glob.IsMatch(to);
        }

        // -type f,d: any of the kinds. -xtype asks about what a link leads to.
        private Func<Found, bool>? TypeTest(string option, string value)
        {
            if (value.Length == 0) return Wrong($"find: Arguments to {option} should contain at least one letter");
            for (var i = 0; i < value.Length; i++)
            {
                if (i % 2 == 1 && value[i] != ',') return Wrong($"find: Must separate multiple arguments to {option} using: ','");
                if (i % 2 == 0 && !"bcdpfls".Contains(value[i], StringComparison.Ordinal)) return Wrong($"find: Unknown argument to {option}: {value[i]}");
            }
            if (value[^1] == ',') return Wrong($"find: Last file type in list argument to {option} is missing, i.e., list is ending on: ','");
            return f => value.Contains(option == "-xtype" && f.File.Link is not null ? (Leads(f)?.Kind ?? 'l') : KindOf(f.File), StringComparison.Ordinal);
        }

        private static char KindOf(SimFile file) => file.Link is not null ? 'l' : file.IsDirectory ? 'd' : 'f';

        // What the link leads to, or null when that is missing.
        private (SimFile File, char Kind)? Leads(Found f) =>
            machine.Files.TryGetValue(shell.Follow(f.Path), out var file) && file.Link is null ? (file, KindOf(file)) : null;

        private Func<Found, bool>? NumberTest(string option, string value)
        {
            var sign = value.Length > 0 && value[0] is '+' or '-' ? value[0] : ' ';
            if (!long.TryParse(sign == ' ' ? value : value[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var wanted))
                return Wrong($"find: non-numeric argument to {option}: ‘{value}’");
            return f =>
            {
                var id = option == "-uid" ? shell.Id(f.File.Owner) : shell.Id(f.File.Group);
                return sign == '+' ? id > wanted : sign == '-' ? id < wanted : id == wanted;
            };
        }

        private Func<Found, bool>? ChangedAfter(string value) =>
            shell.ReadTime(value) is { } limit ? f => f.File.Modified > limit : Wrong($"find: I cannot figure out how to interpret ‘{value}’ as a date or time");

        // -printf: the fields of a file, each with an optional width, and the usual backslash letters.
        private Func<Found, bool>? PrintFormat()
        {
            if (_at + 1 >= _words.Count) return Wrong("find: missing argument to `-printf'");
            var parts = new List<Func<Found, string>>();
            var format = _words[_at + 1];
            for (var i = 0; i < format.Length; i++)
            {
                if (format[i] == '\\' && i + 1 < format.Length)
                {
                    var letter = format[++i];
                    if (letter == 'c') break;
                    var digits = 0;
                    while (digits < 3 && i + digits < format.Length && format[i + digits] is >= '0' and <= '7') digits++;
                    var at = @"abfnrtv\".IndexOf(letter, StringComparison.Ordinal);
                    if (digits == 0 && at < 0) _warnings.Append($"find: warning: unrecognized escape `\\{letter}'\n");
                    var text = digits > 0 ? ((char)(SimMachine.Octal(format.Substring(i, digits)) & 255)).ToString() : at >= 0 ? "\a\b\f\n\r\t\v\\"[at].ToString() : $"\\{letter}";
                    i += Math.Max(digits - 1, 0);
                    parts.Add(_ => text);
                    continue;
                }
                if (format[i] != '%')
                {
                    var plain = format[i].ToString();
                    parts.Add(_ => plain);
                    continue;
                }
                var field = Regex.Match(format[i..], @"\A%([-0 +#]*)([0-9]{0,4})(?:\.([0-9]{0,4}))?([ACT].|.)", RegexOptions.Singleline | RegexOptions.CultureInvariant);
                if (!field.Success) return Wrong("find: error: % at end of format string");
                i += field.Length - 1;
                var name = field.Groups[4].Value;
                if (name == "%") parts.Add(_ => "%");
                else if (Field(name) is not { } value)
                {
                    var whole = field.Value;
                    _warnings.Append($"find: warning: unrecognized format directive `%{name[0]}'\n");
                    parts.Add(_ => whole);
                }
                else
                {
                    var width = field.Groups[2].Length > 0 ? int.Parse(field.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                    var most = field.Groups[3].Success ? field.Groups[3].Length > 0 ? int.Parse(field.Groups[3].Value, CultureInfo.InvariantCulture) : 0 : int.MaxValue;
                    var left = field.Groups[1].Value.Contains('-');
                    parts.Add(f =>
                    {
                        var text = value(f);
                        if (text.Length > most) text = text[..most];
                        return left ? text.PadRight(width) : text.PadLeft(width);
                    });
                }
            }
            _at += 2;
            _hasAction = true;
            return f =>
            {
                foreach (var part in parts) _output.Append(part(f));
                return true;
            };
        }

        // The field a -printf letter stands for, or null.
        private Func<Found, string>? Field(string name)
        {
            static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
            long Blocks(Found f) => f.File.Link is not null ? 0 : f.File.IsDirectory ? 8 : (shell.Bytes(f.File) + 4095) / 4096 * 8;
            const string Whole = "%a %b %e %H:%M:%S.0000000000 %Y";
            return name[0] switch
            {
                'p' => f => f.Shown,
                'P' => f => f.Depth == 0 ? "" : string.Join('/', f.Shown.Split('/')[^f.Depth..]),
                'f' => f => f.Name,
                'h' => f => f.Shown.LastIndexOf('/') is var slash && slash < 0 ? "." : f.Shown[..slash],
                'H' => f => f.Depth == 0 ? f.Shown : string.Join('/', f.Shown.Split('/')[..^f.Depth]) is { Length: > 0 } start ? start : "/",
                's' => f => Number(shell.Bytes(f.File)),
                'u' => f => f.File.Owner,
                'g' => f => f.File.Group,
                'U' => f => Number(shell.Id(f.File.Owner)),
                'G' => f => Number(shell.Id(f.File.Group)),
                'm' => f => Convert.ToString(f.File.Mode & 0xFFF, 8),
                'M' => f => Symbolic(f.File),
                'y' => f => KindOf(f.File).ToString(),
                'Y' => f => f.File.Link is null ? KindOf(f.File).ToString() : Leads(f) is { } to ? to.Kind.ToString() : "N",
                'l' => f => f.File.Link ?? "",
                'd' => f => Number(f.Depth),
                'n' => f => Number(shell.LinkCount(f.Path, f.File)),
                'i' => f => Number(machine.InodeOf(f.File)),
                'b' => f => Number(Blocks(f)),
                'k' => f => Number(Blocks(f) / 2),
                // Only the time of the last change is kept, so the other two are the same.
                't' or 'a' or 'c' => f => shell.TimeText(Whole, shell.Instant(f.File.Modified), false),
                'T' or 'A' or 'C' when name.Length > 1 => name[1] switch
                {
                    '@' => f => shell.Instant(f.File.Modified).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + ".0000000000",
                    '+' => f => shell.TimeText("%Y-%m-%d+%H:%M:%S.0000000000", shell.Instant(f.File.Modified), false),
                    'S' => f => shell.TimeText("%S.0000000000", shell.Instant(f.File.Modified), false),
                    'T' or 'X' => f => shell.TimeText("%H:%M:%S.0000000000", shell.Instant(f.File.Modified), false),
                    var letter => f => shell.TimeText($"%{letter}", shell.Instant(f.File.Modified), false),
                },
                _ => null,
            };
        }
    }
}
