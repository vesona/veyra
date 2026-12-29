# The practice server's manual pages

`man`, `man -k`, `--help`, the shell's `help` and `/usr/share/doc` on the RHCSA practice server show the real text of
Rocky Linux 10. `build.py` takes it from a Rocky root folder and writes three files:

| File | What it is |
| --- | --- |
| `src/Veyra.Labs/Simulated/Rhcsa/Manuals/manuals.br` | The texts, one Brotli stream, built into the program. |
| `third-party/rhcsa-man-sources.tar.xz` | The sources of the pages, as their licenses ask. |
| `third-party/rhcsa-manuals-licenses.txt` | Packages, licenses and license texts. The app ships a copy. |

What is carried is listed in `pages.txt`, `help.txt`, `builtins.txt` and `docs.txt`. Add a name there and build again.

## Building

On Linux, as root, with `brotli` installed:

1. Unpack the Rocky 10 container image (`Rocky-10-Container-Base.latest.x86_64.tar.xz` from
   dl.rockylinux.org/pub/rocky/10/images/x86_64/) into an empty folder, say `rocky`, and give it `/dev` and `/proc`.
2. In it, remove `tsflags=nodocs` from `/etc/dnf/dnf.conf`, `dnf install` the packages that own the pages, and
   `dnf reinstall` those the image already had (they came without their pages).
3. `python3 -I build.py rocky manuals.br rhcsa-man-sources.tar.xz rhcsa-manuals-licenses.txt`

`ROCKY_ROOT` may also be `/`, when it runs inside a Rocky container. It prints what it could not find.

Every page in the index names its package. The practice server hides the pages of the packages in `BringTheirPages`
(`SimRhcsaManuals.cs`) until they are installed. A new page of a package that is not there at first belongs in that list.
When a package keeps its license text in another one, add it to `LICENSE_IN` in `build.py`.
 `dnf.8` is a link to another package's page and needs `python3-dnf` installed.
