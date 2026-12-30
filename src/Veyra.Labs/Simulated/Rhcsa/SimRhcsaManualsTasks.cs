using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>What the lookup drills' checks see on the practice server. See Environments/RhcsaManuals.cs.</summary>
public sealed partial class SimMachine
{
    private bool? ManualsHolds(string type, IReadOnlyDictionary<string, string> a)
    {
        switch (type)
        {
            case "rhcsa_docs_account":
                return FindUser(a["user"]) is { } user && user.Gecos == a["comment"] && (user.Shell == a["shell"] || user.Shell == "/usr" + a["shell"])
                    && FindShadow(user.Name)?.Expire == DateOnly.ParseExact(a["expires"], "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber
                        - new DateOnly(1970, 1, 1).DayNumber;
            case "rhcsa_docs_login_default":
                return Words(Text(LoginDefsPath)).FirstOrDefault(w => w[0] == a["key"]) is [_, var value, ..] && value == a["value"];
            case "rhcsa_docs_journal_size":
                // Exactly this size, or no more than it where the ticket sets only a limit ("most").
                var asked = long.Parse(a["mib"], CultureInfo.InvariantCulture) << 20;
                return Bytes(JournalSetting("SystemMaxUse")) is var most && (a.ContainsKey("most") ? most > 0 && most <= asked : most == asked);
            case "rhcsa_docs_time_source":
                var sources = ChronyLines().Where(l => l[2] is "server" or "pool").ToList();
                return sources.Count == 1 && sources[0][3] == a["server"] && sources[0].Skip(4).Contains("iburst")
                    && IsUnitEnabled("chronyd.service") && IsUnitActive("chronyd.service");
            default:
                return null;
        }
    }

    // A size as systemd reads it: a number, alone or with K, M, G or T in steps of 1024.
    private static long Bytes(string? size)
    {
        if (size is not { Length: > 0 }) return 0;
        size = size.Replace(" ", "", StringComparison.Ordinal);
        var step = "KMGT".IndexOf(size[^1]);
        return long.TryParse(step < 0 ? size : size[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n < 1 << 20
            ? n << (10 * (step + 1)) : 0;
    }

    private static IEnumerable<string[]> Words(string text) => text.Split('\n')
        .Select(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        .Where(w => w.Length > 0 && w[0][0] != '#');
}
