using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

// How the faults of the broken-server tasks are put into the practice server.
public sealed partial class SimMachine
{
    private bool ApplyBrokenTask(StepSpec step)
    {
        string A(string key) => step.Args[key];
        switch (step.Op)
        {
            case "rhcsa_broken_unlisted":
                Files["/etc/fstab"].Content = string.Join('\n', Files["/etc/fstab"].Content.Split('\n')
                    .Where(line => !line.Contains($" {A("folder")} ", StringComparison.Ordinal)));
                Detach(A("folder"));
                return true;
            case "rhcsa_broken_mask":
                EnableUnit(A("unit"), false);
                StopUnit(A("unit"));
                Put(UnitFolder + A("unit"), "", "root", "root", "777");
                Files[UnitFolder + A("unit")].Link = "/dev/null";
                return true;
            case "rhcsa_broken_backup":
                RunAs($"useradd -r -s /sbin/nologin {A("user")}", "root");
                Folder(A("folder"));
                Put(A("script"), RhcsaCatalog.BackupScript(A("source"), A("folder")), mode: "644");
                Put(UnitFolder + "backup-web.service", RhcsaCatalog.BackupService(A("user"), A("script")));
                Put(UnitFolder + "backup-web.timer", RhcsaCatalog.BackupTimer);
                return true;
            default:
                return false;
        }
    }
}
