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
                DropFstabLine(A("folder"));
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
            case "rhcsa_broken_runtime":
                EnableUnit("httpd.service", false);
                RunAs($"firewall-cmd --add-port={A("port")}/tcp", "root");
                RunAs($"setsebool {A("boolean")} on", "root");
                Activate(new() { ["connection.id"] = "enp2s0", ["connection.uuid"] = NameUuid("enp2s0 by hand"),
                    ["ipv4.method"] = "manual", ["ipv4.addresses"] = A("address") }, "enp2s0");
                DropFstabLine(A("folder"));
                return true;
            case "rhcsa_broken_fstab_line":
                Files["/etc/fstab"].Content = string.Join('\n', Files["/etc/fstab"].Content.Split('\n')
                    .Select(line => line.Contains($" {A("folder")} ", StringComparison.Ordinal) ? RhcsaCatalog.FstabLine(step.Args) : line));
                Reboot();
                return true;
            case "rhcsa_broken_people":
                Put("/root/people.txt", RhcsaCatalog.PeopleFile);
                return true;
            default:
                return false;
        }
    }

    private void DropFstabLine(string folder) =>
        Files["/etc/fstab"].Content = string.Join('\n', Files["/etc/fstab"].Content.Split('\n')
            .Where(line => !line.Contains($" {folder} ", StringComparison.Ordinal)));

    private bool? BrokenHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        const string script = "/usr/local/bin/make-accounts";
        switch (type)
        {
            case RhcsaCatalog.AccountsMade:
                if (!Runnable(script)) return false;
                // People and groups the script has not seen, twice: the second time everybody exists.
                Put("/var/tmp/crew", "newkim:crew9\nstudent:crew9\nnewmax:crew9\nnewlou:deck9");
                string[] Try() => [.. RunAs($"{script} /var/tmp/crew", "root").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())];
                bool In(string user, string group) => RunAs($"id -nG {user}", "root").Output.Split([' ', '\n']).Contains(group);
                return Try().SequenceEqual(["newkim: created", "student: exists", "newmax: created", "newlou: created"])
                    && Try().SequenceEqual(["newkim: exists", "student: exists", "newmax: exists", "newlou: exists"])
                    && In("newkim", "crew9") && RunAs("id -gn newkim", "root").Output.Trim() != "crew9" && In("newmax", "crew9") && In("newlou", "deck9") && !In("student", "crew9");
            case RhcsaCatalog.AccountsUsage:
                return Runnable(script) && RunAs(script, "root") is { Code: 2 } usage && usage.Output.Trim().Length == 0
                    && usage.Error.Contains("usage: make-accounts FILE", StringComparison.OrdinalIgnoreCase);
            default:
                return null;
        }
    }
}
