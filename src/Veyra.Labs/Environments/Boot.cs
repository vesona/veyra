using System.Text.RegularExpressions;

namespace Veyra.Labs.Environments;

/// <summary>
/// A server that does not start properly: a data disk that /etc/fstab no longer finds, or a default target that leaves the
/// server half started. Simulated only, because breaking either on a real VM can leave it unreachable.
/// </summary>
public static class BootLab
{
    public const string Folder = "/srv/data";
    public const string Device = "/dev/sdb1";
    public const string Label = "orders";
    public const string Uuid = "7d1c5b52-3f0e-4a8d-9a57-2c6e1f4b9d20";
    /// <summary>The disk that was replaced: what a stale fstab line still names.</summary>
    public const string OldUuid = "1a9f4c6e-88b1-4d2f-b0a3-5e7c2d9f6a11";
    public const string RootUuid = "c4e8a2d6-5b17-49f3-8e0c-91d5f3a7b642";
    public const string Unit = "status-page";
    public const string Page = "Orders are being taken.\n";
    public const string Orders = "order,item,quantity\n1001,pallet,4\n1002,label roll,20\n";
    public const string DefaultTarget = "/etc/systemd/system/default.target";
    public const string TargetFolder = "/usr/lib/systemd/system/";
    public static readonly string[] Targets = ["multi-user.target", "graphical.target", "rescue.target", "emergency.target"];

    public const string UnitText = $"[Unit]\nDescription=Orders page\nAfter=network.target\n\n[Service]\nExecStart=/usr/bin/python3 -m http.server --directory {Folder} 8080\nUser=nobody\nRestart=on-failure\n\n[Install]\nWantedBy=multi-user.target\n";

    public static string Fstab(string dataUuid) =>
        $"# <file system>  <mount point>  <type>  <options>  <dump>  <pass>\nUUID={RootUuid} / ext4 defaults 0 1\nUUID={dataUuid} {Folder} ext4 defaults 0 2\n";
}

public static partial class OperationCatalog
{
    public const string BootDataDisk = "boot_data_disk", BootTarget = "boot_target";

    /// <summary>Whether a step has no script for a real VM, because it could leave one out of reach.</summary>
    // The practice tasks are graded after a restart, which only the simulated server can do for them.
    public static bool SimulatedOnly(string op) => op is BootDataDisk or BootTarget or RouteNetwork or InstallBoard or InstallTeamGit or InstallHomeDatabase || op.StartsWith(RhcsaCatalog.Prefix, StringComparison.Ordinal);

    private static bool ValidateBoot(StepSpec step)
    {
        if (step.Op == BootDataDisk) return true;
        if (step.Op != BootTarget) return false;
        Arg(step, "target", BootTargetPattern());
        return true;
    }

    [GeneratedRegex(@"\A(rescue|emergency)\.target\z")] private static partial Regex BootTargetPattern();
}

public static partial class CheckCatalog
{
    private static CheckProbe? BootProbe(ConditionSpec check) => check.Type switch
    {
        "boot_data_mounted" => new($"findmnt -no SOURCE {BootLab.Folder}", o => o.Trim() == BootLab.Device),
        // Read as the next start reads it: no line that stops it, and the data disk among those mounted then.
        "boot_fstab_good" => new($"findmnt --verify >/dev/null 2>&1 && findmnt --fstab -no OPTIONS {BootLab.Folder}",
            o => o.Trim().Length > 0 && !o.Trim().Split(',').Contains("noauto")),
        "boot_default_target" => new("systemctl get-default", o => o.Trim() is "multi-user.target" or "graphical.target"),
        _ => null,
    };
}
