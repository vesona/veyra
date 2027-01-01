using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>
/// How many files a program may have open: ulimit in a shell, limits.conf for a new login, and LimitNOFILE= for a
/// service. Only this one limit is kept.
/// </summary>
public sealed partial class SimCommands
{
    // What a login starts with on Ubuntu, and the most the kernel allows without being told otherwise.
    private const long SoftFiles = 1024, HardFiles = 524288, MostFiles = 1048576;

    private long _softFiles = SoftFiles, _hardFiles = HardFiles;

    private Result Ulimit(List<string> args, string user)
    {
        bool soft = false, hard = false, files = false;
        string? value = null;
        foreach (var a in args)
        {
            if (a.Length > 1 && a[0] == '-')
                foreach (var letter in a[1..])
                    if (letter == 'S') soft = true;
                    else if (letter == 'H') hard = true;
                    else if (letter == 'n') files = true;
                    else return Fail($"bash: ulimit: the simulated server does not have -{letter}, only the limit on open files (-n)", 2);
            else value = a;
        }
        if (!files) return Fail("bash: ulimit: the simulated server only has the limit on open files: add -n", 2);
        if (value is null) return new Result(Number(hard && !soft ? _hardFiles : _softFiles) + "\n");

        long asked;
        if (value == "hard") asked = _hardFiles;
        else if (value == "soft") asked = _softFiles;
        else if (value == "unlimited") asked = long.MaxValue;
        else if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out asked)) return Fail($"bash: ulimit: {value}: invalid number");
        // With neither -S nor -H, both are set.
        var (newSoft, newHard) = (soft || !hard ? asked : _softFiles, hard || !soft ? asked : _hardFiles);
        if (newSoft > newHard) return Fail("bash: ulimit: open files: cannot modify limit: Invalid argument");
        if ((newHard > _hardFiles && user != "root") || newHard > MostFiles) return Fail("bash: ulimit: open files: cannot modify limit: Operation not permitted");
        (_softFiles, _hardFiles) = (newSoft, newHard);
        return new Result("");

        static string Number(long n) => n == long.MaxValue ? "unlimited" : n.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// What pam_limits gives a new login from limits.conf and limits.d, read in order. A line for the user beats one for
    /// a group of theirs, which beats "*". A soft limit above the hard one is brought down to it.
    /// </summary>
    private void LogIn(string user)
    {
        var soft = (Rank: 0, Value: SoftFiles);
        var hard = (Rank: 0, Value: HardFiles);
        var groups = machine.GroupsOf(user).ToHashSet(StringComparer.Ordinal);
        var files = machine.Files.Keys.Where(k => k.StartsWith("/etc/security/limits.d/", StringComparison.Ordinal) && k.EndsWith(".conf", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Prepend("/etc/security/limits.conf");
        foreach (var path in files)
        {
            if (!machine.Files.TryGetValue(path, out var file)) continue;
            foreach (var line in file.Content.Split('\n'))
            {
                var words = line.Split('#')[0].Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (words is not [var who, var type, "nofile", var given]) continue;
                // Wildcards and group lines are not for root, which has to be named.
                var rank = who == user ? 3 : user != "root" && who.StartsWith('@') && groups.Contains(who[1..]) ? 2 : user != "root" && who == "*" ? 1 : 0;
                if (rank == 0) continue;
                var number = given is "unlimited" or "infinity" or "-1" ? MostFiles
                    : long.TryParse(given, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Min(n, MostFiles) : -1;
                if (number < 0) continue;
                if (type is "soft" or "-" && rank >= soft.Rank) soft = (rank, number);
                if (type is "hard" or "-" && rank >= hard.Rank) hard = (rank, number);
            }
        }
        (_softFiles, _hardFiles) = (Math.Min(soft.Value, hard.Value), hard.Value);
    }

    /// <summary>"systemctl show -p LimitNOFILE": the hard limit of a unit's processes, and with "Soft" the soft one.</summary>
    private static string ServiceFiles(SimUnit unit, bool soft)
    {
        var parts = (SimMachine.Setting(unit, "LimitNOFILE") ?? "").Split(':');
        if (long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first))
        {
            var second = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : first;
            return (soft ? first : second).ToString(CultureInfo.InvariantCulture);
        }
        return (soft ? SoftFiles : HardFiles).ToString(CultureInfo.InvariantCulture);
    }
}
