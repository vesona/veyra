using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The operations and checks of mock exam 4. They run the same scripts as a real machine, except for the
/// checks below, which read what the simulator keeps about disks, cards, repositories and timers.
/// </summary>
public sealed partial class SimMachine
{
    private bool ApplyExam4Task(StepSpec step)
    {
        var (here, there) = (RhcsaCatalog.Exam4Setup(step.Op, step.Args), RhcsaCatalog.Exam4PeerSetup(step.Op, step.Args));
        if (here is null && there is null) return false;
        if (there is not null) Exam4SetUpWith(Peers[PeerName], there, step.Op);
        if (here is not null) Exam4SetUpWith(this, here, step.Op);
        return true;
    }

    private static void Exam4SetUpWith(SimMachine machine, string script, string op)
    {
        var ran = new SimCommands(machine) { Interactive = false }.RunSource(script);
        if (ran.Code != 0) throw new InvalidDataException($"{op}: {ran.Output}{ran.Error}");
    }

    private bool? Exam4Holds(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        int Number(string key) => int.Parse(args[key], CultureInfo.InvariantCulture);
        switch (type)
        {
            case "rhcsa_exam4_repo":
                return Repositories().Repos.Any(r => r.Id == A("id") && r.BaseUrl.TrimEnd('/') == A("url").TrimEnd('/') && r.Enabled == (A("enabled") == "yes")
                    && (r.Flag("gpgcheck") ?? DnfMain().GetValueOrDefault("gpgcheck")?.ToLowerInvariant() is "1" or "true" or "yes"));
            case "rhcsa_exam4_one_connection":
                return Profiles().Where(p => p.GetValueOrDefault("connection.interface-name") == A("device")).ToList() is [var only]
                    && string.IsNullOrEmpty(only.GetValueOrDefault("ipv4.gateway"));
            case "rhcsa_exam4_no_label":
                return !ReadDisks().Signatures.Any(s => s.Key.StartsWith(A("disk"), StringComparison.Ordinal) && s.Value.Label == A("label"))
                    && ReadDisks().FindDisk(A("disk"))?.Parts.Any(p => p.Bytes == Number("mib") * DiskSet.MiB) == false;
            case "rhcsa_exam4_group_on":
                return ReadDisks().Groups.FirstOrDefault(g => g.Name == A("group")) is { } group
                    && new[] { A("one"), A("two") }.All(d => group.Pvs.Where(p => p.StartsWith(d, StringComparison.Ordinal))
                        .Sum(p => ReadDisks().PvBytes(p)) / DiskSet.MiB is var here && here >= Number("min") && here <= Number("max"));
            case "rhcsa_exam4_grown":
                return ReadDisks().FindLv($"{A("group")}/{A("volume")}") is var (vg, lv) && lv.Extents * vg.ExtentMiB - Number("from") - Number("by") is >= 0 and <= 4;
            case "rhcsa_exam4_mount_option":
                var inUse = NetworkMounts().Any(m => m.Target == A("folder"));
                Automount(A("folder") + "/.");
                var options = Mounted().LastOrDefault(m => m.Folder == A("folder")).Options ?? NetworkMounts().FirstOrDefault(m => m.Target == A("folder")).Options;
                // Another check may ask whether the folder is still waiting to be used.
                if (!inUse) UnmountNfs(A("folder"));
                return options?.Split(',').Contains(A("option")) == true;
            case "rhcsa_exam4_not_mounted":
                return Mounted().All(m => m.Folder != A("folder")) && NetworkMounts().All(m => m.Target != A("folder")) && FstabEntries().All(e => e.Folder.TrimEnd('/') != A("folder"));
            case "rhcsa_exam4_flatpak_origin":
                return FlatRefs(null).Any(r => r.Id == A("app") && r.Origin == A("remote"));
            case "rhcsa_exam4_swap_on":
                return ActiveSwap().Contains(DiskSet.PathOf($"{A("group")}/{A("volume")}"));
            case "rhcsa_exam4_monthly":
                return CronMatches(A("user"), A("path"), [Number("minute")], [Number("hour")], d => Numbers(A("days")).Contains(d.Day));
            case "rhcsa_exam4_service_nice":
                return UnitNamesOnDisk().Where(u => u.EndsWith(".service", StringComparison.Ordinal)).Select(UnitSettingsOf)
                    .Any(s => s.GetValueOrDefault("ExecStart", "") is var run && run.Contains(A("path"), StringComparison.Ordinal)
                        && (s.GetValueOrDefault("Nice") == A("nice") || System.Text.RegularExpressions.Regex.IsMatch(run, $"nice (-n *|--adjustment=|-){A("nice")} ")));
            case "rhcsa_exam4_weekly":
                return ActiveTimers().Where(IsUnitEnabled).Any(t => UnitSettingsOf(TimerTarget(t)).GetValueOrDefault("ExecStart", "").Contains(A("path"), StringComparison.Ordinal)
                    && UnitSettingsOf(TimerTarget(t)).GetValueOrDefault("User", "") is "" or "root" && Triggers(t).Monotonic.Count == 0
                    && UnitSettingsOf(t).GetValueOrDefault("Persistent") is "true" or "yes" or "1" or "on"
                    && Triggers(t).Calendar is [var when] && when.Normal == $"{A("day")} *-*-* {A("time")}:00");
            default:
                return RhcsaCatalog.Exam4Check(type, args) is { } script ? new SimCommands(this) { Interactive = false }.RunSource(script).Code == 0 : null;
        }
    }
}
