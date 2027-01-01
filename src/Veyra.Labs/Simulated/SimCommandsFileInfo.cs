using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>What can be asked about a file: stat, file and sha256sum.</summary>
public sealed partial class SimCommands
{
    private Result StatAll(List<string> args, string user)
    {
        var at = args.IndexOf("-c");
        var options = at >= 0 && at + 1 < args.Count ? args.GetRange(at, 2) : [];
        var names = args.Where((_, i) => options.Count == 0 || (i != at && i != at + 1)).ToList();
        if (names.Count == 0) return Missing("stat", "missing operand");
        var results = names.Select(n => Stat([.. options, n], user)).ToList();
        return new Result(string.Concat(results.Select(r => r.Output)), results.Max(r => r.Code), string.Concat(results.Select(r => r.Error)));
    }

    private Result Stat(List<string> args, string user)
    {
        string? format = null;
        var c = args.IndexOf("-c");
        if (c >= 0 && c + 1 < args.Count) { format = args[c + 1]; args.RemoveRange(c, 2); }
        if (args.Count == 0) return Fail("usage: stat [-c FORMAT] FILE");
        var path = Full(args[0]);
        if (!machine.Files.TryGetValue(path, out var file) || !Reachable(path, user))
            return Fail($"stat: cannot statx '{args[0]}': {(file is null ? "No such file or directory" : "Permission denied")}");
        var octal = Convert.ToString(file.Mode, 8);
        if (format is null)
        {
            var size = file.Link is null && file.IsDirectory ? LengthOf(path, file) : SizeOf(file);
            return new Result($"  File: {args[0]}\n  Size: {size,-10}\tBlocks: {(file.IsDirectory && size < 4096 ? 0 : (size + 4095) / 4096 * 8),-10} IO Block: 4096   {KindOf(file)}\n"
                + $"Access: ({octal.PadLeft(4, '0')}/{Symbolic(file)})  Uid: ({Id(file.Owner),5}/{file.Owner,8})   Gid: ({Id(file.Group),5}/{file.Group,8})\n"
                + $"Modify: {Instant(file.Modified).UtcDateTime:yyyy-MM-dd HH:mm:ss.fffffff}00 +0000\n");
        }
        // One pass, so that a "%s" inside a file's name stays as it is.
        return new Result(StatField().Replace(format, m => m.Value[1] switch
        {
            'a' => octal,
            'A' => Symbolic(file),
            'U' => file.Owner,
            'G' => file.Group,
            'u' => Id(file.Owner).ToString(CultureInfo.InvariantCulture),
            'g' => Id(file.Group).ToString(CultureInfo.InvariantCulture),
            'n' => args[0],
            's' => (file.Link is null && file.IsDirectory ? LengthOf(path, file) : SizeOf(file)).ToString(CultureInfo.InvariantCulture),
            'F' => KindOf(file),
            'h' => LinksTo(file).ToString(CultureInfo.InvariantCulture),
            'y' => Instant(file.Modified).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff'00' +0000", CultureInfo.InvariantCulture),
            _ => m.Value,
        }) + "\n");
    }

    [GeneratedRegex("%[aAUGugnsFhy]")] private static partial Regex StatField();

    private static long SizeOf(SimFile file) => file.Link is { } target ? target.Length : file.IsDirectory ? 4096 : file.Size > 0 ? file.Size : Encoding.UTF8.GetByteCount(file.Content);

    private static string KindOf(SimFile file) => file.Link is not null ? "symbolic link" : file.IsDirectory ? "directory"
        : file.Content.Length == 0 && file.Size == 0 ? "regular empty file" : "regular file";

    // A hard link is the same file under a second name; a folder is linked by itself, its parent and each folder in it.
    private int LinksTo(SimFile file)
    {
        if (!file.IsDirectory) return machine.Files.Values.Count(f => ReferenceEquals(f, file));
        var folder = machine.Files.First(f => ReferenceEquals(f.Value, file)).Key;
        return 2 + Children(folder).Count(c => machine.Files[c].IsDirectory);
    }

    private Result FileKind(List<string> operands, string user)
    {
        if (operands.Count == 0) return Fail("Usage: file [-bcCdEhikLlNnprsSvzZ0] [--apple] [--extension] [--mime-encoding]\n"
            + "            [--mime-type] [-e <testname>] [-F <separator>]  [-f <namefile>]\n"
            + "            [-m <magicfiles>] [-P <parameter=value>] [--exclude-quiet]\n            <file> ...\n"
            + "       file -C [-m <magicfiles>]\n       file [--help]");
        var width = operands.Max(o => o.Length) + 2;
        var output = new StringBuilder();
        foreach (var name in operands)
        {
            var path = Full(name);
            string kind;
            if (machine.Files.TryGetValue(path, out var link) && link.Link is { } target)
                kind = machine.Files.ContainsKey(Follow(path)) ? $"symbolic link to {target}" : $"broken symbolic link to {target}";
            else if (!machine.Files.TryGetValue(path, out var file) || !Reachable(path, user))
                kind = $"cannot open `{name}' ({(file is null ? "No such file or directory" : "Permission denied")})";
            else if (file.IsDirectory) kind = "directory";
            else if (!machine.Allows(file, user, 4)) kind = "regular file, no read permission";
            else if (file.Content.Length == 0) kind = "empty";
            else if (file.Content.StartsWith(SimMachine.ProgramStart, StringComparison.Ordinal))
                kind = $"{((file.Mode & SimMachine.Octal("4000")) != 0 ? "setuid " : (file.Mode & SimMachine.Octal("2000")) != 0 ? "setgid " : "")}ELF 64-bit LSB pie executable, x86-64, version 1 (SYSV), "
                    + "dynamically linked, interpreter /lib64/ld-linux-x86-64.so.2, for GNU/Linux 3.2.0, stripped";
            else if (file.Content.StartsWith("#!", StringComparison.Ordinal))
            {
                var first = file.Content.Split('\n')[0];
                var language = first.Contains("python") ? "Python script" : first.Contains("bash") ? "Bourne-Again shell script" : "POSIX shell script";
                kind = $"{language}, ASCII text executable";
            }
            else kind = file.Content.All(char.IsAscii) ? "ASCII text" : "Unicode text, UTF-8 text";
            output.Append((name + ":").PadRight(width)).Append(kind).Append('\n');
        }
        return new Result(output.ToString());
    }
}
