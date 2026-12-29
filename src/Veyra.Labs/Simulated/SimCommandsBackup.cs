namespace Veyra.Labs.Simulated;

/// <summary>What cp, mv and install share: keeping the file they would write over (-b, --backup, -S) and -t for the folder.</summary>
public sealed partial class SimCommands
{
    /// <summary>How the file in the way is kept: 's' simple (f~), 'n' numbered (f.~1~), 'e' numbered only when numbered ones are there.</summary>
    private sealed record Backups(char How, string Suffix);

    // For the one command that is running: how it keeps files, and the name each kept file got, for -v.
    private Backups? _backups;
    private readonly Dictionary<string, string> _keptAs = new(StringComparer.Ordinal);

    /// <summary>
    /// Takes the options the three commands share out of the words, and puts a -t folder last, where the rest of the code
    /// looks for it. Returns what the command complains of, or null.
    /// </summary>
    private Result? TakePlacing(string command, List<string> words, string user)
    {
        _backups = null;
        _keptAs.Clear();
        string? kind = null, suffix = null, folder = null;
        var kept = new List<string>();
        // The short options of each command that take a value of their own.
        var valued = command == "install" ? "Stmog" : "St";
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (word == "--") { kept.AddRange(words.Skip(i + 1)); break; }
            if (word.Length < 2 || word[0] != '-') { kept.Add(word); continue; }
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = word.IndexOf('=', StringComparison.Ordinal);
                var (name, value) = equals < 0 ? (word, null) : (word[..equals], word[(equals + 1)..]);
                if (name == "--backup") { kind = value ?? ""; continue; }
                if (name is "--suffix" or "--target-directory")
                {
                    if ((value ?? (i + 1 < words.Count ? words[++i] : null)) is not { } given) return Missing(command, $"option '{name}' requires an argument");
                    if (name == "--suffix") suffix = given;
                    else folder = given;
                    continue;
                }
                if (name == "--no-target-directory") continue;
                if (command == "install" && InstallLetter(name) is { } letter)
                {
                    kept.Add("-" + letter);
                    if (value is not null) kept.Add(value);
                    else if ("mog".Contains(letter) && i + 1 < words.Count) kept.Add(words[++i]);
                    continue;
                }
                kept.Add(word);
                continue;
            }
            var left = "-";
            for (var j = 1; j < word.Length; j++)
            {
                if (word[j] == 'b') { kind ??= ""; continue; }
                if (word[j] == 'T') continue;
                if (!valued.Contains(word[j])) { left += word[j]; continue; }
                if ((j + 1 < word.Length ? word[(j + 1)..] : i + 1 < words.Count ? words[++i] : null) is not { } given)
                    return Missing(command, $"option requires an argument -- '{word[j]}'");
                if (word[j] == 'S') suffix = given;
                else if (word[j] == 't') folder = given;
                else
                {
                    kept.Add($"{left}{word[j]}");
                    kept.Add(given);
                    left = "-";
                }
                break;
            }
            if (left.Length > 1) kept.Add(left);
        }
        words.Clear();
        words.AddRange(kept);
        if (folder is not null)
        {
            if (!machine.Files.TryGetValue(Follow(Full(folder)), out var there)) return Fail($"{command}: target directory '{folder}': No such file or directory");
            if (!there.IsDirectory) return Fail($"{command}: target directory '{folder}': Not a directory");
            if (words.TrueForAll(w => w.StartsWith('-'))) return Missing(command, "missing file operand");
            words.Add(folder.TrimEnd('/') + "/");
        }
        // -S by itself asks for a backup too.
        if (kind is null && suffix is null) return null;
        if (kind is null or "") kind = Value("VERSION_CONTROL", user) is { Length: > 0 } control ? control : "existing";
        if (suffix is null or "") suffix = Value("SIMPLE_BACKUP_SUFFIX", user) is { Length: > 0 } ending ? ending : "~";
        char? how = kind switch { "none" or "off" => ' ', "simple" or "never" => 's', "existing" or "nil" => 'e', "numbered" or "t" => 'n', _ => null };
        if (how is null)
            return Missing(command, $"invalid argument ‘{kind}’ for ‘backup type’\nValid arguments are:\n  - ‘none’, ‘off’\n  - ‘simple’, ‘never’\n  - ‘existing’, ‘nil’\n  - ‘numbered’, ‘t’");
        if (how != ' ') _backups = new Backups(how.Value, suffix);
        return null;
    }

    private static char? InstallLetter(string name) => name switch
    {
        "--mode" => 'm', "--owner" => 'o', "--group" => 'g', "--directory" => 'd', "--verbose" => 'v', "--preserve-timestamps" => 'p', _ => null,
    };

    /// <summary>Moves the file at a path to its backup name, when the command was told to keep what it replaces.</summary>
    /// <param name="shown">The path as it was typed, for -v.</param>
    private void KeepBackup(string path, string shown)
    {
        if (_backups is not { } how || !machine.Files.TryGetValue(path, out var file) || file.IsDirectory) return;
        var numbers = Children(Parent(path)).Where(p => p.StartsWith(path + ".~", StringComparison.Ordinal) && p.EndsWith('~'))
            .Select(p => int.TryParse(p[(path.Length + 2)..^1], out var n) ? n : 0).Where(n => n > 0).ToList();
        var ending = how.How == 'n' || how.How == 'e' && numbers.Count > 0 ? $".~{(numbers.Count > 0 ? numbers.Max() : 0) + 1}~" : how.Suffix;
        machine.Files.Remove(path);
        machine.Files[path + ending] = file;
        _keptAs[shown] = shown + ending;
    }

    // What -v adds to its line about a file that was replaced.
    private string BackupNote(string shown) => _keptAs.TryGetValue(shown, out var name) ? $" (backup: '{name}')" : "";
}
