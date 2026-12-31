using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>"timedatectl" as the Ubuntu server has it: enough to look, not to change.</summary>
public sealed partial class SimCommands
{
    private Result UbuntuTimedatectl(List<string> args)
    {
        var utc = machine.Clock.GetUtcNow().UtcDateTime;
        // The server keeps the time of the computer it runs on, so it is in that computer's zone.
        var zone = TimeZoneInfo.TryConvertWindowsIdToIanaId(machine.Clock.LocalTimeZone.Id, out var iana) ? iana : machine.Clock.LocalTimeZone.Id;
        var offset = machine.Clock.LocalTimeZone.GetUtcOffset(machine.Clock.GetUtcNow());
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        string At(DateTime time) => time.ToString("ddd yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        switch (words.FirstOrDefault() ?? "status")
        {
            case "status":
                var abbreviation = SimMachine.ZoneAbbreviation(zone, machine.Clock.GetUtcNow());
                return new Result($"               Local time: {At(machine.Now)} {abbreviation}\n           Universal time: {At(utc)} UTC\n                 RTC time: {At(utc)}\n"
                    + $"                Time zone: {zone} ({abbreviation}, {(offset < TimeSpan.Zero ? "-" : "+")}{offset.ToString("hhmm", CultureInfo.InvariantCulture)})\n"
                    + "System clock synchronized: yes\n              NTP service: active\n          RTC in local TZ: no\n");
            case "show":
                return new Result($"Timezone={zone}\nLocalRTC=no\nCanNTP=yes\nNTP=yes\nNTPSynchronized=yes\n");
            case "list-timezones":
                return new Result(Join(SimMachine.Zones));
            default:
                return Fail("The simulated server can only show its time: timedatectl status");
        }
    }
}
