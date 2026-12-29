using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>The tests of find that the practice server has on top: by time, by inode and -ls.</summary>
public sealed partial class SimCommands
{
    private sealed partial class FindRun
    {
        private Func<Found, bool>? PracticeTest(string option)
        {
            if (option is "-samefile" or "-links" or "-inum")
            {
                if (_at + 1 >= _words.Count) return Wrong($"find: missing argument to `{option}'");
                _at += 2;
                return TimeTest(option, _words[_at - 1]);
            }
            // Files left behind by a deleted account carry a bare number that no account or group has.
            if (option is "-nouser" or "-nogroup")
            {
                _at++;
                return option == "-nouser" ? f => !machine.UserExists(f.File.Owner) : f => !machine.GroupExists(f.File.Group);
            }
            if (option is "-xdev" or "-mount")
            {
                _at++;
                _oneFileSystem = true;
                return _ => true;
            }
            // The same as -print, into a file.
            if (option == "-fprint" && _at + 1 < _words.Count)
            {
                var list = shell.Full(_words[_at + 1]);
                if (shell.Write(list, "", user, false) is { } why) return Wrong($"find: ‘{_words[_at + 1]}’: {why}");
                _at += 2;
                _hasAction = true;
                return f => shell.Write(list, f.Shown + "\n", user, true) is null;
            }
            if (option != "-ls") return null;
            _at++;
            _hasAction = true;
            return f =>
            {
                var blocks = f.File.IsDirectory ? 4 : f.File.Link is not null ? 0 : (shell.Bytes(f.File) + 4095) / 4096 * 4;
                _output.Append(CultureInfo.InvariantCulture,
                    $"{machine.InodeOf(f.File),9} {blocks,6} {Symbolic(f.File)} {shell.LinkCount(f.Path, f.File),3} {f.File.Owner,-8} {f.File.Group,-8} {shell.Bytes(f.File),8} {shell.Stamp(f.File.Modified)} {f.Shown}{(f.File.Link is { } to ? " -> " + to : "")}\n");
                return true;
            };
        }

        private Func<Found, bool>? TimeTest(string option, string value)
        {
            if (option == "-newer")
            {
                if (!machine.Files.TryGetValue(shell.Full(value), out var other)) return Wrong($"find: ‘{value}’: No such file or directory");
                return f => f.File.Modified > other.Modified;
            }
            if (option == "-samefile")
            {
                if (!machine.Files.TryGetValue(shell.Full(value), out var same)) return Wrong($"find: ‘{value}’: No such file or directory");
                return f => ReferenceEquals(f.File, same);
            }
            if (option is not ("-mtime" or "-mmin" or "-ctime" or "-cmin" or "-atime" or "-amin" or "-links" or "-inum")) return null;
            var sign = value.Length > 0 && value[0] is '+' or '-' ? value[0] : ' ';
            if (!long.TryParse(sign == ' ' ? value : value[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                return Wrong($"find: invalid argument `{value}' to `{option}'");
            bool Fits(long found) => sign == '+' ? found > count : sign == '-' ? found < count : found == count;
            if (option == "-links") return f => Fits(shell.LinkCount(f.Path, f.File));
            if (option == "-inum") return f => Fits(machine.InodeOf(f.File));
            // Only the time of the last change is kept, so the other two times are taken to be the same.
            var days = option.EndsWith("time", StringComparison.Ordinal);
            return f =>
            {
                var age = machine.Now - f.File.Modified;
                return Fits((long)Math.Floor(days ? age.TotalDays : Math.Ceiling(age.TotalMinutes)));
            };
        }
    }
}
