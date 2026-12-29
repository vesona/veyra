#!/usr/bin/env python3
"""Builds manuals.br for the practice server from a real Rocky Linux 10 root folder (see README.md).

Usage: python3 -I build.py ROCKY_ROOT OUTPUT.br SOURCES.tar.xz LICENSES.txt
"""
import gzip, io, os, re, subprocess, sys, tarfile

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT, OUTPUT, SOURCES, LICENSES = sys.argv[1:5]
WIDTH = "80"
SMALL_DOC = 9000  # bytes: the largest file kept from /usr/share/doc
KEPT_DOC = re.compile(r"(?i)^readme(\.md|\.rst)?$|\.conf$|\.example$|timespec|getopt-example\.bash")


def rocky(*command, **extra):
    env = ["PATH=/usr/sbin:/usr/bin", "LANG=C.UTF-8", "MANWIDTH=" + WIDTH, "HOME=/root"]
    env += [f"{k}={v}" for k, v in extra.items()]
    return subprocess.run(["chroot", ROOT, "/usr/bin/env", "-i", *env, *command],
                          capture_output=True, text=True, errors="replace", timeout=120)


def words(name):
    with open(os.path.join(HERE, name)) as f:
        return [line.strip() for line in f if line.strip() and not line.startswith("#")]


def marks(text):
    """Turns the typewriter bold and underline of a printed page into three short marks."""
    out, open_mark, i = [], "", 0
    while i < len(text):
        mark, step, char = "", 1, text[i]
        if i + 2 < len(text) and text[i + 1] == "\b":
            mark = "\x01" if text[i + 2] == char else "\x02" if char == "_" else "\x01"
            char, step = text[i + 2], 3
            while i + step + 1 < len(text) and text[i + step] == "\b":
                char, step = text[i + step + 1], step + 2
        if mark != open_mark and not (char == " " and mark == ""  and open_mark and i + step + 1 < len(text) and text[i + step + 1] == "\b"):
            if open_mark:
                out.append("\x03")
            out.append(mark)
            open_mark = mark
        out.append(char)
        i += step
    if open_mark:
        out.append("\x03")
    return "".join(out)


def page_notices(sources):
    """The copyright and permission comments at the top of each page source, which their licenses want kept."""
    notices = {}
    for page, raw in sorted(sources.items()):
        head = []
        for line in raw.decode(errors="replace").splitlines():
            comment = re.match(r"""(?:\.|')?\s*\\["#] ?(.*)""", line)
            if comment:
                head.append(comment[1].rstrip())
            elif line.startswith((".Sh", ".SH")):
                break
        text = "\n".join(head).strip()
        if re.search(r"(?i)copyright|SPDX", text):
            notices.setdefault(text, []).append(page)
    return notices


def licenses(paths, sources):
    """Which package each carried page came from, its license, and the license texts those packages ship."""
    owners = sorted(set(rocky("rpm", "-qf", "--qf", "%{NAME}\\n", *paths).stdout.split()))
    out = ["Manual pages, help texts and documentation files of the RHCSA practice server",
           "", "They come from these Rocky Linux 10 packages. Each keeps the license of its package; none is under the",
           "MIT License of Veyra Labs. The page sources are in third-party/rhcsa-man-sources.tar.xz of the Veyra",
           "repository (https://github.com/vesona/veyra), and the complete source packages are at",
           "https://dl.rockylinux.org/pub/rocky/10/ under */source/tree/.", ""]
    texts = {}
    for owner in owners:
        out.append(rocky("rpm", "-q", "--qf", "%{NAME}: %{LICENSE} (source package %{SOURCERPM})", owner).stdout)
        files = rocky("rpm", "-q", "--licensefiles", owner).stdout.split()
        files += [f for f in rocky("rpm", "-ql", owner).stdout.split()
                  if re.search(r"/(COPYING|LICEN[CS]E)[^/]*$", f) and f not in files]
        for file in files:
            full = ROOT + file
            if os.path.isfile(full) and not os.path.islink(full):
                with open(full, encoding="utf-8", errors="replace") as f:
                    texts.setdefault(f.read(), []).append(file)
    # vim-common's pages are under the Vim license, which another of its packages ships.
    with open(f"{ROOT}/usr/share/licenses/vim-data/LICENSE", encoding="utf-8", errors="replace") as f:
        texts.setdefault(f.read(), []).append("/usr/share/licenses/vim-data/LICENSE")
    for text, pages in page_notices(sources).items():
        texts.setdefault(text, []).extend(pages)
    for text, files in texts.items():
        out += ["", "=" * 100, ", ".join(files), "=" * 100, "", text.rstrip()]
    with open(LICENSES, "w", encoding="utf-8") as f:
        f.write("\n".join(out) + "\n")


def main():
    wanted = [w for line in words("pages.txt") for w in line.split()]
    entries, source_of, sources, missing = {}, {}, {}, []
    rocky("mandb", "-q")
    for page in wanted:
        name, section = page.rsplit(".", 1)
        path = rocky("man", "-w", section, name).stdout.strip()
        if not path:
            missing.append(page)
            continue
        shown = rocky("man", "-P", "cat", section, name, MAN_KEEP_FORMATTING="1", GROFF_NO_SGR="1").stdout
        entries["man/" + page] = marks(shown)
        source_of[path] = page
        real = os.path.realpath(ROOT + path) if not os.path.islink(ROOT + path) else os.path.join(os.path.dirname(ROOT + path), os.readlink(ROOT + path))
        with gzip.open(real, "rb") as f:
            raw = f.read()
        if raw.startswith(b".so "):  # the page only points at another one, whose source is the one to keep
            target = raw.split()[1].decode()
            with gzip.open(f"{ROOT}/usr/share/man/{target}.gz", "rb") as f:
                raw += f.read()
        sources[page] = raw

    # "man -k" and "man -f" print these lines. A name that opens a carried page is an alias of it.
    index = []
    for line in rocky("apropos", "-l", ".").stdout.splitlines():
        found = re.match(r"(\S+) \(([^)]+)\)\s+- (.*)", line)
        if not found:
            continue
        name, section, summary = found.groups()
        path = rocky("man", "-w", section, name).stdout.strip()
        if path in source_of:
            index.append(f"{name}\t{section}\t{source_of[path]}\t{summary}")
    entries["whatis"] = "\n".join(sorted(index)) + "\n"

    for line in words("help.txt"):
        command = line.split()
        done = rocky(*command)
        text = done.stdout if len(done.stdout) >= len(done.stderr) else done.stderr
        if len(text) < 40:
            missing.append(line)
            continue
        entries["help/" + " ".join(command[:-1])] = text

    for name in words("builtins.txt"):
        entries["builtin/" + name] = rocky("bash", "-c", f"help {name}").stdout

    for folder in words("docs.txt"):
        base = f"{ROOT}/usr/share/doc/{folder}"
        if not os.path.isdir(base):
            missing.append("doc " + folder)
            continue
        entries[f"doc/{folder}/"] = ""
        for at, _, files in os.walk(base):
            for file in sorted(files):
                full = os.path.join(at, file)
                if os.path.islink(full) or os.path.getsize(full) > SMALL_DOC or not KEPT_DOC.search(file):
                    continue
                with open(full, encoding="utf-8", errors="replace") as f:
                    entries[f"doc/{folder}/{os.path.relpath(full, base)}"] = f.read()

    # One stream: a mark, the entry's name, a line break, its text. Compressed together the pages share their words.
    whole = "".join(f"\x1e{name}\n{entries[name]}" for name in sorted(entries))
    subprocess.run(["brotli", "-f", "-q", "11", "-w", "22", "-o", OUTPUT], input=whole.encode(), check=True)

    with tarfile.open(SOURCES, "w:xz") as tar:
        for name in sorted(sources):
            item = tarfile.TarInfo("man-sources/" + name)
            item.size = len(sources[name])
            tar.addfile(item, io.BytesIO(sources[name]))

    # The help texts and documentation files have owners too, which need not own a page.
    programs = {line.split()[0] for line in words("help.txt")} | {"bash"}
    carried = [rocky("bash", "-c", f"command -v {program}").stdout.strip() for program in programs]
    carried += [f"/usr/share/{name}" for name in entries if name.startswith("doc/") and not name.endswith("/")]
    licenses(sorted(source_of) + sorted(path for path in carried if path.startswith("/")), sources)

    print(f"{sum(n.startswith('man/') for n in entries)} pages, {len(index)} names, "
          f"{os.path.getsize(OUTPUT)} bytes compressed, sources {os.path.getsize(SOURCES)} bytes")
    if missing:
        print("missing:", ", ".join(missing))


main()
