using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// tar with gzip, bzip2 and xz. Nothing is really squeezed: a compressed file is a first line naming the compressor,
/// followed by what it holds, so the sizes are not those of a real machine.
/// </summary>
public sealed partial class SimCommands
{
    private sealed record Squeeze(string Name, string Magic, string Suffix);

    private static readonly Squeeze Gzip = new("gzip", "\u001f\u008bGZ\n", ".gz"), Bzip2 = new("bzip2", "BZh9\u001f\n", ".bz2"), Xz = new("xz", "\u00fd7zXZ\n", ".xz");

    private static Squeeze? SqueezedBy(string content) => new[] { Gzip, Bzip2, Xz }.FirstOrDefault(s => content.StartsWith(s.Magic, StringComparison.Ordinal));

    private Result PracticeTar(List<string> args, string stdin, string user)
    {
        const string Try = "\nTry 'tar --help' or 'tar --usage' for more information.";
        const string Stop = "\ntar: Error is not recoverable: exiting now";
        var mode = '\0';
        var verbose = false;
        var automatic = false;
        Squeeze? with = null;
        string? archive = null, into = null;
        var names = new List<string>();
        var excluded = new List<Regex>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var at = a.IndexOf('=');
                var (name, value) = at > 0 ? (a[..at], a[(at + 1)..]) : (a, null);
                string? Next() => value ?? (i + 1 < args.Count ? args[++i] : null);
                switch (name)
                {
                    case "--create": mode = 'c'; break;
                    case "--list": mode = 't'; break;
                    case "--extract" or "--get": mode = 'x'; break;
                    case "--verbose": verbose = true; break;
                    case "--gzip" or "--gunzip": with = Gzip; break;
                    case "--bzip2": with = Bzip2; break;
                    case "--xz": with = Xz; break;
                    case "--auto-compress": automatic = true; break;
                    case "--file": archive = Next(); break;
                    case "--directory": into = Next(); break;
                    case "--exclude": if (Next() is { Length: > 0 } pattern) excluded.Add(Glob(pattern, false)); break;
                    case "--same-permissions" or "--preserve-permissions" or "--numeric-owner": break;
                    default: return Fail($"tar: the practice server does not have {name}", 2);
                }
            }
            else if ((a.Length > 1 && a[0] == '-') || (i == 0 && a.Length > 0))
            {
                var letters = a.TrimStart('-');
                for (var n = 0; n < letters.Length; n++)
                {
                    var letter = letters[n];
                    if (letter is 'c' or 't' or 'x') mode = letter;
                    else if (letter == 'v') verbose = true;
                    else if (letter == 'z') with = Gzip;
                    else if (letter == 'j') with = Bzip2;
                    else if (letter == 'J') with = Xz;
                    else if (letter == 'a') automatic = true;
                    else if (letter == 'p') continue;
                    else if (letter is 'f' or 'C')
                    {
                        // With a dash, what is left of the word is the value: -fbackup.tar.
                        var value = a[0] == '-' && n + 1 < letters.Length ? letters[(n + 1)..] : i + 1 < args.Count ? args[++i] : null;
                        if (value is null) return Fail($"tar: option requires an argument -- '{letter}'{Try}", 64);
                        if (letter == 'f') archive = value;
                        else into = value;
                        if (a[0] == '-' && n + 1 < letters.Length) break;
                    }
                    else if (letter is 'r' or 'u' or 'A' or 'd' or 'P') return Fail($"tar: the practice server does not have -{letter}", 2);
                    else return Fail($"tar: invalid option -- '{letter}'{Try}", 2);
                }
            }
            else names.Add(a);
        }
        if (mode == '\0') return Fail("tar: You must specify one of the '-Acdtrux', '--delete' or '--test-label' options" + Try, 2);
        archive ??= "-";

        if (mode == 'c')
        {
            if (automatic && with is null)
                with = archive.EndsWith(".gz", StringComparison.Ordinal) || archive.EndsWith(".tgz", StringComparison.Ordinal) ? Gzip
                    : archive.EndsWith(".bz2", StringComparison.Ordinal) || archive.EndsWith(".tbz2", StringComparison.Ordinal) ? Bzip2
                    : archive.EndsWith(".xz", StringComparison.Ordinal) || archive.EndsWith(".txz", StringComparison.Ordinal) ? Xz : null;
            var made = Pack("-", into, names, verbose, zip: false, user);
            if (made.Output.Length == 0) return made;
            // With the archive printed, Pack lists names among its complaints.
            var listed = made.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var shown = listed.Where(l => !l.StartsWith("tar: ", StringComparison.Ordinal)).ToList();
            var errors = Join(listed.Where(l => l.StartsWith("tar: ", StringComparison.Ordinal)));
            var packed = made.Output;
            if (excluded.Count > 0)
            {
                // A pattern may begin at any part of the path. With a folder, all that is in it is left out.
                bool Left(string name)
                {
                    var parts = name.TrimEnd('/').Split('/');
                    for (var end = 1; end <= parts.Length; end++)
                        for (var from = 0; from < end; from++)
                            if (excluded.Any(e => e.IsMatch(string.Join('/', parts[from..end])) || from == 0 && names.Any(n => n.StartsWith('/')) && e.IsMatch('/' + string.Join('/', parts[..end])))) return false;
                    return true;
                }
                var kept = new StringBuilder(TarHead);
                foreach (var m in Members(packed)!.Where(m => Left(m.Name)))
                    kept.Append(CultureInfo.InvariantCulture, $"{m.Kind} {m.Mode} {m.Owner} {m.Group} {m.Modified.Ticks} {m.Content.Length} {m.Name}\n{m.Content}\n");
                packed = kept.ToString();
                shown = shown.Where(Left).ToList();
            }
            if (with is not null) packed = with.Magic + packed;
            if (archive == "-") return new Result(packed, made.Code, errors + Join(shown));
            return Write(Full(archive), packed, user) is { } no
                ? Fail($"tar: {archive}: Cannot open: {no}{Stop}", 2)
                : new Result(Join(shown), made.Code, errors);
        }

        var (read, why) = archive == "-" ? (stdin, null) : Read(Full(archive), user);
        if (why is not null) return Fail($"tar: {archive}: Cannot open: {why}{Stop}", 2);
        var found = SqueezedBy(read!);
        if (with is not null && found != with)
            return Fail($"{(with == Gzip ? "\ngzip: stdin: not in gzip format" : with == Bzip2 ? "bzip2: (stdin) is not a bzip2 file." : "xz: (stdin): File format not recognized")}\ntar: Child returned status {(with == Bzip2 ? 2 : 1)}{Stop}", 2);
        return Unpack(mode, "-", found is null ? read! : read![found.Magic.Length..], into, names, verbose, zip: false, user);
    }

    private Result Compressor(string command, List<string> args, string stdin, string user)
    {
        var kind = command is "gzip" or "gunzip" or "zcat" ? Gzip : command is "bzip2" or "bunzip2" or "bzcat" ? Bzip2 : Xz;
        var program = kind.Name;
        var open = command is "gunzip" or "bunzip2" or "unxz";
        var print = command is "zcat" or "bzcat" or "xzcat";
        if (print) open = true;
        bool keep = false, force = false, verbose = false, list = false, test = false;
        var names = new List<string>();
        foreach (var a in args)
        {
            if (a is "--keep") keep = true;
            else if (a is "--decompress" or "--uncompress") open = true;
            else if (a is "--stdout" or "--to-stdout") print = true;
            else if (a is "--force") force = true;
            else if (a is "--verbose") verbose = true;
            else if (a is "--list") list = true;
            else if (a is "--test") test = true;
            else if (a.Length > 1 && a[0] == '-')
                foreach (var letter in a[1..])
                {
                    if (letter == 'k') keep = true;
                    else if (letter == 'd') open = true;
                    else if (letter == 'c') print = true;
                    else if (letter == 'f') force = true;
                    else if (letter == 'v') verbose = true;
                    else if (letter == 'l') list = true;
                    else if (letter == 't') test = true;
                    else if (!char.IsAsciiDigit(letter)) return Missing(program, $"invalid option -- '{letter}'");
                }
            else names.Add(a);
        }
        if (names.Count == 0)
        {
            if (stdin.Length == 0) return Fail($"{program}: compressed data not written to a terminal. For help, type: {program} -h");
            if (!open) return new Result(kind.Magic + stdin);
            return stdin.StartsWith(kind.Magic, StringComparison.Ordinal) ? new Result(stdin[kind.Magic.Length..]) : Fail($"{program}: stdin: not in {program} format");
        }
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        foreach (var name in names)
        {
            var path = Full(name);
            if (!machine.Files.TryGetValue(path, out var file) || !Reachable(path, user))
            {
                errors.Append($"{program}: {name}: No such file or directory\n");
                code = 1;
                continue;
            }
            if (file.IsDirectory)
            {
                errors.Append($"{program}: {name} is a directory -- ignored\n");
                code = 2;
                continue;
            }
            var (content, unread) = Read(path, user);
            if (unread is not null)
            {
                errors.Append($"{program}: {name}: {unread}\n");
                code = 1;
                continue;
            }
            var squeezed = content!.StartsWith(kind.Magic, StringComparison.Ordinal);
            if (test)
            {
                if (squeezed) { if (verbose) errors.Append($"{name}:\t OK\n"); continue; }
                errors.Append($"\n{program}: {name}: not in {program} format\n");
                code = 1;
                continue;
            }
            if (list)
            {
                var size = squeezed ? Encoding.UTF8.GetByteCount(content[kind.Magic.Length..]) : 0;
                if (!squeezed) { errors.Append($"{program}: {name}: not in {program} format\n"); code = 1; }
                else if (kind == Gzip) output.Append(CultureInfo.InvariantCulture, $"         compressed        uncompressed  ratio uncompressed_name\n{SizeOf(file),19} {size,19}   0.0% {name.Replace(".gz", "", StringComparison.Ordinal)}\n");
                else output.Append(CultureInfo.InvariantCulture, $"Strms  Blocks   Compressed Uncompressed  Ratio  Check   Filename\n    1       1 {SizeOf(file),10} B {size,10} B  1.000  CRC64   {name}\n");
                continue;
            }
            string target, result;
            if (open)
            {
                if (print)
                {
                    if (!squeezed) { errors.Append($"{(command == "zcat" ? "\ngzip" : program)}: {name}: not in {program} format\n"); code = 1; }
                    else output.Append(content[kind.Magic.Length..]);
                    continue;
                }
                var tail = kind == Gzip && path.EndsWith(".tgz", StringComparison.Ordinal) ? ".tgz" : kind.Suffix;
                if (!path.EndsWith(tail, StringComparison.Ordinal))
                {
                    errors.Append($"{program}: {name}: {(kind == Xz ? "Filename has an unknown suffix, skipping" : "unknown suffix -- ignored")}\n");
                    code = 2;
                    continue;
                }
                if (!squeezed) { errors.Append($"{program}: {name}: {(kind == Xz ? "File format not recognized" : $"not in {program} format")}\n"); code = 1; continue; }
                target = path[..^tail.Length] + (tail == ".tgz" ? ".tar" : "");
                result = content[kind.Magic.Length..];
            }
            else
            {
                if (print) { output.Append(kind.Magic).Append(content); continue; }
                if (path.EndsWith(kind.Suffix, StringComparison.Ordinal))
                {
                    errors.Append(kind == Xz ? $"xz: {name}: File already has '.xz' suffix, skipping\n" : $"{program}: {name} already has {kind.Suffix} suffix -- unchanged\n");
                    continue;
                }
                target = path + kind.Suffix;
                result = kind.Magic + content;
            }
            var shown = name.StartsWith('/') ? target : target[(target.LastIndexOf('/') + 1)..];
            if (machine.Files.ContainsKey(target) && !force)
            {
                errors.Append($"{program}: {shown} already exists;\tnot overwritten\n");
                code = 2;
                continue;
            }
            if (!machine.Allows(machine.Files[Parent(path)], user, 2) || Write(target, result, user) is not null)
            {
                errors.Append($"{program}: {shown}: Permission denied\n");
                code = 1;
                continue;
            }
            var made = machine.Files[target];
            (made.Mode, made.Modified) = (file.Mode, file.Modified);
            if (user == "root") (made.Owner, made.Group) = (file.Owner, file.Group);
            if (!keep) machine.Files.Remove(path);
            if (verbose) errors.Append(kind == Gzip ? $"{name}:\t  0.0% -- {(keep ? "created" : "replaced with")} {shown}\n" : $"{name}: done\n");
        }
        return new Result(output.ToString(), code, errors.ToString());
    }

    // file knows the archives this server makes; anything else is left to the general shell.
    private Result? CompressedKind(List<string> args, string user)
    {
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        string? Kind(string name)
        {
            if (!machine.Files.TryGetValue(Full(name), out var file) || file.IsDirectory || file.Link is not null || !machine.Allows(file, user, 4)) return null;
            var squeeze = SqueezedBy(file.Content);
            if (squeeze == Gzip) return "gzip compressed data, from Unix, original size modulo 2^32 " + (file.Content.Length - Gzip.Magic.Length);
            if (squeeze == Bzip2) return "bzip2 compressed data, block size = 900k";
            if (squeeze == Xz) return "XZ compressed data, checksum CRC64";
            return file.Content.StartsWith(TarHead, StringComparison.Ordinal) ? "POSIX tar archive (GNU)" : null;
        }
        if (names.Count == 0 || !names.Any(n => Kind(n) is not null)) return null;
        var width = names.Max(n => n.Length) + 2;
        return new Result(Join(names.Select(n => (n + ":").PadRight(width) + (Kind(n) ?? FileKind([n], user).Output[(n.Length + 2)..].TrimEnd('\n')))));
    }
}
