using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The data disk, /etc/fstab and the default target of a server that did not start properly. Everything is kept in the
/// machine's files, so it is saved and restored like the rest.
/// </summary>
public sealed partial class SimMachine
{
    public bool HasDataDisk => Files.ContainsKey(BootLab.Device);
    public bool DataMounted => Files.ContainsKey(BootLab.Folder + "/index.html");

    private void SetUpDataServer()
    {
        Put(BootLab.Device, "", "root", "disk", "660");
        Put(BootLab.Folder + "/.keep", "");
        Files.Remove(BootLab.Folder + "/.keep");
        Put(UnitFolder + BootLab.Unit + ".service", BootLab.UnitText);
        ReloadUnits();
        Units[BootLab.Unit + ".service"] = Units[BootLab.Unit + ".service"] with { Enabled = true };
        SetDefaultTarget("multi-user.target");
    }

    private void ApplyBoot(StepSpec step)
    {
        SetUpDataServer();
        if (step.Op == OperationCatalog.BootDataDisk)
        {
            Put("/etc/fstab", BootLab.Fstab(BootLab.OldUuid));
            Log("systemd[1]", $"dev-disk-by\\x2duuid-{BootLab.OldUuid.Replace("-", "\\x2d")}.device: Job timed out.");
            Log("systemd[1]", $"Timed out waiting for device /dev/disk/by-uuid/{BootLab.OldUuid}.");
            Log("systemd[1]", $"Dependency failed for {BootLab.Folder}.");
            Log("systemd[1]", "Dependency failed for Local File Systems.");
            Log("systemd[1]", "You are in emergency mode. After logging in, type \"journalctl -xb\" to view system logs.");
        }
        else
        {
            Put("/etc/fstab", BootLab.Fstab(BootLab.Uuid));
            MountData();
            SetDefaultTarget(step.Args["target"]);
            Log("systemd[1]", $"Reached target {step.Args["target"]}.");
        }
    }

    public void MountData()
    {
        Put(BootLab.Folder + "/index.html", BootLab.Page);
        Put(BootLab.Folder + "/orders.csv", BootLab.Orders);
    }

    public string DefaultTargetName => Files.GetValueOrDefault(BootLab.DefaultTarget)?.Link is { } link
        ? link[(link.LastIndexOf('/') + 1)..] : "multi-user.target";

    public void SetDefaultTarget(string target) =>
        Files[BootLab.DefaultTarget] = new SimFile { Link = BootLab.TargetFolder + target, Mode = Octal("777"), Modified = Now };
}
