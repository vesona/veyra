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
                return FindUser(a["user"]) is { } user && user.Gecos == a["comment"] && user.Shell == a["shell"]
                    && FindShadow(user.Name)?.Expire == DateOnly.ParseExact(a["expires"], "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber
                        - new DateOnly(1970, 1, 1).DayNumber;
            case "rhcsa_docs_login_default":
                return Words(Text(LoginDefsPath)).LastOrDefault(w => w[0] == a["key"]) is [_, var value, ..] && value == a["value"];
            case "rhcsa_docs_journal_size":
                return JournalSetting("SystemMaxUse") == a["mib"] + "M";
            case "rhcsa_docs_time_source":
                var sources = ChronyLines().Where(l => l[2] is "server" or "pool").ToList();
                return sources.Count == 1 && sources[0][2] == "server" && sources[0][3] == a["server"] && sources[0].Skip(4).Contains("iburst")
                    && IsUnitEnabled("chronyd.service") && IsUnitActive("chronyd.service");
            default:
                return null;
        }
    }

    private static IEnumerable<string[]> Words(string text) => text.Split('\n')
        .Select(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        .Where(w => w.Length > 0 && w[0][0] != '#');
}
