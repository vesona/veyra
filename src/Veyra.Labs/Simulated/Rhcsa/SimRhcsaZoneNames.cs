namespace Veyra.Labs.Simulated;

/// <summary>The short names of time zones, such as CET and CEST. .NET does not give them, and "date" and timedatectl show them.</summary>
public sealed partial class SimMachine
{
    // From the tz database: the name in January and in July, then the places that use it. A zone that is not here has only a number.
    private const string ZoneShortNames = """
        ACDT/ACST|Australia/Adelaide Broken_Hill South Yancowinna
        ACST|Australia/Darwin North
        AEDT/AEST|Antarctica/Macquarie|Australia/ACT Canberra Currie Hobart Melbourne NSW Sydney Tasmania Victoria
        AEST|Australia/Brisbane Lindeman Queensland
        AKST/AKDT|America/Anchorage Juneau Metlakatla Nome Sitka Yakutat
        AST/ADT|America/Glace_Bay Goose_Bay Halifax Moncton Thule|Atlantic/Bermuda|Canada/Atlantic
        AST|America/Anguilla Antigua Aruba Barbados Blanc-Sablon Curacao Dominica Grenada Guadeloupe Kralendijk Lower_Princes Marigot Martinique Montserrat Port_of_Spain Puerto_Rico Santo_Domingo St_Barthelemy St_Kitts St_Lucia St_Thomas St_Vincent Tortola Virgin
        AWST|Australia/Perth West
        CAT|Africa/Blantyre Bujumbura Gaborone Harare Juba Khartoum Kigali Lubumbashi Lusaka Maputo Windhoek
        CDT|America/Havana
        CET/CEST|Africa/Ceuta|Arctic/Longyearbyen|Atlantic/Jan_Mayen|Europe/Amsterdam Andorra Belgrade Berlin Bratislava Brussels Budapest Busingen Copenhagen Gibraltar Ljubljana Luxembourg Madrid Malta Monaco Oslo Paris Podgorica Prague Rome San_Marino Sarajevo Skopje Stockholm Tirane Vaduz Vatican Vienna Warsaw Zagreb Zurich
        CET|Africa/Algiers Tunis
        CST/CDT|America/Chicago Indiana/Knox Indiana/Tell_City Knox_IN Matamoros Menominee North_Dakota/Beulah North_Dakota/Center North_Dakota/New_Salem Ojinaga Rankin_Inlet Resolute
        CST|America/Bahia_Banderas Belize Chihuahua Costa_Rica Edmonton El_Salvador Guatemala Inuvik Managua Merida Mexico_City Monterrey Regina Swift_Current Tegucigalpa Yellowknife|Asia/Chongqing Chungking Harbin Macao Macau Shanghai Taipei|Canada/Mountain Saskatchewan|Mexico/General
        ChST|Pacific/Guam Saipan
        EAT|Africa/Addis_Ababa Asmara Asmera Dar_es_Salaam Djibouti Kampala Mogadishu Nairobi|Indian/Antananarivo Comoro Mayotte
        EET/EEST|Africa/Cairo|Asia/Beirut Famagusta Gaza Hebron Nicosia|Europe/Athens Bucharest Chisinau Helsinki Kiev Kyiv Mariehamn Nicosia Riga Sofia Tallinn Tiraspol Uzhgorod Vilnius Zaporozhye
        EET|Africa/Tripoli|Europe/Kaliningrad
        EST/EDT|America/Detroit Fort_Wayne Grand_Turk Indiana/Indianapolis Indiana/Marengo Indiana/Petersburg Indiana/Vevay Indiana/Vincennes Indiana/Winamac Indianapolis Iqaluit Kentucky/Louisville Kentucky/Monticello Louisville Montreal Nassau New_York Nipigon Pangnirtung Port-au-Prince Thunder_Bay Toronto|Canada/Eastern
        EST|America/Atikokan Cancun Cayman Coral_Harbour Jamaica Panama Rainy_River Winnipeg|Canada/Central
        GMT/BST|Europe/Belfast Guernsey Isle_of_Man Jersey London
        GMT|Africa/Abidjan Accra Bamako Banjul Bissau Conakry Dakar Freetown Lome Monrovia Nouakchott Ouagadougou Sao_Tome Timbuktu|America/Danmarkshavn|Atlantic/Reykjavik St_Helena
        GMT/IST|Europe/Dublin
        HKT|Asia/Hong_Kong
        HST/HDT|America/Adak Atka
        HST|Pacific/Honolulu Johnston
        IST/IDT|Asia/Jerusalem Tel_Aviv
        IST|Asia/Calcutta Kolkata
        JST|Asia/Tokyo
        KST|Asia/Pyongyang Seoul
        MSK|Europe/Kirov Moscow Simferopol Volgograd
        MST/MDT|America/Boise Cambridge_Bay Ciudad_Juarez Denver Shiprock
        MST|America/Creston Dawson Dawson_Creek Fort_Nelson Hermosillo Mazatlan Phoenix Vancouver Whitehorse|Canada/Pacific Yukon|Mexico/BajaSur
        NST/NDT|America/St_Johns|Canada/Newfoundland
        NZDT/NZST|Antarctica/McMurdo South_Pole|Pacific/Auckland
        PKT|Asia/Karachi
        PST/PDT|America/Ensenada Los_Angeles Santa_Isabel Tijuana|Mexico/BajaNorte
        PST|Asia/Manila
        SAST|Africa/Johannesburg Maseru Mbabane
        SST|Pacific/Midway Pago_Pago Samoa
        WAT|Africa/Bangui Brazzaville Douala Kinshasa Lagos Libreville Luanda Malabo Ndjamena Niamey Porto-Novo
        WET/WEST|Atlantic/Canary Faeroe Faroe Madeira|Europe/Lisbon
        WIB|Asia/Jakarta Pontianak
        WIT|Asia/Jayapura
        WITA|Asia/Makassar Ujung_Pandang
        """;

    private static readonly Lazy<Dictionary<string, (string January, string July)>> ShortNames = new(() =>
    {
        var names = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var line in ZoneShortNames.Split('\n'))
        {
            var parts = line.Trim().Split('|');
            var both = parts[0].Split('/');
            foreach (var area in parts[1..])
            {
                var at = area.IndexOf('/') + 1;
                foreach (var place in area[at..].Split(' ')) names[area[..at] + place] = (both[0], both[^1]);
            }
        }
        return names;
    });

    /// <summary>What "date +%Z" says for a zone at a moment: "CET", or "+04" for a zone without letters.</summary>
    internal static string ZoneAbbreviation(string zone, DateTimeOffset at)
    {
        var offset = ZoneOffset(zone, at);
        if (zone is "UTC" or "Etc/UTC") return "UTC";
        if (ShortNames.Value.TryGetValue(zone, out var names))
            return offset == ZoneOffset(zone, new DateTimeOffset(at.Year, 1, 1, 12, 0, 0, TimeSpan.Zero)) ? names.January : names.July;
        return (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString(offset.Minutes == 0 ? "hh" : "hhmm", System.Globalization.CultureInfo.InvariantCulture);
    }
}
