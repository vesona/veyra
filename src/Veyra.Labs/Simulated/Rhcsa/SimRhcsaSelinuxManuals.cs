namespace Veyra.Labs.Simulated;

/// <summary>
/// Manual pages for the SELinux tools, shorter than the real ones and in our own words. On the exam these pages are all
/// the help there is, so the tasks' hints point to them.
/// </summary>
public sealed partial class SimCommands
{
    private static readonly Dictionary<string, string> SelinuxManuals = new(StringComparer.Ordinal)
    {
        ["semanage-fcontext"] = """
            SEMANAGE-FCONTEXT(8)

            NAME
                   semanage-fcontext - SELinux policy management tool for file contexts

            SYNOPSIS
                   semanage fcontext [-h] [-n] [-l] [-C] [-a|-d|-m] [-t TYPE] [-e EQUAL] file_spec

            DESCRIPTION
                   A rule says which context the files matching a path expression should have. Adding a rule changes no
                   file; restorecon applies it.

                   -a  add    -m  modify    -d  delete    -l  list    -C  only the local changes
                   -t TYPE    the SELinux type
                   -e EQUAL   label file_spec the same way as the path EQUAL

            EXAMPLE
                   Give /web and everything in it the type for web content, then apply it:
                   # semanage fcontext -a -t httpd_sys_content_t "/web(/.*)?"
                   # restorecon -R -v /web

                   Label /disk6/home like /home:
                   # semanage fcontext -a -e /home /disk6/home
            """,
        ["semanage-port"] = """
            SEMANAGE-PORT(8)

            NAME
                   semanage-port - SELinux policy management tool for network port types

            SYNOPSIS
                   semanage port [-h] [-l] [-C] [-a|-d|-m] [-t TYPE] [-p tcp|udp] port_name|port_range

            EXAMPLE
                   List all port types:
                   # semanage port -l

                   Allow Apache to listen on tcp port 81 (a port that already has a type needs -m):
                   # semanage port -a -t http_port_t -p tcp 81

                   Allow sshd to listen on tcp port 8991:
                   # semanage port -a -t ssh_port_t -p tcp 8991
            """,
        ["semanage-boolean"] = """
            SEMANAGE-BOOLEAN(8)

            SYNOPSIS
                   semanage boolean [-h] [-l] [-C] [-m (--on|--off)] boolean

            DESCRIPTION
                   -l lists every Boolean with its state now, its saved state and what it is for.
                   A change made with semanage is saved.
            """,
        ["setsebool"] = """
            SETSEBOOL(8)

            SYNOPSIS
                   setsebool [-PNV] boolean value | bool1=val1 bool2=val2 ...

            DESCRIPTION
                   Sets the current state of a Boolean. Without -P the change is gone after a restart.
                   -P  also write the value to the policy on disk, so that it lasts.
            """,
        ["restorecon"] = """
            RESTORECON(8)

            SYNOPSIS
                   restorecon [-r|-R] [-n] [-v] [-F] pathname...

            DESCRIPTION
                   Sets files to the context the policy expects for their path, including local rules.
                   -R  the folder and everything in it    -v  show changes    -n  change nothing, only show
            """,
        ["chcon"] = """
            CHCON(1)

            SYNOPSIS
                   chcon [-R] -t TYPE FILE...
                   chcon [-R] --reference=RFILE FILE...

            DESCRIPTION
                   Changes the context of files. The change is not part of the policy: restorecon or a relabel undoes it.
            """,
        ["ausearch"] = """
            AUSEARCH(8)

            SYNOPSIS
                   ausearch [-m message-type] [-ts start-time] [-c comm] [-i]

            DESCRIPTION
                   Searches the audit log. SELinux refusals have the message type AVC.
                   Start times include recent (the last ten minutes), today and boot.

            EXAMPLE
                   # ausearch -m AVC -ts recent
            """,
    };

    private Result? SelinuxManual(List<string> args)
    {
        var name = args.LastOrDefault() ?? "";
        if (name == "semanage") return new Result("SEMANAGE(8)\n\nSYNOPSIS\n       semanage {fcontext,port,boolean,...}\n\nSEE ALSO\n       semanage-boolean(8), semanage-fcontext(8), semanage-port(8)\n");
        return SelinuxManuals.TryGetValue(name, out var page) ? new Result(page + "\n") : null;
    }
}
