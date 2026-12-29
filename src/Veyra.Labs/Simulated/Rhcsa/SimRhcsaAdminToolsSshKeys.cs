using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>ssh-keygen and ssh-copy-id. The keys look like real ones and are matched like real ones, with no cryptography behind them.</summary>
public sealed partial class SimCommands
{
    private sealed record SshKey(string Type, string Blob, string Comment, string Pass);

    private static string Hash(string text) => text.Length == 0 ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The base64 part of a public key, the same for the same seed.</summary>
    internal static string MakeKey(string type, int bits, string seed)
    {
        var blob = new List<byte>();
        void Field(byte[] bytes)
        {
            blob.AddRange([(byte)(bytes.Length >> 24), (byte)(bytes.Length >> 16), (byte)(bytes.Length >> 8), (byte)bytes.Length]);
            blob.AddRange(bytes);
        }
        byte[] Noise(int length) => [.. Enumerable.Range(0, (length + 31) / 32).SelectMany(n => SHA256.HashData(Encoding.UTF8.GetBytes($"{seed}|{n}"))).Take(length)];
        if (type == "rsa")
        {
            Field("ssh-rsa"u8.ToArray());
            Field([1, 0, 1]);
            Field([0, .. Noise(bits / 8)]);
        }
        else if (type == "ecdsa")
        {
            Field("ecdsa-sha2-nistp256"u8.ToArray());
            Field("nistp256"u8.ToArray());
            Field([4, .. Noise(64)]);
        }
        else
        {
            Field("ssh-ed25519"u8.ToArray());
            Field(Noise(32));
        }
        return Convert.ToBase64String([.. blob]);
    }

    private static string Fingerprint(string blob)
    {
        try { return "SHA256:" + Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(blob))).TrimEnd('='); }
        catch (FormatException) { return "SHA256:invalid"; }
    }

    private const string KeyTop = "-----BEGIN OPENSSH PRIVATE KEY-----\n", KeyEnd = "-----END OPENSSH PRIVATE KEY-----\n";

    private static string PrivateKey(SshKey key)
    {
        var body = Convert.ToBase64String(Encoding.UTF8.GetBytes($"openssh-key-v1\n{key.Type}\n{key.Blob}\n{key.Comment}\n{key.Pass}"));
        return KeyTop + string.Concat(body.Chunk(70).Select(c => new string(c) + "\n")) + KeyEnd;
    }

    private static SshKey? ReadKey(string content)
    {
        if (!content.StartsWith(KeyTop, StringComparison.Ordinal)) return null;
        try
        {
            var body = content[KeyTop.Length..content.IndexOf("-----END", StringComparison.Ordinal)].Replace("\n", "", StringComparison.Ordinal);
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(body)).Split('\n');
            return parts.Length == 5 ? new(parts[1], parts[2], parts[3], parts[4]) : null;
        }
        catch (Exception fault) when (fault is FormatException or ArgumentOutOfRangeException) { return null; }
    }

    // The picture ssh-keygen draws: a walk over the fingerprint.
    private static string Randomart(string fingerprint, string title)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        var field = new int[17, 9];
        var (x, y) = (8, 4);
        foreach (var b in bytes)
            for (var pair = 0; pair < 4; pair++)
            {
                var move = (b >> (pair * 2)) & 3;
                x = Math.Clamp(x + ((move & 1) != 0 ? 1 : -1), 0, 16);
                y = Math.Clamp(y + ((move & 2) != 0 ? 1 : -1), 0, 8);
                field[x, y]++;
            }
        var art = new StringBuilder($"+{$"--[{title}]",-17}+\n".Replace(' ', '-'));
        const string Marks = " .o+=*BOX@%&#/^";
        for (var row = 0; row < 9; row++)
        {
            art.Append('|');
            for (var col = 0; col < 17; col++)
                art.Append(col == x && row == y ? 'E' : col == 8 && row == 4 ? 'S' : Marks[Math.Min(field[col, row], Marks.Length - 1)]);
            art.Append("|\n");
        }
        return art.Append("+----[SHA256]-----+\n").ToString();
    }

    private Result SshKeygen(List<string> args, string user)
    {
        string type = "ed25519", comment = $"{user}@{machine.Name}";
        string? file = null, phrase = null, remove = null;
        var bits = 0;
        var mode = ' ';
        var quiet = false;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] != '-') return Fail("Too many arguments.");
            var letter = a[1];
            if (letter is 'y' or 'l' or 'p') { mode = letter; continue; }
            if (letter == 'q') { quiet = true; continue; }
            var value = a.Length > 2 ? a[2..] : i + 1 < args.Count ? args[++i] : null;
            if (value is null) return Fail($"option requires an argument -- {letter}", 255);
            if (letter == 't') type = value.ToLowerInvariant();
            else if (letter == 'f') file = value;
            else if (letter == 'N') phrase = value;
            else if (letter == 'P') continue;
            else if (letter == 'C') comment = value;
            else if (letter == 'R') remove = value;
            else if (letter == 'b') { if (!int.TryParse(value, out bits)) return Fail("Bits has bad value invalid", 255); }
            else return Fail($"unknown option -- {letter}", 255);
        }
        var home = HomeOf(user);
        if (remove is not null)
        {
            var known = home + "/.ssh/known_hosts";
            var lines = Lines(Read(known, user).Content ?? "");
            var kept = lines.Where(l => !l.Split(' ')[0].Split(',').Contains(remove)).ToList();
            if (kept.Count == lines.Count) return Fail($"Host {remove} not found in {known}", 1);
            Write(known + ".old", Join(lines), user);
            Write(known, Join(kept), user);
            return new Result($"# Host {remove} found\n{known} updated.\nOriginal contents retained as {known}.old\n");
        }
        if (type is not ("ed25519" or "rsa" or "ecdsa")) return Fail($"unknown key type {type}", 255);
        if (bits == 0) bits = type == "rsa" ? 3072 : 256;
        if (type == "rsa" && bits < 1024) return Fail("Invalid RSA key length: minimum is 1024 bits", 255);
        var standard = $"{home}/.ssh/id_{type}";

        if (mode is 'y' or 'l' or 'p')
        {
            var path = Full(file ?? standard);
            var (content, why) = Read(path, user);
            if (why is not null) return Fail($"{path}: {why}", 255);
            var key = ReadKey(content!);
            if (mode == 'l')
            {
                var publicHalf = (key is null ? content! : $"{key.Type} {key.Blob} {key.Comment}").Split(' ');
                return publicHalf.Length < 2 ? Fail($"{path} is not a public key file.", 255)
                    : new Result($"{(publicHalf[0] == "ssh-rsa" ? 3072 : 256)} {Fingerprint(publicHalf[1].Trim())} {string.Join(' ', publicHalf.Skip(2)).Trim()} ({publicHalf[0].Replace("ssh-", "", StringComparison.Ordinal).Split('-')[0].ToUpperInvariant()})\n");
            }
            if (key is null) return Fail($"Load key \"{path}\": invalid format", 255);
            Result Unlocked()
            {
                if (mode == 'y') return new Result($"{key.Type} {key.Blob} {key.Comment}\n");
                Result Save(string fresh)
                {
                    Write(path, PrivateKey(key with { Pass = Hash(fresh) }), user);
                    return new Result("Your identification has been saved with the new passphrase.\n");
                }
                if (phrase is not null) return Save(phrase);
                return !CanAsk ? Fail("Saving the key failed: give the new passphrase with -N.", 255)
                    : Ask("Enter new passphrase (empty for no passphrase): ", true, first => Ask("Enter same passphrase again: ", true,
                        second => first == second ? Save(first) : Fail("Pass phrases do not match.  Try again.", 255)));
            }
            if (key.Pass.Length == 0) return Unlocked();
            return !CanAsk ? Fail($"Load key \"{path}\": incorrect passphrase supplied to decrypt private key", 255)
                : Ask(mode == 'p' ? "Enter old passphrase: " : "Enter passphrase: ", true, typed => Hash(typed) == key.Pass ? Unlocked() : Fail($"Load key \"{path}\": incorrect passphrase supplied to decrypt private key", 255));
        }

        var opening = quiet ? "" : $"Generating public/private {type} key pair.\n";
        if (file is not null) return At(Full(file), opening);
        if (!CanAsk) return Fail("ssh-keygen: the practice server cannot ask for the file name here; give it with -f", 255);
        return Ask($"Enter file in which to save the key ({standard}): ", false, typed => At(typed.Length == 0 ? standard : Full(typed), ""), said: opening);

        Result At(string path, string said)
        {
            if (path.StartsWith(home + "/.ssh/", StringComparison.Ordinal) && !machine.Files.ContainsKey(home + "/.ssh"))
            {
                SshFolder(machine, user);
                if (!quiet) said += $"Created directory '{home}/.ssh'.\n";
            }
            if (!machine.Files.ContainsKey(path)) return Passphrase(path, said);
            if (!CanAsk) return Fail($"{path} already exists.", 1);
            return Ask("Overwrite (y/n)? ", false, typed => typed is "y" or "Y" ? Passphrase(path, "") : new Result("", 1), said: said + $"{path} already exists.\n");
        }

        Result Passphrase(string path, string said)
        {
            if (phrase is not null) return Save(path, phrase, said);
            if (!CanAsk) return Fail("ssh-keygen: the practice server cannot ask for a passphrase here; give it with -N \"\"", 255);
            Result First(string before) => Ask($"Enter passphrase for \"{path}\" (empty for no passphrase): ", true,
                first => Ask("Enter same passphrase again: ", true,
                    second => first == second ? Save(path, first, "") : Ask($"Enter passphrase for \"{path}\" (empty for no passphrase): ", true,
                        again => Ask("Enter same passphrase again: ", true, last => again == last ? Save(path, again, "") : Fail("Passphrases do not match.", 255)),
                        errors: "Passphrases do not match.  Try again.\n")), said: before);
            return First(said);
        }

        Result Save(string path, string secret, string said)
        {
            var count = int.TryParse(machine.Files.GetValueOrDefault("/var/lib/veyralab/keyseq")?.Content, out var n) ? n + 1 : 1;
            machine.Put("/var/lib/veyralab/keyseq", count.ToString(CultureInfo.InvariantCulture));
            var key = new SshKey(type == "rsa" ? "ssh-rsa" : type == "ecdsa" ? "ecdsa-sha2-nistp256" : "ssh-ed25519",
                MakeKey(type, bits, $"{machine.Name}|{user}|{path}|{count}|{machine.Now.Ticks}"), comment, Hash(secret));
            var fresh = !machine.Files.ContainsKey(path);
            if (Write(path, PrivateKey(key), user) is { } no) return new Result(said, 255, $"Saving key \"{path}\" failed: {no}\n");
            if (Write(path + ".pub", $"{key.Type} {key.Blob} {key.Comment}\n", user) is { } not) return new Result(said, 255, $"Saving key \"{path}.pub\" failed: {not}\n");
            machine.Files[path].Mode = SimMachine.Octal("600");
            if (fresh) machine.Files[path + ".pub"].Mode = SimMachine.Octal("644");
            if (quiet) return new Result(said);
            var print = Fingerprint(key.Blob);
            return new Result($"{said}Your identification has been saved in {path}\nYour public key has been saved in {path}.pub\nThe key fingerprint is:\n{print} {comment}\n"
                + $"The key's randomart image is:\n{Randomart(print, $"{type.ToUpperInvariant()} {bits}")}");
        }
    }

    private Result SshCopyId(List<string> args, string user)
    {
        const string Me = "/usr/bin/ssh-copy-id";
        var options = new SshOptions();
        string? identity = null, spec = null, shownOptions = null;
        var force = false;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "-f") force = true;
            else if (a == "-i") identity = i + 1 < args.Count && !args[i + 1].StartsWith('-') && i + 2 < args.Count ? args[++i] : identity;
            else if (a == "-p" && i + 1 < args.Count && int.TryParse(args[i + 1], out options.Port)) shownOptions += $" -p {args[++i]}";
            else if (a == "-o" && i + 1 < args.Count && options.Set(args[i + 1])) shownOptions += $" -o '{args[++i]}'";
            else if (!a.StartsWith('-') && spec is null) spec = a;
            else return Fail($"Usage: {Me} [-h|-?|-f|-n|-s|-x] [-i [identity_file]] [-p port] [[-o <ssh -o options>] ...] [user@]hostname");
        }
        if (spec is null) return Fail($"Usage: {Me} [-h|-?|-f|-n|-s|-x] [-i [identity_file]] [-p port] [[-o <ssh -o options>] ...] [user@]hostname");

        var folder = HomeOf(user) + "/.ssh";
        string? source;
        if (identity is not null)
        {
            source = Full(identity);
            if (!source.EndsWith(".pub", StringComparison.Ordinal)) source += ".pub";
            if (!machine.Files.ContainsKey(source)) return Fail($"\n{Me}: ERROR: failed to open ID file '{source}': No such file or directory");
            options.Identities.Add(source[..^4]);
        }
        else
        {
            source = machine.Files.Where(f => f.Key.StartsWith(folder + "/id", StringComparison.Ordinal) && f.Key.EndsWith(".pub", StringComparison.Ordinal))
                .OrderByDescending(f => f.Value.Modified).Select(f => f.Key).FirstOrDefault();
            if (source is null) return Fail($"{Me}: ERROR: No identities found");
        }
        var (line, why) = Read(source, user);
        var words = (line ?? "").Trim().Split(' ');
        if (why is not null || words.Length < 2) return Fail($"{Me}: ERROR: failed to open ID file '{source}': {why ?? "not a public key"}");
        var already = false;
        var begun = $"{Me}: INFO: Source of key(s) to be installed: \"{source}\"\n{Me}: INFO: attempting to log in with the new key(s), to filter out any that are already installed\n";
        var host = spec[(spec.LastIndexOf('@') + 1)..];
        var target = FindHost(host);
        var login = options.User ?? (spec.Contains('@') ? spec[..spec.LastIndexOf('@')] : user);
        already = !force && target is not null && target.UserExists(login) && Trusts(target, login, words[1]);
        if (!already) begun += $"{Me}: INFO: {1} key(s) remain to be installed -- if you are prompted now it is to install the new keys\n";

        var result = Connect(spec, options, user, (to, name) =>
        {
            if (already) return new Result("", 0, $"\n{Me}: WARNING: All keys were skipped because they already exist on the remote system.\n\t\t(if you think this is a mistake, you may want to use -f option)\n\n");
            SshFolder(to, name);
            var keys = HomeOf(name) + "/.ssh/authorized_keys";
            var there = On(to, name);
            var old = to.Files.GetValueOrDefault(keys)?.Content ?? "";
            if (there.Write(keys, (old.Length == 0 || old.EndsWith('\n') ? "" : "\n") + line!.Trim() + "\n", name, append: true) is { } no)
                return Fail($"{Me}: ERROR: {keys}: {no}");
            to.Files[keys].Mode = SimMachine.Octal("600");
            return new Result($"\nNumber of key(s) added: 1\n\nNow try logging into the machine, with: \"ssh{shownOptions} '{spec}'\"\nand check to make sure that only the key(s) you wanted were added.\n\n");
        });
        return result with { Error = begun + result.Error };
    }
}
